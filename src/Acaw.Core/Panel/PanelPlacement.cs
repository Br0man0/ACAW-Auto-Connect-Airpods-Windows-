namespace Acaw.Core.Panel;

/// <summary>Un rectangle à l'écran, en pixels indépendants du zoom (DIP) ou en pixels réels : il suffit de ne pas mélanger.</summary>
public readonly record struct ScreenRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>Le bord de l'écran où se trouve la barre des tâches.</summary>
public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

/// <summary>
/// Où poser le panneau : collé au coin de la zone de travail (l'écran moins la barre des tâches), du côté de la barre,
/// comme les volets de Windows 11 (son, Wi-Fi, notifications). Calcul pur, testé sans écran.
/// </summary>
public static class PanelPlacement
{
    /// <summary>L'écart entre le panneau et les bords, comme les volets de Windows 11.</summary>
    public const double Margin = 12;

    /// <summary>
    /// Le bord de la barre des tâches, déduit de la différence entre l'écran et sa zone de travail. Barre masquée
    /// automatiquement (aucune différence) : en bas, comme le réglage par défaut de Windows.
    /// </summary>
    public static TaskbarEdge EdgeOf(ScreenRect screen, ScreenRect workArea)
    {
        if (workArea.Bottom < screen.Bottom) return TaskbarEdge.Bottom;
        if (workArea.Y > screen.Y) return TaskbarEdge.Top;
        if (workArea.X > screen.X) return TaskbarEdge.Left;
        if (workArea.Right < screen.Right) return TaskbarEdge.Right;
        return TaskbarEdge.Bottom;
    }

    /// <summary>
    /// Le rectangle du panneau. Sur un écran trop petit, il est réduit pour tenir dans la zone de travail (le contenu
    /// défile alors).
    /// </summary>
    public static ScreenRect Compute(ScreenRect screen, ScreenRect workArea, double width, double height, double margin = Margin)
    {
        double w = Math.Max(0, Math.Min(width, workArea.Width - 2 * margin));
        double h = Math.Max(0, Math.Min(height, workArea.Height - 2 * margin));
        var edge = EdgeOf(screen, workArea);
        double x = edge == TaskbarEdge.Left ? workArea.X + margin : workArea.Right - margin - w;
        double y = edge == TaskbarEdge.Top ? workArea.Y + margin : workArea.Bottom - margin - h;
        return new ScreenRect(x, y, w, h);
    }
}
