using System.Collections.Concurrent;
using Acaw.Bluetooth.Aap;
using Acaw.Bluetooth.Hci;
using Acaw.Bluetooth.Proxy;

namespace Acaw.Service;

/// <summary>
/// La sonde AAP de la phase W2 : dès que les AirPods sont connectés et chiffrés, elle ouvre le canal AAP, fait la
/// poignée de main, s'abonne aux notifications, et écrit au journal ce qu'ils disent (oreilles, batterie). Elle tourne
/// sur son propre fil, pour ne jamais retenir les tuyaux USB. En W3, l'icône d'ACAW prendra le relais.
/// </summary>
/// <remarks>Aucune demande de clés (opcode 0x30) : rien de secret ne passe, donc rien de secret au journal.</remarks>
internal sealed class AapProbe : IDisposable
{
    private static readonly TimeSpan OpenDelay = TimeSpan.FromSeconds(2);     // laisse Windows installer ses propres canaux
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SetupDelay = TimeSpan.FromMilliseconds(100);
    private const int LoggedPerOpcode = 3;

    private readonly HciProxy _proxy;
    private readonly BlockingCollection<ProxyNotice> _inbox = new();
    private readonly Thread _thread;
    private readonly Dictionary<BdAddr, Session> _sessions = [];
    private readonly Dictionary<ushort, int> _opcodesSeen = [];

    private enum Phase { WaitingToOpen, Opening, WaitingReply, SendingSetup, Ready }

    private sealed class Session
    {
        public Phase Phase { get; set; }
        public DateTime Due { get; set; }
        public EarState? LastEars { get; set; }
    }

    public AapProbe(HciProxy proxy)
    {
        _proxy = proxy;
        _thread = new Thread(Loop) { IsBackground = true, Name = "sonde AAP" };
        _thread.Start();
    }

    public void Post(ProxyNotice notice)
    {
        try
        {
            _inbox.Add(notice);
        }
        catch (InvalidOperationException)
        {
            // Sonde déjà arrêtée (fin de session) : l'avis ne sert plus. Surtout ne pas faire échouer la lecture USB.
        }
    }

    public void Dispose()
    {
        _inbox.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Loop()
    {
        try
        {
            while (!_inbox.IsCompleted)
            {
                if (_inbox.TryTake(out ProxyNotice? notice, 100)) Handle(notice);
                Tick(DateTime.UtcNow);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            // Fin de session.
        }
    }

    private void Handle(ProxyNotice notice)
    {
        switch (notice)
        {
            case LinkEncrypted(_, var address) when !_sessions.ContainsKey(address) && BluetoothRegistry.IsAirPods(address):
                ServiceLog.Info("aap", $"AirPods {address} connectés et chiffrés : ouverture du canal AAP dans 2 s");
                _sessions[address] = new Session { Phase = Phase.WaitingToOpen, Due = DateTime.UtcNow + OpenDelay };
                break;
            case LinkDown(_, var address, var reason) when BluetoothRegistry.IsAirPods(address):
                _sessions.Remove(address);
                ServiceLog.Info("aap", $"AirPods {address} déconnectés (raison 0x{reason:X2})");
                break;
            case AapOpened(var address) when _sessions.TryGetValue(address, out Session? s):
                ServiceLog.Info("aap", "canal AAP ouvert : envoi de la poignée de main");
                _proxy.SendAap(address, AapPacket.Handshake());
                s.Phase = Phase.WaitingReply;
                s.Due = DateTime.UtcNow + ReplyTimeout;
                break;
            case AapClosed(var address, var reason):
                if (_sessions.Remove(address)) ServiceLog.Info("aap", $"canal AAP fermé : {reason}");
                break;
            case AapReceived(var address, var packet) when _sessions.TryGetValue(address, out Session? s):
                Received(address, s, packet);
                break;
        }
    }

    private void Received(BdAddr address, Session session, byte[] packet)
    {
        if (session.Phase == Phase.WaitingReply)
        {
            ServiceLog.Info("aap", "poignée de main : les AirPods ont répondu");
            session.Phase = Phase.SendingSetup;
            session.Due = DateTime.UtcNow + SetupDelay;
        }
        if (EarState.Parse(packet) is { } ears)
        {
            if (ears != session.LastEars) ServiceLog.Info("aap", $"oreilles (0x06) : {ears}");
            session.LastEars = ears;
            return;
        }
        if (BatteryReport.Parse(packet) is { Count: > 0 } levels)
        {
            ServiceLog.Info("aap", $"batterie (0x04) : {BatteryReport.Describe(levels)}");
            return;
        }
        // Les autres messages : leur numéro et leur taille seulement, et pas plus de 3 fois chacun.
        ushort opcode = AapPacket.Opcode(packet) ?? 0xFFFF;
        int seen = _opcodesSeen.GetValueOrDefault(opcode) + 1;
        _opcodesSeen[opcode] = seen;
        if (seen <= LoggedPerOpcode)
            ServiceLog.Info("aap", opcode == 0xFFFF ? $"message sans en-tête AAP ({packet.Length} octets)" : $"message 0x{opcode:X2} ({packet.Length} octets)");
    }

    private void Tick(DateTime now)
    {
        foreach ((BdAddr address, Session session) in _sessions.ToList())
        {
            if (now < session.Due) continue;
            switch (session.Phase)
            {
                case Phase.WaitingToOpen:
                    if (_proxy.OpenAap(address))
                    {
                        session.Phase = Phase.Opening;
                        session.Due = now + OpenTimeout;
                    }
                    else
                    {
                        ServiceLog.Warn("aap", $"ouverture du canal AAP impossible : AirPods {address} plus connectés, ou canal déjà ouvert");
                        _sessions.Remove(address);
                    }
                    break;
                case Phase.Opening:
                    ServiceLog.Warn("aap", "le canal AAP ne s'est pas ouvert en 10 s : abandon jusqu'à la prochaine connexion");
                    _sessions.Remove(address);
                    _proxy.CloseAap(address, "délai d'ouverture dépassé");
                    break;
                case Phase.WaitingReply:
                    ServiceLog.Warn("aap", "pas de réponse à la poignée de main en 10 s : canal fermé");
                    _sessions.Remove(address);
                    _proxy.CloseAap(address, "pas de réponse à la poignée de main");
                    break;
                case Phase.SendingSetup:
                    _proxy.SendAap(address, AapPacket.FeatureFlags());
                    _proxy.SendAap(address, AapPacket.SubscribeAll());
                    ServiceLog.Info("aap", "fonctions annoncées et abonnement aux notifications envoyé");
                    session.Phase = Phase.Ready;
                    session.Due = DateTime.MaxValue;
                    break;
            }
        }
    }
}
