using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Acaw.Core.Panel;

namespace Acaw.Panel;

/// <summary>
/// La capsule « Contrôle du bruit » : quatre segments côte à côte et une bulle de couleur sous le mode choisi. Quand le
/// mode change, la bulle glisse de l'ancien segment au nouveau, avec un léger rebond à l'arrivée.
/// Construite en code plutôt qu'en XAML : les quatre segments sont identiques, seule l'icône change.
/// </summary>
internal sealed class NoiseCapsule : UserControl
{
    private static readonly Duration Slide = TimeSpan.FromMilliseconds(340);

    private readonly Grid _inside = new();
    private readonly Border _bubble;
    private readonly TranslateTransform _move = new();
    private readonly List<Segment> _segments = [];
    private NoiseMode _selected = NoiseMode.NoiseCancellation;

    /// <summary>L'utilisateur a cliqué sur un autre mode (la bulle est déjà partie vers lui).</summary>
    public event Action<NoiseMode>? ModeChosen;

    public NoiseCapsule()
    {
        _bubble = new Border
        {
            CornerRadius = new CornerRadius(26),
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = _move,
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.18, Direction = 270 },
        };
        _bubble.SetResourceReference(Border.BackgroundProperty, "Accent");

        var row = new UniformGrid { Columns = NoiseModes.InCapsuleOrder.Count };
        foreach (var mode in NoiseModes.InCapsuleOrder)
        {
            var segment = new Segment(mode);
            segment.Button.Click += (_, _) => Choose(mode);
            row.Children.Add(segment.Button);
            _segments.Add(segment);
        }
        _inside.Children.Add(_bubble);
        _inside.Children.Add(row);
        _inside.SizeChanged += (_, _) => PlaceBubble(animate: false);

        var track = new Border
        {
            Height = 60,
            CornerRadius = new CornerRadius(30),
            Padding = new Thickness(4),
            BorderThickness = new Thickness(1),
            Child = _inside,
        };
        track.SetResourceReference(Border.BackgroundProperty, "CapsuleBg");
        track.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        Content = track;

        AutomationProperties.SetName(this, "Contrôle du bruit");
        ApplyTexts();
        PaintSegments();
    }

    /// <summary>Les noms des segments, dans la langue en cours.</summary>
    public void ApplyTexts()
    {
        foreach (var segment in _segments)
        {
            segment.Label.Text = NoiseModes.ShortLabel(segment.Mode);
            AutomationProperties.SetName(segment.Button, NoiseModes.FullName(segment.Mode));
        }
    }

    /// <summary>Affiche le mode connu. Grisée et sans clic tant que le contrôle du bruit n'est pas possible.</summary>
    public void Show(NoiseMode mode, bool enabled)
    {
        IsEnabled = enabled;
        Opacity = enabled ? 1 : 0.5;
        if (mode == _selected) return;
        _selected = mode;
        PlaceBubble(animate: IsVisible);
        PaintSegments();
    }

    private void Choose(NoiseMode mode)
    {
        if (!IsEnabled || mode == _selected) return;
        _selected = mode;
        PlaceBubble(animate: true);
        PaintSegments();
        ModeChosen?.Invoke(mode);
    }

    private void PlaceBubble(bool animate)
    {
        double width = _inside.ActualWidth / _segments.Count;
        if (width <= 0) return; // pas encore mesurée : SizeChanged la placera
        _bubble.Width = width;
        double target = width * _segments.FindIndex(s => s.Mode == _selected);
        if (animate)
        {
            _move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(target, Slide)
            {
                EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut },
            });
        }
        else
        {
            _move.BeginAnimation(TranslateTransform.XProperty, null); // arrête une animation en cours
            _move.X = target;
        }
    }

    // Texte et icône du segment choisi sur la couleur « sur accent » (blanc en clair, noir en sombre), les autres normaux.
    private void PaintSegments()
    {
        foreach (var segment in _segments)
        {
            bool chosen = segment.Mode == _selected;
            segment.Button.SetResourceReference(ForegroundProperty, chosen ? "OnAccent" : "TextPrimary");
            AutomationProperties.SetItemStatus(segment.Button, chosen ? Core.Lang.Pick("sélectionné", "selected") : "");
        }
    }

    /// <summary>Un segment : un bouton transparent avec une icône de 20 px et un nom court.</summary>
    private sealed class Segment
    {
        public NoiseMode Mode { get; }
        public Button Button { get; }
        public TextBlock Label { get; } = new() { FontSize = 11, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };

        public Segment(NoiseMode mode)
        {
            Mode = mode;
            Button = new Button { Cursor = System.Windows.Input.Cursors.Hand, Focusable = true };
            Button.SetResourceReference(StyleProperty, "CapsuleSegment");
            var icon = new Canvas { Width = 24, Height = 24 };
            foreach (var shape in Icon(mode, Button)) icon.Children.Add(shape);
            Label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Button.Foreground)) { Source = Button });
            Button.Content = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children = { new Viewbox { Width = 20, Height = 20, Child = icon }, Label },
            };
        }

        // Les icônes de la maquette (traits de 1,6 px dans un carré de 24 px), dessinées avec la couleur du bouton.
        private static IEnumerable<Shape> Icon(NoiseMode mode, Button owner)
        {
            const string Circle8 = "M4,12 A8,8 0 1 1 20,12 A8,8 0 1 1 4,12";
            return mode switch
            {
                NoiseMode.Off => [Stroke(Circle8 + " M6.5,17.5 L17.5,6.5", owner)],
                NoiseMode.Transparency =>
                [
                    Stroke("M9,12 A3,3 0 1 1 15,12 A3,3 0 1 1 9,12", owner),
                    Stroke("M5.5,12 A6.5,6.5 0 1 1 18.5,12 A6.5,6.5 0 1 1 5.5,12", owner, dash: [1.25, 1.6]),
                    Stroke("M2,12 A10,10 0 1 1 22,12 A10,10 0 1 1 2,12", owner, dash: [1.25, 1.9]),
                ],
                NoiseMode.Adaptive =>
                [
                    Stroke(Circle8, owner),
                    Fill("M12,4 A8,8 0 0 1 12,20 Z", owner),
                    Fill("M19,2.5 L19.6,3.9 L21,4.5 L19.6,5.1 L19,6.5 L18.4,5.1 L17,4.5 L18.4,3.9 Z", owner),
                ],
                _ =>
                [
                    Fill("M8.5,12 A3.5,3.5 0 1 1 15.5,12 A3.5,3.5 0 1 1 8.5,12", owner),
                    Stroke("M5,12 A7,7 0 1 1 19,12 A7,7 0 1 1 5,12", owner),
                    Stroke("M1.8,12 A10.2,10.2 0 1 1 22.2,12 A10.2,10.2 0 1 1 1.8,12", owner),
                ],
            };
        }

        private static Path Stroke(string data, Button owner, double[]? dash = null)
        {
            var path = new Path { Data = Geometry.Parse(data), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            if (dash is not null) path.StrokeDashArray = new DoubleCollection(dash);
            path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Button.Foreground)) { Source = owner });
            return path;
        }

        private static Path Fill(string data, Button owner)
        {
            var path = new Path { Data = Geometry.Parse(data) };
            path.SetBinding(Shape.FillProperty, new Binding(nameof(Button.Foreground)) { Source = owner });
            return path;
        }
    }
}
