using Acaw.Bluetooth.Hci;
using Acaw.Bluetooth.Proxy;
using Microsoft.Win32;

namespace Acaw.Service;

/// <summary>
/// Ce que Windows a retenu des appareils appairés (HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices),
/// pour savoir vers quels appareils ouvrir un canal AAP. Lecture seule.
/// </summary>
internal static class BluetoothRegistry
{
    private const string DevicesKey = @"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices";

    /// <summary>true si Windows connaît cet appareil comme un appareil audio d'Apple (AirPods).</summary>
    public static bool IsAirPods(BdAddr address)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey($@"{DevicesKey}\{address.RegistryKey}");
            return key is not null
                && AapTarget.IsAirPods(key.GetValue("VID") as int?, key.GetValue("VIDType") as int?, key.GetValue("COD") as int?);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
