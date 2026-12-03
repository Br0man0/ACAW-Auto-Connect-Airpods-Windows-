using System.Buffers.Binary;

namespace Acaw.Bluetooth.Aap;

/// <summary>
/// AAP (Apple Accessory Protocol), le protocole que l'iPhone parle aux AirPods sur le canal L2CAP du PSM 0x1001.
/// Format observé (WPods, AirPodsDesktop, LibrePods) : <c>04 00 04 00</c>, puis l'opcode sur 2 octets (poids faible
/// d'abord), puis les données. Exception : le tout premier paquet envoyé (« handshake »).
/// </summary>
/// <remarks>Réécrit à partir du fonctionnement documenté de WPods (Aap.cs, AapSession.cs), sans copie de code.</remarks>
public static class AapPacket
{
    public const ushort Psm = 0x1001;
    public const ushort EarDetection = 0x06;
    public const ushort Battery = 0x04;

    /// <summary>« Je suis un hôte AAP » : la première chose envoyée, avant toute autre.</summary>
    public static byte[] Handshake() => [0x00, 0x00, 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Les fonctions que l'hôte annonce comprendre.</summary>
    public static byte[] FeatureFlags() => [0x04, 0x00, 0x04, 0x00, 0x4D, 0x00, 0xFF, 0x00, 0, 0, 0, 0, 0, 0];

    /// <summary>Abonnement à toutes les notifications (oreilles, batterie…).</summary>
    public static byte[] SubscribeAll() => [0x04, 0x00, 0x04, 0x00, 0x0F, 0x00, 0xFF, 0xFF, 0xFF, 0xFF];

    /// <summary>L'opcode d'un paquet reçu, ou null s'il ne commence pas par <c>04 00 04 00</c>.</summary>
    public static ushort? Opcode(ReadOnlySpan<byte> packet) =>
        packet.Length >= 6 && packet[0] == 0x04 && packet[1] == 0x00 && packet[2] == 0x04 && packet[3] == 0x00
            ? BinaryPrimitives.ReadUInt16LittleEndian(packet[4..])
            : null;
}

/// <summary>Où est un écouteur, d'après le message 0x06.</summary>
public enum BudPlace
{
    InEar = 0,
    OutOfEar = 1,
    InCase = 2,
    Disconnected = 3,
    /// <summary>En mouvement (on le met ou on l'enlève) : garder l'état d'avant.</summary>
    Moving = 4,
    Unknown = 0xFF,
}

/// <summary>Message 0x06 : l'écouteur principal (octet 6) puis le secondaire (octet 7).</summary>
public sealed record EarState(BudPlace Primary, BudPlace Secondary)
{
    public static EarState? Parse(ReadOnlySpan<byte> packet) =>
        AapPacket.Opcode(packet) == AapPacket.EarDetection && packet.Length >= 8
            ? new EarState(Place(packet[6]), Place(packet[7]))
            : null;

    private static BudPlace Place(byte value) => value <= 4 ? (BudPlace)value : BudPlace.Unknown;

    public static string Describe(BudPlace place) => place switch
    {
        BudPlace.InEar => "dans l'oreille",
        BudPlace.OutOfEar => "sorti",
        BudPlace.InCase => "dans le boîtier",
        BudPlace.Disconnected => "déconnecté",
        BudPlace.Moving => "en mouvement",
        _ => "inconnu",
    };

    public override string ToString() => $"principal : {Describe(Primary)}, secondaire : {Describe(Secondary)}";
}

/// <summary>Une pièce dans le message 0x04.</summary>
public sealed record BatteryLevel(string Component, int? Percent, bool Charging);

/// <summary>Message 0x04 : nombre d'entrées (octet 6), puis 5 octets par pièce (pièce, ?, niveau, état, ?).</summary>
public static class BatteryReport
{
    public static IReadOnlyList<BatteryLevel>? Parse(ReadOnlySpan<byte> packet)
    {
        if (AapPacket.Opcode(packet) != AapPacket.Battery || packet.Length < 7) return null;
        var levels = new List<BatteryLevel>();
        int count = packet[6];
        for (int i = 0; i < count; i++)
        {
            int at = 7 + 5 * i;
            if (packet.Length < at + 4) break;
            string component = packet[at] switch { 0x01 => "casque", 0x02 => "droite", 0x04 => "gauche", 0x08 => "boîtier", _ => $"pièce 0x{packet[at]:X2}" };
            byte level = packet[at + 2];
            byte status = packet[at + 3];
            bool absent = level == 0xFF || status == 0x04;
            levels.Add(new BatteryLevel(component, absent ? null : Math.Min((int)level, 100), status is 0x01 or 0x05));
        }
        return levels;
    }

    public static string Describe(IReadOnlyList<BatteryLevel> levels) =>
        string.Join(", ", levels.Select(l => l.Percent is { } p ? $"{l.Component} {p} %{(l.Charging ? " (en charge)" : "")}" : $"{l.Component} absent"));
}
