using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Acaw.Core;
using Acaw.Core.Panel;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Acaw.Panel;

/// <summary>
/// La fenêtre du panneau. Elle n'affiche que ce que lui donne <see cref="Apply"/> et signale les clics par ses
/// événements ; <see cref="PanelHost"/> fait le lien avec acaw-tray. Aucune règle d'ACAW ici.
/// </summary>
internal sealed partial class PanelWindow : Window
{
    private static readonly Duration Appear = TimeSpan.FromMilliseconds(170);
    private static readonly Duration PageSlide = TimeSpan.FromMilliseconds(150);

    private enum Page { Main, Headsets, Settings }

    private readonly Func<IReadOnlyList<HeadsetChoice>> _headsets;
    private PanelModel? _model;
    private bool _dark;
    private bool _translucent; // fond acrylique accepté par Windows
    private nint _hwnd;
    private ScreenRect? _bounds;  // écran et zone de travail de la dernière ouverture, pour recaler le panneau
    private ScreenRect? _work;
    private bool _closing;     // fermeture définitive (arrêt d'ACAW) : sinon, fermer = cacher

    public event Action? TakeClicked;
    public event Action? ReleaseClicked;
    public event Action<bool>? AutoToggled;
    public event Action<bool>? MicToggled;
    public event Action<bool>? StartupToggled;
    public event Action<NoiseMode>? NoiseChosen;
    public event Action<Core.Config.PairedHeadset>? HeadsetChosen;
    public event Action<AppLanguage?>? LanguageChosen;
    public event Action<bool>? PauseOnRemovalToggled;
    public event Action? BluetoothClicked;
    public event Action? OpenLogClicked;
    public event Action? OpenConfigClicked;
    public event Action? QuitClicked;
    /// <summary>Le bouton « Activer le Bluetooth » de la page Bluetooth coupé.</summary>
    public event Action? EnableBluetoothClicked;
    /// <summary>La fenêtre veut se cacher (clic ailleurs, Échap, Alt+F4).</summary>
    public event Action? HideRequested;
    /// <summary>Une erreur imprévue pendant un clic : signalée (pour le journal) au lieu d'arrêter acaw-tray.</summary>
    public event Action<Exception>? Error;

    public PanelWindow(Func<IReadOnlyList<HeadsetChoice>> headsets)
    {
        _headsets = headsets;
        InitializeComponent();
        // Sans cela, le clavier (Tab, Entrée, Échap) ne marche pas : la boucle de messages est celle de WinForms.
        Forms.Integration.ElementHost.EnableModelessKeyboardInterop(this);

        _dark = Theme.IsDark();
        Theme.Apply(Resources, _dark, translucent: false);

        TakeButton.Click += (_, _) => TakeClicked?.Invoke();
        ReleaseButton.Click += (_, _) => ReleaseClicked?.Invoke();
        // IsChecked est déjà inversé au moment du clic ; l'état réel revient ensuite par Apply.
        AutoTile.Click += (_, _) => AutoToggled?.Invoke(AutoTile.IsChecked == true);
        MicTile.Click += (_, _) => MicToggled?.Invoke(MicTile.IsChecked == true);
        StartupTile.Click += (_, _) => StartupToggled?.Invoke(StartupTile.IsChecked == true);
        Capsule.ModeChosen += mode => NoiseChosen?.Invoke(mode);
        HeadsetsRow.Click += (_, _) => ShowPage(Page.Headsets, animate: true);
        SettingsRow.Click += (_, _) => ShowPage(Page.Settings, animate: true);
        BackFromHeadsets.Click += (_, _) => ShowPage(Page.Main, animate: true);
        BackFromSettings.Click += (_, _) => ShowPage(Page.Main, animate: true);
        BluetoothRow.Click += (_, _) => BluetoothClicked?.Invoke();
        BluetoothButton.Click += (_, _) => BluetoothClicked?.Invoke();
        LogButton.Click += (_, _) => OpenLogClicked?.Invoke();
        ConfigRow.Click += (_, _) => OpenConfigClicked?.Invoke();
        QuitButton.Click += (_, _) => QuitClicked?.Invoke();
        EnableBluetoothButton.Click += (_, _) => EnableBluetoothClicked?.Invoke();
        LangWindows.Click += (_, _) => LanguageChosen?.Invoke(null);
        LangFrench.Click += (_, _) => LanguageChosen?.Invoke(AppLanguage.French);
        LangEnglish.Click += (_, _) => LanguageChosen?.Invoke(AppLanguage.English);
        EarPauseSwitch.Click += (_, _) => PauseOnRemovalToggled?.Invoke(EarPauseSwitch.IsChecked == true);

        // Une exception dans un clic (ou dans ce que le clic appelle) remonterait jusqu'à la boucle de messages et
        // arrêterait acaw-tray : elle est signalée, et l'application continue.
        Dispatcher.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            Error?.Invoke(e.Exception);
        };
        Deactivated += (_, _) => HideRequested?.Invoke();
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true; // Alt+F4 cache le panneau, sans détruire la fenêtre
            HideRequested?.Invoke();
        };
        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && IsVisible) Place();
        };
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        ApplyTexts();
    }

    /// <summary>Ferme pour de bon (arrêt d'ACAW).</summary>
    public void CloseForGood()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; // événement statique : sinon fuite
        _closing = true;
        Close();
    }

    /// <summary>Affiche ce que dit le modèle. Appelé à chaque changement d'état, panneau ouvert ou non.</summary>
    public void Apply(PanelModel model)
    {
        _model = model;
        var (foreground, tint) = Theme.ForKind(model.Kind, _dark);
        StateCircle.Fill = tint;
        StateIcon.Stroke = foreground;
        StateDot.Fill = foreground;
        TitleText.Text = model.Title;
        StatusLine.Text = model.StatusText;
        EarsLine.Text = model.EarsText ?? "";
        EarsLine.Visibility = model.EarsText is null ? Visibility.Collapsed : Visibility.Visible;
        EarPauseSwitch.IsChecked = model.PauseOnRemoval;

        TakeButton.IsEnabled = model.CanTake;
        ReleaseButton.IsEnabled = model.CanRelease;

        AutoTile.IsEnabled = model.AutoEnabled;
        AutoTile.IsChecked = model.AutoOn;
        AutoSub.Text = model.AutoSubtitle;
        MicTile.IsEnabled = model.MicEnabled;
        MicTile.IsChecked = model.MicOn;
        MicSub.Text = model.MicSubtitle;
        MicWarningText.Text = model.MicWarning ?? "";
        MicWarningText.Visibility = model.MicWarning is null ? Visibility.Collapsed : Visibility.Visible;
        StartupTile.IsChecked = model.StartupOn;
        StartupSub.Text = model.StartupSubtitle;

        Capsule.Show(model.Noise, model.NoiseEnabled);
        NoiseHint.Text = model.NoiseHint;
        HeadsetsRowSub.Text = model.Title;

        // Bluetooth coupé : la page du message et du bouton, seule ; tout le reste (pages, lignes, pied) est caché.
        bool off = model.Kind == StatusKind.BluetoothOff;
        BluetoothOffPage.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        PagesHost.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        Footer.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        EnableBluetoothButton.IsEnabled = !model.BluetoothTurningOn;

        LangWindows.IsChecked = model.Language is null;
        LangFrench.IsChecked = model.Language == AppLanguage.French;
        LangEnglish.IsChecked = model.Language == AppLanguage.English;

        ApplyTexts(); // la langue a pu changer
        if (HeadsetsPage.Visibility == Visibility.Visible) FillHeadsets();
    }

    /// <summary>
    /// Ouvre le panneau au coin de l'écran où se trouve le curseur (celui de l'icône), puis le fait monter en fondu.
    /// </summary>
    public void Present()
    {
        ShowPage(Page.Main, animate: false);

        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        Left = -32000; // d'abord hors de l'écran : sa hauteur n'est connue qu'une fois affiché
        Top = -32000;
        Show();
        // acaw-tray est « DPI système » : les coordonnées des écrans sont en pixels, WPF compte en pixels « logiques ».
        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = ToDip(screen.Bounds, dpi);
        var work = ToDip(screen.WorkingArea, dpi);
        MaxHeight = Math.Max(200, work.Height - 2 * PanelPlacement.Margin);
        UpdateLayout();

        _bounds = bounds;
        _work = work;
        Place();
        // Pas de focus donné par programme : WPF dessinerait le contour du focus clavier sur un bouton (cadre blanc mal
        // placé quand le panneau change de taille, constaté le 2026-12-03). Tab le donne au premier bouton.
        Activate();

        double from = PanelPlacement.EdgeOf(bounds, work) == TaskbarEdge.Top ? -12 : 12;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from, 0, Appear) { EasingFunction = ease });
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Appear) { EasingFunction = ease });
    }

    // Colle le panneau au coin de la zone de travail, du côté de la barre des tâches. Rappelé à chaque changement de
    // hauteur (sous-page, page « Bluetooth désactivé ») : sans cela, la fenêtre garde son haut et déborde sous la barre
    // ou flotte au-dessus (constaté le 2026-12-03).
    private void Place()
    {
        if (_bounds is not { } bounds || _work is not { } work) return;
        var place = PanelPlacement.Compute(bounds, work, ActualWidth, ActualHeight);
        Left = place.X;
        Top = place.Y;
    }

    private static ScreenRect ToDip(System.Drawing.Rectangle r, DpiScale dpi) =>
        new(r.X / dpi.DpiScaleX, r.Y / dpi.DpiScaleY, r.Width / dpi.DpiScaleX, r.Height / dpi.DpiScaleY);

    private void ShowPage(Page page, bool animate)
    {
        MainPage.Visibility = page == Page.Main ? Visibility.Visible : Visibility.Collapsed;
        HeadsetsPage.Visibility = page == Page.Headsets ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == Page.Settings ? Visibility.Visible : Visibility.Collapsed;
        if (page == Page.Headsets) FillHeadsets();
        FrameworkElement shown = page switch { Page.Headsets => HeadsetsPage, Page.Settings => SettingsPage, _ => MainPage };
        if (animate)
        {
            // Une sous-page arrive de la droite, la page principale revient de la gauche.
            var move = new TranslateTransform();
            shown.RenderTransform = move;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(page == Page.Main ? -24 : 24, 0, PageSlide) { EasingFunction = ease });
            shown.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, PageSlide) { EasingFunction = ease });
        }
        Control first = page switch { Page.Headsets => BackFromHeadsets, Page.Settings => BackFromSettings, _ => HeadsetsRow };
        if (IsVisible && animate) first.Focus();
    }

    // La liste est relue à chaque ouverture de la sous-page : une paire a pu être couplée entre-temps.
    private void FillHeadsets()
    {
        HeadsetList.Children.Clear();
        IReadOnlyList<HeadsetChoice> choices;
        try
        {
            choices = _headsets();
        }
        catch (Exception e)
        {
            // Lire les appareils Bluetooth peut échouer de bien des façons : la sous-page reste utilisable, liste vide.
            Error?.Invoke(e);
            choices = [];
        }
        if (choices.Count == 0)
        {
            HeadsetList.Children.Add(new TextBlock
            {
                Text = Lang.Pick("Aucun AirPods appairé à ce PC", "No AirPods paired with this PC"),
                Margin = new Thickness(8, 4, 8, 4),
                Foreground = (Brush)Resources["TextSecondary"],
            });
            return;
        }
        foreach (var choice in choices)
        {
            var name = new TextBlock { Text = choice.Headset.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            var content = new StackPanel { Children = { name } };
            if (choice.Current)
            {
                var status = new TextBlock { Text = Lang.Pick("Pilotés par ACAW", "Controlled by ACAW"), FontSize = 12 };
                status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                content.Children.Add(status);
            }
            var row = new RadioButton { Content = content, IsChecked = choice.Current };
            row.SetResourceReference(StyleProperty, "HeadsetRow");
            AutomationProperties.SetName(row, choice.Headset.Name);
            row.Click += (_, _) => { if (!choice.Current) HeadsetChosen?.Invoke(choice.Headset); };
            HeadsetList.Children.Add(row);
        }
    }

    private void ApplyTexts()
    {
        TakeButton.Content = Lang.Pick("Amener sur ce PC", "Bring to this PC");
        ReleaseButton.Content = Lang.Pick("Rendre à l'iPhone", "Give back to iPhone");
        AutoLabel.Text = Lang.Pick("Bascule auto", "Auto switch");
        MicLabel.Text = Lang.Pick("Micro (appels)", "Mic (calls)");
        StartupLabel.Text = Lang.Pick("Avec Windows", "With Windows");
        AutomationProperties.SetName(AutoTile, Lang.Pick("Bascule automatique", "Automatic switching"));
        AutomationProperties.SetName(MicTile, Lang.Pick("Micro des AirPods (appels)", "AirPods microphone (calls)"));
        AutomationProperties.SetName(StartupTile, Lang.Pick("Démarrer avec Windows", "Start with Windows"));
        NoiseTitle.Text = Lang.Pick("Contrôle du bruit", "Noise control");
        Capsule.ApplyTexts();
        AutomationProperties.SetName(Capsule, NoiseTitle.Text);
        HeadsetsRowTitle.Text = Lang.Pick("AirPods pilotés", "Controlled AirPods");
        SettingsRowTitle.Text = Lang.Pick("Paramètres supplémentaires", "More settings");
        SettingsRowSub.Text = Lang.Pick("Langue, pause au retrait, configuration…", "Language, pause on removal, configuration…");

        HeadsetsTitle.Text = HeadsetsRowTitle.Text;
        HeadsetsNote.Text = Lang.Pick("Seuls les AirPods déjà couplés à Windows apparaissent ici. Pour en ajouter, passe par les paramètres Bluetooth.",
                                      "Only AirPods already paired with Windows appear here. To add some, use the Bluetooth settings.");
        BluetoothRowText.Text = Lang.Pick("Paramètres Bluetooth de Windows", "Windows Bluetooth settings");

        SettingsTitle.Text = SettingsRowTitle.Text;
        GeneralHeader.Text = Lang.Pick("Général", "General");
        LanguageLabel.Text = Lang.Pick("Langue", "Language");
        EarPauseLabel.Text = Lang.Pick("Pause au retrait d'un écouteur", "Pause when an earbud is removed");
        EarPauseSub.Text = Lang.Pick("Reprend quand tu le remets. Avec le service ACAW.", "Resumes when you put it back. Needs the ACAW service.");
        AutomationProperties.SetName(EarPauseSwitch, EarPauseLabel.Text);
        AdvancedHeader.Text = Lang.Pick("Avancé", "Advanced");
        ConfigRowText.Text = Lang.Pick("Ouvrir le fichier de configuration", "Open the configuration file");

        BluetoothOffTitle.Text = Lang.Pick("Bluetooth désactivé", "Bluetooth is off");
        BluetoothOffText.Text = Lang.Pick("Veuillez activer le Bluetooth pour faire marcher l'application.",
                                          "Please turn on Bluetooth for the app to work.");
        EnableBluetoothButton.Content = _model?.BluetoothTurningOn == true ? Lang.Pick("Activation…", "Turning on…")
                                                                          : Lang.Pick("Activer le Bluetooth", "Turn on Bluetooth");
        VersionText.Text = $"ACAW {AppInfo.Version}";
        Describe(LogButton, Lang.Pick("Ouvrir le journal", "Open the log"));
        Describe(BluetoothButton, BluetoothRowText.Text);
        Describe(QuitButton, Lang.Pick("Quitter ACAW", "Quit ACAW"));
        Describe(BackFromHeadsets, Lang.Pick("Retour", "Back"));
        Describe(BackFromSettings, Lang.Pick("Retour", "Back"));
    }

    // Un bouton à icône seule : son nom pour le lecteur d'écran, et la même chose en info-bulle.
    private static void Describe(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        button.ToolTip = text;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (MainPage.Visibility != Visibility.Visible) ShowPage(Page.Main, animate: true); // Échap : d'abord la page principale
        else HideRequested?.Invoke();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Dwm.HideCaptionButtons(_hwnd);
        Dwm.RoundCorners(_hwnd);
        Dwm.DarkFrame(_hwnd, _dark);
        _translucent = Dwm.TryAcrylic(_hwnd);
        if (_translucent && HwndSource.FromHwnd(_hwnd) is { CompositionTarget: { } target })
            target.BackgroundColor = Colors.Transparent; // laisse voir le flou sous les fonds semi-transparents
        ApplyTheme();
    }

    // Levé sur un thread de Windows : ramené sur celui de la fenêtre.
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    private void ApplyTheme()
    {
        _dark = Theme.IsDark();
        Theme.Apply(Resources, _dark, _translucent);
        if (_hwnd != 0) Dwm.DarkFrame(_hwnd, _dark);
        if (_model is not null) Apply(_model); // les couleurs d'état dépendent du thème
    }
}
