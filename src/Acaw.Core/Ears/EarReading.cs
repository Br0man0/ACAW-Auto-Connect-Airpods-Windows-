namespace Acaw.Core.Ears;

/// <summary>Où est un écouteur, d'après les AirPods (message AAP 0x06, relayé par le service ACAW).</summary>
public enum BudPlace
{
    InEar,
    OutOfEar,
    InCase,
    Disconnected,
    Unknown,
}

/// <summary>
/// L'état des deux écouteurs. Les AirPods parlent d'écouteur « principal » et « secondaire » (celui qui relaie le son
/// n'est pas toujours le même) : pour les règles de bascule, seul compte le nombre d'écouteurs portés.
/// </summary>
public sealed record EarReading(BudPlace Primary, BudPlace Secondary)
{
    /// <summary>Nombre d'écouteurs dans les oreilles : 0, 1 ou 2.</summary>
    public int InEarCount => (Primary == BudPlace.InEar ? 1 : 0) + (Secondary == BudPlace.InEar ? 1 : 0);

    /// <summary>Les deux écouteurs rangés dans le boîtier (règle R9 : on rend les AirPods tout de suite).</summary>
    public bool BothInCase => Primary == BudPlace.InCase && Secondary == BudPlace.InCase;

    /// <summary>En clair, pour le journal et le panneau.</summary>
    public string Describe() => BothInCase ? Lang.Pick("dans le boîtier", "in the case") : InEarCount switch
    {
        2 => Lang.Pick("deux écouteurs portés", "both earbuds worn"),
        1 => Lang.Pick("un écouteur porté", "one earbud worn"),
        _ => Lang.Pick("aucun écouteur porté", "no earbud worn"),
    };
}
