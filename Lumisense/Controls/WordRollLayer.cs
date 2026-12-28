using System.Globalization;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Lumisense;

// Отдельный слой нужен только уходящей строке. Входящая остаётся в исходном TextBlock до и после переката.
internal sealed class WordRollLayer : Grid
{
    private const double OutStagger = 0.022;
    private const double InFirstDelay = 0.06;
    private const double InStagger = 0.028;

    // Длинная строка (текст песни) не должна катиться дольше короткого названия: шаг между буквами сжимается так, чтобы последняя
    // буква стартовала не позже OutBudget / InBudget секунд после первой.
    private const double OutBudget = 0.2;
    private const double InBudget = 0.3;

    private sealed class Letter
    {
        public Letter(TextBlock block, int offset, int length, double startValue, double target, double delay)
        {
            Delay = delay;
            Leaving = target < 0;
            Spring.Value = startValue;
            Spring.Target = startValue;
            FinalTarget = target;
            MotionTokens.WordRollLetter.ApplyTo(Spring);
            Spring.RestDistance = 0.004;
            Spring.RestVelocity = 0.04;
            Ink = block.Foreground.CloneCurrentValue();
            BaseOpacity = Ink.Opacity;
            Effect = new TextEffect(Shift, Ink, null, offset, length);
            block.TextEffects.Add(Effect);
        }

        public TextEffect Effect { get; }
        public bool AtRest { get; set; }
        public Brush Ink { get; }
        public double BaseOpacity { get; }
        public double Delay { get; }
        public bool Leaving { get; }
        public double FinalTarget { get; }
        public bool Started { get; set; }
        public SpringValue Spring { get; } = new();
        public TranslateTransform Shift { get; } = new();
    }

    private sealed record Word(TextBlock Panel, List<Letter> Letters);

    private Word? _current;
    private SpringTrack? _track;
    private Action? _finishTrack;

    public WordRollLayer()
    {
        IsHitTestVisible = false;
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;
        TextOptions.SetTextHintingMode(this, TextHintingMode.Animated);

        // Буквы выезжают из-под полосы и уходят за неё: срезаем только по вертикали, по горизонтали остров может расти.
        SizeChanged += (_, e) => Clip = new RectangleGeometry(new Rect(-4000, 0, e.NewSize.Width + 8000, e.NewSize.Height));
    }

    public bool Active => _current is not null;

    // Текст, который показывает слой (возможно, обрезанный), и исходный текст, из которого он получен.
    public string Text { get; private set; } = "";

    public string FullText { get; private set; } = "";

    // Возвращает текст для показа слоем: целиком, если он влезает в availableWidth, иначе обрезанный многоточием.
    // null — если слой применить нельзя (пусто, нет ширины или не влезает даже одна буква).
    public static string? Fit(string text, TextBlock source, double availableWidth)
    {
        if (string.IsNullOrEmpty(text) || availableWidth <= 0) return null;

        // Для измерения нужен только один блок без пружин, трансформаций и дерева анимации.
        var probe = CreateTextBlock(source, text);
        var size = new Size(double.PositiveInfinity, double.PositiveInfinity);
        probe.Measure(size);
        if (probe.DesiredSize.Width <= availableWidth) return text;

        probe.Text = "…";
        probe.Measure(size);
        double ellipsis = probe.DesiredSize.Width;
        double used = 0;
        int cut = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            probe.Text = element;
            probe.Measure(size);
            used += probe.DesiredSize.Width;
            if (used > availableWidth)
            {
                string prefix = text[..cut].TrimEnd();
                return prefix.Length == 0 ? null : prefix + "…";
            }
            if (used + ellipsis <= availableWidth) cut = elements.ElementIndex + element.Length;
        }

        return text;
    }

    internal static double VerticalOffset(double position, double height, bool leaving) =>
        (leaving ? Math.Min(0, position) : Math.Max(0, position)) * height * 1.05;

    private static TextBlock CreateTextBlock(TextBlock source, string element) => new()
    {
        Text = element,
        FontFamily = source.FontFamily,
        FontSize = source.FontSize,
        FontWeight = source.FontWeight,
        FontStyle = source.FontStyle,
        FontStretch = source.FontStretch,
        Foreground = source.Foreground,
    };

    public void Clear()
    {
        _finishTrack?.Invoke();
        Children.Clear();
        _current = null;
        Text = "";
        FullText = "";
    }

    // previous — текст, который сейчас показывает TextBlock (если слой ещё не работал): его буквы тоже уедут вверх.
    public void Show(string fullText, string text, TextBlock source, string? previous, bool animate)
    {
        _finishTrack?.Invoke();

        string? previousText = Active ? Text : previous;
        Children.Clear();
        Word? outgoing = null;
        if (animate && !string.IsNullOrEmpty(previousText))
        {
            outgoing = BuildWord(previousText, source, 0, -1, (k, count) => k * Step(count, OutStagger, OutBudget));
            Children.Add(outgoing.Panel);
        }

        double enter = animate ? 1 : 0;
        var incoming = BuildWord(text, source, enter, 0, (k, count) => InFirstDelay + k * Step(count, InStagger, InBudget));
        source.Opacity = 1;
        _current = incoming;
        Text = text;
        FullText = fullText;

        double height = source.ActualHeight > 0 ? source.ActualHeight : source.FontSize * 1.3;
        var all = new List<Letter>(incoming.Letters);
        if (outgoing is not null) all.AddRange(outgoing.Letters);
        Stopwatch clock = Stopwatch.StartNew();

        void Apply()
        {
            double elapsed = clock.Elapsed.TotalSeconds;
            foreach (Letter letter in all)
            {
                if (letter.AtRest) continue;
                if (!letter.Started && elapsed >= letter.Delay)
                {
                    letter.Started = true;
                    letter.Spring.Target = letter.FinalTarget;
                }

                double y = letter.Spring.Value;
                // Снимаем эффект по одной букве, чтобы WPF не менял сглаживание всей строки в последнем кадре.
                if (!letter.Leaving && y * height <= 0.25)
                {
                    incoming.Panel.TextEffects.Remove(letter.Effect);
                    letter.AtRest = true;
                    continue;
                }
                // Округление каждой буквы отдельно даёт ступеньки и разную базовую линию в конце переката.
                letter.Shift.Y = VerticalOffset(y, height, letter.Leaving);

                // Гаснет только на пути за полосу: небольшой перелёт пружины за «на месте» не должен мигать затемнением.
                double away = letter.Leaving ? Math.Max(0, -y) : Math.Max(0, y);
                double fade = Math.Clamp(away, 0, 1);
                letter.Ink.Opacity = letter.BaseOpacity * (1 - fade * fade * (3 - 2 * fade));
            }
        }

        bool interrupted = false;
        void Done()
        {
            if (outgoing is not null) Children.Remove(outgoing.Panel);

            source.ClearValue(TextBlock.TextEffectsProperty);

            if (!interrupted && ReferenceEquals(_current, incoming) && source.Text == fullText)
            {
                _current = null;
                Text = FullText = "";
                source.Opacity = 1;
            }
            _track = null;
            _finishTrack = null;
        }

        var track = new SpringTrack(Apply, [.. all.Select(letter => letter.Spring)])
        {
            KeepAlive = () => all.Exists(letter => !letter.Started),
            Settled = Done,
        };
        _track = track;
        _finishTrack = () =>
        {
            interrupted = true;
            // Ждущие задержки буквы получают конечную цель до остановки: иначе Finish оставил бы их на старте.
            foreach (Letter letter in all)
            {
                letter.Started = true;
                letter.Spring.Target = letter.FinalTarget;
            }

            SpringRunner.Stop(track, finish: true);
            if (ReferenceEquals(_track, track)) _track = null;
        };

        Apply();
        if (animate) SpringRunner.Start(track);
        else Done();
    }

    private static double Step(int count, double stagger, double budget) =>
        count <= 1 ? stagger : Math.Min(stagger, budget / (count - 1));

    private static HorizontalAlignment AlignmentOf(TextBlock source) => source.TextAlignment switch
    {
        TextAlignment.Center => HorizontalAlignment.Center,
        TextAlignment.Right => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Left,
    };

    private static Word BuildWord(string text, TextBlock source, double startValue, double target, Func<int, int, double> delayOf)
    {
        // Один TextBlock сохраняет кернинг и базовую линию всей строки во время переката.
        var panel = source;
        if (target < 0)
        {
            panel = CreateTextBlock(source, text);
            panel.HorizontalAlignment = AlignmentOf(source);
            panel.VerticalAlignment = VerticalAlignment.Top;
        }
        panel.TextEffects = new TextEffectCollection();
        var letters = new List<Letter>();

        // Пробелы пропускаем, чтобы паузы между словами не накапливались.
        List<string> elements = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) elements.Add((string)enumerator.Current);

        int count = elements.Count(element => !string.IsNullOrWhiteSpace(element));
        int visible = 0;

        int offset = 0;
        foreach (string element in elements)
        {
            if (!string.IsNullOrWhiteSpace(element))
                letters.Add(new Letter(panel, offset, element.Length, startValue, target, delayOf(visible++, count)));
            offset += element.Length;
        }

        return new Word(panel, letters);
    }
}
