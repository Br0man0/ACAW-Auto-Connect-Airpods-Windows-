namespace Acaw.Bluetooth.Proxy;

/// <summary>
/// À quels appareils le proxy ouvre-t-il un canal AAP ? Aux appareils audio d'Apple, d'après ce que Windows a
/// enregistré à l'appairage (BTHPORT\Parameters\Devices\&lt;adresse&gt;) : l'iPhone (Apple, mais « téléphone ») et
/// les enceintes (audio, mais pas Apple) sont laissés tranquilles.
/// </summary>
public static class AapTarget
{
    public const int AppleVendorId = 0x004C;

    /// <summary>VIDType 1 = identifiant attribué par le Bluetooth SIG (celui d'Apple est 0x004C).</summary>
    public const int BluetoothSigSource = 1;

    /// <summary>Classe majeure « audio / vidéo » dans la Class of Device (bits 8 à 12).</summary>
    public const int AudioVideoMajorClass = 0x04;

    public static bool IsAirPods(int? vendorId, int? vendorIdSource, int? classOfDevice) =>
        vendorId == AppleVendorId && vendorIdSource == BluetoothSigSource
        && classOfDevice is { } cod && ((cod >> 8) & 0x1F) == AudioVideoMajorClass;
}
