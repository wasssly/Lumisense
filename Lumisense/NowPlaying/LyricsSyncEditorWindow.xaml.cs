using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace Lumisense;

// Ручная разметка синхронного текста: трек играет, на каждой строке нажимается «Отметить», результат пишется в .lrc рядом с треком.
public partial class LyricsSyncEditorWindow : FluentWindow
{
    // Человек нажимает после того, как услышал начало строки, поэтому метка ставится чуть раньше нажатия.
    private const double ReactionSeconds = 0.25;
    private const double NudgeSeconds = 0.1;
    private const double ShiftAllSeconds = 0.5;
    private const long MaxLyricsBytes = 2 * 1024 * 1024;

    internal sealed class MarkLine : INotifyPropertyChanged
    {
        private double? _time;
        private bool _isNext;

        public MarkLine(string text, double? time = null)
        {
            Text = text;
            _time = time;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Text { get; }
        public double? Time => _time;
        public string Stamp => _time is { } value ? FormatStamp(value) : "[--:--.--]";
        public FontWeight Weight => _isNext ? FontWeights.SemiBold : FontWeights.Normal;

        public void SetTime(double? value)
        {
            _time = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Stamp)));
        }

        public void SetNext(bool value)
        {
            if (_isNext == value) return;

            _isNext = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Weight)));
        }
    }

    private readonly INowPlayingHost _host;
    private readonly string _trackPath;
    private readonly List<MarkLine> _lines = new();
    private bool _marking;
    // Строка, на которую придётся следующая отметка; равна числу строк, когда отмечать больше нечего.
    private int _cursor;
    private bool _syncingSelection;
    private readonly bool _editingExisting;

    public bool Saved { get; private set; }

    internal LyricsSyncEditorWindow(INowPlayingHost host, string trackPath, string initialText, IReadOnlyList<LyricLine>? synced = null)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        AccessibilityPreferences.ApplyToWindow(this, host.Settings);

        _host = host;
        _trackPath = trackPath;
        TrackNameText.Text = Path.GetFileName(trackPath);
        LyricsInput.Text = initialText;

        if (synced is { Count: > 0 })
        {
            _editingExisting = true;
            foreach (var line in synced) _lines.Add(new MarkLine(line.Text, line.Time.TotalSeconds));
            ShowMarkStep();
        }
        else
        {
            ShowTextStep();
        }
    }

    private static string FormatStamp(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"[{(int)span.TotalMinutes:00}:{span.Seconds:00}.{span.Milliseconds / 10:00}]";
    }

    private void ShowTextStep()
    {
        _marking = false;
        LyricsInput.Visibility = Visibility.Visible;
        MarkList.Visibility = Visibility.Collapsed;
        MarkTools.Visibility = Visibility.Collapsed;
        BackToTextButton.Visibility = Visibility.Collapsed;
        PrimaryButton.Content = LocalizationService.Translate("Начать разметку");
        PrimaryButton.IsEnabled = true;
        ProgressText.Text = "";
        HintText.Text = LocalizationService.Translate("Вставьте или впишите текст песни: одна строка текста — одна строка в плеере.");
    }

    private void ShowMarkStep()
    {
        _marking = true;
        LyricsInput.Visibility = Visibility.Collapsed;
        MarkList.Visibility = Visibility.Visible;
        MarkTools.Visibility = Visibility.Visible;
        BackToTextButton.Visibility = Visibility.Visible;
        PrimaryButton.Content = LocalizationService.Translate("Сохранить .lrc");
        HintText.Text = LocalizationService.Translate("Запустите трек и нажимайте «Пробел» в момент, когда начинается очередная строка. Щёлкните строку, чтобы отметить её заново; двойной щелчок включает трек с этого места. Backspace убирает последнюю отметку.");
        MarkList.ItemsSource = null;
        MarkList.ItemsSource = _lines;
        int firstFree = _lines.FindIndex(line => line.Time is null);
        _cursor = firstFree >= 0 ? firstFree : 0;
        RefreshProgress();
        Focus();
    }

    private void RefreshProgress()
    {
        for (int i = 0; i < _lines.Count; i++) _lines[i].SetNext(i == _cursor);
        int marked = _lines.Count(line => line.Time is not null);
        ProgressText.Text = string.Format(LocalizationService.Translate("Отмечено строк: {0} из {1}"), marked, _lines.Count);
        PrimaryButton.IsEnabled = _lines.Count > 0 && marked == _lines.Count;
        _syncingSelection = true;
        MarkList.SelectedIndex = _cursor < _lines.Count ? _cursor : -1;
        _syncingSelection = false;
        if (_cursor < _lines.Count) MarkList.ScrollIntoView(_lines[_cursor]);
    }

    private void MarkList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingSelection || MarkList.SelectedIndex < 0) return;

        _cursor = MarkList.SelectedIndex;
        for (int i = 0; i < _lines.Count; i++) _lines[i].SetNext(i == _cursor);
    }

    private void MarkList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MarkList.SelectedItem is not MarkLine { Time: { } time }) return;

        double duration = _host.CurrentTrackDurationSeconds;
        if (duration <= 0) return;

        _host.ExternalSeekRatio(Math.Clamp((time - 1.5) / duration, 0, 1));
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_marking)
        {
            var previous = _lines.ToList();
            _lines.Clear();
            var used = new HashSet<MarkLine>();
            foreach (string raw in LyricsInput.Text.Split('\n'))
            {
                string text = raw.Trim();
                if (text.Length > 0) _lines.Add(new MarkLine(text, FindPreviousTime(previous, used, _lines.Count, text)));
            }

            if (_lines.Count == 0)
            {
                LocalizedMessageBox.Show(this, "Сначала впишите текст песни.", "Разметка текста",
                    System.Windows.MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ShowMarkStep();
            return;
        }

        Save();
    }

    // Уже поставленные метки переживают правку текста: берутся с той же позиции, а если строк стало иначе, с такой же строки.
    private double? FindPreviousTime(List<MarkLine> previous, HashSet<MarkLine> used, int index, string text)
    {
        if (index < previous.Count && string.Equals(previous[index].Text, text, StringComparison.Ordinal) && used.Add(previous[index]))
            return previous[index].Time;

        var sameText = previous.FirstOrDefault(line => !used.Contains(line) && string.Equals(line.Text, text, StringComparison.Ordinal));
        if (sameText is not null)
        {
            used.Add(sameText);
            return sameText.Time;
        }

        return null;
    }

    private void BackToTextButton_Click(object sender, RoutedEventArgs e)
    {
        LyricsInput.Text = string.Join(Environment.NewLine, _lines.Select(line => line.Text));
        ShowTextStep();
    }

    private void MarkButton_Click(object sender, RoutedEventArgs e) => MarkNext();

    private void MarkNext()
    {
        if (_cursor < 0 || _cursor >= _lines.Count) return;

        _lines[_cursor].SetTime(Math.Max(0, _host.CurrentPlaybackSeconds - ReactionSeconds));
        _cursor++;
        RefreshProgress();
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e) => UndoLast();

    private void UndoLast()
    {
        if (_cursor <= 0) return;

        _cursor--;
        _lines[_cursor].SetTime(null);
        RefreshProgress();
        // Позиция остаётся там, где была: после отмены обычно нужно послушать строку ещё раз и отметить заново.
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _host.ExternalPlayPause();

    private void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var line in _lines) line.SetTime(null);
        _cursor = 0;
        _host.ExternalSeekRatio(0);
        RefreshProgress();
    }

    private void NudgeEarlier_Click(object sender, RoutedEventArgs e) => Nudge(-NudgeSeconds);

    private void NudgeLater_Click(object sender, RoutedEventArgs e) => Nudge(NudgeSeconds);

    private void ShiftAllEarlier_Click(object sender, RoutedEventArgs e) => ShiftAll(-ShiftAllSeconds);

    private void ShiftAllLater_Click(object sender, RoutedEventArgs e) => ShiftAll(ShiftAllSeconds);

    private void ShiftAllEarlierSmall_Click(object sender, RoutedEventArgs e) => ShiftAll(-NudgeSeconds);

    private void ShiftAllLaterSmall_Click(object sender, RoutedEventArgs e) => ShiftAll(NudgeSeconds);

    private void ShiftAll(double delta)
    {
        foreach (var line in _lines)
            if (line.Time is { } time) line.SetTime(Math.Max(0, time + delta));
    }

    // Целится в строку под курсором, а если она ещё не отмечена, в только что отмеченную перед ней.
    private void Nudge(double delta)
    {
        int index = _cursor < _lines.Count && _lines[_cursor].Time is not null ? _cursor : _cursor - 1;
        if (index < 0 || index >= _lines.Count || _lines[index].Time is not { } time) return;

        _lines[index].SetTime(Math.Max(0, time + delta));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_marking) return;

        if (e.Key == Key.Space)
        {
            MarkNext();
            e.Handled = true;
        }
        else if (e.Key == Key.Back)
        {
            UndoLast();
            e.Handled = true;
        }
    }

    private void Save()
    {
        try
        {
            string destination = Path.ChangeExtension(_trackPath, ".lrc");
            if (!_editingExisting && File.Exists(destination))
            {
                string existingName = Path.GetFileName(destination);
                var replace = LocalizedMessageBox.Show(this,
                    $"Рядом с треком уже есть файл «{existingName}». Заменить его новой разметкой?",
                    "Разметка текста", System.Windows.MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (replace != System.Windows.MessageBoxResult.Yes) return;
            }

            string content = string.Join(Environment.NewLine, _lines.Select(line => FormatStamp(line.Time ?? 0) + line.Text));
            if (System.Text.Encoding.UTF8.GetByteCount(content) > MaxLyricsBytes)
            {
                LocalizedMessageBox.Show(this, "Текст больше 2 МБ и не был сохранён.", "Разметка текста",
                    System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            File.WriteAllText(destination, content + Environment.NewLine, new System.Text.UTF8Encoding(false));
            // Синхронный текст из папки приложения (найденный онлайн) читается раньше .lrc рядом с треком и перекрыл бы правку.
            string managedLrc = LyricsService.GetManagedLrcPath(_trackPath);
            if (File.Exists(managedLrc)) File.Delete(managedLrc);
            Saved = true;
            Close();
        }
        catch (Exception ex)
        {
            LocalizedMessageBox.Show(this, $"Не удалось сохранить текст песни.\n\n{ex.Message}", "Разметка текста",
                System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
