namespace Acaw.Core.Switching;

/// <summary>Délais de la machine à états. Les valeurs par défaut sont justifiées dans l'ADR-0003.</summary>
public sealed record SwitchOptions
{
    /// <summary>T_pause : délai entre une pause explicite et la relâche des AirPods.</summary>
    public TimeSpan PauseDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>T_silence : délai entre un silence sans pause et la relâche.</summary>
    public TimeSpan SilenceDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>T_cooldown : après une perte, délai minimal avant de pouvoir reprendre les AirPods.</summary>
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>T_eveil : AirPods considérés éveillés si une annonce BLE a été reçue depuis moins de ce délai.</summary>
    public TimeSpan AwakeWindow { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Temps maximal d'attente d'une connexion ou d'une déconnexion.</summary>
    public TimeSpan SwitchTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Un son hors lecteur média (jeu, Discord) ne compte qu'après avoir duré ce délai : écarte les notifications.</summary>
    public TimeSpan SoundConfirmDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Un son est considéré terminé après ce délai de silence continu.</summary>
    public TimeSpan SilenceConfirmDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>R7 : couper les haut-parleurs pendant l'arrivée des AirPods, pour que le son n'y sorte pas.</summary>
    public bool MuteWhileSwitching { get; init; } = true;

    /// <summary>Une fois les AirPods connectés, délai avant de rétablir les haut-parleurs (le temps que Windows bascule le son).</summary>
    public TimeSpan UnmuteDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Durée maximale de la coupure : si les AirPods ne viennent pas, le son revient sur les haut-parleurs.
    /// Une bascule a été mesurée à 11,6 s (2026-11-09), et ~10–13 s avec le micro des AirPods : 20 s laisse de
    /// la marge. Remplace « MaxMuteDuration » (6 s, trop court) : l'ancienne clé, inscrite dans les config.json
    /// existants, est ignorée à la lecture, si bien que tout le monde passe à la nouvelle valeur.
    /// </summary>
    public TimeSpan MuteTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Bascule suivie : sans liaison radio au bout de ce délai, les AirPods ne viendront pas (boîtier fermé, hors de
    /// portée) et le son revient sur les haut-parleurs. Mesuré : liaison toujours établie en moins de 3,94 s
    /// (17 bascules), jamais quand les AirPods sont injoignables (guide 4, test L, 2026-11-09).
    /// </summary>
    public TimeSpan LinkTimeout { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Fenêtre de démarrage, après le lancement d'ACAW ou la sortie de veille. Windows reconnecte alors les AirPods de
    /// lui-même, et les applis lancées avec Windows font du bruit (son d'Opera GX, journal du 2026-11-26) : une
    /// connexion non demandée est rendue en <see cref="StartupReleaseDelay"/>, et un son hors lecteur média ne
    /// prend pas les AirPods. Une vraie lecture (contrôles média de Windows) les prend toujours.
    /// </summary>
    public TimeSpan StartupWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Pendant la fenêtre de démarrage, délai avant de rendre des AirPods connectés sans qu'on les demande.</summary>
    public TimeSpan StartupReleaseDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Juste après une pause due au retrait d'un écouteur, certains lecteurs disent « lecture » une fraction de seconde
    /// avant « pause » (Apple Music : 60 ms, journal du 2026-12-03). Pendant ce temps-là, une lecture signalée est cet
    /// écho, pas une relance à la main : la pause due aux oreilles est gardée.
    /// </summary>
    public TimeSpan EarPauseEcho { get; init; } = TimeSpan.FromSeconds(1);
}
