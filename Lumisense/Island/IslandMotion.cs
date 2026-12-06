using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Кривые движения острова. Принцип тот же, что у системных интерфейсов Apple: быстрый старт, долгое мягкое замедление,
// у пружин почти нет перелёта и анимацию можно прервать новой, не дёргая значение.
internal static class AppleMotion
{
    // Обычное «ease» и сильное замедление к концу — для появлений и смены текста.
    public static readonly IEasingFunction Standard = new BezierEase(0.25, 0.1, 0.25, 1);
    public static readonly IEasingFunction Decelerate = new BezierEase(0.16, 1, 0.3, 1);

    // Уход: сначала медленно, к концу быстрее.
    public static readonly IEasingFunction Accelerate = new BezierEase(0.4, 0, 1, 1);

    // Пружины по доле демпфирования: 1 — без перелёта, 0,86 — «snappy» с почти незаметным перелётом, 0,7 — «bouncy».
    public static readonly IEasingFunction Smooth = new SpringEase(1.0);
    public static readonly IEasingFunction Snappy = new SpringEase(0.86);
    public static readonly IEasingFunction Bouncy = new SpringEase(0.7);
    public static readonly IEasingFunction Lively = new SpringEase(0.5);
}

// Кубическая кривая Безье с контрольными точками (x1, y1) и (x2, y2), как cubic-bezier в CSS.
internal sealed class BezierEase(double x1, double y1, double x2, double y2) : IEasingFunction
{
    private readonly KeySpline _spline = new(x1, y1, x2, y2);

    public double Ease(double normalizedTime) => _spline.GetSplineProgress(Math.Clamp(normalizedTime, 0, 1));
}

// Ход пружины с единичной целью, растянутый на всю длительность анимации: к её концу колебания затухают до 0,1 %.
// Поэтому одна и та же функция годится для любой длительности: меняется только время, а не форма движения.
internal sealed class SpringEase : IEasingFunction
{
    // exp(-6,9) ≈ 0,001.
    private const double Settle = 6.9;

    private readonly double _ratio, _natural, _tail;

    public SpringEase(double dampingRatio)
    {
        _ratio = Math.Clamp(dampingRatio, 0.3, 1);
        _natural = Settle / _ratio;
        _tail = 1 - Raw(1);
    }

    public double Ease(double normalizedTime)
    {
        double t = Math.Clamp(normalizedTime, 0, 1);
        return Raw(t) + _tail * t;
    }

    private double Raw(double t)
    {
        double decay = Math.Exp(-Settle * t);
        if (_ratio >= 0.999) return 1 - decay * (1 + _natural * t);

        double root = Math.Sqrt(1 - _ratio * _ratio), damped = _natural * root;
        return 1 - decay * (Math.Cos(damped * t) + _ratio / root * Math.Sin(damped * t));
    }
}

// Нажатие кнопки на пружине: при нажатии кнопка быстро проседает, при отпускании возвращается с лёгким отскоком. Движется элемент шаблона
// с именем Root; если нажатие отпустили на полпути, пружина просто меняет цель и скорость не теряется.
internal static class PressSpring
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(PressSpring), new PropertyMetadata(false, OnEnabledChanged));

    // До какого масштаба проседает кнопка.
    public static readonly DependencyProperty DepthProperty = DependencyProperty.RegisterAttached(
        "Depth", typeof(double), typeof(PressSpring), new PropertyMetadata(0.9));

    // Демпфирование пружины при отпускании: меньше — заметнее отскок, ближе к 1 — мягкий возврат без отскока.
    public static readonly DependencyProperty ReleaseDampingProperty = DependencyProperty.RegisterAttached(
        "ReleaseDamping", typeof(double), typeof(PressSpring), new PropertyMetadata(0.55));

    private static readonly DependencyPropertyDescriptor Pressed =
        DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(ButtonBase));

    private sealed class Pad
    {
        public ScaleTransform? Scale { get; set; }

        public SpringValue Spring { get; } = new() { Value = 1, Target = 1 };

        public SpringTrack? Track { get; set; }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ButtonBase, Pad> Pads = new();

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    public static double GetReleaseDamping(DependencyObject element) => (double)element.GetValue(ReleaseDampingProperty);

    public static void SetReleaseDamping(DependencyObject element, double value) => element.SetValue(ReleaseDampingProperty, value);

    public static double GetDepth(DependencyObject element) => (double)element.GetValue(DepthProperty);

    public static void SetDepth(DependencyObject element, double value) => element.SetValue(DepthProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button) return;

        button.Loaded -= OnLoaded;
        button.Unloaded -= OnUnloaded;
        if (e.NewValue is not true) return;

        button.Loaded += OnLoaded;
        button.Unloaded += OnUnloaded;
        if (button.IsLoaded) Attach(button);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Attach((ButtonBase)sender);

    private static void OnUnloaded(object sender, RoutedEventArgs e) => Pressed.RemoveValueChanged(sender, OnPressedChanged);

    private static void Attach(ButtonBase button)
    {
        Pressed.RemoveValueChanged(button, OnPressedChanged);
        Pressed.AddValueChanged(button, OnPressedChanged);
    }

    private static void OnPressedChanged(object? sender, EventArgs e)
    {
        if (sender is not ButtonBase button || button.Template?.FindName("Root", button) is not FrameworkElement root) return;

        Pad pad = Pads.GetOrCreateValue(button);
        if (pad.Scale is null)
        {
            pad.Scale = new ScaleTransform(1, 1);
            root.RenderTransformOrigin = new Point(0.5, 0.5);
            root.RenderTransform = pad.Scale;
        }

        bool down = button.IsPressed;
        pad.Spring.Target = down ? GetDepth(button) : 1;
        // Вниз — быстро и без перелёта, вверх — помягче и с лёгким отскоком.
        pad.Spring.Stiffness = down ? 900 : 420;
        pad.Spring.DampingRatio = down ? 0.95 : GetReleaseDamping(button);

        ScaleTransform scale = pad.Scale;
        if (SpringMotion.Reduced(AnimationAreas.Island))
        {
            pad.Spring.Value = pad.Spring.Target;
            pad.Spring.Velocity = 0;
            scale.ScaleX = scale.ScaleY = pad.Spring.Value;
            return;
        }

        pad.Track ??= new SpringTrack(() => scale.ScaleX = scale.ScaleY = pad.Spring.Value, pad.Spring);
        SpringRunner.Start(pad.Track);
    }
}
