using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Временная подсветка элемента настройки при переходе из результатов поиска. Рисуется
// через AdornerLayer, разметку самого элемента не трогает.
public sealed class SearchHighlightAdorner : Adorner
{
    private readonly Border _visual;
    private readonly bool _wholeRow;

    private SearchHighlightAdorner(UIElement adorned, bool wholeRow) : base(adorned)
    {
        _wholeRow = wholeRow;
        IsHitTestVisible = false;
        _visual = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(80, 96, 165, 250)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(230, 96, 165, 250)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(wholeRow ? 4 : 8)
        };
        AddVisualChild(_visual);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _visual;

    protected override Size MeasureOverride(Size constraint)
    {
        _visual.Measure(constraint);
        return AdornedElement.RenderSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = AdornedElement.RenderSize.Width;
        double height = AdornedElement.RenderSize.Height;
        // Строка настройки подсвечивается ровно по своим границам, одиночный элемент — с запасом вокруг.
        _visual.Arrange(_wholeRow ? new Rect(0, 0, width, height) : new Rect(-8, -6, width + 16, height + 12));
        return finalSize;
    }

    // Подсвечивает target: два коротких всплеска и плавное затухание (~2 с).
    // Если у элемента ещё нет AdornerLayer (не отображён на экране) — просто ничего не делает.
    public static void Flash(FrameworkElement target, bool wholeRow = false)
    {
        var layer = AdornerLayer.GetAdornerLayer(target);
        if (layer == null) return;

        var adorner = new SearchHighlightAdorner(target, wholeRow);
        layer.Add(adorner);

        var pulse = new DoubleAnimationUsingKeyFrames();
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520))));
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(760))));
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2000))));
        pulse.Completed += (_, _) => layer.Remove(adorner);
        adorner.BeginAnimation(OpacityProperty, pulse);
    }
}
