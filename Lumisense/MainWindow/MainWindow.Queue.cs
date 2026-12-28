using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Lumisense;

// Popup очереди воспроизведения и меню «Ещё»: вынесено из MainWindow.xaml.cs
// только ради навигации, логика не менялась.
public partial class MainWindow
{
    private void MoreActionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!MoreActionsPopup.IsOpen) PrepareMoreMenu();
        MoreActionsPopup.IsOpen = !MoreActionsPopup.IsOpen;
        e.Handled = true;
    }

    // Очередь читаема в обычном и расширенном виде: при ширине владельца 524–664 DIP Popup растёт с окном, вне диапазона —
    // минимум/максимум; внешняя рамка шире на 28 DIP из-за Padding.
    private void UpdateQueuePopupWidth()
    {
        QueuePopupContent.Width = Math.Clamp(ActualWidth - 52, 472, 612);
    }

    private void QueueButton_Click(object sender, RoutedEventArgs e)
    {
        // Popup с StaysOpen=False закрывается в том же input-цикле, что и Click: открываем вторую панель в следующем проходе
        // Dispatcher, иначе WPF закрыл бы её вместе с меню «Ещё» или показал бы пустую кнопку.
        MoreActionsPopup.IsOpen = false;
        QueuePopup.IsOpen = false;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isExiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            // Если «Очередь» вынесена в ряд управления, панель открывается у неё; иначе — у кнопки «Ещё», как из меню.
            QueuePopup.PlacementTarget = QueueButton.Parent is System.Windows.Controls.Panel { } parent && ReferenceEquals(parent, ControlsPanel)
                ? QueueButton
                : MoreActionsButton;
            UpdateQueuePopupWidth();
            RefreshQueueUi();
            QueuePopup.IsOpen = true;
        }), DispatcherPriority.Input);
        e.Handled = true;
    }

    private CancellationTokenSource? _queueDurationCts;

    private Dictionary<string, double> _queueDurations = new(PlaylistPaths.Comparer);

    private void QueuePopup_Closed(object sender, EventArgs e)
    {
        _queueDurationCts?.Cancel();
    }

    private static double ReadQueueDuration(string path)
    {
        try
        {
            return (TrackTagCache.TryGetCachedTrack(path) ?? AtlTrackAccess.Open(path)).Duration;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            // Отсутствующий или повреждённый трек остаётся в очереди без длительности.
            return 0;
        }
    }

    private async Task RefreshQueueDurationAsync(string count)
    {
        _queueDurationCts?.Cancel();
        QueueCountText.Text = count;
        if (_playbackQueue.Count == 0)
        {
            _queueDurations = new(PlaylistPaths.Comparer);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _queueDurationCts = cts;
        try
        {
            await Task.Delay(150, cts.Token);
            var paths = _playbackQueue.Items.ToArray();
            var previous = _queueDurations;
            var current = new Dictionary<string, double>(PlaylistPaths.Comparer);
            var (duration, unknown) = await Task.Run(() => PlaybackTimeFormat.QueueDuration(paths,
                path => PlaybackTimeFormat.CachedDuration(path, previous, current, ReadQueueDuration),
                cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !QueuePopup.IsOpen) return;

            _queueDurations = current;
            string template = unknown == 0 ? "Длительность: {0}" : "Длительность: {0} · неизвестно: {1}";
            string time = unknown == paths.Length ? "—" : PlaybackTimeFormat.Format(duration);
            QueueCountText.Text = count + "   ·   " + string.Format(LocalizationService.Translate(template), time, unknown);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Панель закрыта или очередь изменилась во время чтения тегов.
        }
        finally
        {
            if (ReferenceEquals(_queueDurationCts, cts)) _queueDurationCts = null;
        }
    }

    private void QueueSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (IsLoaded && QueuePopup.IsOpen) RefreshQueueUi(searchOnly: true);
    }

    private void QueueSortCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;

        switch (QueueSortCombo.SelectedIndex)
        {
            case 0:
                _playbackQueue.RestoreInsertionOrder();
                break;
            case 1:
                _playbackQueue.SortByDisplayName(descending: false);
                break;
            case 2:
                _playbackQueue.SortByDisplayName(descending: true);
                break;
        }
    }

    private void ClearQueueButton_Click(object sender, RoutedEventArgs e) => _playbackQueue.Clear();

    private void RemoveFromQueueButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: QueueDisplayItem item }) return;
        _playbackQueue.RemoveAt(item.Position - 1, item.FilePath);
    }

    internal static IEnumerable<QueueDisplayItem> GetQueueRows(IReadOnlyList<string> paths, string query)
    {
        for (int i = 0; i < paths.Count; i++)
        {
            string name = Path.GetFileNameWithoutExtension(paths[i]);
            // После поиска удаление всё равно идёт по позиции в полной очереди.
            if (query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase))
                yield return new QueueDisplayItem(paths[i], name, i + 1);
        }
    }

    private void RefreshQueueUi(bool searchOnly = false)
    {
        _queueDisplayItems.Clear();
        string query = QueueSearchBox.Text.Trim();
        foreach (var row in GetQueueRows(_playbackQueue.Items, query))
            _queueDisplayItems.Add(row);

        bool hasQueueItems = _playbackQueue.Count > 0;
        bool hasVisibleItems = _queueDisplayItems.Count > 0;
        QueueItemsList.Visibility = hasVisibleItems ? Visibility.Visible : Visibility.Collapsed;
        QueueToolsPanel.Visibility = hasQueueItems ? Visibility.Visible : Visibility.Collapsed;
        if (!searchOnly)
        {
            string count = string.Format(LocalizationService.Translate("В очереди: {0}"), _playbackQueue.Count);
            BackgroundTask.FireAndForget(RefreshQueueDurationAsync(count), nameof(RefreshQueueDurationAsync));
        }
        QueueEmptyText.Visibility = hasVisibleItems ? Visibility.Collapsed : Visibility.Visible;
        QueueEmptyText.Text = hasQueueItems
            ? LocalizationService.Translate("В очереди нет совпадений.")
            : LocalizationService.Translate("Пусто. Правый клик по треку → «Играть следующим» или «Добавить в очередь».");
        ClearQueueButton.Visibility = hasQueueItems ? Visibility.Visible : Visibility.Collapsed;
    }
}
