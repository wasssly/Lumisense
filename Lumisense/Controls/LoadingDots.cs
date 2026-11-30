using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Lumisense;

// Индикатор ожидания без известной длительности: три акцентные точки по очереди подпрыгивают и разгораются.
public sealed class LoadingDots : FrameworkElement
{
    internal const double CycleSeconds = 1.2;
    private const double Stagger = 0.15;
    private const double GapRatio = 0.65;
    private const double JumpRatio = 0.6;
    private const double RestOpacity = 0.45;
    private const double StaticOpacity = 0.8;

    public static readonly DependencyProperty ForegroundBrushProperty = DependencyProperty.Register(
        nameof(ForegroundBrush), typeof(Brush), typeof(LoadingDots),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush ForegroundBrush
    {
        get => (Brush)GetValue(ForegroundBrushProperty);
        set => SetValue(ForegroundBrushProperty, value);
    }

    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(
        nameof(IsAnimationEnabled), typeof(bool), typeof(LoadingDots),
        new FrameworkPropertyMetadata(true, OnAnimationInputChanged));

    // false (например, «уменьшить движение») — неподвижные точки.
    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    private readonly Stopwatch _clock = new();
    private bool _rendering;

    public LoadingDots()
    {
        IsHitTestVisible = false;

        // «Показывать анимацию в Windows» выключено — точки неподвижны; окна могут переопределить это настройками плеера.
        if (!SystemParameters.ClientAreaAnimation) IsAnimationEnabled = false;
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => StopRendering();
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private static void OnAnimationInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((LoadingDots)d).UpdateAnimation();

    private void UpdateAnimation()
    {
        if (IsLoaded && IsVisible && IsAnimationEnabled)
        {
            if (_rendering) return;

            _clock.Restart();
            CompositionTarget.Rendering += OnRendering;
            _rendering = true;
        }
        else
        {
            StopRendering();
            InvalidateVisual();
        }
    }

    private void StopRendering()
    {
        if (!_rendering) return;

        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        _rendering = false;
    }

    private void OnRendering(object? sender, EventArgs e) => InvalidateVisual();

    // Самая крупная точка, при которой ряд помещается по ширине, а прыжок — по высоте.
    internal static double DiameterFor(double width, double height) =>
        Math.Max(Math.Min(width / (3 + 2 * GapRatio), height / (1 + JumpRatio)), 0);

    // Насколько точка с номером index поднята в этот момент: 0 — лежит, 1 — на вершине прыжка.
    internal static double LiftAt(double seconds, int index) =>
        Math.Max(Math.Sin(2 * Math.PI * (seconds / CycleSeconds - index * Stagger)), 0);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double diameter = DiameterFor(ActualWidth, ActualHeight);
        if (diameter <= 0) return;

        double radius = diameter / 2, step = diameter * (1 + GapRatio), jump = diameter * JumpRatio;
        double seconds = _clock.Elapsed.TotalSeconds;
        // Без анимации ряд стоит по центру, с анимацией по центру весь размах прыжка.
        double rest = ActualHeight / 2 + (IsAnimationEnabled ? jump / 2 : 0);

        for (int i = 0; i < 3; i++)
        {
            double lift = IsAnimationEnabled ? LiftAt(seconds, i) : 0;
            var center = new Point(ActualWidth / 2 + (i - 1) * step, rest - lift * jump);

            dc.PushOpacity(IsAnimationEnabled ? RestOpacity + (1 - RestOpacity) * lift : StaticOpacity);
            dc.DrawEllipse(ForegroundBrush, null, center, radius, radius);
            dc.Pop();
        }
    }
}
