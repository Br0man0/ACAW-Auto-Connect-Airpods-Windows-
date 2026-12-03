namespace Acaw.Core.Ears;

/// <summary>
/// Le contrat du tuyau <c>\.\pipe\ACAW.Ears</c> entre le service ACAW (qui écrit) et l'icône ou <c>acaw status</c>
/// (qui lisent). Une ligne de texte UTF-8 par changement, terminée par un saut de ligne :
/// <list type="bullet">
/// <item><c>ears &lt;principal&gt; &lt;secondaire&gt;</c>, chacun parmi <c>in</c>, <c>out</c>, <c>case</c>, <c>off</c> ;</item>
/// <item><c>ears unknown</c> : canal AAP fermé, AirPods déconnectés, état pas encore connu.</item>
/// </list>
/// Le service envoie l'état actuel à chaque nouveau client, puis chaque changement, et une ligne vide toutes les 30 s
/// (pour voir les clients partis). Une ligne vide ou inconnue est ignorée
/// (un service plus récent pourra ajouter d'autres lignes).
/// </summary>
public static class EarLine
{
    public const string PipeName = "ACAW.Ears";

    public static string Write(EarReading? reading) =>
        reading is null ? "ears unknown" : $"ears {Code(reading.Primary)} {Code(reading.Secondary)}";

    /// <summary>Lit une ligne. <paramref name="known"/> : false si la ligne n'est pas une ligne d'oreilles valide.</summary>
    public static EarReading? Read(string? line, out bool known)
    {
        known = false;
        string[] parts = (line ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0] == "ears" && parts[1] == "unknown")
        {
            known = true;
            return null;
        }
        if (parts.Length != 3 || parts[0] != "ears" || Place(parts[1]) is not { } primary || Place(parts[2]) is not { } secondary)
            return null;
        known = true;
        return new EarReading(primary, secondary);
    }

    private static string Code(BudPlace place) => place switch
    {
        BudPlace.InEar => "in",
        BudPlace.OutOfEar => "out",
        BudPlace.InCase => "case",
        BudPlace.Disconnected => "off",
        _ => "unknown",
    };

    private static BudPlace? Place(string code) => code switch
    {
        "in" => BudPlace.InEar,
        "out" => BudPlace.OutOfEar,
        "case" => BudPlace.InCase,
        "off" => BudPlace.Disconnected,
        "unknown" => BudPlace.Unknown,
        _ => null,
    };
}
