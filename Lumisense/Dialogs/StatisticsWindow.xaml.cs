using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Wpf.Ui.Controls;
using ColumnDefinition = System.Windows.Controls.ColumnDefinition;
using Grid = System.Windows.Controls.Grid;
using RowDefinition = System.Windows.Controls.RowDefinition;

namespace Lumisense;

// Окно "Статистика" — сводка по PlayCountManager и AppSettings.TotalListenSeconds. Названия
// и исполнители читаются из тегов асинхронно (LoadAsync), с индикатором загрузки.
public partial class StatisticsWindow : FluentWindow
{
    private readonly AppSettings _settings;

    public StatisticsWindow(AppSettings settings)
    {
        InitializeComponent();
        WindowSizing.FitToWorkArea(this);
        ShowInTaskbar = true;
        TaskbarWindowIdentity.AssignWhenSourceReady(this, TaskbarWindowIdentity.Statistics);
        _settings = settings;
        AccessibilityPreferences.ApplyToWindow(this, _settings);

        ApplyWindowBackdrop();

        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) => LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        _ = LoadAsync();
    }

    // То же самое, что и MainWindow.ApplyWindowBackdrop/SettingsWindow.ApplyWindowBackdrop —
    // своя копия, потому что применяется к собственному HWND этого окна.
    private void ApplyWindowBackdrop()
    {
        bool blur = WindowBackdropOptions.IsBlur(_settings.WindowBackdropType);
        if (!blur && DwmBlurBackdrop.IsApplied(this))
        {
            DwmBlurBackdrop.Clear(this);
            WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.None;
        }

        WindowBackdropType = WindowBackdropOptions.ToWpfUi(_settings.WindowBackdropType);
        DwmBlurBackdrop.Sync(this, blur);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowBackdrop();
    }

    private async Task LoadAsync()
    {
        // При повторном вызове (ResetStatsButton_Click) возвращаем единый стартовый вид, как при первом открытии окна.
        SkeletonBlock.SetIsAnimationEnabled(LoadingState, !AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Loading));
        SkeletonArtistRows.ItemsSource ??= new int[5];
        SkeletonTrackRows.ItemsSource ??= new int[5];
        LoadingState.Visibility = Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        StatsSinceText.Visibility = Visibility.Collapsed;
        WeekChartPanel.Visibility = Visibility.Collapsed;
        HeroSubText.Visibility = Visibility.Collapsed;

        var played = PlayCountManager.GetAll().Where(kv => kv.Value > 0).ToList();

        if (played.Count == 0)
        {
            LoadingState.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            return;
        }

        int totalPlays = played.Sum(kv => kv.Value);
        int distinctTracks = played.Count;

        // Чтение тегов сотен файлов — заметный ввод-вывод, поэтому в фоновом потоке, а не на UI-потоке (та же проблема,
        // что с зажатой клавишей "следующий трек": MainWindow.HandleHotkeyTrackStep лечит её дебаунсом).
        var trackInfos = await Task.Run(() => played.Select(kv =>
        {
            string unknownArtist = LocalizationService.Translate("Неизвестный исполнитель");

            // Теги из кэша; удалённый или повреждённый файл даёт null, и остаются запасные значения, чтобы он не ронял окно.
            // Исполнитель определяется как при воспроизведении: тег, исполнитель альбома, затем «Исполнитель - Название» в имени файла.
            var metadata = TrackMetadataCache.GetOrRead(kv.Key);
            var resolved = FileNameNormalizer.ResolveArtistAndTitle(kv.Key, metadata?.DisplayArtist, metadata?.Title, unknownArtist);
            string title = resolved.Title;
            string artist = resolved.Artist;

            return (Path: kv.Key, Count: kv.Value, Title: title, Artist: artist, LiteralCommas: metadata?.LiteralCommas == true);
        }).ToList());

        int maxTrackCount = trackInfos.Max(t => t.Count);
        var topTracks = trackInfos
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(5)
            .Select((t, i) => new TopTrackRow
            {
                Rank = i + 1,
                Path = t.Path,
                Title = t.Title,
                Artist = t.Artist,
                CountText = PluralizeListens(t.Count),
                Share = (double)t.Count / maxTrackCount
            })
            .ToList();

        // Обложки только для пяти строк и в маленьком размере: не через TrackTagCache (его 8 записей нужны воспроизведению).
        var covers = await Task.Run(() => topTracks.Select(t => ReadCover(t.Path)).ToList());
        for (int i = 0; i < topTracks.Count; i++) topTracks[i].Cover = covers[i];

        var artistTotals = ArtistTotals(trackInfos.Select(track => (track.Artist, track.Count, track.LiteralCommas)));
        int maxArtistCount = artistTotals[0].Count;
        var topArtists = artistTotals
            .Take(5)
            .Select((a, i) => new TopArtistRow
            {
                Rank = i + 1,
                Name = a.Name,
                CountText = PluralizeListens(a.Count),
                Share = (double)a.Count / maxArtistCount
            })
            .ToList();

        TotalPlaysValue.Text = totalPlays.ToString();
        DistinctTracksValue.Text = distinctTracks.ToString();
        HoursValue.Text = FormatListenDuration(_settings.TotalListenSeconds);
        ArtistsCountValue.Text = artistTotals.Count.ToString();
        TopArtistShareValue.Text = Math.Round(100.0 * artistTotals[0].Count / totalPlays).ToString("0", CultureInfo.CurrentCulture) + "%";

        TopArtistsList.ItemsSource = topArtists;
        TopTracksList.ItemsSource = topTracks;

        if (DateTime.TryParse(_settings.StatsStartedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var since))
        {
            StatsSinceText.Text = LocalizationService.Format("Статистика собирается с {0}",
                since.ToString("d MMMM yyyy", CultureInfo.CurrentCulture));
            StatsSinceText.Visibility = Visibility.Visible;

            // Среднее считается от дня начала отсчёта; меньше суток считаем за сутки, чтобы в первый день не завышать значение.
            double days = Math.Max(1.0, (DateTime.Now - since.ToLocalTime()).TotalDays);
            HeroSubText.Text = LocalizationService.Format("в среднем {0} в день",
                FormatListenDuration(_settings.TotalListenSeconds / days));
            HeroSubText.Visibility = Visibility.Visible;
        }

        BuildWeekChart();

        LoadingState.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;
    }

    // Столбики за последние 7 дней (сегодня справа). Высота — доля от самого длинного дня, у пустого дня тонкая полоска.
    private void BuildWeekChart()
    {
        var history = _settings.ListenSecondsByDay;
        WeekChartPanel.Visibility = Visibility.Visible;
        WeekStreakText.Text = "";
        WeekChartGrid.Children.Clear();

        // История по дням пишется только с этой версии, поэтому сразу после обновления её нет: объясняем, а не прячем блок.
        if (history is null || history.Count == 0)
        {
            ShowWeekEmpty(true);
            return;
        }

        var culture = LocalizationService.IsEnglish ? new CultureInfo("en-US") : new CultureInfo("ru-RU");
        var today = DateTime.Today;
        var values = new int[7];
        for (int i = 0; i < 7; i++)
            values[i] = history.TryGetValue(DayKey(today.AddDays(i - 6)), out int v) ? v : 0;
        int max = values.Max();
        if (max <= 0)
        {
            ShowWeekEmpty(true);
            return;
        }

        ShowWeekEmpty(false);
        WeekChartGrid.ColumnDefinitions.Clear();
        WeekChartGrid.RowDefinitions.Clear();
        WeekChartGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        WeekChartGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < 7; i++)
        {
            WeekChartGrid.ColumnDefinitions.Add(new ColumnDefinition());
            var day = today.AddDays(i - 6);
            double barHeight = values[i] > 0 ? Math.Max(6, 64.0 * values[i] / max) : 3;

            string dayText = day.ToString("dddd, d MMMM", culture);
            string tip = values[i] > 0
                ? $"{dayText}: {FormatListenDuration(values[i])}"
                : $"{dayText}: {LocalizationService.Translate("не слушали")}";

            var bar = new System.Windows.Controls.Border
            {
                Height = barHeight,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(5, 0, 5, 4),
                Background = (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush"),
                Opacity = values[i] == 0 ? 0.2 : (i == 6 ? 1.0 : 0.55),
                IsHitTestVisible = false
            };

            // Подсказка и подсветка на всю колонку, а не на сам столбик: пустой день рисуется полоской в 3 px, в неё не попасть.
            double restingOpacity = bar.Opacity;
            var hit = new System.Windows.Controls.Border { Background = System.Windows.Media.Brushes.Transparent, ToolTip = tip };
            System.Windows.Controls.ToolTipService.SetInitialShowDelay(hit, 150);
            hit.MouseEnter += (_, _) => bar.Opacity = 1.0;
            hit.MouseLeave += (_, _) => bar.Opacity = restingOpacity;
            Grid.SetColumn(hit, i);
            WeekChartGrid.Children.Add(hit);
            Grid.SetColumn(bar, i);
            WeekChartGrid.Children.Add(bar);

            var label = new System.Windows.Controls.TextBlock
            {
                Text = culture.DateTimeFormat.GetAbbreviatedDayName(day.DayOfWeek),
                FontSize = 11,
                Opacity = i == 6 ? 0.85 : 0.5,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(label, i);
            Grid.SetRow(label, 1);
            WeekChartGrid.Children.Add(label);
        }

        // Серия считается назад от сегодня; если сегодня ещё не слушали, день не обрывает её — считаем от вчера.
        int streak = 0;
        var cursor = history.ContainsKey(DayKey(today)) ? today : today.AddDays(-1);
        while (history.TryGetValue(DayKey(cursor), out int secs) && secs > 0)
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        WeekStreakText.Text = streak >= 2 ? LocalizationService.Format("серия дней подряд: {0}", streak) : "";
    }

    private void ShowWeekEmpty(bool empty)
    {
        WeekEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        WeekChartGrid.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string DayKey(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static System.Windows.Media.ImageSource? ReadCover(string path)
    {
        try
        {
            var track = AtlTrackAccess.Open(path, readPictures: true);
            if (track.EmbeddedPictures.Count == 0) return null;

            using var stream = new MemoryStream(track.EmbeddedPictures[0].PictureData);
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 72;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось прочитать обложку для статистики {path}: {ex.Message}");
            return null;
        }
    }

    // Секунды видны на всех масштабах (вплоть до "0 сек"): сумма копится на каждом тике таймера прогресса (250 мс)
    // в MainWindow.ProgressTimer_Tick и отражает реально игравшее время, а не порог в полтрека, как PlayCountManager.
    private static string FormatListenDuration(double totalSeconds)
    {
        var span = TimeSpan.FromSeconds(totalSeconds);

        if (span.TotalDays >= 1)
            return LocalizationService.IsEnglish
                ? $"{(int)span.TotalDays} d {span.Hours} h"
                : $"{(int)span.TotalDays} дн {span.Hours} ч";
        if (span.TotalHours >= 1)
            return LocalizationService.IsEnglish
                ? $"{(int)span.TotalHours} h {span.Minutes} min"
                : $"{(int)span.TotalHours} ч {span.Minutes} мин";
        if (span.TotalMinutes >= 1)
            return LocalizationService.IsEnglish
                ? $"{(int)span.TotalMinutes} min {span.Seconds} sec"
                : $"{(int)span.TotalMinutes} мин {span.Seconds} сек";
        return LocalizationService.IsEnglish
            ? $"{(int)span.TotalSeconds} sec"
            : $"{(int)span.TotalSeconds} сек";
    }

    // Формы прослушиваний определяются в LocalizationService (ru: one/few/many, en: one/other) — окно
    // статистики своей лингвистической логики не хранит.
    private static string PluralizeListens(int count) =>
        LocalizationService.FormatPlural(LocalizationKey.StatisticsListens, count);

    // Сброс необратим: MessageBox YesNo с предупреждающей иконкой и результатом по умолчанию No (как в
    // MainWindow.ClearPlaylistButton_Click); в отличие от ResetStatsButton_Click трогает только счётчики прослушиваний.
    private void ResetPlayCountsButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = LocalizedMessageBox.Show(
            this,
            "Сбросить счётчики прослушиваний по всем трекам?\n\nЭто обнулит \"Прослушано треков\", " +
            "\"Разных треков\" и оба топ-списка. Суммарное время прослушивания не изменится. " +
            "Отменить это действие нельзя.",
            "Сброс прослушиваний",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);

        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        PlayCountManager.Reset();
        _settings.PlayCounts = PlayCountManager.GetAll();
        BackgroundTask.FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");

        _ = LoadAsync();
    }

    // Сброс необратим: MessageBox YesNo с предупреждающей иконкой и результатом по умолчанию No, чтобы
    // случайный Enter не сработал как согласие (тот же паттерн, что у MainWindow.ClearPlaylistButton_Click).
    private void ResetStatsButton_Click(object sender, RoutedEventArgs e)
    {
        var confirm = LocalizedMessageBox.Show(
            this,
            "Сбросить всю статистику прослушивания?\n\nСчётчики прослушиваний по всем трекам и суммарное " +
            "время обнулятся. Сами файлы и плейлист не затрагиваются. Отменить это действие нельзя.",
            "Сброс статистики",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);

        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        PlayCountManager.Reset();
        _settings.TotalListenSeconds = 0;
        _settings.StatsStartedAt = null;
        _settings.ListenSecondsByDay = new Dictionary<string, int>();
        _settings.PlayCounts = PlayCountManager.GetAll();
        BackgroundTask.FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");

        _ = LoadAsync();
    }

    internal static List<(string Name, int Count)> ArtistTotals(IEnumerable<(string Artist, int Count, bool LiteralCommas)> tracks) =>
        tracks.SelectMany(track => ArtistCredits.Split(track.Artist, track.LiteralCommas), (track, name) => (Name: name, track.Count))
            .GroupBy(credit => credit.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Name: group.Key, Count: group.Sum(credit => credit.Count)))
            .OrderByDescending(artist => artist.Count)
            .ThenBy(artist => artist.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private sealed class TopArtistRow
    {
        public int Rank { get; init; }
        public string Name { get; init; } = "";
        public string CountText { get; init; } = "";
        public double Share { get; init; }
    }

    private sealed class TopTrackRow
    {
        public int Rank { get; init; }
        public string Path { get; init; } = "";
        public System.Windows.Media.ImageSource? Cover { get; set; }
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string CountText { get; init; } = "";
        public double Share { get; init; }
    }
}
