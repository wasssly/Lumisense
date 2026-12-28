using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Lumisense.AutoMetadataService;

namespace Lumisense;

// Экспериментальный подбор тегов и обложек сразу для всех треков папки. Ход: поиск по каждому треку (MusicBrainz, не чаще
// одного запроса в секунду) → просмотр результата с галочками и выбором варианта → запись только по «Применить».
public partial class AutoMetadataFolderWindow : Wpf.Ui.Controls.FluentWindow
{
    private static string T(string text) => LocalizationService.Translate(text);

    // Какие теги писать в трек: поля выбираются по отдельности (например, исправить только год и альбом).
    [Flags]
    internal enum TagFields
    {
        None = 0,
        Title = 1,
        Artist = 2,
        Album = 4,
        Year = 8,
        Number = 16,
        All = Title | Artist | Album | Year | Number
    }

    internal sealed class CandidateOption(Candidate candidate)
    {
        public Candidate Candidate { get; } = candidate;

        public string Display
        {
            get
            {
                string head = string.IsNullOrWhiteSpace(Candidate.Artist) ? Candidate.Title : $"{Candidate.Artist} — {Candidate.Title}";
                string details = string.Join(" · ", new[] { Candidate.Album, Candidate.Year > 0 ? Candidate.Year.ToString() : "", Candidate.Source }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                string score = Candidate.Score > 0 ? $" ({Candidate.Score}%)" : string.Empty;
                string length = Candidate.DurationSeconds > 0 ? $" · {Candidate.DurationSeconds / 60}:{Candidate.DurationSeconds % 60:00}" : string.Empty;
                return details.Length > 0 ? $"{head} · {details}{length}{score}" : head + length + score;
            }
        }
    }

    internal sealed class FolderRow(string filePath, Action changed) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private void Notify(params string[] names)
        {
            foreach (string name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public string FilePath { get; } = filePath;
        public string FileName => Path.GetFileName(FilePath);

        // Теги, прочитанные из файла до поиска.
        public string CurrentTitle { get; set; } = string.Empty;
        public string CurrentArtist { get; set; } = string.Empty;
        public string CurrentAlbum { get; set; } = string.Empty;
        public int CurrentYear { get; set; }
        public int CurrentTrack { get; set; }
        public bool HasCover { get; set; }
        public int DurationSeconds { get; set; }
        public bool Read { get; set; }

        public bool IsFilled => CurrentTitle.Length > 0 && CurrentArtist.Length > 0 && CurrentAlbum.Length > 0;

        public string CurrentText => !Read
            ? string.Empty
            : CurrentTitle.Length == 0 && CurrentArtist.Length == 0
                ? T("Теги пусты")
                : $"{T("Сейчас:")} {Describe(CurrentArtist, CurrentTitle, CurrentAlbum, CurrentYear)}";

        public List<CandidateOption> Options { get; private set; } = new();
        public bool HasOptions => Options.Count > 0;
        public Visibility ProposedVisibility => HasOptions ? Visibility.Visible : Visibility.Collapsed;

        private CandidateOption? _selected;
        public CandidateOption? Selected
        {
            get => _selected;
            set
            {
                if (ReferenceEquals(_selected, value)) return;
                _selected = value;
                Notify(nameof(Selected), nameof(ProposedText));
                RefreshStatus();
                changed();
            }
        }

        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                Notify(nameof(IsChecked), nameof(BoxChecked));
                changed();
            }
        }

        // До поиска галочка строки выбирает, искать ли трек; после него — записывать ли найденное.
        private bool _forSearch = true;
        public bool ForSearch
        {
            get => _forSearch;
            set
            {
                if (_forSearch == value) return;
                _forSearch = value;
                Notify(nameof(ForSearch), nameof(BoxChecked));
                changed();
            }
        }

        private bool _choosing = true;
        private bool _searching;

        public bool BoxChecked
        {
            get => _choosing || _searching ? ForSearch : IsChecked;
            set
            {
                if (_choosing) ForSearch = value;
                else if (!_searching) IsChecked = value;
            }
        }

        public bool BoxEnabled => _choosing || (!_searching && HasOptions);

        public void SetPhase(bool choosing, bool searching)
        {
            if (_choosing == choosing && _searching == searching) return;
            _choosing = choosing;
            _searching = searching;
            Notify(nameof(BoxChecked), nameof(BoxEnabled));
        }

        // Что писать именно в этот трек: теги и обложка настраиваются отдельно (например, теги поправить, а обложку не трогать).
        private TagFields _fields = TagFields.All;
        public TagFields Fields
        {
            get => _fields;
            set
            {
                if (_fields == value) return;
                _fields = value;
                Notify(nameof(Fields), nameof(ApplyTags));
                changed();
            }
        }

        public bool ApplyTags => _fields != TagFields.None;

        // 0 — как в общем режиме окна, 1 — не трогать, 2 — добавить, если нет, 3 — заменить.
        private int _coverChoice;
        public int CoverChoice
        {
            get => _coverChoice;
            set
            {
                if (_coverChoice == value) return;
                _coverChoice = value;
                Notify(nameof(CoverChoice));
                changed();
            }
        }

        // Режим обложки для трека в той же шкале, что и общий: 0 — не трогать, 1 — добавить, если нет, 2 — заменить.
        public int EffectiveCover(int globalMode) => CoverChoice == 0 ? globalMode : CoverChoice - 1;

        public bool HasWork(int globalMode) => ApplyTags || EffectiveCover(globalMode) != 0;

        private string _status = T("В очереди");
        public string Status
        {
            get => _status;
            private set
            {
                _status = value;
                Notify(nameof(Status));
            }
        }

        public string ProposedText => Selected is null
            ? string.Empty
            : $"{T("Станет:")} {Describe(Selected.Candidate.Artist, Selected.Candidate.Title, Selected.Candidate.Album, Selected.Candidate.Year)}";

        private static string Describe(string artist, string title, string album, int year)
        {
            string head = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} — {title}";
            string tail = string.Join(" · ", new[] { album, year > 0 ? year.ToString() : "" }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return tail.Length > 0 ? $"{head} · {tail}" : head;
        }

        public void NotifyRead() => Notify(nameof(CurrentText));

        public void SetStatus(string text) => Status = text;

        public void SetCandidates(List<Candidate> candidates)
        {
            // Длительность файла отсеивает не ту версию: оценка вариантов с заметно другой длиной снижается, список пересортировывается.
            Options = candidates
                .Select(c => c with { Score = AdjustScoreByDuration(c.Score, c.DurationSeconds, DurationSeconds) })
                .OrderByDescending(c => c.Score)
                .Select(c => new CandidateOption(c))
                .ToList();
            Notify(nameof(Options), nameof(HasOptions), nameof(ProposedVisibility), nameof(BoxEnabled));
            if (Options.Count == 0)
            {
                SetStatus(T("Не найдено"));
                return;
            }

            // Лучший вариант подставляется сам; галочка стоит, только если оценка высокая и что-то действительно меняется.
            _selected = Options[0];
            Notify(nameof(Selected), nameof(ProposedText));
            _isChecked = IsConfident(_selected.Candidate) && DiffersFromCurrent(_selected.Candidate);
            Notify(nameof(IsChecked), nameof(BoxChecked));
            RefreshStatus();
        }

        // Выбранный вариант надёжный и что-то меняет: по нему работает кнопка «Только уверенные».
        public bool IsConfidentChange => _selected is not null && IsConfident(_selected.Candidate) && DiffersFromCurrent(_selected.Candidate);

        private bool DiffersFromCurrent(Candidate c) =>
            !string.Equals(c.Title, CurrentTitle, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(c.Artist, CurrentArtist, StringComparison.OrdinalIgnoreCase)
            || (c.Album.Length > 0 && !string.Equals(c.Album, CurrentAlbum, StringComparison.OrdinalIgnoreCase))
            || (c.Year > 0 && c.Year != CurrentYear);

        private void RefreshStatus()
        {
            if (_selected is null) return;
            Candidate c = _selected.Candidate;
            if (!DiffersFromCurrent(c)) Status = T("Без изменений: теги уже совпадают");
            else if (IsConfident(c)) Status = $"{T("Уверенное совпадение")} · {c.Source}";
            else Status = $"{T("Сомнительное совпадение: проверьте вариант")} · {c.Source}";
        }
    }

    private enum Stage { Idle, Searching, Review, Applying, Done }

    private readonly MainWindow _owner;
    private readonly ObservableCollection<FolderRow> _rows = new();
    private Stage _stage = Stage.Idle;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _researchCts;
    private readonly Dictionary<(Candidate, SearchSources), byte[]?> _coverCache = new();
    private readonly Dictionary<string, byte[]?> _currentCoverCache = new(StringComparer.OrdinalIgnoreCase);

    // true, если хотя бы в один файл что-то записано: главное окно по этому флагу обновляет плейлист.
    public bool AnyChanged { get; private set; }

    public AutoMetadataFolderWindow(string folderName, IReadOnlyList<string> files, MainWindow owner)
    {
        InitializeComponent();
        AddHandler(PreviewMouseWheelEvent, new System.Windows.Input.MouseWheelEventHandler(ComboBox_PreviewMouseWheel), true);
        WindowSizing.FitToWorkArea(this);
        SizeChanged += (_, _) => UpdateContentScale();
        StateChanged += (_, _) => UpdateContentScale();
        Owner = owner;
        // Принадлежащее окно Windows всегда держит над владельцем: клик по значку плеера не мог поднять плеер над этим окном.
        // Владелец нужен только для центрирования при показе.
        Loaded += (_, _) => Owner = null;
        _owner = owner;
        FolderNameHeader.Text = folderName;
        SourcesPicker.Load(owner.Settings);

        foreach (string path in files) _rows.Add(new FolderRow(path, OnRowChanged));
        RowsList.ItemsSource = _rows;
        ShowChosenCount();

        Closing += (_, e) =>
        {
            // Запись файлов нельзя бросать на середине: окно закроется само, когда она закончится.
            if (_stage == Stage.Applying) e.Cancel = true;
        };
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _previewCts?.Cancel();
            _researchCts?.Cancel();
        };
        Loaded += async (_, _) => await ReadTagsForListAsync();
        UpdateUi();
    }

    // Теги видны в списке ещё до поиска: по ним и выбирают, какие треки искать.
    private async Task ReadTagsForListAsync()
    {
        foreach (FolderRow row in _rows.ToList())
        {
            // Поиск читает теги сам, а после закрытия окна читать незачем.
            if (_stage != Stage.Idle || !IsVisible) return;
            if (row.Read) continue;
            await Task.Run(() => ReadCurrentTags(row));
            row.NotifyRead();
        }
    }

    private int GlobalCoverMode => Math.Max(CoverModeCombo?.SelectedIndex ?? 1, 0);

    // Трек попадает в запись, если отмечен, у него есть вариант и в него есть что писать (теги или обложка).
    private bool IsApplied(FolderRow row) => row.IsChecked && row.Selected is not null && row.HasWork(GlobalCoverMode);

    private int CheckedCount => _rows.Count(IsApplied);

    // Треки, которые только переименовываются по тегам, уже лежащим в файле: без найденного варианта, с отклонённым вариантом
    // или пропущенные как заполненные. Нужны и исполнитель, и название, иначе имя получилось бы вроде «Неизвестный исполнитель - …».
    private List<FolderRow> RenameOnlyRows(ICollection<FolderRow>? written)
    {
        if (RenameCheck is null || RenameOthersCheck is null) return new List<FolderRow>();
        if (RenameCheck.IsChecked != true || RenameOthersCheck.IsChecked != true) return new List<FolderRow>();

        return _rows.Where(r => !IsApplied(r)
                                && (written is null || !written.Contains(r))
                                && r.Read && r.CurrentArtist.Length > 0 && r.CurrentTitle.Length > 0).ToList();
    }

    private void RenameOption_Changed(object sender, RoutedEventArgs e)
    {
        // Событие приходит и во время InitializeComponent, когда часть элементов ещё не создана.
        if (PrimaryButton is null || RenameCheck is null || RenameOthersCheck is null) return;
        UpdateUi();
        if (_stage == Stage.Review) RefreshPreview();
    }

    private int ChosenCount => _rows.Count(r => r.ForSearch);

    private void ShowChosenCount() =>
        StatusText.Text = string.Format(T("Треков в папке: {0}, выбрано для поиска: {1}."), _rows.Count, ChosenCount);

    private void OnRowChanged()
    {
        if (_stage == Stage.Idle)
        {
            ShowChosenCount();
            UpdateUi();
            return;
        }

        if (_stage != Stage.Review) return;
        UpdateUi();
        RefreshPreview();
    }

    private const double BaseWidth = 1100, BaseHeight = 780, MaxContentScale = 1.5;

    // В развёрнутом окне всё содержимое (шрифты, отступы, обложки) крупнее пропорционально размеру окна; заголовок окна не масштабируется.
    private void UpdateContentScale()
    {
        double scale = 1;
        if (WindowState == WindowState.Maximized)
            scale = Math.Round(Math.Clamp(Math.Min(ActualWidth / BaseWidth, ActualHeight / BaseHeight), 1, MaxContentScale) * 20) / 20;

        foreach (UIElement child in RootGrid.Children)
        {
            if (Grid.GetRow(child) == 0) continue;
            double current = (child as FrameworkElement)?.LayoutTransform is ScaleTransform t ? t.ScaleX : 1;
            if (Math.Abs(current - scale) > 0.001)
                ((FrameworkElement)child).LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
        }
    }

    // Колесо над закрытым списком не меняет выбранный вариант (это случайно сбивало выбор при прокрутке): прокручивается окно.
    private static void ComboBox_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (e.Handled) return;

        DependencyObject? node = e.OriginalSource as DependencyObject;
        while (node is not null and not ComboBox)
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

        if (node is not ComboBox { IsDropDownOpen: false } combo || combo.Parent is not UIElement parent) return;

        // Над списком с плавной прокруткой колесо отдаём её же анимации: обычная прокрутка посреди анимации возвращала страницу назад.
        for (DependencyObject? up = VisualTreeHelper.GetParent(combo); up is not null; up = VisualTreeHelper.GetParent(up))
        {
            if (!SmoothScroll.GetEnabled(up)) continue;

            e.Handled = SmoothScroll.TryScroll(up, e);
            if (e.Handled) return;
            break;
        }

        e.Handled = true;
        parent.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = combo
        });
    }

    private void CoverModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewCovers is null) return;
        RefreshPreview();
    }

    private (string Artist, string Title) QueryFor(FolderRow row)
    {
        var (guessArtist, guessTitle) = GuessFromFileName(row.FilePath);
        // Поля «Искать как» показывают тот же запрос, с которым пойдёт поиск: без «Исполнитель - » в названии.
        return AutoMetadataService.CleanQuery(row.CurrentArtist.Length > 0 ? row.CurrentArtist : guessArtist,
                                              row.CurrentTitle.Length > 0 ? row.CurrentTitle : guessTitle);
    }

    private void UpdateUi()
    {
        bool idle = _stage == Stage.Idle;
        bool review = _stage == Stage.Review;
        bool applying = _stage == Stage.Applying;

        SkipFilledCheck.IsEnabled = idle;
        // На просмотре источники тоже меняются: по ним работает повторный поиск одного трека.
        SourcesPicker.IsEnabled = idle || review;
        QueryAllCheck.IsEnabled = idle;
        PreviewResearchButton.IsEnabled = review && RowsList.SelectedItem is FolderRow;
        CoverModeCombo.IsEnabled = idle || review;
        RenameCheck.IsEnabled = idle || review;
        SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = idle || review;
        SelectConfidentButton.IsEnabled = review;
        foreach (FolderRow row in _rows) row.SetPhase(idle, _stage == Stage.Searching);
        CloseButton.IsEnabled = !applying;

        RenameOthersCheck.IsEnabled = (idle || review) && RenameCheck.IsChecked == true;

        int renameOnly = RenameOnlyRows(null).Count;
        PrimaryButton.IsEnabled = _stage switch
        {
            Stage.Review => CheckedCount > 0 || renameOnly > 0,
            Stage.Applying => false,
            Stage.Idle => ChosenCount > 0,
            _ => true
        };
        PrimaryButton.Content = _stage switch
        {
            Stage.Idle => ChosenCount < _rows.Count
                ? string.Format(T("Начать поиск ({0})"), ChosenCount)
                : T("Начать поиск"),
            Stage.Searching => T("Остановить"),
            Stage.Review => CheckedCount > 0
                ? string.Format(T("Применить ({0})"), CheckedCount)
                : string.Format(T("Переименовать ({0})"), renameOnly),
            Stage.Applying => T("Записываю…"),
            _ => T("Готово")
        };
    }

    private async void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_stage)
        {
            case Stage.Idle:
                await RunSearchAsync();
                break;
            case Stage.Searching:
                _cts?.Cancel();
                break;
            case Stage.Review:
                await ApplyAsync();
                break;
            case Stage.Done:
                Close();
                break;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stage == Stage.Idle)
            foreach (var row in _rows) row.ForSearch = true;
        else
            foreach (var row in _rows.Where(r => r.HasOptions)) row.IsChecked = true;
    }

    private void SelectNoneButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            if (_stage == Stage.Idle) row.ForSearch = false;
            else row.IsChecked = false;
        }
    }

    private void SelectConfidentButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.IsChecked = row.IsConfidentChange;
    }

    private static void ReadCurrentTags(FolderRow row)
    {
        try
        {
            var track = AtlTrackAccess.Open(row.FilePath, readPictures: true);
            row.CurrentTitle = (track.Title ?? string.Empty).Trim();
            row.CurrentArtist = (track.Artist ?? string.Empty).Trim();
            row.CurrentAlbum = (track.Album ?? string.Empty).Trim();
            row.CurrentYear = track.Year ?? 0;
            row.CurrentTrack = track.TrackNumber ?? 0;
            row.HasCover = track.EmbeddedPictures.Count > 0;
            row.DurationSeconds = track.Duration;
        }
        catch
        {
            // Нечитаемые теги — то же, что пустые: поиск пойдёт по имени файла.
        }

        row.Read = true;
    }

    private async Task RunSearchAsync()
    {
        _stage = Stage.Searching;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        UpdateUi();

        bool skipFilled = SkipFilledCheck.IsChecked == true;
        SearchSources sources = SourcesPicker.Selected;
        bool queryAll = QueryAllCheck.IsChecked == true;
        List<FolderRow> chosen = _rows.Where(r => r.ForSearch).ToList();
        foreach (FolderRow row in _rows.Where(r => !r.ForSearch)) row.SetStatus(T("Не выбран для поиска"));
        int total = chosen.Count;
        int done = 0;
        int failuresInRow = 0;
        string? abortMessage = null;

        try
        {
            foreach (FolderRow row in chosen)
            {
                token.ThrowIfCancellationRequested();
                row.SetStatus(T("Ищу…"));

                await Task.Run(() => ReadCurrentTags(row), token);
                row.NotifyRead();

                if (skipFilled && row.IsFilled)
                {
                    row.SetStatus(T("Пропущено: теги уже заполнены"));
                }
                else
                {
                    var (guessArtist, guessTitle) = GuessFromFileName(row.FilePath);
                    string title = row.CurrentTitle.Length > 0 ? row.CurrentTitle : guessTitle;
                    string artist = row.CurrentArtist.Length > 0 ? row.CurrentArtist : guessArtist;

                    try
                    {
                        // Альбом в запрос не передаём: в тегах он бывает сборником или опечаткой и сузил бы поиск зря.
                        // MusicBrainz первым, при неуверенном результате или его недоступности — iTunes и Deezer.
                        SearchOutcome outcome = await SearchAsync(artist, title, string.Empty, token, sources, queryAll);
                        row.SetCandidates(outcome.Candidates);
                        if (outcome.Candidates.Count == 0 && outcome.FailedSources.Count > 0)
                            row.SetStatus(string.Format(T("Не найдено, не ответили: {0}"), string.Join(", ", outcome.FailedSources)));
                        failuresInRow = 0;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        // Ни один источник не ответил (в том числе из-за лимита MusicBrainz).
                        row.SetStatus(T("Источники не ответили"));
                        if (++failuresInRow >= 3)
                        {
                            abortMessage = T("Источники тегов не отвечают (возможно, MusicBrainz ограничил запросы). Проверьте интернет, подождите минуту и запустите поиск ещё раз.");
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Подбор тегов для папки: {ex.Message}");
                        row.SetStatus(T("Не удалось выполнить поиск"));
                    }
                }

                done++;
                SearchProgress.Value = (double)done / total;
                StatusText.Text = string.Format(T("Проверено {0} из {1}"), done, total);
            }
        }
        catch (OperationCanceledException)
        {
            abortMessage = T("Поиск остановлен. Просмотрите то, что уже найдено.");
        }

        int found = _rows.Count(r => r.HasOptions);
        // Даже если ничего не найдено или источники не ответили, остаётся «Применить»: переименование по уже имеющимся тегам
        // от поиска не зависит.
        _stage = Stage.Review;
        RowsList.SelectedItem = _rows.FirstOrDefault(r => r.HasOptions) ?? _rows.FirstOrDefault();
        StatusText.Text = abortMessage ?? (found > 0
            ? string.Format(T("Готово: найдены варианты для {0} из {1}. Проверьте список и нажмите «Применить»."), found, total)
            : T("Ничего не нашлось. Файлы можно переименовать по их текущим тегам или повторить поиск позже."));
        UpdateUi();
    }

    private async Task ApplyAsync()
    {
        var selected = _rows.Where(IsApplied).ToList();
        var renameOnly = RenameOnlyRows(selected);
        if (selected.Count == 0 && renameOnly.Count == 0) return;

        _stage = Stage.Applying;
        UpdateUi();

        int coverMode = GlobalCoverMode; // 0 — не трогать, 1 — добавить, если нет, 2 — заменить
        bool rename = RenameCheck.IsChecked == true;
        int written = 0;
        int failed = 0;
        var errors = new List<string>();
        var renamePaths = new List<string>();

        // Играющий трек держит файл открытым: на время записи и переименования плеер его отпускает (с плавным затуханием)
        // и возобновляет уже по новому пути.
        string? playingPath = null;
        (TimeSpan Position, bool WasPlaying)? playingSnapshot = null;

        var work = selected.Concat(renameOnly).ToList();
        var toWrite = selected.ToHashSet();

        SearchProgress.Value = 0;
        int index = 0;
        foreach (FolderRow row in work)
        {
            index++;
            StatusText.Text = string.Format(T("Обрабатываю {0} из {1}…"), index, work.Count);
            SearchProgress.Value = (double)(index - 1) / work.Count;

            try
            {
                var snapshot = await _owner.ReleaseFileForExternalWriteAsync(row.FilePath);
                if (snapshot is not null)
                {
                    playingSnapshot = snapshot;
                    playingPath = row.FilePath;
                }

                if (toWrite.Contains(row))
                {
                    Candidate candidate = row.Selected!.Candidate;
                    int rowCover = row.EffectiveCover(coverMode);
                    byte[]? cover = null;
                    if (rowCover == 2 || (rowCover == 1 && !row.HasCover))
                        cover = await FindCoverAsync(candidate, CancellationToken.None, SourcesPicker.Selected);

                    if (!row.ApplyTags && cover is null)
                    {
                        // Теги не пишем, а обложку найти не удалось: файл остаётся как есть.
                        row.SetStatus(T("Не записано: обложка не найдена"));
                    }
                    else
                    {
                        TagFields fields = row.Fields;
                        await Task.Run(() => WriteTags(row.FilePath, candidate, cover, fields));
                        written++;
                        row.SetStatus(T("Записано"));
                    }
                }

                if (rename) renamePaths.Add(row.FilePath);
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{row.FileName}: {ex.Message}");
                row.SetStatus(T("Ошибка записи"));
                Logger.Warn($"Подбор тегов для папки, запись {row.FileName}: {ex.Message}");
            }
        }

        int renamed = 0;
        IReadOnlyDictionary<string, string>? renamedPaths = null;
        if (rename && renamePaths.Count > 0)
        {
            try
            {
                FileNameNormalizer.RenameResult result = _owner.RenameTrackFilesAfterTagEdit(renamePaths);
                renamed = result.RenamedCount;
                renamedPaths = result.RenamedPaths;
                foreach (string error in result.Errors) errors.Add(error);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
                Logger.Warn($"Подбор тегов для папки, переименование: {ex.Message}");
            }
        }

        if (playingSnapshot is { } snapshotToResume && playingPath is not null)
        {
            string resumePath = renamedPaths is not null && renamedPaths.TryGetValue(playingPath, out string? newPath) ? newPath : playingPath;
            _owner.ResumeAfterExternalWrite(resumePath, snapshotToResume);
        }

        AnyChanged = written > 0 || renamed > 0;
        SearchProgress.Value = 1;

        string summary = string.Format(T("Готово: записано {0}, переименовано {1}, ошибок {2}."), written, renamed, failed);
        if (errors.Count > 0) summary += " " + string.Join(" ", errors.Take(2));
        StatusText.Text = summary;

        _stage = Stage.Done;
        UpdateUi();
    }

    // ----- Предпросмотр -----

    private void RowsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewCovers is null) return;
        if (_stage == Stage.Review) PreviewResearchButton.IsEnabled = RowsList.SelectedItem is FolderRow;
        RefreshPreview();
    }

    private static BitmapImage? Decode(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 300;
            image.StreamSource = new MemoryStream(data);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadEmbeddedCover(string path)
    {
        try
        {
            var track = AtlTrackAccess.Open(path, readPictures: true);
            return track.EmbeddedPictures.Count > 0 ? track.EmbeddedPictures[0].PictureData : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SizeText(byte[]? data)
    {
        if (data is null) return string.Empty;
        var (width, height) = ImageDimensions(data);
        return width > 0 ? $"{width}×{height}" : string.Empty;
    }

    // Показывает справа, что будет записано в выбранный трек: теги «было → станет», обе обложки и новое имя файла.
    // Обложка найденного варианта подгружается отдельно и кэшируется, поэтому листать список можно быстро.
    private async void RefreshPreview()
    {
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        CancellationToken token = _previewCts.Token;

        if (RowsList.SelectedItem is not FolderRow row || _stage == Stage.Idle || _stage == Stage.Searching)
        {
            if (RowsList.SelectedItem is not FolderRow) ClearPreview();
            return;
        }

        PreviewFileName.Text = row.DurationSeconds > 0
            ? $"{row.FileName} · {row.DurationSeconds / 60}:{row.DurationSeconds % 60:00}"
            : row.FileName;
        PreviewCovers.Visibility = Visibility.Visible;
        BuildTagPreview(row);

        SyncRowOptions(row);

        int coverMode = row.EffectiveCover(GlobalCoverMode);
        bool willWriteCover = row.IsChecked && row.Selected is not null && (coverMode == 2 || (coverMode == 1 && !row.HasCover));
        PreviewCoverNote.Visibility = Visibility.Visible;
        PreviewCoverNote.Text = row.Selected is null ? T("Нет варианта: обложка не меняется.")
            : !row.IsChecked ? T("Трек не отмечен галочкой: файл не изменится.")
            : coverMode == 0 ? T("Обложку этого трека не трогаем.")
            : coverMode == 1 && row.HasCover ? T("У трека уже есть обложка: останется она.")
            : T("Новая обложка будет записана.");

        try
        {
            // Текущая обложка из файла.
            PreviewCurrentCover.Source = null;
            PreviewCurrentHint.Text = T("загрузка…");
            if (!_currentCoverCache.TryGetValue(row.FilePath, out byte[]? currentBytes))
            {
                currentBytes = await Task.Run(() => ReadEmbeddedCover(row.FilePath), token);
                _currentCoverCache[row.FilePath] = currentBytes;
            }
            token.ThrowIfCancellationRequested();
            var currentImage = Decode(currentBytes);
            PreviewCurrentCover.Source = currentImage;
            PreviewCurrentHint.Text = currentImage is null ? T("нет обложки") : string.Empty;
            PreviewCurrentSize.Text = SizeText(currentBytes);

            // Обложка варианта.
            PreviewNewCover.Source = null;
            PreviewNewSize.Text = string.Empty;
            if (row.Selected is null)
            {
                PreviewNewHint.Text = T("нет варианта");
                return;
            }

            if (coverMode == 0)
            {
                PreviewNewHint.Text = T("не меняется");
                return;
            }

            Candidate candidate = row.Selected.Candidate;
            PreviewNewHint.Text = T("ищу…");
            var key = (candidate, SourcesPicker.Selected);
            if (!_coverCache.TryGetValue(key, out byte[]? newBytes))
            {
                newBytes = await FindCoverAsync(candidate, token, key.Item2);
                _coverCache[key] = newBytes;
            }
            token.ThrowIfCancellationRequested();

            var newImage = Decode(newBytes);
            PreviewNewCover.Source = newImage;
            PreviewNewSize.Text = SizeText(newBytes);
            PreviewNewCover.Opacity = willWriteCover ? 1.0 : 0.45;
            PreviewNewHint.Text = newImage is null ? T("обложка не найдена") : string.Empty;
            if (newImage is null && willWriteCover)
                PreviewCoverNote.Text = T("Обложка для этого варианта не найдена: останется текущая.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool _syncingRowOptions;
    private FolderRow? _queryRow;

    // Показывает в панели выбранного трека его параметры записи и, один раз на трек, подставляет запрос для повторного поиска.
    private void SyncRowOptions(FolderRow row)
    {
        _syncingRowOptions = true;
        try
        {
            PreviewOptionsPanel.Visibility = Visibility.Visible;
            PreviewApplyTagsCheck.IsChecked = row.ApplyTags;
            foreach (System.Windows.Controls.CheckBox box in PreviewFieldsPanel.Children.OfType<System.Windows.Controls.CheckBox>())
                box.IsChecked = box.Tag is string name && Enum.TryParse(name, out TagFields field) && row.Fields.HasFlag(field);
            PreviewFieldsPanel.IsEnabled = row.ApplyTags;
            PreviewCoverChoiceCombo.SelectedIndex = row.CoverChoice;
            PreviewOptionsPanel.IsEnabled = _stage == Stage.Review && row.HasOptions;

            if (!ReferenceEquals(_queryRow, row))
            {
                _queryRow = row;
                var (artist, title) = QueryFor(row);
                PreviewQueryArtist.Text = artist;
                PreviewQueryTitle.Text = title;
                PreviewResearchHint.Text = string.Empty;
            }
        }
        finally
        {
            _syncingRowOptions = false;
        }
    }

    private void RowOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingRowOptions || RowsList.SelectedItem is not FolderRow row) return;
        if (sender == PreviewApplyTagsCheck)
        {
            // Общая галочка включает все поля или выключает запись тегов совсем.
            row.Fields = PreviewApplyTagsCheck.IsChecked == true ? TagFields.All : TagFields.None;
            SyncRowOptions(row);
        }
        else if (sender is System.Windows.Controls.CheckBox { Tag: string })
        {
            TagFields fields = TagFields.None;
            foreach (System.Windows.Controls.CheckBox box in PreviewFieldsPanel.Children.OfType<System.Windows.Controls.CheckBox>())
                if (box.IsChecked == true && box.Tag is string name && Enum.TryParse(name, out TagFields field)) fields |= field;
            row.Fields = fields;
            SyncRowOptions(row);
        }

        if (PreviewCoverChoiceCombo.SelectedIndex >= 0) row.CoverChoice = PreviewCoverChoiceCombo.SelectedIndex;
    }

    private void ClearPreview()
    {
        PreviewOptionsPanel.Visibility = Visibility.Collapsed;
        PreviewFileName.Text = T("Выберите трек в списке: здесь появятся теги и обложки до и после.");
        PreviewCovers.Visibility = Visibility.Collapsed;
        PreviewCoverNote.Visibility = Visibility.Collapsed;
        PreviewTagsCaption.Visibility = Visibility.Collapsed;
        PreviewDiffPanel.Children.Clear();
        PreviewFileCaption.Visibility = PreviewNewName.Visibility = Visibility.Collapsed;
    }

    private void BuildTagPreview(FolderRow row)
    {
        PreviewDiffPanel.Children.Clear();
        PreviewTagsCaption.Visibility = Visibility.Visible;

        bool apply = row.IsChecked && row.Selected is not null && row.ApplyTags;
        Candidate? c = apply ? row.Selected!.Candidate : null;

        // Как будет записано: пустые поля варианта файл не затирают, номер трека берётся только в пустой.
        TagFields fields = row.Fields;
        string title = c is not null && fields.HasFlag(TagFields.Title) && c.Title.Trim().Length > 0 ? c.Title.Trim() : row.CurrentTitle;
        string artist = c is not null && fields.HasFlag(TagFields.Artist) && c.Artist.Trim().Length > 0 ? c.Artist.Trim() : row.CurrentArtist;
        string album = c is not null && fields.HasFlag(TagFields.Album) && c.Album.Trim().Length > 0 ? c.Album.Trim() : row.CurrentAlbum;
        int year = c is not null && fields.HasFlag(TagFields.Year) && c.Year > 0 ? c.Year : row.CurrentYear;
        int number = c is not null && fields.HasFlag(TagFields.Number) && c.TrackNumber > 0 && row.CurrentTrack == 0 ? c.TrackNumber : row.CurrentTrack;

        AddDiffLine(T("Название"), row.CurrentTitle, title);
        AddDiffLine(T("Исполнитель"), row.CurrentArtist, artist);
        AddDiffLine(T("Альбом"), row.CurrentAlbum, album);
        AddDiffLine(T("Год"), row.CurrentYear > 0 ? row.CurrentYear.ToString() : string.Empty, year > 0 ? year.ToString() : string.Empty);
        AddDiffLine(T("Номер"), row.CurrentTrack > 0 ? row.CurrentTrack.ToString() : string.Empty, number > 0 ? number.ToString() : string.Empty);

        // Имя файла по шаблону из настроек — только если включено переименование и этот трек в него попадает.
        PreviewFileCaption.Visibility = PreviewNewName.Visibility = Visibility.Collapsed;
        if (RenameCheck.IsChecked != true) return;
        bool renamed = IsApplied(row) || (RenameOthersCheck.IsChecked == true && row.CurrentArtist.Length > 0 && row.CurrentTitle.Length > 0);
        if (!renamed || artist.Length == 0 || title.Length == 0) return;

        string? newName = FileNameNormalizer.TryBuildFileName(row.FilePath, _owner.Settings.FileNameNormalizationTemplate,
            artist, title, album, number);
        if (newName is null) return;

        PreviewFileCaption.Visibility = PreviewNewName.Visibility = Visibility.Visible;
        PreviewNewName.Text = string.Equals(newName, row.FileName, StringComparison.OrdinalIgnoreCase)
            ? T("не изменится")
            : $"{row.FileName} → {newName}";
    }

    private void AddDiffLine(string label, string before, string after)
    {
        bool changed = !string.Equals(before, after, StringComparison.Ordinal);

        // У Run нет Opacity: приглушённый цвет берём из темы.
        Brush dim = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var text = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) };
        text.Inlines.Add(new System.Windows.Documents.Run(label + ": ") { Foreground = dim });

        if (!changed)
        {
            text.Inlines.Add(new System.Windows.Documents.Run(after.Length > 0 ? after : "—") { Foreground = dim });
        }
        else
        {
            text.Inlines.Add(new System.Windows.Documents.Run(before.Length > 0 ? before : "—") { Foreground = dim });
            text.Inlines.Add(new System.Windows.Documents.Run(" → "));
            text.Inlines.Add(new System.Windows.Documents.Run(after.Length > 0 ? after : "—") { FontWeight = FontWeights.SemiBold });
        }

        PreviewDiffPanel.Children.Add(text);
    }

    // Повторный поиск для одного трека сразу во всех источниках: когда автоматический выбор ошибся.
    private async void ResearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stage != Stage.Review || RowsList.SelectedItem is not FolderRow row) return;

        _researchCts?.Cancel();
        _researchCts = new CancellationTokenSource();
        CancellationToken token = _researchCts.Token;
        PreviewResearchButton.IsEnabled = false;
        PreviewResearchHint.Text = T("Ищу…");

        try
        {
            string artist = PreviewQueryArtist.Text.Trim();
            string title = PreviewQueryTitle.Text.Trim();
            if (title.Length == 0)
            {
                PreviewResearchHint.Text = T("Введите хотя бы название трека.");
                return;
            }

            // Трек, не участвовавший в общем поиске, ещё без тегов: без них сравнение и режим обложки ошиблись бы.
            if (!row.Read)
            {
                await Task.Run(() => ReadCurrentTags(row), token);
                row.NotifyRead();
            }

            SearchOutcome outcome = await SearchAsync(artist, title, string.Empty, token, SourcesPicker.Selected, queryAll: true);
            row.SetCandidates(outcome.Candidates);
            PreviewResearchHint.Text = outcome.Candidates.Count > 0
                ? string.Format(T("Найдено вариантов: {0}. Выберите нужный в списке справа от трека."), outcome.Candidates.Count)
                : outcome.FailedSources.Count > 0
                    ? string.Format(T("Ничего не нашлось. Не ответили: {0}."), string.Join(", ", outcome.FailedSources))
                    : T("Ничего не нашлось ни в одном источнике.");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            PreviewResearchHint.Text = T("Источники не ответили. Попробуйте позже.");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Подбор тегов для папки, повторный поиск: {ex.Message}");
            PreviewResearchHint.Text = T("Не удалось выполнить поиск.");
        }
        finally
        {
            PreviewResearchButton.IsEnabled = _stage == Stage.Review && RowsList.SelectedItem is FolderRow;
        }

        UpdateUi();
        RefreshPreview();
    }

    // Пишет только непустое из найденного. Номер трека берётся из релиза лишь там, где его в файле ещё нет: у переизданий он другой.
    private static void WriteTags(string path, Candidate candidate, byte[]? cover, TagFields fields)
    {
        var track = AtlTrackAccess.Open(path, readPictures: true);
        if (fields.HasFlag(TagFields.Title) && !string.IsNullOrWhiteSpace(candidate.Title)) track.Title = candidate.Title.Trim();
        if (fields.HasFlag(TagFields.Artist) && !string.IsNullOrWhiteSpace(candidate.Artist)) ArtistCredits.Write(track, candidate.Artist.Trim(), literalCommas: false);
        if (fields.HasFlag(TagFields.Album) && !string.IsNullOrWhiteSpace(candidate.Album)) track.Album = candidate.Album.Trim();
        if (fields.HasFlag(TagFields.Year) && candidate.Year > 0) track.Year = candidate.Year;
        if (fields.HasFlag(TagFields.Number) && candidate.TrackNumber > 0 && (track.TrackNumber ?? 0) == 0) track.TrackNumber = candidate.TrackNumber;

        if (cover is not null)
        {
            track.EmbeddedPictures.Clear();
            track.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(cover, ATL.PictureInfo.PIC_TYPE.Front));
        }

        if (!AtlTrackAccess.Save(track))
            throw new IOException(T("Не удалось записать теги в файл."));
    }
}
