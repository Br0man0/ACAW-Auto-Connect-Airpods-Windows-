using System.Buffers.Binary;

namespace Acaw.Bluetooth.Hci;

/// <summary>
/// Les événements HCI dont le proxy a besoin. Un événement, tel qu'il arrive par le tuyau d'interruption :
/// <c>[code][longueur des paramètres][paramètres…]</c>. Les positions ci-dessous comptent depuis le code (octet 0).
/// </summary>
public static class HciEvent
{
    public const byte ConnectionComplete = 0x03;
    public const byte DisconnectionComplete = 0x05;
    public const byte EncryptionChange = 0x08;
    public const byte CommandComplete = 0x0E;
    public const byte NumberOfCompletedPackets = 0x13;
    public const byte EncryptionKeyRefreshComplete = 0x30;
    public const byte LeMeta = 0x3E;
    public const byte EncryptionChangeV2 = 0x59;

    /// <summary>Taille totale d'un événement dont on connaît les 2 premiers octets.</summary>
    public static int TotalLength(ReadOnlySpan<byte> start) => 2 + start[1];

    /// <summary>Command Complete : l'opcode de la commande terminée (octets 3-4), ou null.</summary>
    public static ushort? CompletedOpcode(ReadOnlySpan<byte> e) =>
        e.Length >= 5 && e[0] == CommandComplete ? BinaryPrimitives.ReadUInt16LittleEndian(e[3..]) : null;

    /// <summary>Command Complete : le statut (octet 5, 0 = réussi).</summary>
    public static byte CompletedStatus(ReadOnlySpan<byte> e) => e.Length >= 6 ? e[5] : (byte)0xFF;

    /// <summary>Poignée de liaison (12 bits) lue à <paramref name="offset"/>.</summary>
    public static ushort Handle(ReadOnlySpan<byte> e, int offset) =>
        (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(e[offset..]) & 0x0FFF);

    /// <summary>
    /// Réécrit un Number_Of_Completed_Packets : <paramref name="adjust"/> reçoit (poignée, nombre annoncé) et rend le
    /// nombre à laisser pour Windows. Rend null quand plus aucune entrée n'a de paquet : l'événement est alors supprimé.
    /// </summary>
    public static byte[]? RewriteCompletedPackets(ReadOnlySpan<byte> e, Func<ushort, int, int> adjust)
    {
        if (e.Length < 3 || e[0] != NumberOfCompletedPackets) return e.ToArray();
        int entries = e[2];
        if (e.Length < 3 + 4 * entries) return e.ToArray(); // abîmé : on n'y touche pas
        byte[] copy = e.ToArray();
        bool any = false;
        for (int i = 0; i < entries; i++)
        {
            int at = 3 + 4 * i;
            ushort handle = Handle(copy, at);
            int count = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(at + 2));
            int left = Math.Clamp(adjust(handle, count), 0, count);
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(at + 2), (ushort)left);
            any |= left > 0;
        }
        return any ? copy : null;
    }
}

/// <summary>Opcodes des commandes HCI suivies par le proxy (OGF &lt;&lt; 10 | OCF).</summary>
public static class HciCommand
{
    public const ushort Reset = 0x0C03;
    public const ushort ReadBufferSize = 0x1005;
    public const ushort LeReadBufferSize = 0x2002;
    public const ushort LeReadBufferSizeV2 = 0x2060;

    /// <summary>L'opcode d'une commande HCI (2 premiers octets), ou null si elle est trop courte.</summary>
    public static ushort? Opcode(ReadOnlySpan<byte> command) =>
        command.Length >= 3 ? BinaryPrimitives.ReadUInt16LittleEndian(command) : null;
}
