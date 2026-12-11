using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Копия прежнего текста поверх TextBlock: пока новый текст проявляется, старый ещё гаснет рядом с ним. Адорнер не участвует
// в раскладке, поэтому остров не меряет лишнего, а после анимации слой убирается целиком.
internal sealed class TextGhostAdorner : Adorner
{
    private readonly TextBlock _text;
    private readonly TranslateTransform _move = new();
    private readonly double _width;
    private readonly HorizontalAlignment _horizontal;
    private readonly VerticalAlignment _vertical;

    public TextGhostAdorner(TextBlock source, string text, double width, double opacity, double offsetY) : base(source)
    {
        IsHitTestVisible = false;
        _width = width;
        _horizontal = source.HorizontalAlignment;
        _vertical = source.VerticalAlignment;
        _move.Y = offsetY;
        _text = new TextBlock
        {
            Text = text,
            FontFamily = source.FontFamily,
            FontSize = source.FontSize,
            FontWeight = source.FontWeight,
            FontStyle = source.FontStyle,
            FontStretch = source.FontStretch,
            Foreground = source.Foreground,
            TextTrimming = source.TextTrimming,
            TextAlignment = source.TextAlignment,
            Width = width,
            Opacity = opacity,
            RenderTransform = _move,
        };
        AddVisualChild(_text);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _text;

    protected override Size MeasureOverride(Size constraint)
    {
        _text.Measure(new Size(_width, double.PositiveInfinity));
        return AdornedElement.RenderSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size desired = _text.DesiredSize;
        double x = _horizontal switch
        {
            HorizontalAlignment.Center => (finalSize.Width - _width) / 2,
            HorizontalAlignment.Right => finalSize.Width - _width,
            _ => 0,
        };
        double y = _vertical switch
        {
            VerticalAlignment.Center => (finalSize.Height - desired.Height) / 2,
            VerticalAlignment.Bottom => finalSize.Height - desired.Height,
            _ => 0,
        };
        _text.Arrange(new Rect(x, y, _width, desired.Height));
        return finalSize;
    }

    // Старый текст уходит вверх и гаснет; по окончании вызывается done, чтобы владелец снял адорнер.
    public void Play(double fadeMs, double slideDistance, TimeSpan delay, IEasingFunction ease, Action done)
    {
        var duration = TimeSpan.FromMilliseconds(fadeMs);
        _move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_move.Y, -slideDistance, duration) { BeginTime = delay, EasingFunction = ease });
        var fade = new DoubleAnimation(0, duration) { BeginTime = delay, EasingFunction = ease };
        fade.Completed += (_, _) => done();
        _text.BeginAnimation(OpacityProperty, fade);
    }
}
