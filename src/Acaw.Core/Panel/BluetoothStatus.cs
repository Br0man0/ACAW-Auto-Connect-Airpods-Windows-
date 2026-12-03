using Acaw.Core.Hosting;

namespace Acaw.Core.Panel;

/// <summary>
/// Faut-il montrer l'écran « Bluetooth désactivé » ? Tout de suite quand Windows dit que le Bluetooth est coupé. Quand il
/// n'y a plus du tout de radio, seulement après <see cref="MissingGrace"/> : le service ACAW change d'adaptateur en ~10 s
/// (pilote Intel ↔ adaptateur virtuel), et l'écran ne doit pas clignoter pour si peu.
/// </summary>
/// <remarks>Le dernier moment où une radio existait est gardé par l'appelant ; tout est passé en paramètre (testable).</remarks>
public static class BluetoothStatus
{
    public static readonly TimeSpan MissingGrace = TimeSpan.FromSeconds(15);

    /// <param name="power">L'état actuel de la radio.</param>
    /// <param name="missingSince">Depuis quand il n'y a plus de radio (null si une radio existe).</param>
    /// <param name="now">L'heure actuelle.</param>
    public static bool ShowOffScreen(RadioPower power, DateTimeOffset? missingSince, DateTimeOffset now) => power switch
    {
        RadioPower.Off => true,
        RadioPower.Missing => missingSince is { } since && now - since >= MissingGrace,
        _ => false,
    };
}
