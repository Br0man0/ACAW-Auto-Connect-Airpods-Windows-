using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Acaw.Core.Ears;

namespace Acaw.Service;

/// <summary>
/// Phase W3 : publie l'état des oreilles sur le tuyau <c>\\.\pipe\ACAW.Ears</c>, pour l'icône d'ACAW et
/// <c>acaw status</c>. Une ligne par changement (contrat : <see cref="EarLine"/>) ; chaque nouveau client reçoit
/// d'abord l'état actuel. Seuls SYSTEM et les administrateurs peuvent écrire ; les utilisateurs connectés lisent.
/// </summary>
/// <remarks>
/// Un fil accepte les clients, un autre leur écrit : la sonde AAP qui publie ne se bloque jamais. Un client qui ne lit
/// plus est abandonné au bout d'une seconde. Un client parti ne se voit qu'en lui écrivant : une ligne vide (ignorée par
/// les lecteurs, voir <see cref="EarLine"/>) part toutes les 30 s, et aussitôt quand le tuyau est plein, pour libérer
/// les places des clients partis (sinon, 8 « acaw status » sans changement d'oreilles et l'icône ne se branchait plus).
/// </remarks>
internal sealed class EarBroadcaster : IDisposable
{
    /// <summary>Le diffuseur du service en marche (null en ligne de commande) : la sonde AAP publie à travers lui.</summary>
    public static EarBroadcaster? Shared { get; set; }

    /// <summary>Publie sur le diffuseur du service, s'il y en a un.</summary>
    public static void Announce(EarReading? reading) => Shared?.Publish(reading);

    internal const int MaxClients = 8;
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(30);
    private const string Ping = ""; // ligne vide : les lecteurs l'ignorent

    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _pingInterval;
    private Task? _ping;

    private readonly string _pipeName;
    private readonly bool _allowCurrentUser;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Item> _items = Channel.CreateUnbounded<Item>(new() { SingleReader = true });
    private readonly List<NamedPipeServerStream> _clients = []; // sous _clientsGate (fil d'écriture, et Dispose)
    private readonly Lock _clientsGate = new();
    private readonly Lock _gate = new();
    private string _current = EarLine.Write(null);
    private Task? _accept;
    private Task? _send;

    // Une ligne pour tous, ou un nouveau client à accueillir avec l'état du moment.
    private sealed record Item(string? Line, NamedPipeServerStream? Newcomer);

    /// <param name="pipeName">Nom du tuyau (les tests en prennent un à eux).</param>
    /// <param name="allowCurrentUser">Tests seulement : l'utilisateur courant, non administrateur, peut créer les
    /// instances suivantes du tuyau.</param>
    /// <param name="pingInterval">Intervalle des lignes vides (30 s ; plus court dans les tests).</param>
    /// <param name="retryDelay">Attente avant de recréer le tuyau après un échec (5 s ; plus court dans les tests).</param>
    public EarBroadcaster(string pipeName = EarLine.PipeName, bool allowCurrentUser = false,
                          TimeSpan? pingInterval = null, TimeSpan? retryDelay = null)
    {
        _pipeName = pipeName;
        _allowCurrentUser = allowCurrentUser;
        _pingInterval = pingInterval ?? DefaultPingInterval;
        _retryDelay = retryDelay ?? DefaultRetryDelay;
    }

    /// <summary>Clients branchés en ce moment, d'après le service (pour les tests).</summary>
    internal int ClientCount
    {
        get { lock (_clientsGate) return _clients.Count; }
    }

    /// <summary>Le tuyau a été créé : ce diffuseur tient le nom (faux si un autre programme l'avait pris avant).</summary>
    internal bool HoldsName => Volatile.Read(ref _holdsName);

    private bool _holdsName;

    public void Start()
    {
        _accept = Task.Run(AcceptLoopAsync);
        _send = Task.Run(SendLoopAsync);
        _ping = Task.Run(PingLoopAsync);
    }

    /// <summary>Nouvel état des oreilles (null = inconnu). Un état identique au précédent n'est pas renvoyé.</summary>
    public void Publish(EarReading? reading)
    {
        string line = EarLine.Write(reading);
        lock (_gate)
        {
            if (line == _current) return;
            _current = line;
            _items.Writer.TryWrite(new Item(line, null)); // sous le verrou : l'ordre des lignes est gardé
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _items.Writer.TryComplete();
        try
        {
            Task.WaitAll([.. new[] { _accept, _send, _ping }.OfType<Task>()], TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // arrêtés quand même
        }
        // Sous le verrou : le fil d'écriture peut encore tourner si l'attente a dépassé 2 s. Une écriture en cours sur
        // un client fermé ici finit en ObjectDisposedException, rattrapée par SendAsync.
        lock (_clientsGate)
        {
            foreach (var client in _clients) client.Dispose();
            _clients.Clear();
        }
    }

    private async Task AcceptLoopAsync()
    {
        bool first = true;
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = Create(first);
                first = false;
                Volatile.Write(ref _holdsName, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Le plus souvent : déjà MaxClients clients ; une ligne vide libère tout de suite les places des clients
                // partis. La première fois : un autre programme a pris le nom avant le service (ADR-0003 W3) ; on ne
                // publie alors rien et on réessaie.
                if (first) ServiceLog.Warn("oreilles", $"tuyau {_pipeName} impossible à créer ({e.Message}) : nouvel essai dans 5 s");
                else _items.Writer.TryWrite(new Item(Ping, null));
                if (!await DelayAsync(_retryDelay)) return;
                continue;
            }
            try
            {
                await server.WaitForConnectionAsync(_stop.Token);
                _items.Writer.TryWrite(new Item(null, server));
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                return;
            }
            catch (IOException)
            {
                server.Dispose(); // client parti aussitôt arrivé
            }
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var item in _items.Reader.ReadAllAsync(_stop.Token))
            {
                if (item.Newcomer is { } newcomer)
                {
                    lock (_clientsGate)
                    {
                        if (_stop.IsCancellationRequested)
                        {
                            newcomer.Dispose();
                            continue;
                        }
                        _clients.Add(newcomer);
                    }
                    string current;
                    lock (_gate) current = _current;
                    await SendAsync(newcomer, current);
                }
                else
                {
                    List<NamedPipeServerStream> clients;
                    lock (_clientsGate) clients = [.. _clients];
                    foreach (var client in clients) await SendAsync(client, item.Line!);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // arrêt
        }
    }

    private async Task SendAsync(NamedPipeServerStream client, string line)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(WriteTimeout);
            await client.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), timeout.Token);
            await client.FlushAsync(timeout.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            lock (_clientsGate) _clients.Remove(client); // parti, ou ne lit plus
            client.Dispose();
        }
    }

    // Une ligne vide de temps en temps : écrire est la seule façon de voir qu'un client est parti.
    private async Task PingLoopAsync()
    {
        while (await DelayAsync(_pingInterval)) _items.Writer.TryWrite(new Item(Ping, null));
    }

    private NamedPipeServerStream Create(bool first)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                                                  PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                                                  PipeAccessRights.FullControl, AccessControlType.Allow));
        // Lecture seule : un programme de l'utilisateur ne peut pas écrire de fausses oreilles dans ce tuyau.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                                                  PipeAccessRights.Read | PipeAccessRights.Synchronize, AccessControlType.Allow));
        if (_allowCurrentUser && WindowsIdentity.GetCurrent().User is { } me)
            security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));

        // FirstPipeInstance : si un autre programme a déjà créé ce nom, échouer plutôt que partager son tuyau.
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.Out, MaxClients, PipeTransmissionMode.Byte,
                                               options, 0, 0, security);
    }

    private async Task<bool> DelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _stop.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
