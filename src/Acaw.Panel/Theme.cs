using System.Windows;
using System.Windows.Media;
using Acaw.Core.Panel;
using Microsoft.Win32;
using Windows.UI.ViewManagement;

namespace Acaw.Panel;

/// <summary>
/// Les couleurs du panneau, celles de Windows 11 : clair ou sombre selon le réglage de Windows, et sa couleur
/// d'accent. Elles sont rangées dans les ressources de la fenêtre ; le XAML les lit par <c>{DynamicResource …}</c>,
/// donc un changement de thème se voit tout de suite, panneau ouvert.
/// </summary>
internal static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    // Accents par défaut de Windows 11 (bleu), si la couleur du système ne peut pas être lue.
    private static readonly Color DefaultAccentLight = Color.FromRgb(0x00, 0x5F, 0xB8);
    private static readonly Color DefaultAccentDark = Color.FromRgb(0x4C, 0xC2, 0xFF);

    /// <summary>Le mode sombre des applications (Paramètres → Personnalisation → Couleurs).</summary>
    public static bool IsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// La couleur d'accent, dans la nuance que Windows 11 utilise pour ses boutons : plus foncée en mode clair, plus
    /// claire en mode sombre (pour rester lisible).
    /// </summary>
    public static Color Accent(bool dark)
    {
        try
        {
            var c = new UISettings().GetColorValue(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1);
            return Color.FromArgb(c.A, c.R, c.G, c.B);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException or TypeLoadException)
        {
            return dark ? DefaultAccentDark : DefaultAccentLight;
        }
    }

    /// <summary>
    /// Range toutes les couleurs dans <paramref name="resources"/>. <paramref name="translucent"/> : le fond acrylique est
    /// actif, les fonds du panneau laissent donc un peu passer le flou (comme les volets de Windows 11).
    /// </summary>
    public static void Apply(ResourceDictionary resources, bool dark, bool translucent)
    {
        var accent = Accent(dark);
        void Set(string key, uint argb) => resources[key] = Freeze(new SolidColorBrush(FromArgb(argb)));

        if (dark)
        {
            Set("PanelBg", translucent ? 0xD92C2C2C : 0xFF2C2C2C);
            Set("CardBg", translucent ? 0x14FFFFFF : 0xFF333333);
            Set("CardHover", translucent ? 0x1FFFFFFF : 0xFF3A3A3A);
            Set("CardBorder", 0x12FFFFFF);
            Set("FooterBg", translucent ? 0x40000000 : 0xFF242424);
            Set("TextPrimary", 0xFFFFFFFF);
            Set("TextSecondary", 0xFFC5C5C5);
            Set("ControlBg", translucent ? 0x17FFFFFF : 0xFF383838);
            Set("ControlHover", translucent ? 0x24FFFFFF : 0xFF404040);
            Set("ControlBorder", 0x1AFFFFFF);
            Set("DisabledBg", translucent ? 0x0DFFFFFF : 0xFF333333);
            Set("DisabledText", 0xFF7A7A7A);
            Set("CapsuleBg", translucent ? 0x1AFFFFFF : 0xFF383838);
            Set("Warning", 0xFFFFB95C);
            Set("OnAccent", 0xFF000000);
        }
        else
        {
            Set("PanelBg", translucent ? 0xD9F3F3F3 : 0xFFF3F3F3);
            Set("CardBg", translucent ? 0xB3FFFFFF : 0xFFFFFFFF);
            Set("CardHover", translucent ? 0xD9FFFFFF : 0xFFF9F9F9);
            Set("CardBorder", 0x0F000000);
            Set("FooterBg", translucent ? 0x1A000000 : 0xFFEBEBEB);
            Set("TextPrimary", 0xFF1A1A1A);
            Set("TextSecondary", 0xFF5D5D5D);
            Set("ControlBg", translucent ? 0xB3FFFFFF : 0xFFFFFFFF);
            Set("ControlHover", translucent ? 0xD9FFFFFF : 0xFFF6F6F6);
            Set("ControlBorder", 0x1F000000);
            Set("DisabledBg", 0x0F000000);
            Set("DisabledText", 0xFF8A8A8A);
            Set("CapsuleBg", 0x14000000);
            Set("Warning", 0xFF8A5300);
            Set("OnAccent", 0xFFFFFFFF);
        }
        resources["Accent"] = Freeze(new SolidColorBrush(accent));
        resources["AccentHover"] = Freeze(new SolidColorBrush(Color.FromArgb(0xE6, accent.R, accent.G, accent.B)));
    }

    /// <summary>La couleur de l'état (texte, pastille, icône) et son fond clair, comme l'icône de la barre des tâches.</summary>
    public static (Brush Foreground, Brush Tint) ForKind(StatusKind kind, bool dark)
    {
        (uint fg, uint tint) = (kind, dark) switch
        {
            (StatusKind.OnPc, false) => (0xFF0F7B0Fu, 0xFFDFF6DDu),
            (StatusKind.OnPc, true) => (0xFF6CCB5Fu, 0xFF1F3A1Fu),
            (StatusKind.Busy, false) => (0xFFB35900u, 0xFFFCE8D4u),
            (StatusKind.Busy, true) => (0xFFFFB95Cu, 0xFF3D2C17u),
            (StatusKind.Away, false) => (0xFF4A5C66u, 0xFFE3E8EBu),
            (StatusKind.Away, true) => (0xFFB0C4CEu, 0xFF3A4A53u),
            (_, false) => (0xFF8A8A8Au, 0xFFEDEDEDu),
            (_, true) => (0xFF9E9E9Eu, 0xFF3A3A3Au),
        };
        return (Freeze(new SolidColorBrush(FromArgb(fg))), Freeze(new SolidColorBrush(FromArgb(tint))));
    }

    private static Color FromArgb(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    // Un pinceau « gelé » ne change plus : WPF le partage sans surcoût.
    private static T Freeze<T>(T brush) where T : Freezable
    {
        brush.Freeze();
        return brush;
    }
}
