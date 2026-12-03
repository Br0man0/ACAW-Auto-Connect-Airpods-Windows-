using Acaw.Core;
using Acaw.Core.Config;
using Acaw.Core.Panel;

namespace Acaw.Panel;

/// <summary>Une paire d'AirPods proposée dans la sous-page « AirPods pilotés ».</summary>
public sealed record HeadsetChoice(PairedHeadset Headset, bool Current);

/// <summary>
/// Le panneau vu depuis acaw-tray : l'ouvrir ou le fermer, lui donner l'état à afficher, écouter les clics.
/// Aucun type WPF n'apparaît ici, pour qu'acaw-tray reste en WinForms. À utiliser sur le thread de l'interface.
/// </summary>
public sealed class PanelHost : IDisposable
{
    // Un clic sur l'icône pendant que le panneau est ouvert le ferme d'abord (il perd le focus), puis arrive ici :
    // ce délai empêche ce même clic de le rouvrir aussitôt.
    private const long ReopenGuardMs = 300;

    private readonly Func<IReadOnlyList<HeadsetChoice>> _headsets;
    private PanelWindow? _window;
    private PanelModel? _model;
    private long _hiddenAt = long.MinValue / 2;

    /// <param name="headsets">Les paires proposées dans la sous-page, relues à chaque ouverture.</param>
    public PanelHost(Func<IReadOnlyList<HeadsetChoice>> headsets) => _headsets = headsets;

    /// <summary>Juste avant l'ouverture : le moment de relire ce qui a pu changer (raccourci, micro) et d'appeler <see cref="Update"/>.</summary>
    public event Action? Opening;
    public event Action? TakeClicked;
    public event Action? ReleaseClicked;
    public event Action<bool>? AutoToggled;
    public event Action<bool>? MicToggled;
    public event Action<bool>? StartupToggled;
    public event Action<NoiseMode>? NoiseChosen;
    public event Action<PairedHeadset>? HeadsetChosen;
    /// <summary>null = suivre la langue de Windows.</summary>
    public event Action<AppLanguage?>? LanguageChosen;
    /// <summary>W3 : la case « Pause au retrait d'un écouteur » (Paramètres supplémentaires).</summary>
    public event Action<bool>? PauseOnRemovalToggled;
    public event Action? BluetoothClicked;
    public event Action? OpenLogClicked;
    public event Action? OpenConfigClicked;
    public event Action? QuitClicked;
    /// <summary>« Activer le Bluetooth » (page affichée quand le Bluetooth de Windows est coupé).</summary>
    public event Action? EnableBluetoothClicked;
    /// <summary>Une erreur imprévue dans le panneau, à noter au journal (l'application continue).</summary>
    public event Action<Exception>? Error;

    public bool IsOpen => _window?.IsVisible == true;

    /// <summary>Clic gauche sur l'icône : ouvre le panneau, ou le ferme s'il est ouvert.</summary>
    public void Toggle()
    {
        if (IsOpen)
        {
            Hide();
            return;
        }
        if (Environment.TickCount64 - _hiddenAt < ReopenGuardMs) return;
        _window ??= Create();
        Opening?.Invoke();
        _window.Present();
    }

    public void Hide()
    {
        if (_window is not { IsVisible: true } window) return;
        window.Hide();
        _hiddenAt = Environment.TickCount64;
    }

    /// <summary>Le nouvel état à afficher. Gardé tant que la fenêtre n'existe pas encore.</summary>
    public void Update(PanelModel model)
    {
        _model = model;
        _window?.Apply(model);
    }

    public void Dispose()
    {
        _window?.CloseForGood();
        _window = null;
    }

    private PanelWindow Create()
    {
        var window = new PanelWindow(_headsets);
        window.HideRequested += Hide;
        window.Error += e => Error?.Invoke(e);
        window.TakeClicked += () => TakeClicked?.Invoke();
        window.ReleaseClicked += () => ReleaseClicked?.Invoke();
        window.AutoToggled += on => AutoToggled?.Invoke(on);
        window.MicToggled += on => MicToggled?.Invoke(on);
        window.StartupToggled += on => StartupToggled?.Invoke(on);
        window.NoiseChosen += mode => NoiseChosen?.Invoke(mode);
        window.HeadsetChosen += headset => HeadsetChosen?.Invoke(headset);
        window.LanguageChosen += language => LanguageChosen?.Invoke(language);
        window.PauseOnRemovalToggled += on => PauseOnRemovalToggled?.Invoke(on);
        // Ces trois-là ouvrent une autre fenêtre : le panneau se range, comme les volets de Windows.
        window.BluetoothClicked += () => { Hide(); BluetoothClicked?.Invoke(); };
        window.OpenLogClicked += () => { Hide(); OpenLogClicked?.Invoke(); };
        window.OpenConfigClicked += () => { Hide(); OpenConfigClicked?.Invoke(); };
        window.QuitClicked += () => { Hide(); QuitClicked?.Invoke(); };
        window.EnableBluetoothClicked += () => EnableBluetoothClicked?.Invoke();
        if (_model is not null) window.Apply(_model);
        return window;
    }
}
