using System.Globalization;

namespace Acaw.Bluetooth.Hci;

/// <summary>
/// Une adresse Bluetooth (6 octets). Dans les trames HCI, elle est écrite à l'envers (octet de poids faible
/// d'abord) ; à l'écran et dans le registre de Windows, à l'endroit (« F4:78:AC:EA:15:66 », « f478acea1566 »).
/// </summary>
public readonly record struct BdAddr(ulong Value)
{
    /// <summary>Lit les 6 octets d'une trame HCI (poids faible d'abord).</summary>
    public static BdAddr FromHci(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (int i = 5; i >= 0; i--) value = (value << 8) | bytes[i];
        return new BdAddr(value);
    }

    /// <summary>« f478acea1566 » (nom de clé du registre) ou « F4:78:AC:EA:15:66 ».</summary>
    public static bool TryParse(string? text, out BdAddr address)
    {
        string hex = (text ?? "").Replace(":", "").Replace("-", "");
        ulong value = 0;
        bool ok = hex.Length == 12 && ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        address = ok ? new BdAddr(value) : default;
        return ok;
    }

    /// <summary>Le nom de la clé de cet appareil dans le registre de Windows (BTHPORT\Parameters\Devices).</summary>
    public string RegistryKey => Value.ToString("x12", CultureInfo.InvariantCulture);

    public override string ToString()
    {
        ulong value = Value;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => ((value >> (8 * (5 - i))) & 0xFF).ToString("X2", CultureInfo.InvariantCulture)));
    }
}
