using System.Buffers.Binary;

namespace Acaw.Bluetooth.L2cap;

/// <summary>
/// L2CAP, la couche qui fait passer plusieurs « canaux » sur une même liaison Bluetooth. Chaque paquet L2CAP :
/// <c>[longueur][CID][données]</c>. Le CID 1 est le canal de signalisation, où l'on demande l'ouverture,
/// la configuration et la fermeture des autres canaux.
/// </summary>
public static class L2capFrame
{
    public const ushort SignalingCid = 0x0001;

    public static byte[] Build(ushort cid, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), cid);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static ushort Cid(ReadOnlySpan<byte> frame) => BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]);

    public static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> frame) => frame[4..];
}

/// <summary>Codes des commandes de signalisation L2CAP.</summary>
public static class SignalCode
{
    public const byte CommandReject = 0x01;
    public const byte ConnectionRequest = 0x02;
    public const byte ConnectionResponse = 0x03;
    public const byte ConfigureRequest = 0x04;
    public const byte ConfigureResponse = 0x05;
    public const byte DisconnectionRequest = 0x06;
    public const byte DisconnectionResponse = 0x07;

    /// <summary>Les codes pairs de 0x02 à 0x16 sont des demandes (la réponse a le code suivant).</summary>
    public static bool IsRequest(byte code) => code is >= 0x02 and <= 0x16 && code % 2 == 0;

    public static bool IsResponse(byte code) => code == CommandReject || (code is >= 0x03 and <= 0x17 && code % 2 == 1);
}

/// <summary>Une commande de signalisation : <c>[code][identifiant][longueur][données]</c>.</summary>
public sealed record SignalCommand(byte Code, byte Id, byte[] Data)
{
    public ushort Word(int offset) => Data.Length >= offset + 2 ? BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(offset)) : (ushort)0;

    public byte[] ToBytes()
    {
        var bytes = new byte[4 + Data.Length];
        bytes[0] = Code;
        bytes[1] = Id;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)Data.Length);
        Data.CopyTo(bytes, 4);
        return bytes;
    }

    /// <summary>Découpe le contenu d'une trame de signalisation ; null si elle est abîmée.</summary>
    public static List<SignalCommand>? ParseAll(ReadOnlySpan<byte> payload)
    {
        var commands = new List<SignalCommand>();
        int at = 0;
        while (at < payload.Length)
        {
            if (payload.Length - at < 4) return null;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[(at + 2)..]);
            if (payload.Length - at - 4 < length) return null;
            commands.Add(new SignalCommand(payload[at], payload[at + 1], payload.Slice(at + 4, length).ToArray()));
            at += 4 + length;
        }
        return commands;
    }

    /// <summary>Rassemble des commandes dans une trame de signalisation (CID 1).</summary>
    public static byte[] Frame(IEnumerable<SignalCommand> commands) =>
        L2capFrame.Build(L2capFrame.SignalingCid, commands.SelectMany(c => c.ToBytes()).ToArray());

    private static byte[] Words(params ushort[] words)
    {
        var data = new byte[2 * words.Length];
        for (int i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2 * i), words[i]);
        return data;
    }

    // Les commandes dont le proxy a besoin. Les noms des CID suivent la norme : « source » = celui de l'émetteur.

    public static SignalCommand ConnectionRequest(byte id, ushort psm, ushort sourceCid) =>
        new(SignalCode.ConnectionRequest, id, Words(psm, sourceCid));

    /// <summary>Demande de configuration avec une seule option : notre MTU (taille maximale d'un paquet reçu).</summary>
    public static SignalCommand ConfigureRequest(byte id, ushort destinationCid, ushort mtu) =>
        new(SignalCode.ConfigureRequest, id, [.. Words(destinationCid, 0), 0x01, 0x02, (byte)mtu, (byte)(mtu >> 8)]);

    /// <summary>Réponse « d'accord » à une configuration, sans option.</summary>
    public static SignalCommand ConfigureAccepted(byte id, ushort sourceCid) =>
        new(SignalCode.ConfigureResponse, id, Words(sourceCid, 0, 0));

    public static SignalCommand DisconnectionRequest(byte id, ushort destinationCid, ushort sourceCid) =>
        new(SignalCode.DisconnectionRequest, id, Words(destinationCid, sourceCid));

    public static SignalCommand DisconnectionResponse(byte id, ushort destinationCid, ushort sourceCid) =>
        new(SignalCode.DisconnectionResponse, id, Words(destinationCid, sourceCid));
}

/// <summary>
/// Reconstitue un paquet L2CAP arrivé en plusieurs fragments ACL (un début, puis des suites).
/// </summary>
public sealed class L2capReassembler
{
    private byte[]? _buffer;
    private int _filled;

    /// <summary>Un début : rend le paquet s'il est déjà complet, sinon null. Un paquet incomplet en cours est abandonné.</summary>
    public byte[]? Start(ReadOnlySpan<byte> data, out bool droppedIncomplete)
    {
        droppedIncomplete = _buffer is not null;
        _buffer = null;
        if (data.Length < 2) return null;
        int total = 4 + BinaryPrimitives.ReadUInt16LittleEndian(data);
        _buffer = new byte[total];
        _filled = 0;
        return Append(data);
    }

    /// <summary>Une suite : rend le paquet quand il est complet. Une suite sans début est ignorée.</summary>
    public byte[]? Continue(ReadOnlySpan<byte> data) => _buffer is null ? null : Append(data);

    public bool InProgress => _buffer is not null;

    public void Reset() => _buffer = null;

    private byte[]? Append(ReadOnlySpan<byte> data)
    {
        int n = Math.Min(data.Length, _buffer!.Length - _filled);
        data[..n].CopyTo(_buffer.AsSpan(_filled));
        _filled += n;
        if (_filled < _buffer.Length) return null;
        byte[] done = _buffer;
        _buffer = null;
        return done;
    }
}
