using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace Lumisense;

// Библиотека (вид плеера в главном окне): слева разделы, справа сетка альбомов или три колонки «исполнитель → альбомы → треки».
// Теги читаются в фоне и запоминаются на время работы приложения, обложки берутся из дискового кэша миниатюр.
public partial class LibraryView : UserControl
{
    private const double TileSlot = 192; // плитка 184 + отступ 8

    internal enum LibraryMode { Albums, Artists, ArtistGrid, Favorites, Frequent }

    internal sealed record NavItem(string Icon, string Label, LibraryMode Mode);

    internal sealed record LayoutOption(string Label, bool Columns);

    internal sealed record SortOption(string Label, LibrarySort Sort);

    internal sealed record ArtistItem(string Name, int Count, string? Key);

    internal sealed class AlbumRow
    {
        public required IReadOnlyList<AlbumTile> Tiles { get; init; }
    }

    internal sealed class AlbumTile : INotifyPropertyChanged
    {
        private readonly List<string> _paths;
        private bool _coverRequested;
        private Brush? _coverBrush;

        public AlbumTile(LibraryArtist artist, LibraryAlbum album, bool isArtistTile = false)
        {
            Artist = artist;
            Album = album;
            IsArtistTile = isArtistTile;
            _paths = album.Tracks.Select(track => track.Path).ToList();
            string artistName = artist.Name.Length == 0 ? LocalizationService.Translate("Неизвестный исполнитель") : artist.Name;
            string tracks = string.Format(LocalizationService.Translate("треков: {0}"), album.Tracks.Count);
            ArtistName = artistName;
            if (isArtistTile)
            {
                // Плитка исполнителя: в «альбом» собраны все его треки, поэтому обложка, запуск и очередь работают как у альбома.
                Title = artistName;
                Subtitle = string.Format(LocalizationService.Translate("альбомов: {0}"), artist.Albums.Count) + " · " + tracks;
                YearText = Subtitle;
                return;
            }

            Title = album.Name.Length == 0 ? LocalizationService.Translate("Без альбома") : album.Name;
            Subtitle = album.Year > 0 ? $"{artistName} · {album.Year}" : artistName;
            YearText = album.Year > 0 ? $"{album.Year} · {tracks}" : tracks;
        }

        public static AlbumTile ForArtist(LibraryArtist artist) => new(
            artist,
            new LibraryAlbum(artist.Name, 0, artist.Albums.SelectMany(album => album.Tracks).ToList()),
            isArtistTile: true);

        public event PropertyChangedEventHandler? PropertyChanged;

        public LibraryArtist Artist { get; }
        public LibraryAlbum Album { get; }
        public bool IsArtistTile { get; }
        public string Title { get; }
        public string ArtistName { get; }
        public string Subtitle { get; }
        public int Year => Album.Year;
        public string YearText { get; }
        public int Plays { get; private set; }

        public Brush? CoverBrush
        {
            get => _coverBrush;
            private set
            {
                _coverBrush = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverBrush)));
            }
        }

        public void RefreshPlays() => Plays = _paths.Sum(PlayCountManager.GetCount);

        public void RequestCover(CancellationToken token)
        {
            if (_coverRequested) return;

            _coverRequested = true;
            BackgroundTask.FireAndForget(LoadCoverAsync(token), nameof(LoadCoverAsync));
        }

        // Плитка вышла из видимой области: миниатюру освобождаем, при возврате она быстро прочитается из кэша на диске.
        public void ReleaseCover()
        {
            _coverRequested = false;
            if (_coverBrush is not null) CoverBrush = null;
        }

        private async Task LoadCoverAsync(CancellationToken token)
        {
            try
            {
                var source = await LibraryCoverCache.GetAsync(_paths, token);
                if (!_coverRequested || source is null) return;

                var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                CoverBrush = brush;
            }
            catch (OperationCanceledException)
            {
                // Окно закрыто: обложка больше не нужна.
            }
        }
    }

    internal sealed class TrackItem : INotifyPropertyChanged
    {
        public TrackItem(LibraryEntry entry, int index)
        {
            Entry = entry;
            Number = entry.TrackNumber > 0 ? entry.TrackNumber.ToString() : (index + 1).ToString();
            Refresh();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public LibraryEntry Entry { get; }
        public string Number { get; }
        public string Title => Entry.Title;
        public string PlaysText { get; private set; } = "";
        public string Heart { get; private set; } = "";
        public bool IsFavorite { get; private set; }

        public void Refresh()
        {
            int plays = PlayCountManager.GetCount(Entry.Path);
            PlaysText = plays > 0 ? string.Format(LocalizationService.Translate("прослушиваний: {0}"), plays) : "";
            IsFavorite = FavoritesManager.IsFavorite(Entry.Path);
            Heart = IsFavorite ? "♥" : "♡";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    // Теги не меняются между открытиями окна: запись действует, пока совпадают размер и время изменения файла.
    private static readonly ConcurrentDictionary<string, (long Ticks, long Length, LibraryEntry Entry)> EntryCache =
        new(StringComparer.OrdinalIgnoreCase);

    // Выбранный вид помнится до закрытия приложения: повторное открытие библиотеки не сбрасывает его.
    private static bool _rememberedColumns;

    private readonly MainWindow _owner;
    private readonly List<string> _paths;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _detailCoverCts;
    private List<LibraryArtist> _artists = new();
    private List<AlbumTile> _tiles = new();
    private List<AlbumTile> _visible = new();
    private AlbumTile? _openTile;
    private List<AlbumTile> _artistTiles = new();
    private LibraryArtist? _openArtist;
    private LibraryMode _mode = LibraryMode.Albums;
    private int _columns;
    private bool _loaded;
    private int? _playsEpoch;
    private readonly SearchDelay _search;

    internal sealed class SearchDelay
    {
        private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
        private readonly Action _apply;

        internal SearchDelay(Action apply)
        {
            _apply = apply;
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                _apply();
            };
        }

        internal void Schedule(string query)
        {
            _timer.Stop();
            if (string.IsNullOrWhiteSpace(query)) _apply();
            else _timer.Start();
        }

        internal void Cancel() => _timer.Stop();
    }

    internal event EventHandler? CloseRequested;

    internal LibraryView(MainWindow owner, List<string> paths)
    {
        _search = new SearchDelay(ApplyFilter);
        InitializeComponent();
        // Библиотека создаётся после Loaded главного окна и не попадает в его проход локализации.
        LocalizationService.Apply(this);
        _owner = owner;
        _paths = paths;

        NavList.ItemsSource = new List<NavItem>
        {
            new("IconLibrary", LocalizationService.Translate("Альбомы"), LibraryMode.Albums),
            new("IconProfile", LocalizationService.Translate("Исполнители"), LibraryMode.ArtistGrid),
            new("IconHeart", LocalizationService.Translate("Избранное"), LibraryMode.Favorites),
            new("IconPulse", LocalizationService.Translate("Часто слушаю"), LibraryMode.Frequent),
        };
        NavList.SelectedIndex = 0;

        SortBox.DisplayMemberPath = nameof(SortOption.Label);
        SortBox.Items.Add(new SortOption(LocalizationService.Translate("По исполнителю"), LibrarySort.Artist));
        SortBox.Items.Add(new SortOption(LocalizationService.Translate("По альбому"), LibrarySort.Album));
        SortBox.Items.Add(new SortOption(LocalizationService.Translate("Сначала новые"), LibrarySort.YearNewest));
        SortBox.Items.Add(new SortOption(LocalizationService.Translate("По прослушиваниям"), LibrarySort.Plays));
        SortBox.SelectedIndex = 0;

        LayoutBox.DisplayMemberPath = nameof(LayoutOption.Label);
        LayoutBox.Items.Add(new LayoutOption(LocalizationService.Translate("Витрина"), false));
        LayoutBox.Items.Add(new LayoutOption(LocalizationService.Translate("Три колонки"), true));
        LayoutBox.SelectedIndex = _rememberedColumns ? 1 : 0;

        Loaded += (_, _) => BackgroundTask.FireAndForget(ScanAsync(), nameof(ScanAsync));
    }

    // Вид убирают из окна, не закрывая его: чтение тегов и загрузку обложек надо остановить вручную.
    internal void Shutdown()
    {
        _search.Cancel();
        _cts.Cancel();
        _detailCoverCts?.Cancel();
    }

    private void CloseLibraryButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void ItemToolTip_Opening(object sender, ToolTipEventArgs e)
    {
        if (sender is FrameworkElement { ToolTip: string text } element)
            element.ToolTip = LocalizationService.Translate(text);
    }

    private async Task ScanAsync()
    {
        int total = _paths.Count;
        int done = 0;
        var found = new ConcurrentBag<LibraryEntry>();
        string progressTemplate = LocalizationService.Translate("Прочитано треков: {0} из {1}");
        StatusText.Text = string.Format(progressTemplate, 0, total);

        List<LibraryArtist> artists;
        try
        {
            artists = await Task.Run(() =>
            {
                Parallel.ForEach(
                    _paths,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _cts.Token },
                    path =>
                    {
                        TryRead(path, found);
                        int current = Interlocked.Increment(ref done);
                        if (current % 25 == 0 || current == total)
                            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = string.Format(progressTemplate, current, total)));
                    });

                _cts.Token.ThrowIfCancellationRequested();
                PruneEntryCache(EntryCache, found);
                return LibraryGrouping.Build(found);
            }, _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }

        if (_cts.IsCancellationRequested) return;
        _artists = artists;
        _tiles = artists.SelectMany(artist => artist.Albums.Select(album => new AlbumTile(artist, album))).ToList();
        _artistTiles = artists.Select(AlbumTile.ForArtist).ToList();

        SummaryText.Text = string.Format(LocalizationService.Translate("альбомов: {0}"), _tiles.Count)
            + " · " + string.Format(LocalizationService.Translate("треков: {0}"), found.Count);

        _loaded = true;
        LoadingPanel.Visibility = Visibility.Collapsed;
        ApplyFilter();
    }

    internal static void PruneEntryCache(
        ConcurrentDictionary<string, (long Ticks, long Length, LibraryEntry Entry)> cache, IEnumerable<LibraryEntry> found)
    {
        var scanned = PlaylistPaths.ToSet(found.Select(entry => entry.Path));
        foreach (string path in cache.Keys)
            if (!scanned.Contains(path)) cache.TryRemove(path, out _);
    }

    private static void TryRead(string path, ConcurrentBag<LibraryEntry> found)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;

            if (EntryCache.TryGetValue(path, out var cached) &&
                cached.Ticks == info.LastWriteTimeUtc.Ticks && cached.Length == info.Length)
            {
                found.Add(cached.Entry);
                return;
            }

            var tags = new ATL.Track(path);
            string artist = !string.IsNullOrWhiteSpace(tags.AlbumArtist) ? tags.AlbumArtist : tags.Artist ?? "";
            var metadata = FileNameNormalizer.ResolveArtistAndTitle(path, tags.Artist, tags.Title, "—");
            var entry = new LibraryEntry(
                path, artist, tags.Album ?? "", tags.Year ?? 0, tags.TrackNumber ?? 0, metadata.Title);
            EntryCache[path] = (info.LastWriteTimeUtc.Ticks, info.Length, entry);
            found.Add(entry);
        }
        catch
        {
            // Файл не читается: в библиотеке его просто нет.
        }
    }

    private static string ArtistDisplayName(LibraryArtist artist) =>
        artist.Name.Length == 0 ? LocalizationService.Translate("Неизвестный исполнитель") : artist.Name;

    // Единая точка обновления: пересобирает то, что показывает текущий раздел, и закрывает открытый альбом.
    private void ApplyFilter()
    {
        _search.Cancel();
        if (!_loaded || _cts.IsCancellationRequested) return;

        _detailCoverCts?.Cancel();
        _openTile = null;
        AlbumView.Visibility = Visibility.Collapsed;

        string search = SearchBox.Text.Trim();
        int epoch = PlayCountChangeNotifier.Instance.Epoch;
        if (_playsEpoch != epoch)
        {
            foreach (var tile in _tiles) tile.RefreshPlays();
            foreach (var tile in _artistTiles) tile.RefreshPlays();
            _playsEpoch = epoch;
        }

        if (_mode == LibraryMode.Artists)
        {
            ShowArtists(search);
            return;
        }

        ArtistsView.Visibility = Visibility.Collapsed;
        bool artistGrid = _mode == LibraryMode.ArtistGrid;
        if (!artistGrid) _openArtist = null;
        ArtistBackBar.Visibility = artistGrid && _openArtist is not null ? Visibility.Visible : Visibility.Collapsed;
        if (artistGrid && _openArtist is null)
        {
            SortBox.Visibility = Visibility.Collapsed;
            _visible = _artistTiles
                .Where(tile => search.Length == 0 || Contains(tile.ArtistName, search)
                               || tile.Artist.Albums.Any(album => Contains(album.Name, search)
                                                                  || album.Tracks.Any(track => Contains(track.Title, search))))
                .OrderBy(tile => tile.Artist.Name.Length == 0 ? 1 : 0)
                .ThenBy(tile => tile.Artist.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            RebuildGrid();
            return;
        }

        SortBox.Visibility = _mode == LibraryMode.Frequent ? Visibility.Collapsed : Visibility.Visible;
        LibrarySort sort = _mode == LibraryMode.Frequent
            ? LibrarySort.Plays
            : (SortBox.SelectedItem as SortOption)?.Sort ?? LibrarySort.Artist;

        IEnumerable<AlbumTile> query = _tiles;
        if (artistGrid && _openArtist is not null)
        {
            ArtistBackTitle.Text = ArtistDisplayName(_openArtist);
            query = query.Where(tile => ReferenceEquals(tile.Artist, _openArtist));
        }
        if (_mode == LibraryMode.Favorites)
            query = query.Where(tile => tile.Album.Tracks.Any(track => FavoritesManager.IsFavorite(track.Path)));
        else if (_mode == LibraryMode.Frequent)
            query = query.Where(tile => tile.Plays > 0);
        if (search.Length > 0)
            query = query.Where(tile => Contains(tile.ArtistName, search) || Contains(tile.Title, search)
                                        || tile.Album.Tracks.Any(track => Contains(track.Title, search)));

        _visible = LibrarySorter.Sort(query, sort, tile => tile.Artist.Name, tile => tile.Album.Name, tile => tile.Year, tile => tile.Plays);
        RebuildGrid();
    }

    private static bool Contains(string text, string search) =>
        text.Contains(search, StringComparison.CurrentCultureIgnoreCase);

    private int ColumnsFor(double width) => Math.Max(1, (int)((width - 20) / TileSlot));

    private void RebuildGrid()
    {
        _columns = ColumnsFor(AlbumList.ActualWidth > 0 ? AlbumList.ActualWidth : 900);
        var rows = new List<AlbumRow>();
        for (int start = 0; start < _visible.Count; start += _columns)
            rows.Add(new AlbumRow { Tiles = _visible.Skip(start).Take(_columns).ToList() });

        AlbumList.ItemsSource = rows;
        bool empty = _visible.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AlbumList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowArtists(string search)
    {
        AlbumList.Visibility = Visibility.Collapsed;
        SortBox.Visibility = Visibility.Collapsed;

        string? previous = (ArtistList.SelectedItem as ArtistItem)?.Key;
        var items = _artists
            .Where(artist => search.Length == 0 || Contains(ArtistDisplayName(artist), search)
                             || artist.Albums.Any(album => Contains(album.Name, search)
                                                           || album.Tracks.Any(track => Contains(track.Title, search))))
            .Select(artist => new ArtistItem(ArtistDisplayName(artist), artist.TrackCount, artist.Name))
            .ToList();

        bool empty = items.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ArtistsView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ArtistList.ItemsSource = items;
        ArtistList.SelectedItem = items.FirstOrDefault(item => item.Key == previous) ?? items.FirstOrDefault();
    }

    private void AlbumList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loaded && _mode != LibraryMode.Artists && AlbumView.Visibility != Visibility.Visible
            && ColumnsFor(e.NewSize.Width) != _columns)
            RebuildGrid();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded || _cts.IsCancellationRequested) return;
        _search.Schedule(SearchBox.Text);
    }

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    // «Витрина» — разделы слева и сетка альбомов; «Колонки» — исполнитель → альбомы → треки без левой панели.
    private void LayoutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LayoutBox.SelectedItem is not LayoutOption option) return;

        _rememberedColumns = option.Columns;
        NavColumn.Width = option.Columns ? new GridLength(0) : new GridLength(190);
        NavList.Visibility = option.Columns ? Visibility.Collapsed : Visibility.Visible;
        _mode = option.Columns ? LibraryMode.Artists : (NavList.SelectedItem as NavItem)?.Mode ?? LibraryMode.Albums;
        ApplyFilter();
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rememberedColumns || NavList.SelectedItem is not NavItem item || item.Mode == _mode) return;

        _mode = item.Mode;
        _openArtist = null;
        ApplyFilter();
    }

    private void ArtistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ArtistList.SelectedItem is not ArtistItem item)
        {
            ArtistAlbumList.ItemsSource = null;
            ShowArtistAlbum(null);
            return;
        }

        var tiles = _tiles
            .Where(tile => string.Equals(tile.Artist.Name, item.Key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        ArtistAlbumList.ItemsSource = tiles;
        ArtistAlbumList.SelectedIndex = tiles.Count > 0 ? 0 : -1;
    }

    private void ArtistAlbumList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowArtistAlbum(ArtistAlbumList.SelectedItem as AlbumTile);

    private void ShowArtistAlbum(AlbumTile? tile)
    {
        _openTile = tile;
        ArtistAlbumPanel.Visibility = tile is null ? Visibility.Collapsed : Visibility.Visible;
        ArtistHintText.Visibility = tile is null ? Visibility.Visible : Visibility.Collapsed;
        if (tile is null)
        {
            ArtistTrackList.ItemsSource = null;
            return;
        }

        ArtistAlbumTitle.Text = tile.Title;
        ArtistAlbumStats.Text = AlbumStats(tile);
        ArtistTrackList.ItemsSource = tile.Album.Tracks.Select((entry, index) => new TrackItem(entry, index)).ToList();
    }

    private static string AlbumStats(AlbumTile tile) =>
        string.Format(LocalizationService.Translate("треков: {0}"), tile.Album.Tracks.Count)
        + (tile.Plays > 0 ? " · " + string.Format(LocalizationService.Translate("прослушиваний: {0}"), tile.Plays) : "");

    private void Tile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumTile tile }) tile.RequestCover(_cts.Token);
    }

    private void Tile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumTile tile }) tile.ReleaseCover();
    }

    // Кнопка «играть» на плитке запускает альбом сразу, не открывая его.
    private void TilePlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: AlbumTile tile })
            _owner.PlayAlbumFromLibrary(tile.Album.Tracks.Select(track => track.Path).ToList());
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlbumTile tile }) return;

        if (tile.IsArtistTile)
        {
            _openArtist = tile.Artist;
            ApplyFilter();
            return;
        }

        ShowAlbum(tile);
    }

    private void ArtistBackButton_Click(object sender, RoutedEventArgs e)
    {
        _openArtist = null;
        ApplyFilter();
    }

    private void ShowAlbum(AlbumTile tile)
    {
        _openTile = tile;
        DetailTitle.Text = tile.Title;
        DetailSubtitle.Text = tile.Subtitle;
        DetailStats.Text = AlbumStats(tile);
        TrackList.ItemsSource = tile.Album.Tracks.Select((entry, index) => new TrackItem(entry, index)).ToList();

        DetailCover.Background = null;
        _detailCoverCts?.Cancel();
        _detailCoverCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        BackgroundTask.FireAndForget(LoadDetailCoverAsync(tile, _detailCoverCts.Token), nameof(LoadDetailCoverAsync));

        AlbumList.Visibility = Visibility.Collapsed;
        ArtistBackBar.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        AlbumView.Visibility = Visibility.Visible;
    }

    private async Task LoadDetailCoverAsync(AlbumTile tile, CancellationToken token)
    {
        try
        {
            var source = await LibraryCoverCache.GetAsync(tile.Album.Tracks.Select(track => track.Path).ToList(), token);
            if (source is null || token.IsCancellationRequested) return;

            var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            DetailCover.Background = brush;
        }
        catch (OperationCanceledException)
        {
            // Альбом закрыт или окно закрыто.
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) =>
        // Прослушивания и избранное могли измениться, пока был открыт альбом.
        ApplyFilter();

    private List<string> AlbumPaths() => _openTile?.Album.Tracks.Select(track => track.Path).ToList() ?? new List<string>();

    private void PlayAlbumButton_Click(object sender, RoutedEventArgs e) => _owner.PlayAlbumFromLibrary(AlbumPaths());

    private void PlayNextButton_Click(object sender, RoutedEventArgs e) => _owner.QueueFromLibrary(AlbumPaths(), next: true);

    private void AddToQueueButton_Click(object sender, RoutedEventArgs e) => _owner.QueueFromLibrary(AlbumPaths(), next: false);

    private void TrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Двойной щелчок по пустому месту или полосе прокрутки трек не запускает.
        if (sender is not System.Windows.Controls.ListView list || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(list, source) is null) return;
        if (list.SelectedItem is not TrackItem item) return;

        // Играет выбранный трек и остаток альбома после него.
        var paths = AlbumPaths();
        int index = paths.FindIndex(path => string.Equals(path, item.Entry.Path, StringComparison.OrdinalIgnoreCase));
        _owner.PlayAlbumFromLibrary(index > 0 ? paths.Skip(index).ToList() : paths);
    }

    private void TrackFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { DataContext: TrackItem item }) return;

        e.Handled = true;
        _owner.ToggleFavoriteFromLibrary(item.Entry.Path);
        item.Refresh();
    }
}
