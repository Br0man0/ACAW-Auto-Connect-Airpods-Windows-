using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Acaw.Core.Ears;
using Acaw.Core.Hosting;
using Microsoft.Win32;

namespace Acaw.Windows.Ears;

/// <summary>
/// Le port « oreilles » de l'hôte (W3) : client du tuyau <c>\\.\pipe\ACAW.Ears</c> que publie le service ACAW. Tant
/// qu'il n'est pas branché (service absent, arrêté, en train de démarrer), l'état vaut « inconnu » ; il réessaie
/// toutes les 5 s. Le contrat des lignes est dans <see cref="EarLine"/>.
/// </summary>
/// <remarks>
/// Un tuyau qui n'appartient ni à SYSTEM ni aux administrateurs n'est pas celui du service (un programme de
/// l'utilisateur qui aurait pris le nom avant lui) : il est ignoré, et les oreilles restent « inconnues ».
/// </remarks>
public sealed class ServiceEarSensor : IEarSensor, IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly TimeSpan _retryDelay;
    private readonly bool _anyOwner;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private EarReading? _current;
    private bool _connected;
    private Task? _loop;

    /// <param name="pipeName">Nom du tuyau (les tests en prennent un à eux).</param>
    /// <param name="retryDelay">Délai entre deux essais (5 s ; plus court dans les tests).</param>
    /// <param name="anyOwner">Tests seulement : accepter un tuyau créé par l'utilisateur courant.</param>
    public ServiceEarSensor(string pipeName = EarLine.PipeName, TimeSpan? retryDelay = null, bool anyOwner = false)
    {
        _pipeName = pipeName;
        _retryDelay = retryDelay ?? RetryDelay;
        _anyOwner = anyOwner;
    }

    /// <summary>Le propriétaire d'un tuyau créé par le service : SYSTEM, ou les administrateurs (ligne de commande).</summary>
    public static bool IsTrustedOwner(SecurityIdentifier? owner) =>
        owner is not null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
                              || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    private static bool OwnedByService(PipeStream pipe)
    {
        try
        {
            return IsTrustedOwner(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or InvalidOperationException
                                       or System.Security.AccessControl.PrivilegeNotHeldException)
        {
            return false;
        }
    }

    public EarReading? Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Branché au tuyau du service en ce moment.</summary>
    public bool Connected
    {
        get { lock (_gate) return _connected; }
    }

    /// <summary>Levé quand <see cref="Current"/> ou <see cref="Connected"/> change, depuis un fil d'arrière-plan.</summary>
    public event Action? Changed;

    /// <summary>
    /// Le service ACAW est installé sur ce PC (clé du service lisible par tous). Sans lui, pas d'oreilles : le panneau
    /// n'en parle pas du tout.
    /// </summary>
    public static bool ServiceInstalled
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AcawService");
                return key is not null;
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    public void Start() => _loop = Task.Run(RunAsync);

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // arrêté quand même
        }
    }

    /// <summary>
    /// Lit l'état une seule fois, pour <c>acaw status</c>. <paramref name="connected"/> : false si le tuyau n'a pas
    /// répondu dans <paramref name="timeout"/>.
    /// </summary>
    public static EarReading? ReadOnce(TimeSpan timeout, out bool connected, string pipeName = EarLine.PipeName,
                                       bool anyOwner = false)
    {
        connected = false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
            pipe.Connect((int)timeout.TotalMilliseconds);
            if (!anyOwner && !OwnedByService(pipe)) return null;
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var read = reader.ReadLineAsync();
            if (!read.Wait(timeout)) return null;
            var reading = EarLine.Read(read.Result, out bool known);
            connected = known;
            return reading;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or AggregateException)
        {
            return null;
        }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, _stop.Token);
                if (!_anyOwner && !OwnedByService(pipe)) throw new UnauthorizedAccessException("tuyau qui n'est pas celui du service");
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                Set(null, connected: true);
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var reading = EarLine.Read(line, out bool known);
                    if (known) Set(reading, connected: true); // ligne inconnue : un service plus récent, ignorée
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
            {
                // pas de service, ou il vient de partir
            }
            Set(null, connected: false);
            try
            {
                await Task.Delay(_retryDelay, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Set(EarReading? reading, bool connected)
    {
        lock (_gate)
        {
            if (reading == _current && connected == _connected) return;
            _current = reading;
            _connected = connected;
        }
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // un abonné en échec ne doit pas arrêter la lecture du tuyau
        }
    }
}
