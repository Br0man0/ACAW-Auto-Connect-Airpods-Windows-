using System.Buffers.Binary;

namespace Acaw.Bluetooth.Hci;

/// <summary>
/// Découpe en paquets un flux d'octets lu sur un tuyau USB (événements HCI sur l'interruption, données ACL sur le
/// bulk). Un paquet peut s'étaler sur plusieurs lectures ; une lecture peut en contenir plusieurs.
/// </summary>
/// <remarks>
/// Une lecture qui se termine « courte » (moins d'octets que demandé) marque la fin d'un transfert USB, donc la fin
/// d'un paquet. S'il reste alors un paquet incomplet, le flux est décalé : ce morceau est abandonné, pour que les
/// paquets suivants soient de nouveau lus au bon endroit.
/// </remarks>
public abstract class PacketStream
{
    private byte[] _pending = [];

    /// <summary>Nombre de morceaux abandonnés depuis le début (pour le journal).</summary>
    public int Dropped { get; private set; }

    protected abstract int HeaderLength { get; }

    protected abstract int TotalLength(ReadOnlySpan<byte> header);

    /// <summary>Ajoute une lecture ; rend les paquets complets, dans l'ordre.</summary>
    public List<byte[]> Feed(ReadOnlySpan<byte> data, bool endsTransfer)
    {
        byte[] all = [.. _pending, .. data];
        var packets = new List<byte[]>();
        int at = 0;
        while (all.Length - at >= HeaderLength)
        {
            int total = TotalLength(all.AsSpan(at));
            if (all.Length - at < total) break;
            packets.Add(all[at..(at + total)]);
            at += total;
        }
        _pending = all[at..];
        if (endsTransfer && _pending.Length > 0)
        {
            Dropped++;
            _pending = [];
        }
        return packets;
    }

    public void Reset() => _pending = [];
}

/// <summary>Événements HCI : <c>[code][longueur][paramètres]</c>.</summary>
public sealed class HciEventStream : PacketStream
{
    protected override int HeaderLength => 2;
    protected override int TotalLength(ReadOnlySpan<byte> header) => HciEvent.TotalLength(header);
}

/// <summary>Données ACL : en-tête de 4 octets (poignée et drapeaux, longueur).</summary>
public sealed class AclStream : PacketStream
{
    protected override int HeaderLength => AclPacket.HeaderLength;
    protected override int TotalLength(ReadOnlySpan<byte> header) => AclPacket.HeaderLength + BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
}

/// <summary>Le drapeau PB d'un paquet ACL : début ou suite d'un paquet L2CAP.</summary>
public enum AclBoundary
{
    /// <summary>00 : début, de l'hôte, non vidable (rare).</summary>
    StartNonFlushable = 0,
    /// <summary>01 : suite d'un paquet L2CAP commencé avant.</summary>
    Continuation = 1,
    /// <summary>10 : début d'un paquet L2CAP.</summary>
    Start = 2,
}

/// <summary>
/// Un paquet ACL : <c>[poignée (12 bits) + PB (2 bits) + BC (2 bits)][longueur][données]</c>. Le début d'un paquet
/// L2CAP commence par <c>[longueur L2CAP][CID]</c>.
/// </summary>
public static class AclPacket
{
    public const int HeaderLength = 4;

    public static ushort Handle(ReadOnlySpan<byte> p) => (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(p) & 0x0FFF);

    public static AclBoundary Boundary(ReadOnlySpan<byte> p) => (AclBoundary)((p[1] >> 4) & 0x03);

    public static bool IsStart(ReadOnlySpan<byte> p) => Boundary(p) != AclBoundary.Continuation;

    public static int DataLength(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);

    /// <summary>Début de paquet L2CAP : sa longueur totale (en-tête L2CAP de 4 octets compris), ou null.</summary>
    public static int? L2capTotal(ReadOnlySpan<byte> p) =>
        IsStart(p) && p.Length >= HeaderLength + 2 ? 4 + BinaryPrimitives.ReadUInt16LittleEndian(p[HeaderLength..]) : null;

    /// <summary>Début de paquet L2CAP : son CID, ou null.</summary>
    public static ushort? Cid(ReadOnlySpan<byte> p) =>
        IsStart(p) && p.Length >= HeaderLength + 4 ? BinaryPrimitives.ReadUInt16LittleEndian(p[(HeaderLength + 2)..]) : null;

    /// <summary>Fabrique un paquet ACL.</summary>
    public static byte[] Build(ushort handle, AclBoundary boundary, ReadOnlySpan<byte> data)
    {
        var packet = new byte[HeaderLength + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)((handle & 0x0FFF) | ((int)boundary << 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)data.Length);
        data.CopyTo(packet.AsSpan(HeaderLength));
        return packet;
    }

    /// <summary>
    /// Découpe le contenu d'un transfert bulk OUT de Windows en paquets ACL. Rend null si les octets ne forment pas
    /// une suite exacte de paquets (le proxy les laisse alors passer sans les compter).
    /// </summary>
    public static List<byte[]>? Split(ReadOnlySpan<byte> data)
    {
        var packets = new List<byte[]>();
        int at = 0;
        while (at < data.Length)
        {
            if (data.Length - at < HeaderLength) return null;
            int total = HeaderLength + DataLength(data[at..]);
            if (data.Length - at < total) return null;
            packets.Add(data[at..(at + total)].ToArray());
            at += total;
        }
        return packets.Count > 0 ? packets : null;
    }
}
