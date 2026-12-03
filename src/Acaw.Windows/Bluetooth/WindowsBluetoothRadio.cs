using Acaw.Core.Hosting;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Acaw.Windows.Bluetooth;

/// <summary>
/// L'interrupteur Bluetooth de Windows (celui des paramètres rapides), par l'API des radios (<c>Windows.Devices.Radios</c>).
/// </summary>
/// <remarks>
/// La radio change d'objet quand le service ACAW passe de l'adaptateur virtuel au pilote Intel, ou l'inverse : la liste
/// des radios est relue à chaque arrivée ou départ (surveillance <see cref="DeviceWatcher"/>), et l'état de la radio
/// Bluetooth suivie par son événement <c>StateChanged</c>. Tout peut arriver depuis des threads de Windows.
/// </remarks>
public sealed class WindowsBluetoothRadio : IBluetoothRadio, IDisposable
{
    private readonly Lock _gate = new();
    private readonly DeviceWatcher? _watcher;
    private Radio? _radio;
    private RadioPower _state = RadioPower.Missing;
    private bool _disposed;

    public event Action? StateChanged;

    public WindowsBluetoothRadio()
    {
        try
        {
            _watcher = DeviceInformation.CreateWatcher(Radio.GetDeviceSelector());
            _watcher.Added += (_, _) => _ = RefreshAsync();
            _watcher.Removed += (_, _) => _ = RefreshAsync();
            _watcher.EnumerationCompleted += (_, _) => _ = RefreshAsync();
            _watcher.Start();
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            _watcher = null; // sans surveillance : l'état est relu à chaque essai de rallumage
        }
        _ = RefreshAsync();
    }

    public RadioPower State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public async Task<bool> TurnOnAsync()
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return false;
            await RefreshAsync();
            Radio? radio;
            lock (_gate) radio = _radio;
            if (radio is null) return false;
            return await radio.SetStateAsync(RadioState.On) == RadioAccessStatus.Allowed;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_radio is not null) _radio.StateChanged -= OnRadioStateChanged;
            _radio = null;
        }
        if (_watcher is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted }) _watcher.Stop();
    }

    // Relit la liste des radios et garde la radio Bluetooth (la première trouvée).
    private async Task RefreshAsync()
    {
        Radio? found;
        try
        {
            found = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            found = null;
        }
        bool changed;
        lock (_gate)
        {
            if (_disposed) return;
            if (!ReferenceEquals(found, _radio))
            {
                if (_radio is not null) _radio.StateChanged -= OnRadioStateChanged;
                if (found is not null) found.StateChanged += OnRadioStateChanged;
                _radio = found;
            }
            changed = Update();
        }
        if (changed) StateChanged?.Invoke();
    }

    private void OnRadioStateChanged(Radio sender, object args)
    {
        bool changed;
        lock (_gate) changed = Update();
        if (changed) StateChanged?.Invoke();
    }

    // Sous _gate : recalcule l'état ; true s'il a changé.
    private bool Update()
    {
        RadioPower next = _radio is null ? RadioPower.Missing : _radio.State == RadioState.On ? RadioPower.On : RadioPower.Off;
        if (next == _state) return false;
        _state = next;
        return true;
    }
}
