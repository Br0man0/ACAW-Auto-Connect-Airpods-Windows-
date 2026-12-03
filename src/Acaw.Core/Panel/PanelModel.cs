using Acaw.Core.Switching;

namespace Acaw.Core.Panel;

/// <summary>Le genre d'état, qui donne la couleur de l'en-tête du panneau (la même que celle de l'icône).</summary>
public enum StatusKind
{
    /// <summary>Vert : les AirPods sont sur ce PC.</summary>
    OnPc,
    /// <summary>Orange : connexion ou relâche en cours.</summary>
    Busy,
    /// <summary>Gris-bleu : ailleurs, libres ou pris par un autre appareil.</summary>
    Away,
    /// <summary>Gris clair : ACAW ne peut pas fonctionner (non configuré, AirPods introuvables…).</summary>
    Unavailable,
    /// <summary>Bluetooth coupé dans Windows : le panneau ne montre que le message et le bouton pour le rallumer.</summary>
    BluetoothOff,
}

/// <summary>Ce que l'application sait au moment d'afficher le panneau. Tout est relu par l'interface, rien n'est décidé.</summary>
public sealed record PanelInput
{
    /// <summary>L'état de la bascule, ou null si ACAW ne tourne pas (pas d'hôte).</summary>
    public SwitchState? State { get; init; }

    public bool AutoSwitch { get; init; } = true;

    /// <summary>Pourquoi ACAW ne tourne pas, quand <see cref="State"/> est null.</summary>
    public string? Problem { get; init; }

    /// <summary>Le nom des AirPods pilotés, s'il y en a.</summary>
    public string? HeadsetName { get; init; }

    public bool MicOn { get; init; }

    /// <summary>Activation ou retrait du micro en cours (~3 s).</summary>
    public bool MicBusy { get; init; }

    /// <summary>Pendant <see cref="MicBusy"/> : true = activation, false = retrait.</summary>
    public bool MicTurningOn { get; init; }

    public bool StartupOn { get; init; }

    /// <summary>Le contrôle du bruit est-il possible (canal AAP du service, phase W2) ? Faux pour l'instant.</summary>
    public bool NoiseSupported { get; init; }

    /// <summary>Le mode de bruit en cours, s'il est connu.</summary>
    public NoiseMode? Noise { get; init; }

    /// <summary>La langue choisie dans config.json, ou null pour suivre celle de Windows.</summary>
    public AppLanguage? Language { get; init; }

    /// <summary>Bluetooth coupé dans Windows (voir <see cref="BluetoothStatus"/>) : rien ne peut marcher.</summary>
    public bool BluetoothOff { get; init; }

    /// <summary>Le rallumage du Bluetooth demandé par le bouton est en cours.</summary>
    public bool BluetoothTurningOn { get; init; }
}

/// <summary>
/// Ce que le panneau et le menu réduit affichent, calculé à partir de <see cref="PanelInput"/>. Les règles d'affichage
/// (quel bouton est actif, quel texte) sont ici, dans le Core, pour être testées sans Windows.
/// </summary>
public sealed record PanelModel
{
    public required StatusKind Kind { get; init; }
    public required string Title { get; init; }
    public required string StatusText { get; init; }
    public required bool CanTake { get; init; }
    public required bool CanRelease { get; init; }

    public required bool AutoEnabled { get; init; }
    public required bool AutoOn { get; init; }
    public required string AutoSubtitle { get; init; }

    public required bool MicEnabled { get; init; }
    public required bool MicOn { get; init; }
    public required string MicSubtitle { get; init; }
    /// <summary>Rappel sous les tuiles quand le micro est actif, sinon null.</summary>
    public required string? MicWarning { get; init; }

    public required bool StartupOn { get; init; }
    public required string StartupSubtitle { get; init; }

    /// <summary>La capsule répond aux clics (service prêt ET AirPods sur ce PC).</summary>
    public required bool NoiseEnabled { get; init; }
    /// <summary>Le mode mis en avant par la bulle.</summary>
    public required NoiseMode Noise { get; init; }
    /// <summary>Le texte au-dessus de la capsule, à droite.</summary>
    public required string NoiseHint { get; init; }

    /// <summary>La langue choisie (Paramètres supplémentaires), null = celle de Windows.</summary>
    public required AppLanguage? Language { get; init; }

    /// <summary>Le bouton « Activer le Bluetooth » attend la réponse de Windows : grisé, « Activation… ».</summary>
    public required bool BluetoothTurningOn { get; init; }

    public static PanelModel From(PanelInput input)
    {
        bool bluetoothOff = input.BluetoothOff;
        // Bluetooth coupé : ACAW ne peut rien faire, comme s'il ne tournait pas (tout est grisé).
        bool running = input.State is not null && !bluetoothOff;
        var state = input.State ?? SwitchState.Away;
        bool onPc = running && state == SwitchState.OnWindows;
        var noise = input.Noise ?? NoiseMode.NoiseCancellation;

        return new PanelModel
        {
            Kind = bluetoothOff ? StatusKind.BluetoothOff : !running ? StatusKind.Unavailable : state switch
            {
                SwitchState.OnWindows => StatusKind.OnPc,
                SwitchState.Switching or SwitchState.Releasing => StatusKind.Busy,
                _ => StatusKind.Away,
            },
            Title = input.HeadsetName ?? "AirPods",
            StatusText = bluetoothOff ? Lang.Pick("Bluetooth désactivé", "Bluetooth is off")
                       : running ? Switching.StatusText.Describe(state, input.AutoSwitch)
                                 : input.Problem ?? Lang.Pick("Non configuré", "Not configured"),
            // Mêmes règles que l'ancien menu : on peut amener des AirPods ailleurs, perdus ou en cours de relâche,
            // et rendre des AirPods présents ou en cours d'arrivée.
            CanTake = running && state is SwitchState.Away or SwitchState.Lost or SwitchState.Releasing,
            CanRelease = running && state is SwitchState.OnWindows or SwitchState.Switching,

            AutoEnabled = running,
            AutoOn = input.AutoSwitch,
            AutoSubtitle = input.AutoSwitch ? Lang.Pick("Activée", "On") : Lang.Pick("Manuelle", "Manual"),

            MicEnabled = running && !input.MicBusy,
            MicOn = input.MicOn,
            MicSubtitle = input.MicBusy
                ? (input.MicTurningOn ? Lang.Pick("Activation…", "Turning on…") : Lang.Pick("Retrait…", "Turning off…"))
                : input.MicOn ? Lang.Pick("Activé", "On") : Lang.Pick("Retiré", "Off"),
            MicWarning = input.MicOn && !input.MicBusy
                ? Lang.Pick("Micro actif : chaque bascule prend environ 10 s.", "Microphone on: each switch takes about 10 s.")
                : null,

            StartupOn = input.StartupOn,
            StartupSubtitle = input.StartupOn ? Lang.Pick("Au démarrage", "At sign-in") : Lang.Pick("Non", "No"),

            NoiseEnabled = input.NoiseSupported && onPc,
            Noise = noise,
            NoiseHint = !input.NoiseSupported ? Lang.Pick("Bientôt disponible", "Coming soon")
                      : !onPc ? Lang.Pick("Quand les AirPods sont sur ce PC", "When the AirPods are on this PC")
                      : NoiseModes.FullName(noise),
            Language = input.Language,
            BluetoothTurningOn = bluetoothOff && input.BluetoothTurningOn,
        };
    }
}
