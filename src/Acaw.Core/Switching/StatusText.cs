namespace Acaw.Core.Switching;

/// <summary>
/// La phrase qui dit où sont les AirPods, dans la langue en cours : info-bulle de l'icône, menu et panneau.
/// </summary>
public static class StatusText
{
    public static string Describe(SwitchState state, bool autoSwitch)
    {
        string where = state switch
        {
            SwitchState.OnWindows => Lang.Pick("AirPods sur ce PC", "AirPods on this PC"),
            SwitchState.Switching => Lang.Pick("Connexion des AirPods…", "Connecting the AirPods…"),
            SwitchState.Releasing => Lang.Pick("AirPods rendus…", "Giving the AirPods back…"),
            SwitchState.Lost => Lang.Pick("AirPods pris par un autre appareil", "AirPods taken by another device"),
            _ => Lang.Pick("AirPods ailleurs ou libres", "AirPods elsewhere or idle"),
        };
        return autoSwitch ? where : $"{where} · {Lang.Pick("bascule manuelle", "manual switching")}";
    }
}
