using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Значок «играть/пауза», который перетекает из одного вида в другой. Оба состоят из двух четырёхугольников в одной рамке:
// у «играть» это две половинки треугольника, у «паузы» две планки. При смене меняются только положения вершин, поэтому треугольник
// раскалывается на планки и собирается обратно, как единая фигура, а не два значка, сменяющих друг друга.
internal sealed class PlayPauseGlyph : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(PlayPauseGlyph),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    // 0 — «играть», 1 — «пауза».
    private static readonly DependencyProperty MorphProperty = DependencyProperty.Register(
        nameof(Morph), typeof(double), typeof(PlayPauseGlyph),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double BoxWidth = 15, BoxHeight = 18, FitShare = 0.8, Rounding = 2.2, MorphMilliseconds = 420, TriangleNudge = 1;

    // Вершины двух четырёхугольников в рамке 15×18, каждый по кругу от левого верхнего угла.
    private static readonly Point[] Play =
        [new(0, 0), new(7.5, 4.5), new(7.5, 13.5), new(0, 18), new(7.5, 4.5), new(15, 9), new(15, 9), new(7.5, 13.5)];

    private static readonly Point[] Pause =
        [new(0, 0), new(4.5, 0), new(4.5, 18), new(0, 18), new(10.5, 0), new(15, 0), new(15, 18), new(10.5, 18)];

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    private double Morph
    {
        get => (double)GetValue(MorphProperty);
        set => SetValue(MorphProperty, value);
    }

    public void SetPlaying(bool playing, bool animate)
    {
        double target = playing ? 1 : 0;
        if (!animate)
        {
            BeginAnimation(MorphProperty, null);
            Morph = target;
            return;
        }

        BeginAnimation(MorphProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(MorphMilliseconds)) { EasingFunction = AppleMotion.Snappy });
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        double morph = Morph, scale = Math.Min(width / BoxWidth, height / BoxHeight) * FitShare;

        // Треугольник визуально центруют правее геометрического центра, у паузы сдвиг уже не нужен.
        double left = (width - BoxWidth * scale) / 2 + (1 - Math.Clamp(morph, 0, 1)) * TriangleNudge * scale, top = (height - BoxHeight * scale) / 2;

        var shape = new StreamGeometry();
        using (StreamGeometryContext context = shape.Open())
        {
            for (int quad = 0; quad < 2; quad++)
            {
                for (int corner = 0; corner < 4; corner++)
                {
                    int i = quad * 4 + corner;
                    var point = new Point(
                        left + scale * (Play[i].X + (Pause[i].X - Play[i].X) * morph),
                        top + scale * (Play[i].Y + (Pause[i].Y - Play[i].Y) * morph));
                    if (corner == 0) context.BeginFigure(point, true, true);
                    else context.LineTo(point, true, true);
                }
            }
        }

        shape.Freeze();
        var pen = new Pen(Foreground, Rounding * scale) { LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(Foreground, pen, shape);
    }
}
