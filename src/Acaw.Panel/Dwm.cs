using System.Runtime.InteropServices;

namespace Acaw.Panel;

/// <summary>
/// Le gestionnaire de fenêtres de Windows (DWM) : coins arrondis, barre sombre et fond « acrylique » des volets de
/// Windows 11. Chaque réglage est facultatif : sur une version qui ne le connaît pas, Windows renvoie une erreur et la
/// fenêtre garde un fond uni.
/// </summary>
internal static partial class Dwm
{
    private const int UseImmersiveDarkMode = 20;     // DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 11, et 10 20H1+)
    private const int WindowCornerPreference = 33;   // DWMWA_WINDOW_CORNER_PREFERENCE (Windows 11)
    private const int SystemBackdropType = 38;       // DWMWA_SYSTEMBACKDROP_TYPE (Windows 11 22H2)
    private const int CornerRound = 2;               // DWMWCP_ROUND
    private const int BackdropTransientWindow = 3;   // DWMSBT_TRANSIENTWINDOW : l'acrylique des volets et menus

    /// <summary>Windows 11 22H2 (build 22621) : le premier à connaître le fond acrylique pour toutes les applications.</summary>
    public static bool SupportsBackdrop => Environment.OSVersion.Version.Build >= 22621;

    public static void RoundCorners(nint hwnd) => Set(hwnd, WindowCornerPreference, CornerRound);

    public static void DarkFrame(nint hwnd, bool dark) => Set(hwnd, UseImmersiveDarkMode, dark ? 1 : 0);

    /// <summary>Demande le fond acrylique ; true si Windows l'a accepté (sinon, fond uni).</summary>
    public static bool TryAcrylic(nint hwnd)
    {
        if (!SupportsBackdrop) return false;
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 }; // le cadre couvre toute la fenêtre
        return DwmExtendFrameIntoClientArea(hwnd, ref margins) >= 0
            && Set(hwnd, SystemBackdropType, BackdropTransientWindow);
    }

    /// <summary>
    /// Retire le menu système de la fenêtre : sans lui, Windows ne dessine plus de bouton « × » dans le cadre étendu
    /// (le panneau se ferme en cliquant ailleurs ou avec Échap).
    /// </summary>
    public static void HideCaptionButtons(nint hwnd)
    {
        const int GwlStyle = -16;
        const nint WsSysMenu = 0x00080000;
        nint style = GetWindowLongPtr(hwnd, GwlStyle);
        if (style != 0) SetWindowLongPtr(hwnd, GwlStyle, style & ~WsSysMenu);
    }

    private static bool Set(nint hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) >= 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hwnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);
}
