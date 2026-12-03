using Acaw.Bluetooth.Hci;
using Acaw.Bluetooth.Proxy;

namespace Acaw.Service;

/// <summary>
/// Le proxy HCI côté service (phase W2) : il fait les vraies lectures et écritures WinUSB des tuyaux HCI et confie
/// toutes les décisions à <see cref="HciProxyCore"/>, sous un seul verrou. Un fil à lui envoie les paquets d'ACAW.
/// </summary>
/// <remarks>
/// <para><b>Lectures (événements, ACL entrant).</b> Une lecture de Windows reçoit d'abord ce qui l'attend déjà. Sinon,
/// le proxy lit l'adaptateur et recommence tant que rien n'est pour Windows (un événement « paquets finis » qui ne
/// concernait qu'ACAW, une réponse destinée au canal AAP…).</para>
/// <para><b>Écritures (ACL sortant).</b> Toutes, celles de Windows comme celles d'ACAW, passent sous le verrou
/// <c>_out</c> : un paquet d'ACAW ne peut donc pas s'intercaler entre la décision et l'écriture d'un paquet de
/// Windows. Une écriture de Windows attend qu'une place se libère dans les tampons du contrôleur ; si elle attend plus
/// de 3 s, le compte est remis à zéro (soupape) : mieux vaut laisser passer que bloquer tout le Bluetooth.</para>
/// </remarks>
internal sealed class HciProxy : IDisposable
{
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(3);
    private const int MaxWarnings = 20;

    private readonly WinUsbDevice _device;
    private readonly byte _events;
    private readonly byte _aclIn;
    private readonly byte _aclOut;
    private readonly HciProxyCore _core = new();
    private readonly object _gate = new();    // protège _core ; sert aussi de signal (Monitor.Wait / PulseAll)
    private readonly Lock _out = new();       // une seule écriture ACL à la fois, décision comprise
    private readonly Thread _sender;
    private readonly AapProbe _probe;
    private volatile bool _stopped;
    private int _warnings;

    public HciProxy(WinUsbDevice device, byte events, byte aclIn, byte aclOut)
    {
        _device = device;
        _events = events;
        _aclIn = aclIn;
        _aclOut = aclOut;
        _probe = new AapProbe(this);
        _sender = new Thread(SendOwnLoop) { IsBackground = true, Name = "proxy AAP" };
        _sender.Start();
    }

    /// <summary>true si ce tuyau passe par le proxy.</summary>
    public bool Handles(byte pipe) => pipe == _events || pipe == _aclIn || pipe == _aclOut;

    public void Dispose()
    {
        _stopped = true;
        lock (_gate) Monitor.PulseAll(_gate);
        _sender.Join(TimeSpan.FromSeconds(2));
        _probe.Dispose();
    }

    /// <summary>Une commande HCI de Windows va partir (elle n'est jamais modifiée).</summary>
    public void OnCommand(ReadOnlySpan<byte> command)
    {
        lock (_gate)
        {
            _core.OnCommand(command);
            Dispatch();
        }
    }

    /// <summary>
    /// Une lecture de Windows sur le tuyau d'événements ou d'ACL entrant. Rend une erreur WinUSB, ou ce qui est pris
    /// (null si <paramref name="stop"/> l'a interrompue avant).
    /// </summary>
    public (int Error, Acaw.Bluetooth.Proxy.PacketQueue.Taken? Taken) Read(byte pipe, int max, Func<bool> stop)
    {
        bool events = pipe == _events;
        var buffer = new byte[events ? 1024 : 4096];
        while (true)
        {
            lock (_gate)
            {
                if ((events ? _core.EventsForWindows : _core.AclForWindows).Take(max) is { } taken) return (0, taken);
            }
            if (stop() || _stopped) return (0, null);
            int error = _device.Read(pipe, buffer, out uint got);
            if (error != 0) return (error, null);
            lock (_gate)
            {
                bool endsTransfer = got < buffer.Length;
                if (events) _core.FeedEvents(buffer.AsSpan(0, (int)got), endsTransfer);
                else _core.FeedAclIn(buffer.AsSpan(0, (int)got), endsTransfer);
                Dispatch();
                Monitor.PulseAll(_gate); // des places ont pu se libérer
            }
        }
    }

    /// <summary>Remet en tête ce qu'une lecture annulée par Windows avait pris.</summary>
    public void PutBack(byte pipe, Acaw.Bluetooth.Proxy.PacketQueue.Taken taken)
    {
        lock (_gate) (pipe == _events ? _core.EventsForWindows : _core.AclForWindows).PutBack(taken);
    }

    /// <summary>Une écriture ACL de Windows : attend une place, puis écrit. 995 si elle est annulée en attendant.</summary>
    public int WriteFromWindows(byte[] data, Func<bool> stop, out uint got)
    {
        got = 0;
        lock (_out)
        {
            DateTime since = DateTime.UtcNow;
            lock (_gate)
            {
                while (!_core.TryReserveWindowsOut(data))
                {
                    if (stop() || _stopped) return 995;
                    if (DateTime.UtcNow - since > StallLimit)
                    {
                        Warn($"écriture de Windows bloquée depuis 3 s ({_core.Outstanding} paquets en vol sur {_core.AclBuffers}) : compte remis à zéro");
                        _core.ResetCredits();
                        continue;
                    }
                    Monitor.Wait(_gate, 100);
                }
            }
            return _device.Write(_aclOut, data, out got);
        }
    }

    // ───── Appelés par la sonde AAP ─────

    public bool OpenAap(BdAddr address) => WithCore(c => c.OpenAap(address));

    public bool SendAap(BdAddr address, byte[] packet) => WithCore(c => c.SendAap(address, packet));

    public void CloseAap(BdAddr address, string reason) => WithCore(c =>
    {
        c.CloseAap(address, reason);
        return true;
    });

    private bool WithCore(Func<HciProxyCore, bool> action)
    {
        lock (_gate)
        {
            bool result = action(_core);
            Dispatch();
            Monitor.PulseAll(_gate); // un paquet d'ACAW attend peut-être son envoi
            return result;
        }
    }

    // Sous _gate : les avis du cœur partent vers la sonde (son propre fil) ou au journal.
    private void Dispatch()
    {
        foreach (ProxyNotice notice in _core.DrainNotices())
        {
            if (notice is ProxyWarning w) Warn(w.Message);
            else if (notice is ControllerReset) ServiceLog.Info("proxy", "adaptateur réinitialisé par Windows : liaisons oubliées");
            else _probe.Post(notice);
        }
    }

    private void Warn(string message)
    {
        if (Interlocked.Increment(ref _warnings) <= MaxWarnings) ServiceLog.Warn("proxy", message);
    }

    private void SendOwnLoop()
    {
        try
        {
            while (!_stopped)
            {
                List<byte[]>? packets;
                lock (_out)
                {
                    lock (_gate) packets = _core.NextOwnPackets();
                    foreach (byte[] packet in packets ?? [])
                    {
                        int error = _device.Write(_aclOut, packet, out _);
                        if (error == 0) continue;
                        if (WinUsbDevice.IsDeviceLost(error)) return;
                        Warn($"envoi d'un paquet d'ACAW : erreur Win32 {error}");
                        lock (_gate) _core.OwnWriteFailed(packets!); // pas parti : sa place est rendue
                        break;
                    }
                }
                if (packets is null)
                {
                    lock (_gate)
                    {
                        if (!_stopped) Monitor.Wait(_gate, 200);
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Adaptateur fermé (fin de session) : plus rien à envoyer.
        }
    }
}
