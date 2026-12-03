namespace Acaw.Bluetooth.Proxy;

/// <summary>
/// Les paquets qui attendent une lecture de Windows sur un tuyau. Une lecture ne rend jamais les octets de deux
/// paquets à la fois : pour Windows, une lecture courte marque la fin d'un paquet, comme sur le vrai adaptateur.
/// Une lecture plus petite que le paquet en reçoit le début, la suivante la suite.
/// </summary>
public sealed class PacketQueue
{
    private readonly LinkedList<Item> _items = new();

    private sealed class Item(byte[] data)
    {
        public byte[] Data { get; } = data;
        public int Offset { get; set; }
    }

    /// <summary>Ce qu'une lecture a pris, pour pouvoir le remettre si Windows l'annule entre-temps.</summary>
    public sealed class Taken
    {
        internal Taken(object item, int start, byte[] data)
        {
            Item = item;
            Start = start;
            Data = data;
        }

        internal object Item { get; }
        internal int Start { get; }
        public byte[] Data { get; }
    }

    public int Count => _items.Count;

    public void Add(byte[] packet)
    {
        if (packet.Length > 0) _items.AddLast(new Item(packet));
    }

    /// <summary>Prend au plus <paramref name="max"/> octets du premier paquet ; null si rien n'attend.</summary>
    public Taken? Take(int max)
    {
        if (_items.First is not { } node || max <= 0) return null;
        Item item = node.Value;
        int n = Math.Min(max, item.Data.Length - item.Offset);
        var taken = new Taken(item, item.Offset, item.Data[item.Offset..(item.Offset + n)]);
        item.Offset += n;
        if (item.Offset == item.Data.Length) _items.RemoveFirst();
        return taken;
    }

    /// <summary>Remet en tête ce qu'une lecture annulée avait pris : rien n'est perdu ni découpé autrement.</summary>
    public void PutBack(Taken taken)
    {
        var item = (Item)taken.Item;
        if (_items.First?.Value != item) _items.AddFirst(item);
        item.Offset = taken.Start;
    }

    public void Clear() => _items.Clear();
}
