using Acaw.Core.Hosting;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace Acaw.Windows.Ble;

/// <summary>
/// Le port « écoute BLE » de l'hôte. Un nouvel écouteur Windows est créé à chaque démarrage : après une
/// erreur (Bluetooth coupé puis rallumé), c'est le moyen le plus sûr de repartir proprement.
/// </summary>
/// <remarks>
/// Quand l'adaptateur Bluetooth disparaît puis revient (service ACAW relancé, adaptateur virtuel rebranché), l'écouteur
/// de Windows peut rester « démarré » sans plus rien recevoir, et sans signaler d'erreur (constaté le 2026-12-01). Le
/// radar surveille donc l'arrivée des adaptateurs : un adaptateur qui (ré)apparaît est signalé comme un arrêt
/// (<see cref="Stopped"/>), et l'hôte relance l'écoute.
/// </remarks>
public sealed class AirPodsRadar(ushort model) : IAirPodsRadar, IDisposable
{
    private readonly Lock _gate = new();
    private BleScanner? _scanner;
    private DeviceWatcher? _adapters;
    private bool _adaptersListed;   // la liste initiale est passée : les « ajouts » suivants sont de vrais retours

    public event Action? AirPodsSeen;
    public event Action? Stopped;

    public void Start()
    {
        Stop();
        WatchAdapters();
        var scanner = new BleScanner(model);
        scanner.FrameReceived += _ => AirPodsSeen?.Invoke();
        scanner.Stopped += () => Stopped?.Invoke();
        scanner.Start(); // lève une exception si le Bluetooth est coupé : l'hôte réessaiera
        _scanner = scanner;
    }

    public void Stop()
    {
        _scanner?.Dispose();
        _scanner = null;
    }

    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            if (_adapters is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted }) _adapters.Stop();
            _adapters = null;
        }
    }

    // Une seule surveillance pour toute la vie du radar (l'écouteur BLE, lui, est recréé à chaque démarrage).
    private void WatchAdapters()
    {
        lock (_gate)
        {
            if (_adapters is not null) return;
            try
            {
                DeviceWatcher watcher = DeviceInformation.CreateWatcher(BluetoothAdapter.GetDeviceSelector());
                watcher.Added += (_, _) =>
                {
                    if (_adaptersListed) Stopped?.Invoke(); // un adaptateur revient : l'écoute est à refaire
                };
                watcher.Removed += (_, _) => Stopped?.Invoke();
                watcher.EnumerationCompleted += (_, _) => _adaptersListed = true;
                watcher.Start();
                _adapters = watcher;
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                // Sans surveillance, la relance « par silence » de l'hôte (2 min) prend le relais.
            }
        }
    }
}
