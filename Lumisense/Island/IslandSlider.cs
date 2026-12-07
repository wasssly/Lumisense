using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Lumisense;

// Ползунок для меню острова: тонкая полоса, заливка и бегунок. Мышь забирает себе целиком, чтобы клик не доходил до острова.
// Движение на пружинах: пока тянешь, бегунок идёт ровно за курсором, а при колесе, сбросе и программной смене плавно доезжает;
// при захвате бегунок вырастает, при отпускании возвращается с лёгким отскоком; под курсором ничего не меняется.
internal sealed class IslandSlider : FrameworkElement
{
    private const double TrackHeight = 4, ThumbSize = 12, ThumbGrowth = 0.4;

    private readonly SpringValue _shown = new() { Stiffness = 520, DampingRatio = 0.9 };
    private readonly SpringValue _grow = new() { Stiffness = 700, DampingRatio = 0.8 };
    private SpringTrack? _track;
    private double _value;
    private bool _dragging;
    private double _zoom = 1;

    public IslandSlider()
    {
        Loaded += (_, _) => Settle();
    }

    public double Minimum { get; set; }

    public double Maximum { get; set; } = 1;

    public double Step { get; set; } = 0.01;

    public double WheelStep { get; set; } = 0.01;

    // Значение, к которому возвращает правая кнопка мыши.
    public double Default { get; set; }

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

    // Масштаб острова поверх DPI монитора: нужен, чтобы дорожка и бегунок занимали целое число пикселей.
    public double Zoom
    {
        get => _zoom;
        set
        {
            if (value == _zoom) return;

            _zoom = value;
            InvalidateVisual();
        }
    }

    public double Value
    {
        get => _value;
        set
        {
            value = Snap(value);
            if (value == _value) return;

            _value = value;
            Follow(instant: !IsLoaded);
        }
    }

    // Меняет значение пользователь (мышь, колесо, сброс), а не код.
    public event Action<double>? ValueEdited;

    private double Snap(double value) =>
        Math.Clamp(Math.Round(value / Step) * Step, Minimum, Maximum);

    // Толщина в DIP, которая при данном масштабе равна целому числу пикселей.
    internal static double SnappedThickness(double thickness, double pixelsPerUnit) =>
        Math.Max(Math.Round(thickness * pixelsPerUnit), 1) / pixelsPerUnit;

    // Бегунок той же чётности в пикселях, что и дорожка, встаёт ровно по её середине.
    internal static double SnappedDiameter(double diameter, double thickness, double pixelsPerUnit)
    {
        double track = Math.Round(SnappedThickness(thickness, pixelsPerUnit) * pixelsPerUnit);
        double sides = Math.Round((diameter * pixelsPerUnit - track) / 2);
        return (track + 2 * sides) / pixelsPerUnit;
    }

    private double RatioOf(double value) => Maximum > Minimum ? (value - Minimum) / (Maximum - Minimum) : 0;

    private void Edit(double value)
    {
        value = Snap(value);
        if (Math.Abs(value - _value) < 1e-9) return;

        _value = value;

        // Пока тянут, бегунок идёт ровно за курсором (пружина вела бы его с отставанием); колесо и сброс едут пружиной.
        Follow(instant: _dragging);
        ValueEdited?.Invoke(value);
    }

    private void EditAt(MouseEventArgs e)
    {
        double span = Math.Max(ActualWidth - ThumbSize, 1);
        double ratio = Math.Clamp((e.GetPosition(this).X - ThumbSize / 2) / span, 0, 1);
        Edit(Minimum + ratio * (Maximum - Minimum));
    }

    // Положение бегунка: сразу (instant) или пружиной.
    private void Follow(bool instant)
    {
        _shown.Target = RatioOf(_value);
        if (instant || SpringMotion.Reduced(AnimationAreas.Sliders))
        {
            _shown.Value = _shown.Target;
            _shown.Velocity = 0;
            InvalidateVisual();
            return;
        }

        Run();
    }

    private void Run()
    {
        _track ??= new SpringTrack(InvalidateVisual, _shown, _grow);
        SpringRunner.Start(_track);
    }

    // Рост бегунка: только пока его держат; дорожка не меняется, поэтому её края остаются на целых пикселях.
    private void Grow()
    {
        double target = _dragging ? 1 : 0;
        if (target == _grow.Target) return;

        _grow.Target = target;
        _grow.Stiffness = target > 0 ? 700 : 420;
        _grow.DampingRatio = target > 0 ? 0.8 : 0.6;
        if (SpringMotion.Reduced(AnimationAreas.Sliders))
        {
            _grow.Value = target;
            _grow.Velocity = 0;
            InvalidateVisual();
            return;
        }

        Run();
    }

    private void Settle()
    {
        _shown.Value = _shown.Target = RatioOf(_value);
        _shown.Velocity = 0;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        _dragging = CaptureMouse();
        Grow();
        EditAt(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging) EditAt(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Grow();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _dragging = false;
        Grow();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        Edit(Default);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        e.Handled = true;
        Edit(_value + Math.Sign(e.Delta) * WheelStep);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        // Прозрачная заливка, чтобы мышь ловила всю высоту, а не только тонкую полосу.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        double span = Math.Max(width - ThumbSize, 0), center = height / 2;
        double grow = Math.Clamp(_grow.Value, -0.2, 1.4);
        double thumbX = ThumbSize / 2 + span * Math.Clamp(_shown.Value, -0.05, 1.05);
        double pixelsPerUnit = VisualTreeHelper.GetDpi(this).DpiScaleY * Zoom;
        double thickness = SnappedThickness(TrackHeight, pixelsPerUnit);
        double top = center - thickness / 2, radius = thickness / 2;
        var track = new SolidColorBrush(Color.FromArgb(51, 255, 255, 255));

        // Без направляющих соседние строки меню попадают на разные доли пикселя, и одна дорожка выглядит толще другой.
        dc.PushGuidelineSet(new GuidelineSet(null, new[] { top, top + thickness }));
        dc.DrawRoundedRectangle(track, null, new Rect(ThumbSize / 2, top, span, thickness), radius, radius);
        dc.DrawRoundedRectangle(new SolidColorBrush(Accent), null,
            new Rect(ThumbSize / 2, top, Math.Max(thumbX - ThumbSize / 2, 0), thickness), radius, radius);
        dc.Pop();

        // Оба края бегунка по обеим осям привязаны к пикселям, иначе на дробной позиции круг выходит сплюснутым.
        double knob = SnappedDiameter(ThumbSize * (1 + ThumbGrowth * grow), TrackHeight, pixelsPerUnit) / 2;
        dc.PushGuidelineSet(new GuidelineSet(new[] { thumbX - knob, thumbX + knob }, new[] { center - knob, center + knob }));
        dc.DrawEllipse(Brushes.White, null, new Point(thumbX, center), knob, knob);
        dc.Pop();
    }
}
