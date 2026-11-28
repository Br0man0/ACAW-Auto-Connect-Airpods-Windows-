namespace Acaw.Core.Panel;

/// <summary>
/// Les modes de contrôle du bruit des AirPods, dans l'ordre de la capsule du panneau (de gauche à droite).
/// Ils ne pourront être appliqués qu'avec le canal AAP du service (phase W2) : d'ici là, la capsule est grisée.
/// </summary>
public enum NoiseMode
{
    Off,
    Transparency,
    Adaptive,
    NoiseCancellation,
}

public static class NoiseModes
{
    /// <summary>L'ordre de la capsule : Désactivé, Transparence, Adaptatif, Réduction (choix de Romsy, 2026-11-28).</summary>
    public static IReadOnlyList<NoiseMode> InCapsuleOrder { get; } =
        [NoiseMode.Off, NoiseMode.Transparency, NoiseMode.Adaptive, NoiseMode.NoiseCancellation];

    /// <summary>Le nom court, sous l'icône du segment (la capsule est étroite).</summary>
    public static string ShortLabel(NoiseMode mode) => mode switch
    {
        NoiseMode.Off => Lang.Pick("Désactivé", "Off"),
        NoiseMode.Transparency => Lang.Pick("Transparence", "Transparency"),
        NoiseMode.Adaptive => Lang.Pick("Adaptatif", "Adaptive"),
        _ => Lang.Pick("Réduction", "Noise canc."),
    };

    /// <summary>Le nom complet, affiché au-dessus de la capsule.</summary>
    public static string FullName(NoiseMode mode) => mode switch
    {
        NoiseMode.NoiseCancellation => Lang.Pick("Réduction de bruit", "Noise cancellation"),
        _ => ShortLabel(mode),
    };
}
