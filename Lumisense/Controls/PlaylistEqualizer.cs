using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

public sealed class PlaylistEqualizer : Control
{
    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(PlaylistEqualizer), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AnimateProperty = DependencyProperty.Register(
        nameof(Animate), typeof(bool), typeof(PlaylistEqualizer), new PropertyMetadata(false,
            (sender, _) => ((PlaylistEqualizer)sender).UpdateMotion()));

    public bool Animate
    {
        get => (bool)GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public PlaylistEqualizer()
    {
        IsVisibleChanged += (_, _) => UpdateMotion();
        Loaded += (_, _) => UpdateMotion();
        Unloaded += (_, _) => BeginAnimation(PhaseProperty, null);
    }

    private void UpdateMotion()
    {
        bool run = IsLoaded && IsVisible && Animate;
        if (run == HasAnimatedProperties) return;
        BeginAnimation(PhaseProperty, run ? new DoubleAnimation(0, Math.Tau, TimeSpan.FromSeconds(2.4))
        {
            RepeatBehavior = RepeatBehavior.Forever
        } : null);
    }

    internal static double BarHeight(int index, double phase, bool moving)
    {
        if (!moving) return index switch { 1 => 14, 2 => 10, _ => 6 };
        return 9 + 4 * Math.Sin((index + 2) * phase + index * 2) + Math.Sin(phase * 7 + index);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double phase = (double)GetValue(PhaseProperty);
        for (int i = 0; i < 4; i++)
        {
            double height = BarHeight(i, phase, Animate);
            dc.DrawRoundedRectangle(Foreground, null, new Rect(5 + 4 * i, 12 - height / 2, 2, height), 1, 1);
        }
    }
}
