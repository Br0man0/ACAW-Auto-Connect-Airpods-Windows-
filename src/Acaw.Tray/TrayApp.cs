using System.ComponentModel;
using System.Diagnostics;
using Acaw.Core;
using Acaw.Core.Config;
using Acaw.Core.Hosting;
using Acaw.Core.Panel;
using Acaw.Core.Switching;
using Acaw.Panel;
using Acaw.Windows;
using Acaw.Windows.Audio;
using Acaw.Windows.Ears;
using Acaw.Windows.Ble;
using Acaw.Windows.Bluetooth;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace Acaw.Tray;

/// <summary>
/// L'application de la barre des tâches : une icône, le panneau du clic gauche (projet Acaw.Panel, en WPF) et un menu
/// réduit au clic droit. Ce fichier ne contient aucune règle : la bascule est décidée par l'hôte, la configuration
/// (choix des AirPods, relecture de config.json) par le <see cref="ConfigCoordinator"/>, et ce qu'il faut afficher par
/// <see cref="PanelModel"/>. Ici, on affiche l'état et on transmet les clics.
/// Tout se passe sur le thread de l'interface ; ce qui arrive d'ailleurs (hôte, fichier) y est ramené.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    // Tant qu'ACAW ne tourne pas (pas d'AirPods trouvés, service Windows pas prêt), il réessaie à ce rythme.
    private const int RetryIntervalMs = 30_000;

    // Fichier verrouillé par un éditeur pendant la lecture : nouvel essai peu après, mais pas indéfiniment
    // (un fichier verrouillé en permanence inonderait le journal). La prochaine écriture relancera la relecture.
    private const int LockedRetryMs = 1_000;
    private const int MaxLockedRetries = 10;

    private readonly NotifyIcon _icon = new() { Visible = true };
    // Menu de secours du clic droit ; tout le reste est dans le panneau.
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly ToolStripMenuItem _take = new();
    private readonly ToolStripMenuItem _release = new();
    private readonly ToolStripMenuItem _openLog = new();
    private readonly ToolStripMenuItem _exit = new();
    private readonly PanelHost _panel;
    private bool _micOn;                 // profil mains libres actif (relu à chaque ouverture du panneau)
    private bool _micBusy;               // activation ou retrait du micro en cours (~3 s)
    private bool _micTurningOn;          // pendant _micBusy : activation (true) ou retrait (false)
    private bool _startupOn;             // raccourci de démarrage présent (relu à chaque ouverture du panneau)
    private readonly WindowsBluetoothRadio _radio;          // l'interrupteur Bluetooth de Windows (créé après _ui)
    private RadioPower _lastRadio = RadioPower.Missing;    // dernier état connu, pour le journal
    private DateTimeOffset? _radioMissingSince;         // plus de radio depuis… (changement d'adaptateur, ou absente)
    private bool _bluetoothTurningOn;                   // « Activer le Bluetooth » attend la réponse de Windows
    private readonly Timer _radioRecheck = new() { Interval = (int)BluetoothStatus.MissingGrace.TotalMilliseconds + 500 };
    private Action? _balloonAction;      // ce que fait un clic sur la notification affichée
    private readonly Control _ui = new(); // sert à revenir sur le thread de l'interface depuis l'hôte ou le fichier
    private readonly StartupShortcut _startupShortcut = StartupShortcut.ForCurrentUser(Application.ExecutablePath);
    private readonly Timer _retry = new() { Interval = RetryIntervalMs };
    private readonly Timer _lockedRetry = new() { Interval = LockedRetryMs };
    private readonly ConfigCoordinator _coordinator;
    private readonly ConfigWatcher? _watcher;
    private readonly EventWaitHandle _quit;
    private readonly RegisteredWaitHandle _quitWait;
    private AcawHost? _subscribedHost; // l'hôte dont on écoute les changements d'état
    private int _lockedRetries;         // essais successifs sur un fichier verrouillé
    private readonly ServiceEarSensor _ears = new();  // W3 : les oreilles, lues sur le tuyau du service ACAW
    private readonly bool _earServiceInstalled = ServiceEarSensor.ServiceInstalled;
    private readonly HashSet<string> _handsFreeChecked = new(StringComparer.OrdinalIgnoreCase); // paires déjà vérifiées

    public TrayApp()
    {
        _ui.CreateControl();
        _panel = new PanelHost(Headsets);
        _radio = new WindowsBluetoothRadio(); // après _ui : ses événements y sont ramenés
        _radio.StateChanged += () => _ui.BeginInvoke(OnRadioChanged);
        _radioRecheck.Tick += (_, _) => { _radioRecheck.Stop(); Render(); }; // 15 s sans radio : l'écran peut s'afficher
        // État de départ : la radio est relue en arrière-plan, « absente » en attendant. Si elle l'est vraiment, aucun
        // événement ne suivra : le minuteur affichera l'écran 15 s plus tard. (Pas de Render ici : rien n'est encore prêt.)
        _radioMissingSince = DateTimeOffset.UtcNow;
        _radioRecheck.Start();
        _startupOn = ReadStartup();

        _coordinator = new ConfigCoordinator(new FileConfigSource(ConfigStore.DefaultPath), new WindowsHeadsetCatalog(),
                                             new AdaptersFactory(_ears), FileLog.Write);
        // Un seul capteur pour toute la vie de l'icône : il survit aux changements de configuration (hôte recréé).
        _ears.Changed += () => _ui.BeginInvoke(Render);
        _ears.Start();
        _coordinator.Changed += OnCoordinatorChanged;
        _coordinator.Notice += message => ShowBalloon("ACAW", message, ToolTipIcon.Info);
        BuildMenu();
        WirePanel();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Lang.Changed += OnLanguageChanged;

        try
        {
            _watcher = new ConfigWatcher(ConfigStore.DefaultPath);
            _watcher.Changed += () => _ui.BeginInvoke(RefreshConfig);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Sans surveillance, ACAW marche quand même : il faudra le relancer après une modification à la main.
            FileLog.Write(Lang.Pick($"Surveillance de config.json impossible : {e.Message}", $"Cannot watch config.json: {e.Message}"));
        }

        // « acaw quit » (l'installateur) demande un arrêt propre : comme « Quitter ».
        _quit = new QuitSignal().Listen();
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quit, (_, _) => _ui.BeginInvoke(ExitThread),
                                                           null, Timeout.Infinite, executeOnlyOnce: true);

        _retry.Tick += (_, _) => { if (_coordinator.Host is null) RefreshConfig(); };
        _lockedRetry.Tick += (_, _) => { _lockedRetry.Stop(); RefreshConfig(); };
        _retry.Start();

        FileLog.Write(Lang.Pick("Lecture de la configuration…", "Reading the configuration…"));
        RefreshConfig();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged; // événement statique : à retirer sinon fuite
            Lang.Changed -= OnLanguageChanged;                  // idem
            _quitWait.Unregister(null);
            _quit.Dispose();
            _watcher?.Dispose(); // d'abord : plus aucune relecture ne doit arriver pendant l'arrêt
            _retry.Dispose();
            _lockedRetry.Dispose();
            _panel.Dispose();
            _radioRecheck.Dispose();
            _radio.Dispose();
            _coordinator.Dispose();
            _ears.Dispose(); // après les hôtes, qui s'en désabonnent
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _ui.Dispose();
        }
        base.Dispose(disposing);
    }

    private void BuildMenu()
    {
        _take.Click += (_, _) => _coordinator.Host?.Request(new TakeRequested());
        _release.Click += (_, _) => _coordinator.Host?.Request(new ReleaseRequested());
        _openLog.Click += (_, _) => Safely(OpenLog);
        _exit.Click += (_, _) => ExitThread();
        // Pas d'effacement à la fermeture : sous Windows 11, une bulle expirée reste dans le centre de
        // notifications (Win + N) et peut être cliquée plus tard. Seule la notification suivante la remplace.
        _icon.BalloonTipClicked += (_, _) =>
        {
            var action = _balloonAction;
            _balloonAction = null;
            if (action is not null) Safely(action);
        };
        // Clic gauche : le panneau. Le clic droit garde le menu (ContextMenuStrip, géré par WinForms).
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Safely(_panel.Toggle); };

        _menu.Items.AddRange(
        [
            _status,
            new ToolStripSeparator(),
            _take,
            _release,
            new ToolStripSeparator(),
            _openLog,
            new ToolStripMenuItem($"ACAW {AppInfo.Version}") { Enabled = false },
            _exit,
        ]);
        _menu.Opening += (_, _) =>
        {
            _panel.Hide();
            if (_coordinator.Host is null) RefreshConfig(); // les AirPods viennent peut-être d'être appairés
        };

        _icon.ContextMenuStrip = _menu;
        _icon.Icon = TrayIcons.Unavailable;
        _icon.Text = "ACAW";
        ApplyTexts();
        _status.Text = Lang.Pick("Démarrage…", "Starting…");
    }

    // Chaque clic du panneau appelle ce que faisait l'ancien menu. Toujours protégé : une erreur ne doit pas fermer ACAW.
    private void WirePanel()
    {
        _panel.Opening += () =>
        {
            _startupOn = ReadStartup();
            if (_coordinator.Host is null) RefreshConfig(); // les AirPods viennent peut-être d'être appairés
            ReadMicrophoneState();
            Render();
        };
        _panel.Error += e => FileLog.Write(Lang.Pick($"Erreur inattendue dans le panneau : {e}", $"Unexpected error in the panel: {e}"));
        _panel.TakeClicked += () => Safely(() => _coordinator.Host?.Request(new TakeRequested()));
        _panel.ReleaseClicked += () => Safely(() => _coordinator.Host?.Request(new ReleaseRequested()));
        _panel.AutoToggled += on => Safely(() => SetAutoSwitch(on));
        _panel.MicToggled += on => Safely(() => ToggleMicrophone(on));
        _panel.StartupToggled += on => Safely(() => SetStartup(on));
        _panel.HeadsetChosen += headset => Safely(() => _coordinator.Choose(headset));
        _panel.LanguageChosen += language => Safely(() => _coordinator.SetLanguage(language));
        _panel.PauseOnRemovalToggled += on => Safely(() => { _coordinator.SetPauseOnRemoval(on); Render(); });
        _panel.NoiseChosen += _ => { }; // contrôle du bruit : arrive avec le canal AAP du service (W2)
        _panel.BluetoothClicked += () => Safely(() => OpenShell("ms-settings:bluetooth"));
        _panel.OpenLogClicked += () => Safely(OpenLog);
        _panel.OpenConfigClicked += () => Safely(OpenConfig);
        _panel.QuitClicked += ExitThread;
        _panel.EnableBluetoothClicked += () => Safely(TurnOnBluetooth);
    }

    // Les textes fixes du menu, dans la langue en cours. Ceux qui dépendent de l'état sont refaits par Render.
    private void ApplyTexts()
    {
        _take.Text = Lang.Pick("Amener sur ce PC", "Bring to this PC");
        _release.Text = Lang.Pick("Rendre à l'iPhone", "Give back to the iPhone");
        _openLog.Text = Lang.Pick("Ouvrir le journal", "Open the log");
        _exit.Text = Lang.Pick("Quitter", "Quit");
    }

    // Peut être levé depuis un autre thread : tout est ramené sur celui de l'interface.
    private void OnLanguageChanged() => _ui.BeginInvoke(() =>
    {
        ApplyTexts();
        if (_coordinator.Host is null) RefreshConfig(); // « pourquoi ACAW ne tourne pas », dans la nouvelle langue
        Render();
    });

    private void RefreshConfig() => Safely(() =>
    {
        if (_coordinator.Refresh()) _lockedRetries = 0;
        else if (++_lockedRetries <= MaxLockedRetries) _lockedRetry.Start();
        else if (_lockedRetries == MaxLockedRetries + 1)
            FileLog.Write(Lang.Pick("config.json reste verrouillé : relu à la prochaine modification", "config.json stays locked: re-read on the next change"));
    });

    // La sous-page « AirPods pilotés » relit la liste à chaque ouverture : un casque a pu être appairé entre-temps.
    private IReadOnlyList<HeadsetChoice> Headsets() =>
        _coordinator.Candidates()
                    .Select(h => new HeadsetChoice(h, AirPodsPicker.SameMac(h.Mac, _coordinator.Config?.Mac)))
                    .ToList();

    // Nouvel hôte, ou plus d'hôte : on écoute le bon, et on met l'affichage à jour.
    private void OnCoordinatorChanged()
    {
        var host = _coordinator.Host;
        if (host != _subscribedHost)
        {
            if (_subscribedHost is not null) _subscribedHost.StateChanged -= OnHostStateChanged;
            if (host is not null) host.StateChanged += OnHostStateChanged;
            _subscribedHost = host;
            if (host is not null)
            {
                FileLog.Write(Lang.Pick($"ACAW démarré pour {_coordinator.Config!.Name}", $"ACAW started for {_coordinator.Config!.Name}"));
                WarnIfHandsFree(_coordinator.Config.Mac!);
                ReadMicrophoneState();
            }
        }
        Render();
    }

    // Profil mains libres actif = bascules de 10 s au lieu de 2 (ADR-0001). Une bulle par session et par paire.
    private void WarnIfHandsFree(string mac)
    {
        if (!_handsFreeChecked.Add(mac)) return;
        bool active;
        try
        {
            active = HandsFreeProfile.IsEnabled(mac);
        }
        catch (Exception e)
        {
            FileLog.Write(Lang.Pick($"Vérification du profil mains libres impossible : {e.Message}", $"Cannot check the hands-free profile: {e.Message}"));
            return;
        }
        if (!active) return;
        FileLog.Write(Lang.Pick("Profil mains libres actif : chaque bascule prendra ~10 s au lieu de ~2 s",
                                "Hands-free profile active: each switch will take ~10 s instead of ~2 s"));
        if (_coordinator.Config?.Microphone == true) return; // activé exprès depuis ACAW : pas d'avertissement
        ShowBalloon(Lang.Pick("ACAW : bascules lentes", "ACAW: slow switching"),
            Lang.Pick("Le micro des AirPods (profil « mains libres ») est actif : chaque bascule prend ~10 s au lieu de 2. " +
                      "Clique ici pour le retirer, ou garde-le pour les appels (panneau → Micro).",
                      "The AirPods microphone (hands-free profile) is on: each switch takes ~10 s instead of 2. " +
                      "Click here to turn it off, or keep it for calls (panel → Mic)."),
            ToolTipIcon.Warning, onClick: () => ToggleMicrophone(on: false));
    }

    // La tuile reflète l'état réel du profil (il a pu être changé dans les propriétés Bluetooth de Windows).
    private void ReadMicrophoneState()
    {
        if (_micBusy) return;
        string? mac = _coordinator.Host is null ? null : _coordinator.Config?.Mac;
        try
        {
            _micOn = mac is not null && HandsFreeProfile.IsEnabled(mac);
        }
        catch (Exception e)
        {
            FileLog.Write(Lang.Pick($"Lecture du profil mains libres impossible : {e.Message}", $"Cannot read the hands-free profile: {e.Message}"));
        }
    }

    // Active ou retire le micro (~3 s, hors du thread de l'interface). L'hôte est prévenu : les coupures du lien
    // que Windows provoque pendant ce temps ne sont pas une perte des AirPods (pas de pause, pas de relâche).
    private void ToggleMicrophone(bool on)
    {
        if (_micBusy || _coordinator.Config?.Mac is not { } mac)
        {
            Render(); // la tuile reprend son état réel
            return;
        }
        var host = _coordinator.Host;
        _micBusy = true;
        _micTurningOn = on;
        Render();
        FileLog.Write(on ? Lang.Pick("Micro des AirPods : activation demandée", "AirPods microphone: turning on requested")
                         : Lang.Pick("Micro des AirPods : retrait demandé", "AirPods microphone: turning off requested"));
        host?.BeginProfileChange();

        Task.Run(() => HandsFreeProfile.SetEnabled(mac, on)).ContinueWith(task => _ui.BeginInvoke(() =>
        {
            host?.EndProfileChange();
            _micBusy = false;
            if (task.Exception is { } e)
            {
                FileLog.Write(Lang.Pick($"Micro des AirPods : erreur {e.InnerException}", $"AirPods microphone: error {e.InnerException}"));
                ShowBalloon("ACAW", Lang.Pick("Changement du micro impossible (détail dans le journal).",
                                              "Could not change the microphone (details in the log)."), ToolTipIcon.Warning);
                ReadMicrophoneState();
                Render();
                return;
            }
            var outcome = task.Result;
            FileLog.Write(Lang.Pick($"Micro des AirPods : {outcome.Result} (code Windows {outcome.Code})",
                                    $"AirPods microphone: {outcome.Result} (Windows code {outcome.Code})"));
            if (outcome.Succeeded) Safely(() => _coordinator.SetMicrophone(on));
            ReadMicrophoneState();
            Render();
            ShowBalloon("ACAW", HandsFreeProfile.Describe(outcome.Result, on),
                        outcome.Succeeded ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }));
    }

    // Une seule notification à la fois : la suivante remplace la précédente, et son action de clic avec elle.
    private void ShowBalloon(string title, string text, ToolTipIcon icon, Action? onClick = null)
    {
        _balloonAction = onClick;
        _icon.ShowBalloonTip(10_000, title, text, icon);
    }

    // Levé sur le thread de l'hôte. On ne transmet pas l'état reçu : Render relit celui de l'hôte ACTUEL, pour
    // qu'un message en retard de l'ancien hôte (configuration changée entre-temps) n'affiche pas un état faux.
    private void OnHostStateChanged(SwitchState _) => _ui.BeginInvoke(Render);

    private void Render()
    {
        var host = _coordinator.Host;
        var config = _coordinator.Config;
        bool auto = config?.AutoSwitch ?? true; // à jour tout de suite, contrairement à l'hôte (sa file)
        var model = PanelModel.From(new PanelInput
        {
            State = host?.State,
            AutoSwitch = auto,
            Problem = _coordinator.Problem,
            HeadsetName = host is null ? null : config?.Name,
            MicOn = _micOn,
            MicBusy = _micBusy,
            MicTurningOn = _micTurningOn,
            StartupOn = _startupOn,
            NoiseSupported = false, // canal AAP du service : phase W2
            Language = LanguageSetting(config?.Language),
            BluetoothOff = BluetoothStatus.ShowOffScreen(_radio.State, _radioMissingSince, DateTimeOffset.UtcNow),
            BluetoothTurningOn = _bluetoothTurningOn,
            EarServiceInstalled = _earServiceInstalled || _ears.Connected,
            EarServiceConnected = _ears.Connected,
            Ears = _ears.Current,
            PauseOnRemoval = config?.PauseOnRemoval ?? true,
        });

        _status.Text = model.StatusText;
        _icon.Text = model.StatusText.Length <= 127 ? model.StatusText : model.StatusText[..127]; // limite de Windows
        _icon.Icon = host is null || model.Kind == StatusKind.BluetoothOff ? TrayIcons.Unavailable : TrayIcons.For(host.State, auto);
        _take.Enabled = model.CanTake;
        _release.Enabled = model.CanRelease;
        _panel.Update(model);
    }

    // Le réglage Language de config.json : « fr », « en », ou vide (= la langue de Windows).
    private static AppLanguage? LanguageSetting(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "fr" => AppLanguage.French,
        "en" => AppLanguage.English,
        _ => null,
    };

    // L'interrupteur Bluetooth de Windows a changé (ou la radio est apparue, a disparu) : journal, puis affichage.
    private void OnRadioChanged()
    {
        RadioPower power = _radio.State;
        if (power == RadioPower.Missing) _radioMissingSince ??= DateTimeOffset.UtcNow;
        else _radioMissingSince = null;
        if (power == RadioPower.Missing) _radioRecheck.Start(); // l'écran ne s'affiche qu'après 15 s sans radio
        if (power != _lastRadio && power != RadioPower.Missing)
            FileLog.Write(power == RadioPower.Off ? Lang.Pick("Bluetooth désactivé dans Windows", "Bluetooth turned off in Windows")
                                                  : Lang.Pick("Bluetooth activé", "Bluetooth turned on"));
        // Bluetooth rallumé : Windows va reconnecter les AirPods tout seul. Comme au démarrage, ACAW les rend 2 s après si
        // rien ne joue (sinon ils restaient 30 s, constaté le 2026-12-03).
        if (power == RadioPower.On && _lastRadio == RadioPower.Off) _coordinator.Host?.OnBluetoothTurnedOn();
        if (power != RadioPower.Missing) _lastRadio = power;
        Render();
    }

    // « Activer le Bluetooth » : comme l'interrupteur des paramètres rapides. Si Windows refuse (ou qu'il n'y a aucune
    // radio à rallumer), les Paramètres Bluetooth s'ouvrent.
    private void TurnOnBluetooth()
    {
        if (_bluetoothTurningOn) return;
        _bluetoothTurningOn = true;
        Render();
        FileLog.Write(Lang.Pick("Activation du Bluetooth demandée depuis le panneau", "Bluetooth turn-on requested from the panel"));
        _radio.TurnOnAsync().ContinueWith(task => _ui.BeginInvoke(() =>
        {
            _bluetoothTurningOn = false;
            bool ok = task.Status == TaskStatus.RanToCompletion && task.Result;
            if (!ok)
            {
                FileLog.Write(Lang.Pick("Windows n'a pas rallumé le Bluetooth : ouverture des Paramètres", "Windows did not turn Bluetooth on: opening Settings"));
                ShowBalloon("ACAW", Lang.Pick("Windows n'a pas pu rallumer le Bluetooth (mode Avion ?). Active-le dans les Paramètres qui viennent de s'ouvrir.",
                                              "Windows could not turn Bluetooth on (airplane mode?). Turn it on in the Settings that just opened."), ToolTipIcon.Warning);
                Safely(() => OpenShell("ms-settings:bluetooth"));
            }
            Render();
        }));
    }

    private void SetAutoSwitch(bool on)
    {
        _coordinator.SetAutoSwitch(on);
        Render();
    }

    // Erreurs attendues en touchant au dossier Démarrage ou au registre : droits, disque, ou COM (le raccourci).
    private static bool IsStartupFailure(Exception e) =>
        e is UnauthorizedAccessException or System.Security.SecurityException or IOException
          or System.Runtime.InteropServices.COMException or InvalidCastException;

    private bool ReadStartup()
    {
        try
        {
            return _startupShortcut.IsEnabled;
        }
        catch (Exception e) when (IsStartupFailure(e))
        {
            return false;
        }
    }

    private void SetStartup(bool enabled)
    {
        try
        {
            _startupShortcut.Set(enabled);
        }
        catch (Exception e) when (IsStartupFailure(e))
        {
            ShowBalloon("ACAW", Lang.Pick($"Réglage impossible : {e.Message}", $"Setting failed: {e.Message}"), ToolTipIcon.Warning);
        }
        _startupOn = ReadStartup();
        Render();
    }

    // Levé sur un thread de Windows : ramené sur celui de l'interface, où vit le coordinateur.
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        FileLog.Write(Lang.Pick("Sortie de veille", "Resumed from sleep"));
        _ui.BeginInvoke(() => _coordinator.Host?.OnResumed());
    }

    // Une erreur imprévue dans un clic ou une relecture ne doit jamais fermer l'application résidente.
    private static void Safely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            FileLog.Write(Lang.Pick($"Erreur inattendue : {e}", $"Unexpected error: {e}"));
        }
    }

    private static void OpenLog()
    {
        if (!File.Exists(FileLog.Path)) FileLog.Write(Lang.Pick("Journal créé", "Log created"));
        OpenShell(FileLog.Path);
    }

    // config.json s'ouvre avec l'éditeur associé aux .json ; s'il n'y en a pas, avec le Bloc-notes.
    private void OpenConfig()
    {
        string path = ConfigStore.DefaultPath;
        if (!File.Exists(path))
        {
            ShowBalloon("ACAW", Lang.Pick("config.json n'existe pas encore : il sera créé au premier réglage.",
                                          "config.json does not exist yet: it will be created by the first setting."), ToolTipIcon.Info);
            return;
        }
        try
        {
            OpenShell(path);
        }
        catch (Win32Exception)
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
    }

    private static void OpenShell(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    /// <summary>Crée les branchements Windows et l'hôte pour une configuration (port du coordinateur).</summary>
    private sealed class AdaptersFactory(ServiceEarSensor ears) : IAcawServiceFactory
    {
        // Les objets COM de Windows doivent être créés hors du thread de l'interface (STA) :
        // l'hôte les utilisera depuis ses propres threads (MTA). Task.Run s'en charge.
        public IAcawService Create(AcawConfig config) =>
            Task.Run(() => Adapters.CreateAsync(config, ears)).GetAwaiter().GetResult();
    }

    /// <summary>Les branchements Windows et l'hôte, créés et libérés ensemble.</summary>
    private sealed class Adapters(AcawHost host, SpeakerMute speakers, IDisposable[] owned) : IAcawService
    {
        public AcawHost Host { get; } = host;

        public static async Task<Adapters> CreateAsync(AcawConfig config, IEarSensor ears)
        {
            var headset = new WindowsHeadset(config.Mac!);
            var media = await MediaSessions.CreateAsync();
            var radar = new AirPodsRadar(config.ModelNumber!.Value);
            var speakers = new SpeakerMute();
            var link = new WindowsRadioLink(config.Mac!); // bascule suivie (R7) : lu par l'hôte à son démarrage
            var host = new AcawHost(config, headset, media, new AudioMeter(), speakers, radar,
                                    TimeProvider.System, FileLog.Write, link, ears);
            // Le capteur des oreilles n'est pas à lui : il est partagé par les hôtes successifs (TrayApp le libère).
            return new Adapters(host, speakers, [host, radar, media, headset, link]);
        }

        public void Start() => Host.Start();

        public void Dispose()
        {
            foreach (var item in owned) item.Dispose(); // l'hôte d'abord : il attend la fin de son ordre en cours
            try
            {
                // Arrêté pendant l'arrivée des AirPods, l'hôte a pu laisser les haut-parleurs coupés (R7) :
                // on les rend. Sans effet si ACAW ne les avait pas coupés.
                speakers.Unmute();
            }
            catch (Exception e)
            {
                FileLog.Write(Lang.Pick($"Rétablissement du son impossible : {e.Message}", $"Cannot restore the sound: {e.Message}"));
            }
        }
    }
}
