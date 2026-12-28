using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media.Animation;

namespace Lumisense;

internal static class SidebarMotion
{
    internal static void CollapseHeight(FrameworkElement element, bool compact, bool animate)
    {
        double from = element.ActualHeight;
        element.BeginAnimation(FrameworkElement.HeightProperty, null);
        element.Height = compact ? 0 : double.NaN;
        element.ClipToBounds = true;
        if (!animate) return;
        if (!compact) element.Measure(new Size(198, double.PositiveInfinity));
        double to = compact ? 0 : Math.Max(0, element.DesiredSize.Height - element.Margin.Top - element.Margin.Bottom);
        element.BeginAnimation(FrameworkElement.HeightProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(210))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    internal static void Set(FrameworkElement pane, double width, bool compact, IEnumerable<FrameworkElement> labels, bool animate)
    {
        foreach (var label in labels)
            Transition(label, UIElement.OpacityProperty, compact ? 0 : 1, compact ? 0 : 170, 90);
        Transition(pane, FrameworkElement.WidthProperty, width, compact ? 90 : 0, 210);

        void Transition(FrameworkElement element, DependencyProperty property, double value, int delay, int duration)
        {
            double from = (double)element.GetValue(property);
            element.BeginAnimation(property, null);
            element.SetValue(property, value);
            if (!animate || from == value) return;

            // Удерживаем текущую величину и во время задержки, в том числе при смене направления.
            var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.FromMilliseconds(delay)));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(value, TimeSpan.FromMilliseconds(delay + duration),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            element.BeginAnimation(property, animation);
        }
    }
}
