using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Полоса перемотки раскрытого острова: если у трека есть синхронный текст, она делится на сегменты
// по строкам (паузы без слов дают длинные «пустые» сегменты), иначе это сплошная полоса. Под курсором полоса утолщается волной.
// Границы сегментов считаются один раз на ширину и держатся отсортированными, поэтому текущий сегмент, сегмент под курсором
// и ближайшая граница для притяжения находятся бинарным поиском.
internal sealed class IslandSeekBar : FrameworkElement
{
    private const double MarkGap = 2, MinSegmentWidth = 6, SnapReach = 5, SampleStep = 4;
    private const double PassedOpacity = 0.85, CurrentOpacity = 0.3, FutureOpacity = 0.2, PointedOpacity = 0.45;
    private const double MinThickness = 2, RestThickness = 5, SwellThickness = 6, SwellReach = 34;
    private const int CapSteps = 6;

    private static readonly DependencyProperty HoverProperty = DependencyProperty.Register(
        nameof(Hover), typeof(double), typeof(IslandSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly Dictionary<(uint Rgb, int Percent), Brush> _brushes = [];
    private double[] _starts = [];
    private double[]? _edges;
    private double _edgesWidth;
    private double _duration, _ratio, _hoverX, _hoverTarget;

    public IslandSeekBar() => IsHitTestVisible = false;

    // Цвет «текущего» сегмента.
    public Color Accent
    {
        get => _accent;
        set
        {
            if (value == _accent) return;

            _accent = value;
            InvalidateVisual();
        }
    }

    private Color _accent = Colors.White;

    public bool HasMarks => _starts.Length > 0 && _duration > 1;

    private double Hover
    {
        get => (double)GetValue(HoverProperty);
        set => SetValue(HoverProperty, value);
    }

    // Доля пройденного трека 0..1.
    public double Ratio
    {
        get => _ratio;
        set
        {
            value = Math.Clamp(value, 0, 1);
            if (value == _ratio) return;

            _ratio = value;
            InvalidateVisual();
        }
    }

    // Начала строк текста в секундах; пустой список — сплошная полоса.
    public void SetLines(IReadOnlyList<double> seconds)
    {
        _starts = [.. seconds];
        _edges = null;
        InvalidateVisual();
    }

    public void SetDuration(double seconds)
    {
        if (seconds == _duration) return;

        _duration = seconds;
        _edges = null;
        InvalidateVisual();
    }

    // Положение курсора по горизонтали; null — курсор ушёл. Утолщение появляется и гаснет плавно.
    public void SetPointer(double? x)
    {
        if (x is { } value)
        {
            _hoverX = value;
            InvalidateVisual();
        }

        double target = x.HasValue ? 1 : 0;
        if (target == _hoverTarget) return;

        _hoverTarget = target;
        BeginAnimation(HoverProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(target > 0 ? 160 : 220)));
    }

    // Притягивает позицию к границе строки, если она рядом: так перематывают ровно к началу строки.
    public double Snap(double x)
    {
        if (!HasMarks) return x;

        double[] edges = EdgesFor(ActualWidth);
        int after = Array.BinarySearch(edges, x);
        if (after < 0) after = ~after;

        double result = x, best = SnapReach;
        for (int candidate = after - 1; candidate <= after; candidate++)
        {
            if (candidate < 1 || candidate > edges.Length - 2) continue;

            double gap = Math.Abs(edges[candidate] - x);
            if (gap > best) continue;

            best = gap;
            result = edges[candidate];
        }

        return result;
    }

    // Границы сегментов от 0 до ширины; строки, оставляющие меньше MinSegmentWidth с любой стороны, границ не создают.
    private double[] EdgesFor(double width)
    {
        if (_edges is not null && _edgesWidth == width) return _edges;

        var edges = new List<double>(_starts.Length + 2) { 0 };
        if (_duration > 1)
        {
            foreach (double start in _starts)
            {
                double x = start / _duration * width;
                if (x - edges[^1] >= MinSegmentWidth && width - x >= MinSegmentWidth) edges.Add(x);
            }
        }

        edges.Add(width);
        _edgesWidth = width;
        return _edges = [.. edges];
    }

    // Номер сегмента, в который попадает x; за краями — ближайший крайний.
    private static int SegmentAt(double[] edges, double x)
    {
        int index = Array.BinarySearch(edges, x);
        return Math.Clamp(index >= 0 ? index : ~index - 1, 0, edges.Length - 2);
    }

    // Утолщение плавной «горкой» (косинус) вокруг курсора; distance — расстояние от курсора до участка полосы.
    private double ThicknessAt(double distance)
    {
        double hover = Hover;
        if (hover <= 0.001 || distance >= SwellReach) return RestThickness;

        return RestThickness + SwellThickness * hover * 0.5 * (1 + Math.Cos(Math.PI * distance / SwellReach));
    }

    private double ThicknessOver(double left, double right) =>
        ThicknessAt(Math.Max(0, Math.Max(left - _hoverX, _hoverX - right)));

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        double middle = height / 2, fill = _ratio * width;
        if (HasMarks) RenderLines(dc, width, middle, fill);
        else RenderSolid(dc, width, middle, fill);
    }

    private void RenderLines(DrawingContext dc, double width, double middle, double fill)
    {
        double[] edges = EdgesFor(width);
        int last = edges.Length - 2, current = SegmentAt(edges, fill);
        int pointed = Hover > 0.001 && _hoverX >= 0 && _hoverX <= width ? SegmentAt(edges, _hoverX) : -1;

        for (int i = 0; i <= last; i++)
        {
            double left = edges[i] + (i > 0 ? MarkGap / 2 : 0), right = edges[i + 1] - (i < last ? MarkGap / 2 : 0);
            if (right <= left) continue;

            double thick = Math.Max(MinThickness, ThicknessOver(left, right));
            var segment = new Rect(left, middle - thick / 2, right - left, thick);
            double radius = Math.Min(thick, segment.Width) / 2;

            if (i < current) dc.DrawRoundedRectangle(BrushOf(Colors.White, PassedOpacity), null, segment, radius, radius);
            else if (i > current)
            {
                double opacity = i == pointed ? FutureOpacity + (PointedOpacity - FutureOpacity) * Hover : FutureOpacity;
                dc.DrawRoundedRectangle(BrushOf(Colors.White, opacity), null, segment, radius, radius);
            }
            else
            {
                dc.DrawRoundedRectangle(BrushOf(Accent, CurrentOpacity), null, segment, radius, radius);
                if (fill <= left) continue;

                dc.PushClip(new RectangleGeometry(new Rect(0, 0, fill, ActualHeight)));
                dc.DrawRoundedRectangle(BrushOf(Accent, 1), null, segment, radius, radius);
                dc.Pop();
            }
        }
    }

    // Сплошная полоса — один многоугольник с профилем толщины вдоль ширины; концы скруглены самим профилем (четверть окружности).
    private void RenderSolid(DrawingContext dc, double width, double middle, double fill)
    {
        double Half(double x) => Math.Max(MinThickness, ThicknessAt(Math.Abs(x - _hoverX))) / 2;

        double leftRadius = Math.Min(Half(0), width / 2), rightRadius = Math.Min(Half(width), width / 2);
        var xs = new List<double>((int)(width / SampleStep) + 2 * CapSteps + 2) { 0 };
        for (int step = 1; step < CapSteps; step++) xs.Add(leftRadius * (1 - Math.Cos(Math.PI / 2 * step / CapSteps)));
        for (double x = SampleStep; x < width; x += SampleStep)
            if (x > leftRadius && x < width - rightRadius) xs.Add(x);
        for (int step = CapSteps - 1; step >= 1; step--) xs.Add(width - rightRadius * (1 - Math.Cos(Math.PI / 2 * step / CapSteps)));
        xs.Add(width);

        double HalfAt(double x)
        {
            double half = Half(x);
            if (x < leftRadius) half = Math.Min(half, Math.Sqrt(Math.Max(0, leftRadius * leftRadius - (leftRadius - x) * (leftRadius - x))));
            double fromRight = width - x;
            if (fromRight < rightRadius) half = Math.Min(half, Math.Sqrt(Math.Max(0, rightRadius * rightRadius - (rightRadius - fromRight) * (rightRadius - fromRight))));
            return half;
        }

        var outline = new Point[xs.Count * 2];
        for (int i = 0; i < xs.Count; i++)
        {
            double half = HalfAt(xs[i]);
            outline[i] = new Point(xs[i], middle - half);
            outline[outline.Length - 1 - i] = new Point(xs[i], middle + half);
        }

        var shape = new StreamGeometry();
        using (StreamGeometryContext context = shape.Open())
        {
            context.BeginFigure(outline[0], true, true);
            context.PolyLineTo(outline[1..], true, true);
        }

        shape.Freeze();
        dc.DrawGeometry(BrushOf(Colors.White, FutureOpacity), null, shape);
        if (fill <= 0) return;

        // Пройденная часть: прямоугольник до скруглённого конца плюс сам конец-круг.
        double reach = Math.Min(Half(fill), fill / 2);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, Math.Max(0, fill - reach), ActualHeight)));
        dc.DrawGeometry(Brushes.White, null, shape);
        dc.Pop();
        dc.DrawEllipse(Brushes.White, null, new Point(fill - reach, middle), reach, reach);
    }

    private Brush BrushOf(Color color, double opacity)
    {
        int percent = (int)Math.Round(Math.Clamp(opacity, 0, 1) * 100);
        var key = ((uint)(color.R << 16 | color.G << 8 | color.B), percent);
        if (_brushes.TryGetValue(key, out var known)) return known;

        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * percent / 100.0), color.R, color.G, color.B));
        brush.Freeze();
        return _brushes[key] = brush;
    }
}
