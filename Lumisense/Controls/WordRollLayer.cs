using System.Globalization;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Lumisense;

// Word roll (designbookmark.com/motion): при смене текста буквы старого слова по очереди уезжают вверх, а буквы нового выезжают
// снизу. Слой кладётся поверх обычного TextBlock в одну ячейку Grid: TextBlock остаётся источником шрифта, размера и запасным
// вариантом, когда слой выключен. Слишком длинный текст перед показом обрезается многоточием по ширине строки (Fit).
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
        public Letter(TextBlock block, double startValue, double target, double delay)
        {
            Block = block;
            Delay = delay;
            Leaving = target < 0;
            Spring.Value = startValue;
            Spring.Target = startValue;
            FinalTarget = target;
            MotionTokens.WordRollLetter.ApplyTo(Spring);
            // Значение нормировано на путь буквы (около 30 px), поэтому порог остановки в сотых доли — это доли пикселя.
            Spring.RestDistance = 0.004;
            Spring.RestVelocity = 0.04;
            block.RenderTransform = Shift;
        }

        public TextBlock Block { get; }
        public double Delay { get; }
        public bool Leaving { get; }
        public double FinalTarget { get; }
        public bool Started { get; set; }
        public SpringValue Spring { get; } = new();
        public TranslateTransform Shift { get; } = new();
    }

    private sealed class Word
    {
        public Word(StackPanel panel, List<Letter> letters)
        {
            Panel = panel;
            Letters = letters;
        }

        public StackPanel Panel { get; }
        public List<Letter> Letters { get; }
    }

    private Word? _current;
    private SpringTrack? _track;
    private Action? _finishTrack;

    public WordRollLayer()
    {
        IsHitTestVisible = false;

        // Буквы выезжают из-под полосы и уходят за неё: срезаем только по вертикали, по горизонтали остров может расти.
        SizeChanged += (_, e) => Clip = new RectangleGeometry(new Rect(-4000, 0, e.NewSize.Width + 8000, e.NewSize.Height));
    }

    // true, пока текст показывает слой, а не сам TextBlock.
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
        var probe = CreateLetterBlock(source, "…");
        var size = new Size(double.PositiveInfinity, double.PositiveInfinity);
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

    private static TextBlock CreateLetterBlock(TextBlock source, string element) => new()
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

        Word? outgoing = _current;
        if (outgoing is null && animate && !string.IsNullOrEmpty(previous))
        {
            StackPanel panel = BuildPanel(previous, source, AlignmentOf(source), out List<Letter> letters, startValue: 0, target: -1, delayOf: (k, count) => k * Step(count, OutStagger, OutBudget));
            Children.Add(panel);
            outgoing = new Word(panel, letters);
        }
        else if (outgoing is not null)
        {
            foreach (Letter letter in outgoing.Letters) letter.Spring.Value = letter.Spring.Target = 0;
            RebindOutgoing(outgoing);
        }

        double enter = animate ? 1 : 0;
        StackPanel incomingPanel = BuildPanel(text, source, AlignmentOf(source), out List<Letter> incomingLetters,
            startValue: enter, target: 0, delayOf: (k, count) => InFirstDelay + k * Step(count, InStagger, InBudget));
        Children.Add(incomingPanel);
        var incoming = new Word(incomingPanel, incomingLetters);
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
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
            foreach (Letter letter in all)
            {
                if (!letter.Started && elapsed >= letter.Delay)
                {
                    letter.Started = true;
                    letter.Spring.Target = letter.FinalTarget;
                }

                double y = letter.Spring.Value;
                // На ходу буква движется плавно, по дробным координатам: целые пиксели давали ступенчатый, дёрганый бег. У самой остановки
                // (меньше двух пикселей) координата привязывается к пикселю устройства, чтобы буква не оставалась мягкой.
                double raw = y * height * 1.05;
                double shift = Math.Abs(raw) < 2 ? Math.Round(raw * dpi) / dpi : raw;
                if (shift == 0 && !letter.Leaving)
                {
                    letter.Shift.Y = 0;
                    letter.Block.Opacity = 1;
                    continue;
                }

                letter.Shift.Y = shift;

                // Гаснет только на пути за полосу: небольшой перелёт пружины за «на месте» не должен мигать затемнением.
                double away = letter.Leaving ? Math.Max(0, -y) : Math.Max(0, y);
                double fade = Math.Clamp(away, 0, 1);
                letter.Block.Opacity = 1 - fade * fade * (3 - 2 * fade);
            }
        }

        void Done()
        {
            if (outgoing is not null) Children.Remove(outgoing.Panel);

            // Новое слово после остановки стоит ровно на месте: незапущенная буква не должна остаться бледной и сдвинутой.
            foreach (Letter letter in incoming.Letters)
            {
                letter.Shift.Y = 0;
                letter.Block.Opacity = 1;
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

    // Буквы уходящего слова при повторном показе стартуют с места и получают свои задержки заново.
    private static void RebindOutgoing(Word outgoing)
    {
        int count = outgoing.Letters.Count(letter => !string.IsNullOrWhiteSpace(letter.Block.Text));
        double step = Step(count, OutStagger, OutBudget);
        int visible = 0;
        for (int k = 0; k < outgoing.Letters.Count; k++)
        {
            Letter old = outgoing.Letters[k];
            if (!string.IsNullOrWhiteSpace(old.Block.Text)) visible++;
            outgoing.Letters[k] = new Letter(old.Block, 0, -1, Math.Max(0, visible - 1) * step);
        }
    }

    private static double Step(int count, double stagger, double budget) =>
        count <= 1 ? stagger : Math.Min(stagger, budget / (count - 1));

    private static HorizontalAlignment AlignmentOf(TextBlock source) => source.TextAlignment switch
    {
        TextAlignment.Center => HorizontalAlignment.Center,
        TextAlignment.Right => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Left,
    };

    private static StackPanel BuildPanel(string text, TextBlock source, HorizontalAlignment alignment, out List<Letter> letters,
        double startValue, double target, Func<int, int, double> delayOf)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Top,
        };
        letters = [];

        // Пробел не катится и не занимает очередь: задержка считается по видимым буквам, иначе в строке из многих слов
        // между словами возникали бы паузы.
        List<string> elements = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) elements.Add((string)enumerator.Current);

        int count = elements.Count(element => !string.IsNullOrWhiteSpace(element));
        int visible = 0;

        // Буква — это текстовый элемент, а не char: «й» в разложенном виде (и + знак краткости U+0306) иначе делилась бы на два блока, и знак
        // рисовался отдельно, полоской над соседней буквой.
        foreach (string element in elements)
        {
            if (!string.IsNullOrWhiteSpace(element)) visible++;

            var block = CreateLetterBlock(source, element);
            panel.Children.Add(block);
            letters.Add(new Letter(block, startValue, target, delayOf(Math.Max(0, visible - 1), count)));
        }

        return panel;
    }
}
