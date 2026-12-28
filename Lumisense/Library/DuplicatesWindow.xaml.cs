using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace Lumisense;

// Поиск дубликатов по всему плейлисту: теги читаются в фоне, затем показываются группы с галочками «удалить».
public partial class DuplicatesWindow : FluentWindow
{
    private sealed class Row
    {
        public required DuplicateCandidate Item { get; init; }
        public required System.Windows.Controls.CheckBox Box { get; init; }
        public required FrameworkElement Container { get; init; }
    }

    private sealed class Group
    {
        public required List<Row> Rows { get; init; }
        public required FrameworkElement Container { get; init; }
    }

    private readonly MainWindow _owner;
    private readonly List<string> _paths;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Group> _groups = new();

    internal DuplicatesWindow(MainWindow owner, List<string> paths)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        _owner = owner;
        _paths = paths;
        Owner = owner;
        // См. AutoMetadataFolderWindow: принадлежащее окно нельзя опустить под плеер.
        Loaded += (_, _) => Owner = null;
        Closed += (_, _) => _cts.Cancel();
        Loaded += (_, _) => BackgroundTask.FireAndForget(ScanAsync(), nameof(ScanAsync));
    }

    private async Task ScanAsync()
    {
        int total = _paths.Count;
        int done = 0;
        var found = new ConcurrentBag<DuplicateCandidate>();
        string progressTemplate = LocalizationService.Translate("Прочитано треков: {0} из {1}");
        StatusText.Text = string.Format(progressTemplate, 0, total);

        try
        {
            await Task.Run(() => Parallel.ForEach(
                _paths,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _cts.Token },
                path =>
                {
                    TryRead(path, found);
                    int current = Interlocked.Increment(ref done);
                    if (current % 25 == 0 || current == total)
                        Dispatcher.BeginInvoke(new Action(() => StatusText.Text = string.Format(progressTemplate, current, total)));
                }));
        }
        catch (OperationCanceledException)
        {
            return;
        }

        LoadingIndicator.Visibility = Visibility.Collapsed;
        var groups = DuplicateFinder.Find(found);
        foreach (var group in groups) AddGroup(group);

        StatusText.Text = groups.Count == 0
            ? LocalizationService.Translate("Дубликатов не найдено.")
            : string.Format(LocalizationService.Translate("Найдено групп дубликатов: {0}"), groups.Count);
        UpdateSelection();
    }

    private static void TryRead(string path, ConcurrentBag<DuplicateCandidate> found)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;

            var tags = AtlTrackAccess.Open(path);
            var metadata = FileNameNormalizer.ResolveArtistAndTitle(path, tags.Artist, tags.Title, "—");
            found.Add(new DuplicateCandidate(path, metadata.Artist, metadata.Title, tags.Duration, info.Length, tags.Bitrate));
        }
        catch
        {
            // Файл не читается или формат не распознан: такой трек просто не участвует в поиске.
        }
    }

    private void AddGroup(IReadOnlyList<DuplicateCandidate> items)
    {
        string? current = _owner.CurrentTrackPathForDialogs;
        var panel = new StackPanel();
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Background = (System.Windows.Media.Brush)FindResource("ControlFillColorDefaultBrush"),
            Child = panel
        };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"{items[0].Artist} — {items[0].Title}",
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var rows = new List<Row>();
        var group = new Group { Rows = rows, Container = card };
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            bool isPlaying = current != null && string.Equals(current, item.Path, StringComparison.OrdinalIgnoreCase);
            var box = new System.Windows.Controls.CheckBox
            {
                IsChecked = i > 0 && !isPlaying,
                IsEnabled = !isPlaying,
                Margin = new Thickness(0, 4, 0, 4),
                Content = BuildRowContent(item, i == 0, isPlaying)
            };
            box.Checked += (_, _) => OnBoxChanged(group, box);
            box.Unchecked += (_, _) => UpdateSelection();
            rows.Add(new Row { Item = item, Box = box, Container = box });
            panel.Children.Add(box);
        }

        // Все копии нельзя отметить к удалению: хотя бы одна остаётся.
        if (rows.All(r => r.Box.IsChecked == true)) rows[0].Box.IsChecked = false;

        _groups.Add(group);
        GroupsPanel.Children.Add(card);
    }

    private static FrameworkElement BuildRowContent(DuplicateCandidate item, bool best, bool playing)
    {
        string format = Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant();
        var duration = TimeSpan.FromSeconds(item.DurationSeconds);
        string details = string.Join(" · ", new[]
        {
            format,
            item.BitrateKbps > 0 ? $"{item.BitrateKbps} {LocalizationService.Translate("кбит/с")}" : "",
            FormatSize(item.SizeBytes),
            duration.ToString(@"m\:ss")
        }.Where(part => part.Length > 0));
        if (best) details += " · " + LocalizationService.Translate("лучшая копия");
        if (playing) details += " · " + LocalizationService.Translate("сейчас играет");

        var stack = new StackPanel();
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = item.Path,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.Path,
            FontSize = 13
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock { Text = details, FontSize = 12, Opacity = 0.6 });
        return stack;
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:0.0} {LocalizationService.Translate("МБ")}"
            : $"{bytes / 1024.0:0.0} {LocalizationService.Translate("КБ")}";

    private void OnBoxChanged(Group group, System.Windows.Controls.CheckBox changed)
    {
        // Если отмечены все копии, последнюю отметку возвращаем обратно.
        if (group.Rows.All(r => r.Box.IsChecked == true)) changed.IsChecked = false;
        else UpdateSelection();
    }

    private List<Row> SelectedRows() =>
        _groups.SelectMany(g => g.Rows).Where(r => r.Box.IsChecked == true).ToList();

    private void UpdateSelection()
    {
        int count = SelectedRows().Count;
        DeleteButton.IsEnabled = count > 0;
        SelectionText.Text = count == 0
            ? ""
            : string.Format(LocalizationService.Translate("Отмечено к удалению: {0}"), count);
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRows();
        if (selected.Count == 0) return;

        var confirm = LocalizedMessageBox.Show(
            this,
            string.Format(LocalizationService.Translate("Переместить в корзину файлов: {0}?\n\nТреки также будут убраны из всех плейлистов."), selected.Count),
            LocalizationService.Translate("Удаление дубликатов"),
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);
        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        var deleted = new List<string>();
        int failed = 0;
        foreach (var row in selected)
        {
            try
            {
                if (File.Exists(row.Item.Path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        row.Item.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }

                deleted.Add(row.Item.Path);
            }
            catch
            {
                failed++;
            }
        }

        if (deleted.Count > 0) _owner.RemoveDeletedTracks(deleted);

        // Убираем удалённые строки; группа, где осталась одна копия, больше не дубликат.
        foreach (var group in _groups.ToList())
        {
            group.Rows.RemoveAll(r => deleted.Contains(r.Item.Path, StringComparer.OrdinalIgnoreCase));
            if (group.Rows.Count < 2)
            {
                GroupsPanel.Children.Remove(group.Container);
                _groups.Remove(group);
            }
            else if (group.Container is Border { Child: StackPanel panel })
            {
                panel.Children.Clear();
                panel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = $"{group.Rows[0].Item.Artist} — {group.Rows[0].Item.Title}",
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 6)
                });
                foreach (var row in group.Rows) panel.Children.Add(row.Container);
            }
        }

        StatusText.Text = failed > 0
            ? string.Format(LocalizationService.Translate("Удалено: {0}, не удалось: {1}"), deleted.Count, failed)
            : string.Format(LocalizationService.Translate("Удалено: {0}"), deleted.Count);
        UpdateSelection();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
