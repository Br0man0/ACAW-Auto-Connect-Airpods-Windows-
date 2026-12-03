using Acaw.Bluetooth.Aap;
using Acaw.Bluetooth.Hci;
using Acaw.Bluetooth.L2cap;

namespace Acaw.Bluetooth.Proxy;

/// <summary>Ce que le proxy signale au service : liaisons, canal AAP, paquets AAP reçus, anomalies.</summary>
public abstract record ProxyNotice;
public sealed record LinkUp(ushort Handle, BdAddr Address) : ProxyNotice;
public sealed record LinkEncrypted(ushort Handle, BdAddr Address) : ProxyNotice;
public sealed record LinkDown(ushort Handle, BdAddr Address, byte Reason) : ProxyNotice;
public sealed record ControllerReset : ProxyNotice;
public sealed record AapOpened(BdAddr Address) : ProxyNotice;
public sealed record AapClosed(BdAddr Address, string Reason) : ProxyNotice;
public sealed record AapReceived(BdAddr Address, byte[] Packet) : ProxyNotice;
public sealed record ProxyWarning(string Message) : ProxyNotice;

/// <summary>
/// Le cœur du proxy HCI : il voit passer tout le trafic entre Windows et l'adaptateur, et y glisse un canal L2CAP à
/// lui (AAP, PSM 0x1001) vers les AirPods, sans que Windows le voie. Aucun fil, aucune horloge, aucun appel à
/// Windows : le service l'appelle sous un verrou, et tout se teste avec des octets écrits à la main.
/// </summary>
/// <remarks>
/// <para><b>Tampons du contrôleur.</b> L'adaptateur n'accepte qu'un nombre limité de paquets ACL en attente
/// (<c>Read_Buffer_Size</c>) et signale ceux qu'il a fini d'envoyer (<c>Number_Of_Completed_Packets</c>). Windows
/// compte de son côté : si ACAW envoie un paquet, il prend une place que Windows croit libre. Le proxy note donc à
/// qui est chaque paquet en vol (file par liaison), fait attendre Windows quand tout est pris, et retire ses propres
/// paquets des comptes annoncés à Windows. ACAW n'a jamais plus d'un paquet en vol.</para>
/// <para><b>Fragments.</b> Un paquet L2CAP long part en plusieurs paquets ACL (un début, des suites) : ACAW ne glisse
/// jamais le sien au milieu de ceux de Windows sur la même liaison.</para>
/// <para><b>Identifiants.</b> Les demandes de signalisation d'ACAW utilisent les identifiants 0xC0 à 0xFF et les CID
/// locaux 0x7F40 à 0x7FFF ; une réponse n'est prise pour ACAW que si son identifiant, son code et son CID
/// correspondent à une demande d'ACAW en attente.</para>
/// <para>Réécrit à partir du fonctionnement de WPods (HciProxy.cs), sans copie de code.</para>
/// </remarks>
public sealed class HciProxyCore
{
    public const ushort FirstLocalCid = 0x7F40;
    public const ushort LastLocalCid = 0x7FFF;
    public const byte FirstSignalId = 0xC0;
    /// <summary>Notre MTU (taille maximale d'un paquet AAP reçu) : le minimum garanti par L2CAP, largement assez.</summary>
    public const ushort OurMtu = 672;

    private readonly HciEventStream _events = new();
    private readonly AclStream _aclIn = new();
    private readonly Dictionary<ushort, Link> _links = [];
    private readonly Queue<ProxyNotice> _notices = new();
    private bool _aclFramed;
    private int _aclBuffers;            // 0 = pas encore connu : ni attente pour Windows, ni envoi pour ACAW
    private int _aclMaxLength = 1021;
    private bool _leShared = true;      // les liaisons LE prennent les tampons ACL tant que l'adaptateur n'a pas dit le contraire
    private int _outstanding;           // paquets en vol dans les tampons ACL (Windows + ACAW)
    private ushort _nextCid = FirstLocalCid;
    private int _droppedEvents;
    private int _droppedAcl;

    /// <summary>Événements à rendre aux lectures de Windows (tuyau d'interruption).</summary>
    public PacketQueue EventsForWindows { get; } = new();

    /// <summary>Données ACL à rendre aux lectures de Windows (bulk IN).</summary>
    public PacketQueue AclForWindows { get; } = new();

    public int Outstanding => _outstanding;
    public int AclBuffers => _aclBuffers;
    public bool AclFramed => _aclFramed;

    private enum Route { Windows, Signaling, Aap }

    private enum ChannelState { WaitingEncryption, Connecting, Configuring, Open }

    private sealed class Channel(ushort localCid)
    {
        public ushort LocalCid { get; } = localCid;
        public ushort RemoteCid { get; set; }
        public ChannelState State { get; set; }
        public bool LocalConfigured { get; set; }
        public bool RemoteConfigured { get; set; }
    }

    private sealed class Link(ushort handle, BdAddr? address, bool isLe)
    {
        public ushort Handle { get; } = handle;
        public BdAddr? Address { get; } = address;
        public bool IsLe { get; } = isLe;
        public bool Encrypted { get; set; }
        public LinkedList<bool> Owners { get; } = new();     // un par paquet en vol, dans l'ordre d'envoi : true = ACAW
        public int OwnOutstanding { get; set; }
        public int WindowsRemaining { get; set; }            // octets restants du paquet L2CAP de Windows en cours
        public Route InboundRoute { get; set; }
        public L2capReassembler Reassembler { get; } = new();
        public byte NextId { get; set; } = FirstSignalId;
        public Dictionary<byte, (byte Code, ushort Cid)> Pending { get; } = [];
        public HashSet<byte> WindowsPending { get; } = [];
        public HashSet<ushort> DeadCids { get; } = [];
        public Channel? Channel { get; set; }
        public Queue<byte[]> Outbox { get; } = new();         // trames L2CAP d'ACAW à envoyer

        public bool Interesting => Channel is not null || Pending.Count > 0 || DeadCids.Count > 0;
    }

    /// <summary>Les avis accumulés depuis le dernier appel.</summary>
    public List<ProxyNotice> DrainNotices()
    {
        var list = _notices.ToList();
        _notices.Clear();
        return list;
    }

    // ───────────── Commandes et événements ─────────────

    /// <summary>Une commande HCI de Windows (transfert de contrôle classe 0x20). Elle part telle quelle.</summary>
    public void OnCommand(ReadOnlySpan<byte> command)
    {
        if (HciCommand.Opcode(command) == HciCommand.Reset)
        {
            ResetState("HCI_Reset de Windows");
            _aclFramed = false; // jusqu'à sa réponse, le tuyau bulk peut porter autre chose que de l'ACL (chargeur Intel)
        }
    }

    /// <summary>Une lecture du tuyau d'interruption. Les événements pour Windows vont dans <see cref="EventsForWindows"/>.</summary>
    public void FeedEvents(ReadOnlySpan<byte> data, bool endsTransfer)
    {
        foreach (byte[] e in _events.Feed(data, endsTransfer))
        {
            if (OnEvent(e) is { } forWindows) EventsForWindows.Add(forWindows);
        }
        if (_events.Dropped != _droppedEvents)
        {
            _droppedEvents = _events.Dropped;
            _notices.Enqueue(new ProxyWarning("événement HCI incomplet abandonné"));
        }
    }

    private byte[]? OnEvent(byte[] e)
    {
        if (e.Length < 2) return e;
        switch (e[0])
        {
            case HciEvent.CommandComplete:
                OnCommandComplete(e);
                return e;
            case HciEvent.ConnectionComplete when e.Length >= 13 && e[2] == 0 && e[11] == 1: // ACL seulement
            {
                var link = new Link(HciEvent.Handle(e, 3), BdAddr.FromHci(e.AsSpan(5, 6)), isLe: false) { Encrypted = e[12] != 0 };
                _links[link.Handle] = link;
                _notices.Enqueue(new LinkUp(link.Handle, link.Address!.Value));
                // Déjà chiffrée dès la connexion (ancien mode de sécurité) : aucun Encryption Change ne suivra.
                if (link.Encrypted) _notices.Enqueue(new LinkEncrypted(link.Handle, link.Address!.Value));
                return e;
            }
            case HciEvent.LeMeta when e.Length >= 6 && e[2] is 0x01 or 0x0A or 0x29 && e[3] == 0:
            {
                ushort handle = HciEvent.Handle(e, 4);
                _links[handle] = new Link(handle, null, isLe: true);
                return e;
            }
            case HciEvent.DisconnectionComplete when e.Length >= 6 && e[2] == 0:
                OnDisconnected(HciEvent.Handle(e, 3), e[5]);
                return e;
            case HciEvent.EncryptionChange or HciEvent.EncryptionChangeV2 when e.Length >= 6 && e[2] == 0:
                OnEncryption(HciEvent.Handle(e, 3), e[5] != 0);
                return e;
            case HciEvent.NumberOfCompletedPackets:
                return HciEvent.RewriteCompletedPackets(e, Completed);
            default:
                return e;
        }
    }

    private void OnCommandComplete(byte[] e)
    {
        if (HciEvent.CompletedStatus(e) != 0) return;
        switch (HciEvent.CompletedOpcode(e))
        {
            case HciCommand.Reset:
                ResetState("adaptateur réinitialisé");
                _aclFramed = true;
                _notices.Enqueue(new ControllerReset());
                break;
            case HciCommand.ReadBufferSize when e.Length >= 11:
                _aclMaxLength = Math.Max(27, (int)BitConverter.ToUInt16(e, 6));
                _aclBuffers = BitConverter.ToUInt16(e, 9);
                break;
            case HciCommand.LeReadBufferSize or HciCommand.LeReadBufferSizeV2 when e.Length >= 9:
                _leShared = BitConverter.ToUInt16(e, 6) == 0 || e[8] == 0;
                break;
        }
    }

    // Number_Of_Completed_Packets : les paquets finis sont retirés de la file de leur liaison, dans l'ordre d'envoi.
    // Ceux d'ACAW ne sont pas annoncés à Windows.
    private int Completed(ushort handle, int count)
    {
        if (!_links.TryGetValue(handle, out Link? link) || !Counted(link)) return count;
        int forWindows = 0;
        for (int i = 0; i < count; i++)
        {
            if (link.Owners.First is not { } first)
            {
                forWindows++; // paquet que le proxy n'a pas vu partir (avant le reset, par exemple) : il est à Windows
                continue;
            }
            bool ours = first.Value;
            link.Owners.RemoveFirst();
            _outstanding = Math.Max(0, _outstanding - 1);
            if (ours) link.OwnOutstanding = Math.Max(0, link.OwnOutstanding - 1);
            else forWindows++;
        }
        return forWindows;
    }

    private bool Counted(Link link) => !link.IsLe || _leShared;

    private void OnDisconnected(ushort handle, byte reason)
    {
        if (!_links.Remove(handle, out Link? link)) return;
        // Les paquets encore en vol sur cette liaison ne seront jamais annoncés finis : leurs places se libèrent.
        if (Counted(link)) _outstanding = Math.Max(0, _outstanding - link.Owners.Count);
        if (link.Channel is not null && link.Address is { } address) _notices.Enqueue(new AapClosed(address, "liaison coupée"));
        if (link.Address is { } a) _notices.Enqueue(new LinkDown(handle, a, reason));
    }

    private void OnEncryption(ushort handle, bool encrypted)
    {
        if (!_links.TryGetValue(handle, out Link? link)) return;
        bool became = encrypted && !link.Encrypted;
        link.Encrypted = encrypted;
        if (!became || link.Address is not { } address) return;
        _notices.Enqueue(new LinkEncrypted(handle, address));
        if (link.Channel is { State: ChannelState.WaitingEncryption }) StartConnect(link);
    }

    private void ResetState(string why)
    {
        foreach (Link link in _links.Values)
        {
            if (link.Channel is not null && link.Address is { } address) _notices.Enqueue(new AapClosed(address, why));
        }
        _links.Clear();
        _outstanding = 0;
        _aclBuffers = 0;
        _leShared = true;
        _aclIn.Reset();
    }

    // ───────────── Données ACL reçues ─────────────

    /// <summary>Une lecture du tuyau bulk IN. Les données pour Windows vont dans <see cref="AclForWindows"/>.</summary>
    public void FeedAclIn(ReadOnlySpan<byte> data, bool endsTransfer)
    {
        if (!_aclFramed)
        {
            AclForWindows.Add(data.ToArray());
            return;
        }
        foreach (byte[] packet in _aclIn.Feed(data, endsTransfer)) RouteInbound(packet);
        if (_aclIn.Dropped != _droppedAcl)
        {
            _droppedAcl = _aclIn.Dropped;
            _notices.Enqueue(new ProxyWarning("paquet ACL incomplet abandonné"));
        }
    }

    private void RouteInbound(byte[] packet)
    {
        if (!_links.TryGetValue(AclPacket.Handle(packet), out Link? link))
        {
            AclForWindows.Add(packet);
            return;
        }
        ReadOnlySpan<byte> data = packet.AsSpan(AclPacket.HeaderLength);
        if (AclPacket.IsStart(packet))
        {
            ushort? cid = AclPacket.Cid(packet);
            link.InboundRoute = !link.Interesting || cid is null ? Route.Windows
                              : cid == link.Channel?.LocalCid || link.DeadCids.Contains(cid.Value) ? Route.Aap
                              : cid == L2capFrame.SignalingCid ? Route.Signaling
                              : Route.Windows;
            if (link.InboundRoute == Route.Windows)
            {
                if (cid == L2capFrame.SignalingCid) ObserveWindowsInbound(link, data);
                AclForWindows.Add(packet);
                return;
            }
            if (link.Reassembler.Start(data, out bool dropped) is { } frame) Deliver(link, frame);
            if (dropped) _notices.Enqueue(new ProxyWarning("paquet L2CAP incomplet abandonné"));
            return;
        }
        if (link.InboundRoute == Route.Windows)
        {
            AclForWindows.Add(packet);
            return;
        }
        if (link.Reassembler.Continue(data) is { } whole) Deliver(link, whole);
    }

    private void Deliver(Link link, byte[] frame)
    {
        if (link.InboundRoute == Route.Signaling)
        {
            OnInboundSignaling(link, frame);
            return;
        }
        ushort cid = L2capFrame.Cid(frame);
        if (link.Channel is { State: ChannelState.Open } channel && cid == channel.LocalCid && link.Address is { } address)
            _notices.Enqueue(new AapReceived(address, L2capFrame.Payload(frame).ToArray()));
        // Sinon : un reste d'un canal déjà fermé, simplement oublié.
    }

    // Les réponses de signalisation que Windows reçoit libèrent ses identifiants.
    private static void ObserveWindowsInbound(Link link, ReadOnlySpan<byte> l2cap)
    {
        if (l2cap.Length < 4 || 4 + BitConverter.ToUInt16(l2cap) != l2cap.Length) return; // fragmenté : tant pis
        foreach (SignalCommand c in SignalCommand.ParseAll(l2cap[4..]) ?? [])
        {
            if (SignalCode.IsResponse(c.Code)) link.WindowsPending.Remove(c.Id);
        }
    }

    private void OnInboundSignaling(Link link, byte[] frame)
    {
        List<SignalCommand>? commands = SignalCommand.ParseAll(L2capFrame.Payload(frame));
        if (commands is null)
        {
            AclForWindows.Add(AclPacket.Build(link.Handle, AclBoundary.Start, frame));
            return;
        }
        var forWindows = new List<SignalCommand>();
        foreach (SignalCommand c in commands)
        {
            if (IsOurs(link, c))
            {
                HandleOurs(link, c);
                continue;
            }
            forWindows.Add(c);
            if (SignalCode.IsResponse(c.Code)) link.WindowsPending.Remove(c.Id);
        }
        if (forWindows.Count == commands.Count)
            AclForWindows.Add(AclPacket.Build(link.Handle, AclBoundary.Start, frame)); // rien pour ACAW : la trame d'origine
        else if (forWindows.Count > 0)
            AclForWindows.Add(AclPacket.Build(link.Handle, AclBoundary.Start, SignalCommand.Frame(forWindows)));
    }

    private static bool IsOurs(Link link, SignalCommand c)
    {
        bool pending = link.Pending.TryGetValue(c.Id, out (byte Code, ushort Cid) request);
        ushort local = link.Channel?.LocalCid ?? 0;
        return c.Code switch
        {
            // Réponses : identifiant en attente, code de la réponse attendue, et notre CID au bon endroit.
            SignalCode.ConnectionResponse => pending && request.Code == SignalCode.ConnectionRequest && c.Word(2) == request.Cid,
            SignalCode.ConfigureResponse => pending && request.Code == SignalCode.ConfigureRequest && c.Word(0) == request.Cid,
            SignalCode.DisconnectionResponse => pending && request.Code == SignalCode.DisconnectionRequest && c.Word(2) == request.Cid,
            // Un rejet n'a pas de CID : il n'est à nous que si Windows n'attend rien sous le même identifiant.
            SignalCode.CommandReject => pending && !link.WindowsPending.Contains(c.Id),
            // Demandes des AirPods sur notre canal.
            SignalCode.ConfigureRequest or SignalCode.DisconnectionRequest => local != 0 && c.Word(0) == local,
            _ => false,
        };
    }

    private void HandleOurs(Link link, SignalCommand c)
    {
        Channel? channel = link.Channel;
        switch (c.Code)
        {
            case SignalCode.ConnectionResponse:
            {
                ushort result = c.Word(4);
                if (result == 1) return; // « en attente » : la vraie réponse suivra, sous le même identifiant
                link.Pending.Remove(c.Id);
                if (channel is null) return;
                if (result != 0)
                {
                    CloseChannel(link, $"ouverture refusée par les AirPods (code {result})", sendDisconnect: false);
                    return;
                }
                channel.RemoteCid = c.Word(0);
                channel.State = ChannelState.Configuring;
                byte id = NextId(link, SignalCode.ConfigureRequest, channel.LocalCid);
                SendSignal(link, SignalCommand.ConfigureRequest(id, channel.RemoteCid, OurMtu));
                return;
            }
            case SignalCode.ConfigureResponse:
            {
                ushort result = c.Word(4);
                if (result == 4) return; // « en attente »
                link.Pending.Remove(c.Id);
                if (channel is null) return;
                if (result != 0)
                {
                    CloseChannel(link, $"configuration refusée par les AirPods (code {result})", sendDisconnect: true);
                    return;
                }
                channel.LocalConfigured = true;
                MaybeOpened(link);
                return;
            }
            case SignalCode.ConfigureRequest when channel is not null:
                SendSignal(link, SignalCommand.ConfigureAccepted(c.Id, channel.RemoteCid));
                if ((c.Word(2) & 0x0001) == 0) channel.RemoteConfigured = true; // pas de suite annoncée
                MaybeOpened(link);
                return;
            case SignalCode.DisconnectionRequest when channel is not null:
                SendSignal(link, SignalCommand.DisconnectionResponse(c.Id, channel.LocalCid, channel.RemoteCid));
                CloseChannel(link, "fermé par les AirPods", sendDisconnect: false);
                return;
            case SignalCode.DisconnectionResponse:
                link.Pending.Remove(c.Id);
                return;
            case SignalCode.CommandReject:
                link.Pending.Remove(c.Id);
                if (channel is not null) CloseChannel(link, "demande rejetée par les AirPods", sendDisconnect: false);
                return;
        }
    }

    private void MaybeOpened(Link link)
    {
        if (link.Channel is not { LocalConfigured: true, RemoteConfigured: true } channel || channel.State == ChannelState.Open) return;
        channel.State = ChannelState.Open;
        _notices.Enqueue(new AapOpened(link.Address!.Value));
    }

    private void CloseChannel(Link link, string reason, bool sendDisconnect)
    {
        if (link.Channel is not { } channel) return;
        if (sendDisconnect && channel.RemoteCid != 0)
        {
            byte id = NextId(link, SignalCode.DisconnectionRequest, channel.LocalCid);
            SendSignal(link, SignalCommand.DisconnectionRequest(id, channel.RemoteCid, channel.LocalCid));
        }
        // Les demandes encore en attente pour ce canal ne servent plus, sauf la déconnexion qu'on vient d'envoyer.
        foreach (byte id in link.Pending.Where(p => p.Value.Code != SignalCode.DisconnectionRequest).Select(p => p.Key).ToList())
            link.Pending.Remove(id);
        link.DeadCids.Add(channel.LocalCid);
        link.Channel = null;
        if (link.Address is { } address) _notices.Enqueue(new AapClosed(address, reason));
    }

    // ───────────── Canal AAP ─────────────

    /// <summary>
    /// Demande l'ouverture du canal AAP vers cette adresse. Il s'ouvre dès que la liaison est chiffrée. Rend false si
    /// l'appareil n'est pas connecté ou qu'un canal existe déjà.
    /// </summary>
    public bool OpenAap(BdAddr address)
    {
        Link? link = _links.Values.FirstOrDefault(l => !l.IsLe && l.Address == address);
        if (link is null || link.Channel is not null) return false;
        link.Channel = new Channel(NextCid()) { State = ChannelState.WaitingEncryption };
        link.DeadCids.Remove(link.Channel.LocalCid);
        if (link.Encrypted) StartConnect(link);
        return true;
    }

    /// <summary>Ferme le canal AAP (abandon, délai dépassé).</summary>
    public void CloseAap(BdAddr address, string reason)
    {
        Link? link = _links.Values.FirstOrDefault(l => !l.IsLe && l.Address == address);
        if (link is not null) CloseChannel(link, reason, sendDisconnect: true);
    }

    /// <summary>Envoie un paquet AAP ; false si le canal n'est pas ouvert.</summary>
    public bool SendAap(BdAddr address, ReadOnlySpan<byte> packet)
    {
        Link? link = _links.Values.FirstOrDefault(l => !l.IsLe && l.Address == address);
        if (link?.Channel is not { State: ChannelState.Open } channel) return false;
        link.Outbox.Enqueue(L2capFrame.Build(channel.RemoteCid, packet));
        return true;
    }

    public bool IsAapOpen(BdAddr address) =>
        _links.Values.Any(l => !l.IsLe && l.Address == address && l.Channel?.State == ChannelState.Open);

    private void StartConnect(Link link)
    {
        Channel channel = link.Channel!;
        channel.State = ChannelState.Connecting;
        byte id = NextId(link, SignalCode.ConnectionRequest, channel.LocalCid);
        SendSignal(link, SignalCommand.ConnectionRequest(id, AapPacket.Psm, channel.LocalCid));
    }

    private void SendSignal(Link link, SignalCommand command) => link.Outbox.Enqueue(SignalCommand.Frame([command]));

    // Un identifiant libre de 0xC0 à 0xFF, ni en attente chez ACAW, ni chez Windows. Les réponses n'en prennent pas.
    private static byte NextId(Link link, byte requestCode, ushort cid)
    {
        for (int tries = 0; tries < 64; tries++)
        {
            byte id = link.NextId;
            link.NextId = id == 0xFF ? FirstSignalId : (byte)(id + 1);
            if (link.Pending.ContainsKey(id) || link.WindowsPending.Contains(id)) continue;
            link.Pending[id] = (requestCode, cid);
            return id;
        }
        link.Pending.Clear(); // 64 demandes sans réponse : on repart de zéro plutôt que de bloquer
        link.Pending[FirstSignalId] = (requestCode, cid);
        return FirstSignalId;
    }

    private ushort NextCid()
    {
        var used = _links.Values.Select(l => l.Channel?.LocalCid ?? 0).ToHashSet();
        for (int tries = 0; tries <= LastLocalCid - FirstLocalCid; tries++)
        {
            ushort cid = _nextCid;
            _nextCid = cid == LastLocalCid ? FirstLocalCid : (ushort)(cid + 1);
            if (!used.Contains(cid)) return cid;
        }
        return FirstLocalCid;
    }

    // ───────────── Envois ─────────────

    /// <summary>
    /// Un transfert bulk OUT de Windows (un ou plusieurs paquets ACL) va partir. Rend false s'il doit attendre une place
    /// dans les tampons du contrôleur ; sinon ses paquets sont notés comme en vol, et il peut partir.
    /// </summary>
    public bool TryReserveWindowsOut(ReadOnlySpan<byte> data)
    {
        if (!_aclFramed || AclPacket.Split(data) is not { } packets) return true;
        int needed = packets.Count(p => _links.TryGetValue(AclPacket.Handle(p), out Link? l) && Counted(l));
        if (_aclBuffers > 0 && needed > 0 && _outstanding + needed > _aclBuffers) return false;
        foreach (byte[] p in packets)
        {
            if (!_links.TryGetValue(AclPacket.Handle(p), out Link? link)) continue;
            if (Counted(link))
            {
                link.Owners.AddLast(false);
                _outstanding++;
            }
            int length = AclPacket.DataLength(p);
            if (AclPacket.IsStart(p))
            {
                link.WindowsRemaining = Math.Max(0, (AclPacket.L2capTotal(p) ?? length) - length);
                if (AclPacket.Cid(p) == L2capFrame.SignalingCid) ObserveWindowsOutbound(link, p.AsSpan(AclPacket.HeaderLength));
            }
            else
            {
                link.WindowsRemaining = Math.Max(0, link.WindowsRemaining - length);
            }
        }
        return true;
    }

    // Les demandes de signalisation de Windows : leurs identifiants sont évités par ACAW tant qu'elles attendent.
    private static void ObserveWindowsOutbound(Link link, ReadOnlySpan<byte> l2cap)
    {
        if (l2cap.Length < 4 || 4 + BitConverter.ToUInt16(l2cap) != l2cap.Length) return;
        if (link.WindowsPending.Count > 64) link.WindowsPending.Clear();
        foreach (SignalCommand c in SignalCommand.ParseAll(l2cap[4..]) ?? [])
        {
            if (SignalCode.IsRequest(c.Code)) link.WindowsPending.Add(c.Id);
        }
    }

    /// <summary>
    /// Les paquets ACL d'ACAW à écrire maintenant, à la suite et sans rien entre eux ; null s'il n'y a rien, ou pas
    /// encore de place (tampons pleins, paquet de Windows en plusieurs fragments en cours, paquet d'ACAW déjà en vol).
    /// </summary>
    public List<byte[]>? NextOwnPackets()
    {
        if (_aclBuffers == 0) return null;
        foreach (Link link in _links.Values)
        {
            if (link.Outbox.Count == 0 || link.WindowsRemaining > 0 || link.OwnOutstanding > 0) continue;
            byte[] frame = link.Outbox.Peek();
            var packets = new List<byte[]>();
            for (int at = 0; at < frame.Length; at += _aclMaxLength)
            {
                int n = Math.Min(_aclMaxLength, frame.Length - at);
                packets.Add(AclPacket.Build(link.Handle, at == 0 ? AclBoundary.Start : AclBoundary.Continuation, frame.AsSpan(at, n)));
            }
            if (Counted(link) && _outstanding + packets.Count > _aclBuffers) continue;
            link.Outbox.Dequeue();
            if (Counted(link))
            {
                foreach (byte[] _ in packets) link.Owners.AddLast(true);
                _outstanding += packets.Count;
                link.OwnOutstanding += packets.Count;
            }
            return packets;
        }
        return null;
    }

    /// <summary>
    /// L'écriture des paquets d'ACAW rendus par <see cref="NextOwnPackets"/> a échoué : ils ne sont pas partis, leurs places
    /// sont rendues (sinon ACAW, qui n'a qu'un paquet en vol, ne pourrait plus jamais rien envoyer).
    /// </summary>
    public void OwnWriteFailed(IReadOnlyList<byte[]> packets)
    {
        if (packets.Count == 0 || !_links.TryGetValue(AclPacket.Handle(packets[0]), out Link? link) || !Counted(link)) return;
        for (int i = 0; i < packets.Count && link.Owners.Last is { Value: true }; i++)
        {
            link.Owners.RemoveLast();
            _outstanding = Math.Max(0, _outstanding - 1);
            link.OwnOutstanding = Math.Max(0, link.OwnOutstanding - 1);
        }
    }

    /// <summary>
    /// Soupape de sécurité : les écritures de Windows attendent depuis trop longtemps. Le compte des paquets en vol est
    /// remis à zéro, pour laisser passer Windows plutôt que de bloquer tout le Bluetooth.
    /// </summary>
    public void ResetCredits()
    {
        foreach (Link link in _links.Values)
        {
            link.Owners.Clear();
            link.OwnOutstanding = 0;
        }
        _outstanding = 0;
    }
}
