using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Lumisense;

// Фон раскрытого острова: свечение цвета акцента, волна спектра и матрица точек вдоль нижнего края. Всё живёт от спектра звука.
internal sealed class IslandBackdrop : FrameworkElement
{
    [Flags]
    public enum Layers
    {
        None = 0,
        Glow = 1,
        Matrix = 2,
        Wave = 4,
        Aura = 8,
    }

    private const int Bands = 16, PatchCount = 4, MatrixRows = 4, OpacitySteps = 64, WaveSamples = 48;
    private const double RiseSeconds = 0.04, FallSeconds = 0.27, LongestStep = 0.05, ShortestStep = 0.016;
    private const double GlowBase = 0.16, GlowGain = 0.5, GlowWidth = 0.26, GlowWidthGain = 0.1, GlowHeight = 0.3, GlowHeightGain = 0.4, DriftRange = 0.06;
    private const double ColumnPitch = 8, RowPitch = 6.5, DotRadius = 1.5, MatrixBottom = 7, SideInset = 6, EdgeClearance = 3;
    private const double UnlitOpacity = 0.08, LitOpacity = 0.85, LitReach = 1.1, Absent = 0.01;
    private const double WaveBase = 8, WaveReach = 0.42;
    private const double AuraRadius = 165, AuraCenterX = 40, AuraCenterY = 30;

    private static readonly (double Center, double Speed, double Phase, int Palette)[] Patches =
        [(0.40, 0.55, 0.0, 1), (0.63, 0.43, 2.1, 2), (0.15, 0.71, 4.0, 0), (0.86, 0.62, 5.3, 0)];

    private static readonly (double Offset, double Alpha)[] Falloff = [(0, 1), (0.25, 0.7), (0.5, 0.3), (0.75, 0.07), (1, 0)];

    // Lift — сдвиг столбца вверх (соседние столбцы стоят в шахматном порядке); FirstRow — самый нижний ряд, который помещается в контур.
    private readonly record struct Column(double X, double Share, double Lift, int FirstRow);

    private readonly RadialGradientBrush[] _glow = new RadialGradientBrush[PatchCount];
    private readonly BandMeter _meter = new(Bands);
    private readonly LevelSprings _springs = new(Bands, RiseSeconds, FallSeconds);
    private readonly float[] _spectrum = new float[SpectrumAnalyzer.Bands];
    private readonly Dictionary<(uint Rgb, int Step), Brush> _shades = [];
    private readonly Point[] _wavePoints = new Point[WaveSamples + 1];
    private readonly long _start = Stopwatch.GetTimestamp();
    private Color[] _palette = [Colors.White, Colors.White, Colors.White];
    private Brush _waveFill = Brushes.Transparent;
    private RadialGradientBrush _aura = new();
    private Pen _wavePen = new(Brushes.Transparent, 1);
    private Column[] _columns = [];
    private Geometry? _unlit;
    private Size _laidOut;
    private Layers _mode;
    private double _rounding;
    private long _last;
    private bool _active, _running;

    public IslandBackdrop()
    {
        for (int p = 0; p < PatchCount; p++)
        {
            _glow[p] = new RadialGradientBrush { Opacity = GlowBase };
            foreach (var (offset, _) in Falloff) _glow[p].GradientStops.Add(new GradientStop(Colors.White, offset));
        }

        IsHitTestVisible = false;
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    public Func<float[], bool>? Spectrum { get; set; }

    // Радиус скругления карточки: точки матрицы не заходят в углы.
    public double Rounding
    {
        get => _rounding;
        set
        {
            if (value == _rounding) return;
            _rounding = value;
            _unlit = null;
            InvalidateVisual();
        }
    }

    public Layers Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            Visibility = value == Layers.None ? Visibility.Collapsed : Visibility.Visible;
            Start();
            InvalidateVisual();
        }
    }

    // Крутится, пока раскрытый остров на экране; в остальное время цикл кадров стоит.
    public bool Active
    {
        get => _active;
        set
        {
            _active = value;
            if (value) Start();
        }
    }

    // Цвета свечения и матрицы: акцент и два соседних по оттенку.
    public void Tint(Color accent)
    {
        _palette = [accent, Rotate(accent, 28), Rotate(accent, -28)];
        for (int p = 0; p < PatchCount; p++)
        {
            Color color = _palette[Patches[p].Palette % _palette.Length];
            for (int i = 0; i < Falloff.Length; i++)
                _glow[p].GradientStops[i].Color = Color.FromArgb((byte)(255 * Falloff[i].Alpha), color.R, color.G, color.B);
        }

        // «Аура»: большое пятно цвета обложки слева сверху, от плотного центра к прозрачному краю.
        _aura = new RadialGradientBrush(accent, Color.FromArgb(0, accent.R, accent.G, accent.B));
        var fill = new LinearGradientBrush(Color.FromArgb(90, accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B), 90);
        fill.Freeze();
        _waveFill = fill;
        var line = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B));
        line.Freeze();
        _wavePen = new Pen(line, 1.4) { LineJoin = PenLineJoin.Round };
        _wavePen.Freeze();
        _shades.Clear();
        InvalidateVisual();
    }

    private void Start()
    {
        if (_running || !_active || !IsLoaded || _mode == Layers.None) return;

        _running = true;
        _last = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    private void Stop()
    {
        if (!_running) return;

        _running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double step = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        if (step < ShortestStep) return;

        _last = now;
        if (!_active) Stop();
        else Advance(Math.Min(step, LongestStep));
    }

    private void Advance(double step)
    {
        bool playing = Spectrum?.Invoke(_spectrum) == true;
        if (playing)
        {
            _meter.Measure(_spectrum, step);
            Array.Copy(_meter.Heights, _springs.Targets, Bands);
        }
        else Array.Clear(_springs.Targets);

        bool moving = _springs.Advance(step);

        // Свечение медленно дрейфует и без звука; остальным слоям, пока всё стоит, перерисовка не нужна.
        if (moving || playing || _mode.HasFlag(Layers.Glow)) InvalidateVisual();
    }

    // Уровень 0..1 для доли ширины от середины к краю: середина отвечает за низкие частоты, края за высокие.
    private double Sample(double share)
    {
        double position = Math.Clamp(share, 0, 1) * (Bands - 1);
        int lower = (int)position, upper = Math.Min(lower + 1, Bands - 1);
        return double.Lerp(_springs.Levels[lower], _springs.Levels[upper], position - lower);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0 || _mode == Layers.None) return;

        if (_mode.HasFlag(Layers.Aura)) DrawAura(dc);
        if (_mode.HasFlag(Layers.Glow)) DrawGlow(dc, w, h, Stopwatch.GetElapsedTime(_start).TotalSeconds);
        if (_mode.HasFlag(Layers.Wave)) DrawWave(dc, w, h);
        if (_mode.HasFlag(Layers.Matrix)) DrawMatrix(dc, w, h);
    }

    // Аура у обложки: пятно света диаметром ~330 px, центр левее и выше центра обложки. Басы делают его ярче и крупнее (дыхание в такт),
    // а в тишине оно остаётся спокойным и тусклым.
    private void DrawAura(DrawingContext dc)
    {
        double bass = (_springs.Levels[0] + _springs.Levels[1] + _springs.Levels[2]) / 3;
        _aura.Opacity = 0.28 + 0.6 * bass;
        double radius = AuraRadius * (0.94 + 0.3 * bass);
        dc.DrawEllipse(_aura, null, new Point(AuraCenterX, AuraCenterY), radius, radius);
    }

    private void DrawGlow(DrawingContext dc, double w, double h, double time)
    {
        for (int p = 0; p < PatchCount; p++)
        {
            int from = p * Bands / PatchCount, to = (p + 1) * Bands / PatchCount;
            double level = 0;
            for (int band = from; band < to; band++) level += _springs.Levels[band];
            level /= to - from;

            _glow[p].Opacity = GlowBase + GlowGain * level;
            var patch = Patches[p];
            double x = w * (patch.Center + DriftRange * Math.Sin(time * patch.Speed + patch.Phase));
            dc.DrawEllipse(_glow[p], null, new Point(x, h), w * (GlowWidth + GlowWidthGain * level), h * (GlowHeight + GlowHeightGain * level));
        }
    }

    // Гладкая волна спектра вдоль низа карточки: холм посередине (басы), спад к краям.
    private void DrawWave(DrawingContext dc, double w, double h)
    {
        Point[] points = _wavePoints;
        for (int i = 0; i <= WaveSamples; i++)
        {
            double x = w * i / WaveSamples, share = Math.Abs(x / w - 0.5) * 2;
            points[i] = new Point(x, h - WaveBase - Sample(share) * h * WaveReach);
        }

        // LineTo по точке вместо PolyLineTo(points[1..]): срезы выделяли два массива на каждый кадр, геометрия та же.
        var area = new StreamGeometry();
        using (StreamGeometryContext context = area.Open())
        {
            context.BeginFigure(new Point(0, h), true, true);
            context.LineTo(points[0], false, false);
            for (int i = 1; i < points.Length; i++) context.LineTo(points[i], false, true);
            context.LineTo(new Point(w, h), false, false);
        }

        area.Freeze();
        dc.DrawGeometry(_waveFill, null, area);

        var line = new StreamGeometry();
        using (StreamGeometryContext context = line.Open())
        {
            context.BeginFigure(points[0], false, false);
            for (int i = 1; i < points.Length; i++) context.LineTo(points[i], true, true);
        }

        line.Freeze();
        dc.DrawGeometry(null, _wavePen, line);
    }

    // Точки вдоль нижнего края в шахматном порядке, середина — низкие частоты. Чем громче, тем выше «взбираются» точки и тем крупнее они
    // и ярче; цвет идёт по палитре обложки слева направо. Точки, не влезающие в скруглённый контур, не рисуются.
    private void DrawMatrix(DrawingContext dc, double w, double h)
    {
        dc.DrawGeometry(Shade(Colors.White, UnlitOpacity), null, LayOut(w, h));
        foreach (Column column in _columns)
        {
            double climb = Sample(column.Share) * MatrixRows * LitReach;
            Color color = Along(column.Share);
            for (int row = column.FirstRow; row < MatrixRows; row++)
            {
                double fill = Math.Clamp(climb - row, 0, 1);
                if (fill <= Absent) break;

                var center = new Point(column.X, h - MatrixBottom - column.Lift - row * RowPitch);
                double radius = DotRadius * (0.7 + 0.65 * fill);
                dc.DrawEllipse(Shade(color, LitOpacity * fill), null, center, radius, radius);
            }
        }
    }

    // Раскладка точек под контур острова; пересчитывается только при смене размера.
    private Geometry LayOut(double w, double h)
    {
        Size size = new(w, h);
        if (_unlit is not null && _laidOut == size) return _unlit;

        // Нечётное число столбцов: средний стоит ровно по центру и отвечает за самые низкие частоты.
        int count = Math.Max(1, (int)Math.Floor((w - 2 * SideInset) / ColumnPitch)) | 1;
        double middle = (count - 1) / 2.0, firstX = w / 2 - middle * ColumnPitch;
        Geometry outline = IslandOutline.Create(new Rect(0, 0, w, h), _rounding);

        var columns = new List<Column>();
        var dots = new StreamGeometry();
        using (StreamGeometryContext context = dots.Open())
        {
            for (int i = 0; i < count; i++)
            {
                double x = firstX + i * ColumnPitch, lift = i % 2 == 0 ? 0 : RowPitch / 2;
                Point CenterOf(int row) => new(x, h - MatrixBottom - lift - row * RowPitch);

                // Нижний ряд может не влезть в угол, выше — влезает; если не влезает верхний, столбца нет.
                int first = 0;
                while (first < MatrixRows && !Fits(outline, CenterOf(first))) first++;
                if (first == MatrixRows || !Fits(outline, CenterOf(MatrixRows - 1))) continue;

                for (int row = first; row < MatrixRows; row++) AddDot(context, CenterOf(row));
                columns.Add(new Column(x, Math.Abs(i - middle) / middle, lift, first));
            }
        }

        dots.Freeze();
        _columns = [.. columns];
        _laidOut = size;
        return _unlit = dots;
    }

    // Точка с запасом EdgeClearance со всех четырёх сторон лежит внутри контура.
    private static bool Fits(Geometry outline, Point center)
    {
        double reach = DotRadius + EdgeClearance;
        return outline.FillContains(center)
            && outline.FillContains(new Point(center.X - reach, center.Y))
            && outline.FillContains(new Point(center.X + reach, center.Y))
            && outline.FillContains(new Point(center.X, center.Y - reach))
            && outline.FillContains(new Point(center.X, center.Y + reach));
    }

    private static void AddDot(StreamGeometryContext context, Point center)
    {
        var size = new Size(DotRadius, DotRadius);
        Point left = center - new Vector(DotRadius, 0), right = center + new Vector(DotRadius, 0);
        context.BeginFigure(left, true, true);
        context.ArcTo(right, size, 0, false, SweepDirection.Clockwise, true, false);
        context.ArcTo(left, size, 0, false, SweepDirection.Clockwise, true, false);
    }

    private Color Along(double share)
    {
        double at = Math.Clamp(share, 0, 1) * (_palette.Length - 1);
        int low = Math.Min((int)at, _palette.Length - 2);
        double part = at - low;
        Color a = _palette[low], b = _palette[low + 1];
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * part), (byte)(a.G + (b.G - a.G) * part), (byte)(a.B + (b.B - a.B) * part));
    }

    private Brush Shade(Color color, double opacity)
    {
        int step = (int)Math.Round(Math.Clamp(opacity, 0, 1) * OpacitySteps);
        var key = ((uint)(color.R << 16 | color.G << 8 | color.B), step);
        if (_shades.TryGetValue(key, out var cached)) return cached;

        var brush = new SolidColorBrush(Color.FromArgb((byte)(255 * step / OpacitySteps), color.R, color.G, color.B));
        brush.Freeze();
        return _shades[key] = brush;
    }

    // Поворот оттенка цвета на заданное число градусов.
    private static Color Rotate(Color color, double degrees)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
        double hue = delta == 0 ? 0 : max == r ? ((g - b) / delta + 6) % 6 * 60 : max == g ? ((b - r) / delta + 2) * 60 : ((r - g) / delta + 4) * 60;
        double saturation = max == 0 ? 0 : delta / max;
        hue = (hue + degrees + 360) % 360;
        double c = max * saturation, x = c * (1 - Math.Abs(hue / 60 % 2 - 1)), m = max - c;
        (double R, double G, double B) = (int)(hue / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)Math.Round((R + m) * 255), (byte)Math.Round((G + m) * 255), (byte)Math.Round((B + m) * 255));
    }
}
