using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Число, у которого меняются только отличающиеся символы: старый уезжает вверх или вниз и гаснет, новый выезжает
// с противоположной стороны. Рисует сам, один параметр Phase 0..1 на весь переход; символы выровнены по правому краю,
// цифры стоят в ячейках одинаковой ширины.
internal sealed class RollingDigits : FrameworkElement
{
    private const double RollMilliseconds = 340, TravelInEm = 0.45, ExitShare = 0.5, EntranceShare = 0.6;

    public static readonly DependencyProperty FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner(typeof(RollingDigits),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(RollingDigits),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontSize, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = TextElement.FontWeightProperty.AddOwner(typeof(RollingDigits),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontStyleProperty = TextElement.FontStyleProperty.AddOwner(typeof(RollingDigits),
        new FrameworkPropertyMetadata(FontStyles.Normal, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(RollingDigits),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        nameof(Phase), typeof(double), typeof(RollingDigits),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private string _text = "", _previous = "";
    private bool _decreased;

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public FontStyle FontStyle
    {
        get => (FontStyle)GetValue(FontStyleProperty);
        set => SetValue(FontStyleProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    private double Phase => (double)GetValue(PhaseProperty);

    public string Text
    {
        get => _text;
        set
        {
            value ??= "";
            if (value == _text) return;

            _decreased = Decreased(_text, value) ?? _decreased;
            _previous = _text;
            _text = value;
            InvalidateMeasure();

            if (IsVisible && Opacity > 0.05)
                BeginAnimation(PhaseProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(RollMilliseconds)));
            else
            {
                BeginAnimation(PhaseProperty, null);
                SetValue(PhaseProperty, 1.0);
                InvalidateVisual();
            }
        }
    }

    // null — сравнить нечего (нет цифр или число то же): направление остаётся прежним.
    private static bool? Decreased(string was, string next) =>
        TryNumber(was, out long before) && TryNumber(next, out long after) && before != after ? after < before : null;

    private static bool TryNumber(string text, out long number) =>
        long.TryParse(string.Concat(text.Where(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private Typeface CurrentTypeface => new(FontFamily, FontStyle, FontWeight, FontStretches.Normal);

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    private FormattedText Format(string symbol, Brush brush) =>
        new(symbol, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, CurrentTypeface, FontSize, brush, PixelsPerDip);

    private double DigitCell()
    {
        double widest = 0;
        for (char digit = '0'; digit <= '9'; digit++) widest = Math.Max(widest, Format(digit.ToString(), Brushes.Black).WidthIncludingTrailingWhitespace);
        return widest;
    }

    private double CellWidth(char symbol, double digitCell) =>
        char.IsAsciiDigit(symbol) ? digitCell : Format(symbol.ToString(), Brushes.Black).WidthIncludingTrailingWhitespace;

    protected override Size MeasureOverride(Size availableSize)
    {
        double digitCell = DigitCell(), width = 0;
        foreach (char symbol in _text) width += CellWidth(symbol, digitCell);
        return new Size(width, Format("0", Brushes.Black).Height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_text.Length == 0 && _previous.Length == 0) return;

        double phase = Phase, digitCell = DigitCell(), travel = FontSize * TravelInEm;
        double heading = _decreased ? 1 : -1;
        double exit = Math.Min(phase / ExitShare, 1), entrance = Math.Min(phase / EntranceShare, 1);
        bool moving = phase < 1;

        double right = 0;
        foreach (char symbol in _text) right += CellWidth(symbol, digitCell);

        double x = right;
        int slots = moving ? Math.Max(_text.Length, _previous.Length) : _text.Length;
        for (int slot = 0; slot < slots; slot++)
        {
            char? now = slot < _text.Length ? _text[^(slot + 1)] : null;
            char? was = slot < _previous.Length ? _previous[^(slot + 1)] : null;
            double cell = CellWidth(now ?? was!.Value, digitCell);
            x -= cell;

            if (now is { } current)
            {
                bool changes = moving && was != current;
                double lift = changes ? -heading * travel * Math.Pow(1 - phase, 4) : 0;
                DrawSymbol(dc, current, x, cell, lift, changes ? entrance : 1);
            }

            if (moving && was is { } gone && gone != now)
                DrawSymbol(dc, gone, x, cell, heading * travel * exit * exit, 1 - exit);
        }
    }

    private void DrawSymbol(DrawingContext dc, char symbol, double x, double cell, double lift, double opacity)
    {
        if (opacity <= 0.01 || symbol == ' ') return;

        FormattedText text = Format(symbol.ToString(), Foreground);
        var origin = new Point(x + (cell - text.WidthIncludingTrailingWhitespace) / 2, (ActualHeight - text.Height) / 2 + lift);
        if (opacity >= 0.99)
        {
            dc.DrawText(text, origin);
            return;
        }

        dc.PushOpacity(opacity);
        dc.DrawText(text, origin);
        dc.Pop();
    }
}
