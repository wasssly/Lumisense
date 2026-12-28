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
    private int _tileSlot;

    internal static int ColumnsFor(double width, int slot) =>
        Math.Max(1, (int)Math.Round((width - 20) / slot, MidpointRounding.AwayFromZero));

    internal static int ZoomSlot(int slot, int delta) => Math.Clamp(slot + Math.Sign(delta) * 24, 144, 264);

    internal enum LibraryMode { Albums, Artists, ArtistGrid, Favorites, Frequent, Recent }

    internal sealed record NavItem(string Icon, string Label, LibraryMode Mode);

    internal sealed record LayoutOption(string Label, bool Columns);

    internal sealed record SortOption(string Label, LibrarySort Sort);

    internal sealed record ArtistItem(string Name, int Count, string? Key);

    internal sealed class AlbumRow
    {
        public required IReadOnlyList<AlbumTile> Tiles { get; init; }
        public required int Columns { get; init; }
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
        public bool IsCurrent { get; private set; }
        public bool Animate { get; private set; }

        internal void SetPlayback(bool current, bool animate)
        {
            if (IsCurrent == current && Animate == animate) return;
            IsCurrent = current;
            Animate = animate;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Animate)));
        }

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

        internal IReadOnlyList<string> ContinueFrom(string? lastPath)
        {
            int index = PlaylistPaths.IndexOf(_paths, lastPath);
            return index > 0 ? _paths.GetRange(index, _paths.Count - index) : _paths;
        }

        public void RequestCover(CancellationToken token, bool largeCover)
        {
            if (_coverRequested) return;

            _coverRequested = true;
            BackgroundTask.FireAndForget(LoadCoverAsync(token, largeCover), nameof(LoadCoverAsync));
        }

        // Плитка вышла из видимой области: миниатюру освобождаем, при возврате она быстро прочитается из кэша на диске.
        public void ReleaseCover()
        {
            _coverRequested = false;
            if (_coverBrush is not null) CoverBrush = null;
        }

        private async Task LoadCoverAsync(CancellationToken token, bool largeCover)
        {
            try
            {
                var source = await LibraryCoverCache.GetAsync(_paths, token, largeCover);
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
        public bool IsFavorite { get; private set; }

        public void Refresh()
        {
            int plays = PlayCountManager.GetCount(Entry.Path);
            PlaysText = plays > 0 ? string.Format(LocalizationService.Translate("прослушиваний: {0}"), plays) : "";
            IsFavorite = FavoritesManager.IsFavorite(Entry.Path);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    // Теги не меняются между открытиями окна: запись действует, пока совпадают размер и время изменения файла.
    private static readonly ConcurrentDictionary<string, (long Ticks, long Length, LibraryEntry Entry)> EntryCache =
        new(StringComparer.OrdinalIgnoreCase);

    // Выбранный вид помнится до закрытия приложения: повторное открытие библиотеки не сбрасывает его.
    private static bool _rememberedColumns;

    private readonly MainWindow _owner;
    private void Cover_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Grid host) StartCoverTilt(host);
    }

    private void StartCoverTilt(Grid host)
    {
        if (AccessibilityPreferences.ShouldReduceMotion(_owner.Settings, AnimationAreas.Cover)) return;
        if (host == DetailCoverHost)
        {
            if (DetailCover.Background is ImageBrush detail) AlbumCoverTilt.Start(host, detail);
        }
        else if (host.DataContext is AlbumTile { IsArtistTile: false, CoverBrush: ImageBrush cover })
            AlbumCoverTilt.Start(host, cover);
    }

    private bool? _manualCompact;
    private bool? _compact;

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _manualCompact = _compact != true;
        UpdateSidebar();
    }

    private void UpdateSidebar()
    {
        bool compact = _manualCompact ?? (ActualWidth < 930);
        if (_compact == compact) return;
        bool animate = _compact.HasValue && IsVisible &&
            !AccessibilityPreferences.ShouldReduceMotion(_owner.Settings, AnimationAreas.ScrollLibrary);
        _compact = compact;
        SidebarArrow.RenderTransform = new ScaleTransform(compact ? 1 : -1, 1);
        SidebarMotion.Set(NavPane, compact ? 48 : 194, compact, [NavHint], animate);
    }
    private readonly List<string> _paths;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _detailCoverCts;
    private List<AlbumTile> _tiles = new();
    private List<AlbumTile> _visible = new();
    private AlbumTile? _openTile;
    private List<AlbumTile> _artistTiles = new();
    private LibraryArtist? _openArtist;
    private LibraryMode _mode = LibraryMode.Albums;
    private int _columns;
    private readonly Dictionary<string, AlbumTile> _byPath = new(PlaylistPaths.Comparer);
    private List<AlbumTile> _performerAlbums = new();
    private readonly Dictionary<string, List<AlbumTile>> _performerTilesByPath = new(PlaylistPaths.Comparer);
    private string? _currentPath;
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
        SizeChanged += (_, _) => UpdateSidebar();
        // Библиотека создаётся после Loaded главного окна и не попадает в его проход локализации.
        LocalizationService.Apply(this);
        _owner = owner;
        _tileSlot = owner.Settings.LibraryTileSize;
        _paths = paths;

        NavList.ItemsSource = new List<NavItem>
        {
            new("IconLibrary", LocalizationService.Translate("Альбомы"), LibraryMode.Albums),
            new("IconClock", LocalizationService.Translate("Продолжить слушать"), LibraryMode.Recent),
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

        _owner.TrackInfoChanged += OnTrackChanged;
        _owner.PlaybackStateChanged += OnPlaybackChanged;
        Loaded += (_, _) => BackgroundTask.FireAndForget(ScanAsync(), nameof(ScanAsync));
    }

    // Вид убирают из окна, не закрывая его: чтение тегов и загрузку обложек надо остановить вручную.
    internal void Shutdown()
    {
        _owner.TrackInfoChanged -= OnTrackChanged;
        _owner.PlaybackStateChanged -= OnPlaybackChanged;
        _search.Cancel();
        _cts.Cancel();
        _detailCoverCts?.Cancel();
    }

    private void CloseLibraryButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void ItemToolTip_Opening(object sender, ToolTipEventArgs e)
    {
        if (sender is FrameworkElement { ToolTip: string text } element)
            element.ToolTip = LocalizationService.Translate(element.DataContext is AlbumTile
                ? _mode == LibraryMode.Recent ? "Продолжить альбом" : "Играть альбом"
                : text);
    }

    private async Task ScanAsync()
    {
        int total = _paths.Count;
        int done = 0;
        int progressStep = Math.Max(25, (total + 99) / 100);
        var found = new ConcurrentBag<LibraryEntry>();
        string progressTemplate = LocalizationService.Translate("Прочитано треков: {0} из {1}");
        StatusText.Text = string.Format(progressTemplate, 0, total);

        List<LibraryArtist> artists, albums;
        try
        {
            (artists, albums) = await Task.Run(() =>
            {
                Parallel.ForEach(
                    _paths,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _cts.Token },
                    path =>
                    {
                        TryRead(path, found);
                        int current = Interlocked.Increment(ref done);
                        if (current % progressStep == 0 || current == total)
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!_loaded && !_cts.IsCancellationRequested)
                                    StatusText.Text = string.Format(progressTemplate, Volatile.Read(ref done), total);
                            }));
                    });

                _cts.Token.ThrowIfCancellationRequested();
                PruneEntryCache(EntryCache, found);
                var albums = LibraryGrouping.BuildAlbums(found);
                bool separate = found.Any(entry => entry.Performer != null || entry.Artist.IndexOfAny([',', ';']) >= 0);
                return (separate ? LibraryGrouping.Build(found) : albums, albums);
            }, _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }

        if (_cts.IsCancellationRequested) return;
        static List<AlbumTile> AlbumTiles(List<LibraryArtist> groups) =>
            groups.SelectMany(artist => artist.Albums.Select(album => new AlbumTile(artist, album))).ToList();

        _tiles = AlbumTiles(albums);
        _performerAlbums = ReferenceEquals(artists, albums) ? _tiles : AlbumTiles(artists);
        _artistTiles = artists.Select(AlbumTile.ForArtist).ToList();
        _byPath.Clear();
        _performerTilesByPath.Clear();
        foreach (var tile in _tiles)
            foreach (var track in tile.Album.Tracks)
                _byPath[track.Path] = tile;
        foreach (var tile in _artistTiles.Concat(_performerAlbums))
        {
            foreach (var track in tile.Album.Tracks)
            {
                if (!_performerTilesByPath.TryGetValue(track.Path, out var matches))
                    _performerTilesByPath[track.Path] = matches = [];
                matches.Add(tile);
            }
        }
        OnPlaybackChanged(_owner.IsPlayingNow);

        SummaryText.Text = string.Format(LocalizationService.Translate("альбомов: {0}"), _tiles.Count)
            + " · " + string.Format(LocalizationService.Translate("треков: {0}"), found.Count);

        int skipped = total - found.Count;
        if (skipped > 0)
        {
            ScanWarning.Text = string.Format(LocalizationService.Translate("Не прочитано: {0}"), skipped);
            ScanWarning.Visibility = Visibility.Visible;
            ScanWarning.ToolTip = string.Join(Environment.NewLine, _paths.Where(path => !_byPath.ContainsKey(path)).Take(10));
        }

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

            var tags = AtlTrackAccess.Open(path);
            string artist = !string.IsNullOrWhiteSpace(tags.AlbumArtist) ? tags.AlbumArtist : tags.Artist ?? "";
            var metadata = FileNameNormalizer.ResolveArtistAndTitle(path,
                !string.IsNullOrWhiteSpace(tags.Artist) ? tags.Artist : tags.AlbumArtist, tags.Title, "");
            if (string.IsNullOrWhiteSpace(artist)) artist = metadata.Artist;
            var entry = new LibraryEntry(
                path, artist, tags.Album ?? "", tags.Year ?? 0, tags.TrackNumber ?? 0, metadata.Title,
                string.Equals(artist, metadata.Artist, StringComparison.OrdinalIgnoreCase) ? null : metadata.Artist,
                ArtistCredits.HasLiteralCommas(tags));
            EntryCache[path] = (info.LastWriteTimeUtc.Ticks, info.Length, entry);
            found.Add(entry);
        }
        catch
        {
            // Файл не читается: в библиотеке его просто нет.
        }
    }

    private void OnTrackChanged(string title, string artist, Brush? cover)
    {
        OnPlaybackChanged(_owner.IsPlayingNow);
    }

    private void OnPlaybackChanged(bool playing)
    {
        if (playing && _loaded && _mode == LibraryMode.Recent && _openTile is null) ApplyFilter();
        var path = _owner.CurrentTrackPath;
        if (_currentPath != null && !PlaylistPaths.Comparer.Equals(_currentPath, path))
            SetTrackPlayback(_currentPath, false, false);
        _currentPath = path;
        if (path != null)
            SetTrackPlayback(path, true, playing && !AccessibilityPreferences.ShouldReduceMotion(_owner.Settings, AnimationAreas.Cover));
    }

    private void SetTrackPlayback(string path, bool current, bool animate)
    {
        _byPath.GetValueOrDefault(path)?.SetPlayback(current, animate);
        if (_performerTilesByPath.TryGetValue(path, out var matches))
            foreach (var tile in matches) tile.SetPlayback(current, animate);
    }

    internal static IEnumerable<AlbumTile> RecentAlbums(
        IReadOnlyList<string> history, IReadOnlyDictionary<string, AlbumTile> byPath)
    {
        var seen = new HashSet<AlbumTile>();
        for (int i = history.Count - 1; i >= 0; i--)
            if (byPath.TryGetValue(history[i], out var tile) && seen.Add(tile)) yield return tile;
    }

    private static string ArtistDisplayName(LibraryArtist artist) =>
        artist.Name.Length == 0 ? LocalizationService.Translate("Неизвестный исполнитель") : artist.Name;

    // Единая точка обновления: пересобирает то, что показывает текущий раздел, и закрывает открытый альбом.
    private void ApplyFilter() => BackgroundTask.FireAndForget(ApplyFilterAsync(), nameof(ApplyFilter));

    private CancellationTokenSource? _filterCts;

    private async Task ApplyFilterAsync()
    {
        _filterCts?.Cancel();
        _search.Cancel();
        if (!_loaded || _cts.IsCancellationRequested) return;

        _detailCoverCts?.Cancel();
        _openTile = null;
        AlbumView.Visibility = Visibility.Collapsed;
        DetailCover.Background = null;

        ClearHistoryButton.Visibility = _mode == LibraryMode.Recent ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.IsEnabled = _owner.RecentLibraryTracks.Count > 0;
        string search = SearchBox.Text.Trim();
        EmptyText.Text = LocalizationService.Translate(_mode == LibraryMode.Recent && search.Length == 0
            ? "Здесь появятся недавно прослушанные альбомы."
            : "Ничего не найдено.");
        int epoch = PlayCountChangeNotifier.Instance.Epoch;
        if (_playsEpoch != epoch)
        {
            foreach (var tile in _tiles) tile.RefreshPlays();
            if (!ReferenceEquals(_tiles, _performerAlbums))
                foreach (var tile in _performerAlbums) tile.RefreshPlays();
            foreach (var tile in _artistTiles) tile.RefreshPlays();
            _playsEpoch = epoch;
        }

        var mode = _mode;
        bool artists = mode == LibraryMode.Artists;
        bool grid = mode == LibraryMode.ArtistGrid;
        if (!grid) _openArtist = null;
        var artist = _openArtist;
        bool artistTiles = artists || (grid && artist is null);
        ArtistBackBar.Visibility = artist is null ? Visibility.Collapsed : Visibility.Visible;
        if (artist is not null) ArtistBackTitle.Text = ArtistDisplayName(artist);
        SortBox.Visibility = artistTiles || mode is LibraryMode.Frequent or LibraryMode.Recent
            ? Visibility.Collapsed : Visibility.Visible;
        LibrarySort sort = mode == LibraryMode.Frequent
            ? LibrarySort.Plays
            : (SortBox.SelectedItem as SortOption)?.Sort ?? LibrarySort.Artist;

        // Метаданные неизменяемы после сканирования. Снимки изменяемых коллекций делаем на UI-потоке.
        var source = artistTiles ? _artistTiles : artist is not null ? _performerAlbums : mode == LibraryMode.Recent
            ? RecentAlbums(_owner.RecentLibraryTracks, _byPath).ToList() : _tiles;
        var favorites = mode == LibraryMode.Favorites ? FavoritesManager.GetOrder().ToHashSet() : null;
        var plays = !artistTiles && sort == LibrarySort.Plays ? source.ToDictionary(t => t, t => t.Plays) : null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _filterCts = cts;
        try
        {
            var result = await Task.Run(() => FilterTiles(source, mode, artist, sort, search, favorites, plays, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            if (artists)
            {
                ShowArtists(result);
                return;
            }

            ArtistsView.Visibility = Visibility.Collapsed;
            _visible = result;
            RebuildGrid();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Новый запрос или закрытие библиотеки отменяет предыдущую выдачу.
        }
        finally
        {
            if (ReferenceEquals(_filterCts, cts)) _filterCts = null;
        }
    }

    internal static List<AlbumTile> FilterTiles(IEnumerable<AlbumTile> source, LibraryMode mode, LibraryArtist? artist,
        LibrarySort sort, string search, HashSet<string>? favorites, Dictionary<AlbumTile, int>? plays, CancellationToken token)
    {
        var query = source.Where(tile =>
        {
            token.ThrowIfCancellationRequested();
            if (artist is not null && !ReferenceEquals(tile.Artist, artist)) return false;
            if (favorites is not null && !tile.Album.Tracks.Any(track => favorites.Contains(track.Path))) return false;
            if (mode == LibraryMode.Frequent && plays![tile] == 0) return false;
            if (search.Length == 0 || Contains(tile.ArtistName, search)) return true;
            if (tile.IsArtistTile && tile.Artist.Albums.Any(album => Contains(album.Name, search))) return true;
            return Contains(tile.Title, search) || tile.Album.Tracks.Any(track =>
                Contains(track.Title, search) || (!tile.IsArtistTile && track.Performer is { } name && Contains(name, search)));
        });

        if (mode is LibraryMode.Artists or LibraryMode.Recent) return query.ToList();
        if (mode == LibraryMode.ArtistGrid && artist is null)
            return query.OrderBy(tile => tile.Artist.Name.Length == 0 ? 1 : 0)
                .ThenBy(tile => tile.Artist.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        return LibrarySorter.Sort(query, sort, tile => tile.Artist.Name, tile => tile.Album.Name, tile => tile.Year,
            tile => plays![tile]);
    }

    private static bool Contains(string text, string search) =>
        text.Contains(search, StringComparison.CurrentCultureIgnoreCase);

    private void AlbumList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (AlbumList.Visibility != Visibility.Visible || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        int slot = ZoomSlot(_tileSlot, e.Delta);
        if (slot == _tileSlot) return;
        _owner.Settings.LibraryTileSize = _tileSlot = slot;
        var anchor = (e.OriginalSource as FrameworkElement)?.DataContext as AlbumTile;
        RebuildGrid();
        int index = anchor is null ? -1 : _visible.IndexOf(anchor);
        if (index >= 0) AlbumList.ScrollIntoView(AlbumList.Items[index / _columns]);
    }

    private void RebuildGrid()
    {
        _columns = ColumnsFor(AlbumList.ActualWidth > 0 ? AlbumList.ActualWidth : 900, _tileSlot);
        var rows = new List<AlbumRow>();
        for (int start = 0; start < _visible.Count; start += _columns)
            rows.Add(new AlbumRow { Columns = _columns, Tiles = _visible.GetRange(start, Math.Min(_columns, _visible.Count - start)) });

        AlbumList.ItemsSource = rows;
        bool empty = _visible.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AlbumList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowArtists(List<AlbumTile> matches)
    {
        AlbumList.Visibility = Visibility.Collapsed;
        string? previous = (ArtistList.SelectedItem as ArtistItem)?.Key;
        var items = matches.Select(tile => new ArtistItem(tile.ArtistName, tile.Artist.TrackCount, tile.Artist.Name)).ToList();

        bool empty = items.Count == 0;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ArtistsView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ArtistList.ItemsSource = items;
        ArtistList.SelectedItem = items.FirstOrDefault(item => item.Key == previous) ?? items.FirstOrDefault();
    }

    private void AlbumList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loaded && _mode != LibraryMode.Artists && AlbumView.Visibility != Visibility.Visible
            && ColumnsFor(e.NewSize.Width, _tileSlot) != _columns)
            RebuildGrid();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded || _cts.IsCancellationRequested) return;
        _filterCts?.Cancel();
        _search.Schedule(SearchBox.Text);
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (LocalizedMessageBox.Show(_owner,
                "Удалить все альбомы из раздела «Продолжить слушать»? Очередь, избранное и статистика сохранятся.",
                "Очистить историю прослушивания?", System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            return;

        _owner.ClearListeningHistory();
        ApplyFilter();
    }

    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    // «Витрина» — разделы слева и сетка альбомов; «Колонки» — исполнитель → альбомы → треки без левой панели.
    private void LayoutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LayoutBox.SelectedItem is not LayoutOption option) return;

        _rememberedColumns = option.Columns;
        NavPane.Visibility = option.Columns ? Visibility.Collapsed : Visibility.Visible;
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

        var tiles = _performerAlbums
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
        if (sender is FrameworkElement { DataContext: AlbumTile tile })
            tile.RequestCover(_cts.Token, largeCover: sender is System.Windows.Controls.Border && !tile.IsArtistTile);
    }

    private void Tile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumTile tile }) tile.ReleaseCover();
    }

    // Кнопка «играть» на плитке запускает альбом сразу, не открывая его.
    private void TilePlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: AlbumTile tile }) PlayTile(tile);
    }

    private void PlayTile(AlbumTile tile)
    {
        if (_mode != LibraryMode.Recent)
        {
            _owner.PlayAlbumFromLibrary(tile.ContinueFrom(null));
            return;
        }

        var last = _owner.RecentLibraryTracks.LastOrDefault(path => _byPath.GetValueOrDefault(path) == tile);
        _owner.PlayAlbumFromLibrary(tile.ContinueFrom(last), continueCurrent: true);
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
        _search.Cancel();
        _filterCts?.Cancel();
        _openTile = tile;
        ClearHistoryButton.Visibility = Visibility.Collapsed;
        DetailPlayButton.Content = LocalizationService.Translate(_mode == LibraryMode.Recent ? "Продолжить" : "Играть");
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
            var source = await LibraryCoverCache.GetAsync(tile.Album.Tracks.Select(track => track.Path).ToList(), token, largeCover: true);
            if (source is null || token.IsCancellationRequested) return;

            var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            DetailCover.Background = brush;
            if (DetailCoverHost.IsMouseOver) StartCoverTilt(DetailCoverHost);
        }
        catch (OperationCanceledException)
        {
            // Альбом закрыт или окно закрыто.
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) =>
        // Прослушивания и избранное могли измениться, пока был открыт альбом.
        ApplyFilter();

    private IReadOnlyList<string> AlbumPaths() => _openTile?.ContinueFrom(null) ?? [];

    private void PlayAlbumButton_Click(object sender, RoutedEventArgs e)
    {
        if (_openTile != null) PlayTile(_openTile);
    }

    private void PlayNextButton_Click(object sender, RoutedEventArgs e) => _owner.QueueFromLibrary(AlbumPaths(), next: true);

    private void AddToQueueButton_Click(object sender, RoutedEventArgs e) => _owner.QueueFromLibrary(AlbumPaths(), next: false);

    private void TrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Двойной щелчок по пустому месту или полосе прокрутки трек не запускает.
        if (sender is not System.Windows.Controls.ListView list || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(list, source) is null) return;
        if (list.SelectedItem is not TrackItem item) return;

        // Играет выбранный трек и остаток альбома после него.
        if (_openTile != null) _owner.PlayAlbumFromLibrary(_openTile.ContinueFrom(item.Entry.Path));
    }

    private void TrackFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { DataContext: TrackItem item }) return;

        e.Handled = true;
        _owner.ToggleFavoriteFromLibrary(item.Entry.Path);
        item.Refresh();
    }
}
