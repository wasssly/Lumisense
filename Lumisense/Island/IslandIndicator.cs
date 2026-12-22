using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Lumisense;

// Как эквалайзер острова связывает звук со столбиками.
internal enum IslandEqualizerStyle
{
    Center, // низкие частоты в середине, высокие по краям
    Meter, // общий уровень: столбики загораются от середины к краям
    Wave, // общая громкость бежит по столбикам волной
}

// Эквалайзер острова: высоту даёт BandMeter (вверх быстро, вниз медленнее), порядок и форму задаёт IslandEqualizerStyle;
// без спектра ведёт общая громкость. Без звука столбики ложатся точками, кадры не идут.
internal sealed class IslandIndicator : FrameworkElement
{
    private const int MaxBars = 8, OpacitySteps = 64;
    private const double LongestStep = 0.05, RiseSeconds = 0.03, FallSeconds = 0.17;
    private const double BarWidth = 3, BarQuietOpacity = 0.55, BarLoudOpacity = 1;
    private const double GoldenAngle = 2.399963;

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Color), typeof(IslandIndicator),
        new FrameworkPropertyMetadata(Colors.White, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) => Array.Clear(((IslandIndicator)d)._brushes)));

    private LevelSmoother _bars = new(2, RiseSeconds, FallSeconds);
    private BandMeter _meter = new(2);
    private int[] _bandOfBar = [];
    private readonly float[] _spectrum = new float[SpectrumAnalyzer.Bands];
    private readonly Brush?[] _brushes = new Brush?[OpacitySteps + 1];
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _last;
    private int _barCount;
    private bool _active, _running;
    private IslandEqualizerStyle _style;
    private IslandLevelAlgorithm _algorithm;
    private readonly LevelFollower _follower = new();

    public IslandIndicator()
    {
        BarCount = 5;
        Loaded += (_, _) =>
        {
            if (_active) Start();
        };
        Unloaded += (_, _) => Stop();
    }

    public Color Fill
    {
        get => (Color)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    // Число столбиков (5 в свёрнутом острове, 8 в раскрытом).
    public int BarCount
    {
        get => _barCount;
        set
        {
            value = Math.Clamp(value, 2, MaxBars);
            if (value == _barCount) return;

            _barCount = value;
            _bars = new LevelSmoother(value, RiseSeconds, FallSeconds);
            _meter = new BandMeter(value);

            RebuildBandOrder();
            InvalidateVisual();
        }
    }

    public IslandEqualizerStyle Shape
    {
        get => _style;
        set
        {
            if (value == _style) return;

            _style = value;
            InvalidateVisual();
        }
    }

    public IslandLevelAlgorithm Algorithm
    {
        get => _algorithm;
        set => _algorithm = value;
    }

    private void RebuildBandOrder()
    {
        _bandOfBar = new int[_barCount];

        // Самая низкая полоса в середине, следующие по очереди справа и слева от неё.
        int middle = (_barCount - 1) / 2;
        var outward = new List<int> { middle };
        for (int reach = 1; outward.Count < _barCount; reach++)
        {
            if (middle + reach < _barCount) outward.Add(middle + reach);
            if (middle - reach >= 0) outward.Add(middle - reach);
        }

        for (int band = 0; band < _barCount; band++) _bandOfBar[outward[band]] = band;
    }

    // Спектр звука (SpectrumAnalyzer.Bands полос); false — звука нет или спектр недоступен.
    public Func<float[], bool>? Spectrum { get; set; }

    // Запасной вариант без спектра: громкость 0..1.
    public Func<double>? Level { get; set; }

    // Выключенный эквалайзер плавно опускается и замирает, цикл кадров при этом сам останавливается.
    public bool Active
    {
        get => _active;
        set
        {
            _active = value;
            Start();
        }
    }

    public void Reset()
    {
        _bars.Reset();
        InvalidateVisual();
    }

    private void Start()
    {
        if (_running || !IsLoaded) return;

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
        // Общий счётчик кадров (FrameClock): не чаще 60 раз в секунду и в тех же кадрах, что подсветка и волна острова.
        // Пропущенный кадр время не теряет: оно копится до следующего.
        if (!FrameClock.IsTick(e)) return;

        long now = Stopwatch.GetTimestamp();
        double step = Math.Min(Stopwatch.GetElapsedTime(_last, now).TotalSeconds, LongestStep);
        if (step <= 0) return;

        _last = now;
        if (!Advance(step, Stopwatch.GetElapsedTime(_start, now).TotalSeconds)) Stop();
    }

    private bool Advance(double step, double time)
    {
        if (!_active) Array.Clear(_bars.Targets);
        else if (Spectrum?.Invoke(_spectrum) == true) FollowSpectrum(step, time);
        else if (_style == IslandEqualizerStyle.Center) FollowLoudness(Level?.Invoke() ?? 0, time);
        else FollowLevelShape(Math.Pow(Math.Clamp(Level?.Invoke() ?? 0, 0, 1), 0.6), time);

        bool moving = _bars.Advance(step);
        if (moving) InvalidateVisual();
        return _active || moving;
    }

    // «Относительная» оставляет спектр как есть; остальные алгоритмы масштабируют его своим общим уровнем.
    private void FollowSpectrum(double step, double time)
    {
        if (_style != IslandEqualizerStyle.Center)
        {
            FollowLevelShape(Math.Clamp(_follower.Measure(_algorithm, _spectrum, step), 0, 1), time);
            return;
        }

        if (LevelFollower.IsMix(_algorithm))
        {
            // Каждый столбик берёт свои октавные группы с их собственным окном громкости: бас не прижимает голос и наоборот.
            _follower.Measure(_algorithm, _spectrum, step);
            double[] groups = _follower.MixBands;
            for (int bar = 0; bar < _barCount; bar++)
            {
                int band = _bandOfBar[bar], first = band * groups.Length / _barCount, end = Math.Max((band + 1) * groups.Length / _barCount, first + 1);
                double peak = 0, sum = 0;
                for (int group = first; group < end; group++)
                {
                    peak = Math.Max(peak, groups[group]);
                    sum += groups[group];
                }

                // Среднее вместе с максимумом: у столбика на две группы одна случайно громкая не должна задирать его к верху.
                _bars.Targets[bar] = 0.5 * peak + 0.5 * sum / (end - first);
            }

            return;
        }

        _meter.Measure(_spectrum, step);
        double gain = 0.3 + 0.7 * Math.Clamp(_follower.Measure(_algorithm, _spectrum, step), 0, 1);
        for (int bar = 0; bar < _barCount; bar++) _bars.Targets[bar] = _meter.Heights[_bandOfBar[bar]] * gain;
    }

    // Шкала загорает столбики парами от середины к краям, волна гонит уровень по столбикам.
    private void FollowLevelShape(double level, double time)
    {
        int rings = (_barCount + 1) / 2;
        double middle = (_barCount - 1) / 2.0;
        for (int bar = 0; bar < _barCount; bar++)
            _bars.Targets[bar] = _style == IslandEqualizerStyle.Meter
                ? Math.Clamp(level * rings - Math.Floor(Math.Abs(bar - middle)), 0, 1)
                : level * (0.3 + 0.7 * (0.5 + 0.5 * Math.Sin(time * 7 - bar * 0.9)));
    }

    // Без спектра: общая громкость, у каждого столбика свой ритм, а средние выше крайних.
    private void FollowLoudness(double loudness, double time)
    {
        double level = Math.Pow(Math.Clamp(loudness, 0, 1), 0.6), middle = (_barCount - 1) / 2.0;
        for (int bar = 0; bar < _barCount; bar++)
        {
            double quick = Math.Sin(time * (5.2 + 0.83 * bar) + bar * GoldenAngle), slow = Math.Sin(time * (1.7 + 0.37 * (bar * 5 % 7)) + bar * 1.3);
            double sway = 0.5 + 0.28 * quick + 0.22 * slow, dome = 1 - 0.28 * Math.Pow(Math.Abs(bar - middle) / middle, 2);
            _bars.Targets[bar] = level * dome * (0.25 + 0.75 * sway);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        double gap = (width - _barCount * BarWidth) / (_barCount - 1);
        for (int i = 0; i < _barCount; i++)
        {
            double level = _bars.Levels[i], barHeight = BarWidth + level * (height - BarWidth);
            double opacity = BarQuietOpacity + (BarLoudOpacity - BarQuietOpacity) * level;
            dc.DrawRoundedRectangle(Shade(opacity), null,
                new Rect(i * (BarWidth + gap), (height - barHeight) / 2, BarWidth, barHeight),
                BarWidth / 2, BarWidth / 2);
        }
    }

    // Кисть цвета заливки с заданной непрозрачностью; кэшируется по ступеням.
    private Brush Shade(double opacity)
    {
        int step = (int)Math.Round(Math.Clamp(opacity, 0, 1) * OpacitySteps);
        if (_brushes[step] is { } cached) return cached;

        Color fill = Fill;
        var brush = new SolidColorBrush(Color.FromArgb((byte)(fill.A * step / OpacitySteps), fill.R, fill.G, fill.B));
        brush.Freeze();
        return _brushes[step] = brush;
    }
}
