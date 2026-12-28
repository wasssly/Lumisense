using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using WpfSlider = System.Windows.Controls.Slider;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using static Lumisense.BackgroundTask;

namespace Lumisense;

// Position — номер в полной очереди, даже если список отфильтрован.
public sealed record QueueDisplayItem(string FilePath, string DisplayName, int Position);

public partial class MainWindow : FluentWindow, IIntegrationHost, INowPlayingHost, IMiniPlayerHost, ISettingsHost
{
    private enum RepeatMode { Off, All, One }

    // Три вида плеера (контекстное меню заголовка, TitleClickArea): квадратный (без плейлиста, Width == Height), прямоугольный
    // (с плейлистом, по умолчанию) и мини-плеер (отдельное окно MiniPlayerWindow).
    private enum PlayerViewMode { Square, Rectangular, Mini }

    // Поддерживаемые расширения — используются при сканировании папок
    private static readonly string[] SupportedExtensions = AudioFormats.Extensions;

    // AudioFileReader умеет читать mp3/wav/wma и сразу даёт регулировку громкости
    private ITrackReader? _audioFile;
    private SoundTouchSampleProvider? _tempoProvider;

    // WasapiPlayer открывает поток для одного IWaveProvider, поэтому устройство создаётся заново на каждый трек; fade-out/fade-in
    // сглаживает переход, endpoint освобождается после Stop. Только Shared: системные звуки и другие приложения не блокируются.
    private IWavePlayer? _outputDevice;
    private MMDevice? _outputEndpoint;
    private readonly AudioOutputSession _audioOutputSession = new();
    private readonly AudioOutputDeviceManager _audioOutputDeviceManager = new();
    private readonly AudioOutputRecoveryCoordinator _audioOutputRecoveryCoordinator = new();
    private readonly AudioOutputRecoveryService _audioOutputRecoveryService;
    private readonly TrackExportService _trackExportService = new();
    private bool _trackExportInProgress;
    private AudioOutputEndpointMonitor? _audioOutputEndpointMonitor;
    private readonly AudioOutputDiagnostics _outputDiagnostics = new();
    private string? _pendingSystemDefaultEndpointId;
    private const int OutputRecoveryCooldownMilliseconds = 1500;
    private const int SystemDefaultEndpointDebounceMilliseconds = 180;

    // ReplayGain применяется до эквалайзера, громкость ползунка — после него (_masterVolume).
    private EqualizerSampleProvider? _equalizer;
    private ParametricEqSampleProvider? _parametricEq;
    private string? _autoEqCacheText;
    private ParametricEqProfile? _autoEqCache;
    // Измеряет уже обработанный эквалайзером сигнал для визуальной реакции Now Playing.
    private AudioLevelSampleProvider? _audioLevelMeter;
    private ChannelModeSampleProvider? _channelMode;
    private MasterVolumeSampleProvider? _masterVolume;
    private LimiterSampleProvider? _limiter;
    private GaplessSampleProvider? _gapless;
    private StereoImageSampleProvider? _stereoImage;
    private LoudnessSampleProvider? _loudness;
    // Данные для режимов подписи состояния трека (TrackStateBadgeMode), считаются один раз при загрузке трека.
    private string? _currentTrackExtensionText;
    private string? _currentTrackQualityText;
    private string? _currentTrackBitrateText;
    private string? _currentTrackSampleRateText;
    private string? _currentTrackFileSizeText;
    private SmoothFadeSampleProvider? _activeFade;
    private SmoothFadeSampleProvider? _fadingOutProvider;
    // Быстрые повторные Pause/Play не должны пересекаться с fade и состоянием WASAPI.
    private bool _playPauseTransitionInProgress;
    // Храним нечётное число кликов, сделанных во время короткого fade, чтобы не терять
    // намерение пользователя и всё равно выполнять переключения строго последовательно.
    private bool _playPausePendingToggle;

    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    // Потолок естественного прироста позиции за тик (250 мс). С запасом на скорость до 2.0x
    // и задержки планировщика; всё, что больше — перемотка, а не прозвучавший звук.
    private const double MaxNaturalTickAdvanceSeconds = 1.5;
    private readonly DispatcherTimer _playbackRatePersistenceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _systemDefaultEndpointDebounceTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(SystemDefaultEndpointDebounceMilliseconds)
    };

    // UI-настройки меняются в памяти без Save на каждое движение слайдера; checkpoint делает их устойчивыми к закрытию
    // консоли, SettingsManager пропускает неизменившийся JSON.
    private readonly DispatcherTimer _settingsCheckpointTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // Пауза объединяет быстрый ввод поиска в один запрос, фильтрация снимка идёт вне Dispatcher — иначе каждое нажатие
    // перестраивало бы раскладку тысяч ListViewItem.
    private readonly DispatcherTimer _playlistSearchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    // Discord отбрасывает обновления сверх ~5 за 20 секунд, а смена трека шлёт два: сразу и после поиска обложки.
    private static readonly TimeSpan DiscordTrackChangeMinInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DiscordSettleDelay = TimeSpan.FromMilliseconds(300);
    private readonly DispatcherTimer _discordTrackChangeTimer = new();
    private DateTime _discordTrackChangeAtUtc;
    private bool _discordTrackChangePending;
    private CancellationTokenSource? _playlistSearchCts;
    private int _playlistSearchGeneration;
    private readonly Stopwatch _playbackClock = new();

    // Множитель из ReplayGain-тегов трека (1.0 без тегов); применяется на AudioFileReader.Volume.
    private double _replayGainFactor = 1.0;
    private int _sourceBitDepth;
    private bool _sourceLossless;
    private DitherSampleProvider? _dither;
    private Color? _coverAccentColor;
    private readonly Dictionary<string, WaveformGenerator.CachedPeaks> _waveformCache = new();
    private readonly Dictionary<string, LinkedListNode<string>> _waveformCacheNodes = new();
    private readonly LinkedList<string> _waveformCacheOrder = new();
    private const int WaveformCacheLimit = 40;

    // Главная обложка 150 DIP, мини-плеер и уведомления меньше: ограничиваем декодирование UI-копии, чтобы огромные
    // embedded 4K-обложки не занимали память и не тормозили масштабирование при анимации.
    private const int ArtworkDisplayDecodePixelWidth = TrackPreparationService.ArtworkDisplayDecodePixelWidth;

    // Отменяет расчёт формы волны предыдущего трека при быстром переключении: иначе устаревший результат перезапишет волну нового.
    private CancellationTokenSource? _waveformCts;
    private readonly AudioPlaybackCoordinator _audioPlaybackCoordinator = new();
    private readonly TrackPreparationService _trackPreparationService = new();
    private CancellationTokenSource? _replayGainCts;
    // Сохраняет исходное намерение воспроизведения только на время серии отменяемых Next/Previous.
    // См. LoadAndPlay: промежуточный StopPlayback не должен превратить последний переход в Pause.
    private bool _pendingNavigationAutoPlay;
    private readonly CancellationTokenSource _lifetimeCts = new();

    // Прослушивание засчитывается, когда реально сыграна (не перемотана) половина трека (ProgressTimer_Tick); сбрасывается
    // на каждую загрузку, включая повтор того же трека (RepeatMode.One).
    private bool _halfPlayCounted;

    // Фактически прозвучавшие секунды трека: считаются по приросту позиции между тиками, скачки от перемотки не
    // учитываются, иначе перетаскивание ползунка в конец сразу засчитывало бы прослушивание.
    private double _actuallyPlayedSeconds;
    private double _lastTickPositionSeconds = -1;

    // ObservableCollection: PlaylistFoldersControl (RestoreSavedPlaylistAsync) привязан один раз и получает через
    // CollectionChanged только реально новые/удалённые папки, без пересоздания контейнеров всех папок.
    private readonly ObservableCollection<PlaylistFolder> _folders = new();

    // FileSystemWatcher шлёт несколько событий на копирование файла, поэтому объединяем их в один повторный скан после
    // короткой паузы, а не пересобираем список на каждое уведомление.
    private readonly List<FileSystemWatcher> _folderWatchers = new();
    private readonly HashSet<string> _pendingFolderRefreshPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _folderRefreshDebounceTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _isFolderRefreshInProgress;

    // Пока конструктор не перенёс SavedPlaylistFolders в _folders, сохранение пустой коллекции затёрло бы плейлист в
    // settings.json при исключении в ранней инициализации; флаг true — после восстановления или подтверждённого отсутствия групп.
    private bool _playlistRestoreCompleted;

    // Виртуальная группа "Избранное" не входит в _folders и не сохраняется: собирается из FavoritesManager перед показом
    // (RefreshPlaylistView); один экземпляр переиспользуется, чтобы не терять IsExpanded при обновлении.
    private readonly PlaylistFolder _favoritesFolder = new()
    {
        DisplayName = "Избранное",
        IsFavoritesGroup = true
    };

    // true, пока вместо плейлиста показано "Избранное" (FavoritesButton_Click/SetFavoritesViewActive): влияет на PlaylistFoldersControl
    // и на список для "Далее"/"Назад"/шафла (FlattenAll/FlattenActive).
    private bool _isFavoritesView;

    private List<string>? _allTracksCache;
    private List<string>? _activeTracksCache;
    private bool _trackCachesAreFavoritesView;
    private readonly TrackAvailabilityCache _trackAvailability = new();

    // Нефильтрованные снимки строк для текущего вида. В отличие от прежнего Binding-конвертера,
    // поиск строит из них отдельный ItemsSource и не запускает массовую смену Visibility.
    private List<object> _playlistDisplayItems = new();
    private List<object> _favoriteDisplayItems = new();

    private readonly Random _random = new();

    // true, если settings.json ещё ни разу не сохранялся (самый первый запуск) — от этого зависит стартовый вид плеера
    // (ResolveStartupViewMode); проверяется до загрузки настроек, порядок не важен.
    private readonly bool _isFirstLaunch = !SettingsManager.HasSavedSettingsFile;
    private readonly AppSettings _settings = StartupTrace.Time("settings-load", SettingsManager.Load);

    // Путь к треку, который сейчас загружен/играет. Хранится как путь, а не как индекс —
    // это позволяет треку спокойно доигрывать даже если его папку потом удалили из плейлиста.
    private string? _currentTrackPath;

    // Исходные значения до UI-fallback: нужны, чтобы при нормализации имени уже загруженного
    // трека сразу заново вывести исполнителя/название, не перезапуская AudioFileReader.
    private string? _currentTrackTaggedTitle;
    private string? _currentTrackTaggedArtist;
    private string? _currentTrackAlbum;

    private bool _isUserInteractingWithProgress;
    private bool _isSyncingProgressFromPlayback;
    private bool _isPlaying;
    private TrackUserState _trackUserState = TrackUserState.NoTrack;
    private readonly PlaybackStateMachine _playbackStateMachine = new();
    private readonly ShuffleSession _shuffleSession;

    // Очередь "Играть следующим" (см. PlaybackQueue) — временная вставка перед обычным
    // продолжением плейлиста/шаффла, см. ResolveNextTrackPathRespectingQueue.
    private readonly PlaybackQueue _playbackQueue = new();

    // Popup рендерится в отдельном визуальном дереве, где RelativeSource/DataContext-биндинги ненадёжны, поэтому очередь
    // заполняется из code-behind (как PlaybackControlPopup).
    private readonly ObservableCollection<QueueDisplayItem> _queueDisplayItems = new();
    private readonly ObservableCollection<PlaylistTrackRow> _unavailableFileRows = new();

    private bool _isMiniMode;

    // Отличает обычное свёрнутое окно от главного окна, только что открытого из мини-плеера внешней активацией: следующий клик
    // по кнопке в панели задач вернёт мини-плеер, не меняя обычное поведение «Свернуть».
    private bool _returnToMiniOnNextTaskbarMinimize;

    // Устанавливается строго на время синхронной обработки системной кнопки «Свернуть»
    // в TitleBar. Нужен, чтобы эта кнопка никогда не считалась кликом по панели задач.
    private bool _isSystemTitleBarMinimize;
    private RepeatMode _repeatMode = RepeatMode.Off;

    // Текущий вид (PlayerViewMode) и вид перед переходом в мини-режим — чтобы "развернуть" возвращал именно его,
    // а не вид по умолчанию.
    private PlayerViewMode _viewMode = PlayerViewMode.Square;
    private PlayerViewMode _preMiniViewMode = PlayerViewMode.Square;

    private const double DefaultWindowWidth = 440; // как задана ширина окна в XAML
    private double _lastNonZeroVolume = 0.3;

    private readonly MainWindowIntegrationController _integrations = new();
    private readonly DiscordRichPresenceManager _discordRichPresence = new();
    private MiniPlayerWindow? _miniPlayerWindow;
    private IslandPlayerWindow? _islandWindow;

    private SettingsWindow? _settingsWindow;
    private StatisticsWindow? _statisticsWindow;
    private readonly TrackChangeToastController _trackChangeToastController = new();
    // См. GameOverlayDetectionService — эвристика, независимая от ручной галочки настроек,
    // может временно поднять эффективное состояние режима совместимости.
    private DispatcherTimer? _gameOverlayDetectionTimer;
    private bool _autoDetectedGameOverlayActive;
    private CoverArtWindow? _coverArtWindow;
    private NowPlayingWindow? _nowPlayingWindow;

    private bool _isExiting;
    // Стартовые значения Slider из XAML не сохраняем, пока ApplySettingsOnStartup не восстановит settings.json; потом
    // изменения пользователя сохраняются асинхронно, чтобы движение ползунка не блокировало UI.
    private bool _isApplyingStartupSettings = true;
    private bool _isOpeningPlaybackControlPopup;
    // Единственный runtime-источник скорости. До завершения InitializeComponent Slider не
    // имеет права менять его: XAML всегда создаёт Slider с Value=1.0.
    private double _runtimePlaybackRate;
    private bool _playbackRateIsReady;
    private bool _isUpdatingPlaybackRateControl;

    // Обычная ширина ContentHost совпадает со стартовой шириной окна, чтобы в исходном размере интерфейс выглядел как раньше.
    private const double NormalContentMaxWidth = 440;
    private bool _isFullscreenLayout;

    // Фиксированная ширина рабочей области квадратного вида (Square): в отличие от полноэкранного режима, где она
    // подстраивается под монитор, окно здесь обычное, поэтому предел ширины фиксирован.
    private const double SquareContentMaxWidth = 560;

    // События для внешнего окна мини-плеера (MiniPlayerWindow), которое не является частью
    // этого окна и получает обновления только через них
    public event Action<string, string, Brush?>? TrackInfoChanged;
    public event Action<double, double>? ProgressChanged;
    public event Action<bool>? PlaybackStateChanged;

    // Единый независимый снимок для мини-плеера, Now Playing и будущих интеграций. Старые
    // узкие события ниже сохраняются как совместимый фасад для уже существующих подписчиков.
    public PlaybackStateStore PlaybackState { get; } = new();

    // Только для мини-плеера: у него своя кнопка повтора (MiniPlayerWindow.RepeatButton_Click), её вид должен
    // синхронно следовать режиму, как бы его ни переключили — кнопкой, в основном окне или хоткеем.
    public event Action<string>? RepeatModeChanged;

    // Аналог RepeatModeChanged для "Перемешать" (MiniPlayerSecondaryButton показывает либо повтор, либо перемешать):
    // состояние меняется откуда угодно — из основного окна, мини-плеера или хоткеем.
    public event Action<bool>? ShuffleStateChanged;

    // Отдельно от VolumeSlider_ValueChanged (тот срабатывает и при загрузке сохранённой громкости): для индикатора процентов
    // мини-плеера при изменении хоткеями/скроллом; аргумент — итоговая громкость 0..1, как VolumeSlider.Value.
    public event Action<double>? VolumeChanged;
    public event Action<AudioOutputDeviceInfo>? OutputDeviceChanged;

    private void PublishPlaybackSnapshot()
    {
        PlaybackState.Publish(new PlaybackSnapshot(
            _currentTrackPath,
            TrackTitleText.Text,
            TrackArtistText.Text,
            _isPlaying,
            CurrentPlaybackSeconds,
            CurrentTrackDurationSeconds));
    }

    private void RaiseTrackInfoChanged(string title, string artist, Brush? artBrush)
    {
        PublishPlaybackSnapshot();
        if (TrackInfoChanged is not { } handlers) return;
        foreach (Action<string, string, Brush?> handler in handlers.GetInvocationList())
        {
            long started = Stopwatch.GetTimestamp();
            handler(title, artist, artBrush);
            LogSlowSubscriber("TrackInfoChanged", handler, started);
        }
    }

    // Без разбивки по подписчикам в журнале видна только сумма, а не то, какое окно или интеграция тормозит смену трека.
    private static void LogSlowSubscriber(string eventName, Delegate handler, long started)
    {
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (ms >= 20)
            Logger.Warn($"Подписчик {eventName} занял {ms:0} мс: {handler.Method.DeclaringType?.Name}.{handler.Method.Name}");
    }

    private void RaiseProgressChanged(double currentSeconds, double totalSeconds)
    {
        PublishPlaybackSnapshot();
        if (ProgressChanged is not { } handlers) return;
        foreach (Action<double, double> handler in handlers.GetInvocationList())
        {
            long started = Stopwatch.GetTimestamp();
            handler(currentSeconds, totalSeconds);
            LogSlowSubscriber("ProgressChanged", handler, started);
        }
    }

    private void RaisePlaybackStateChanged(bool isPlaying)
    {
        ProgressMaterial.IsWaving = isPlaying;
        PlaylistRowAppearance.Instance.UpdatePlayback(isPlaying, AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Progress));
        PublishPlaybackSnapshot();
        PlaybackStateChanged?.Invoke(isPlaying);
    }

    public bool IsMiniMode => _isMiniMode;
    public AppSettings Settings => _settings;

    // Явная реализация IIntegrationHost — доступно только через ссылку на этот интерфейс, не через window.IsPlaying.
    bool IIntegrationHost.IsPlaying => _isPlaying;

    public string CurrentTitle => TrackTitleText.Text;
    public string CurrentArtist => TrackArtistText.Text;
    // Мини-плеер и уведомление получают ImageBrush, хотя главное окно рисует artwork отдельным Image ради качества
    // масштабирования; кисть создаётся один раз при смене трека, а не на каждый запрос.
    public Brush? CurrentArtBrush => _currentArtBrush;

    // Сырые байты обложки (JPEG/PNG из тега), а не Brush/BitmapImage: TrayIconManager сам декодирует их через BitmapFrame
    // для миниатюры в меню трея (TrayIconManager.SetNowPlaying), не завися от WPF-типа остального кода.
    public byte[]? CurrentAlbumArtBytes => AlbumArtIcon.Visibility == Visibility.Visible ? null : _currentAlbumArtBytes;
    public BitmapImage? CurrentAlbumArt => _currentAlbumArt;
    public double CurrentPlaybackSeconds => _audioFile is null ? 0 : CurrentPlaybackPosition().TotalSeconds;
    public double CurrentTrackDurationSeconds => _audioFile?.TotalTime.TotalSeconds ?? 0;
    public bool IsPlayingNow => _isPlaying;
    public double CurrentVolume => VolumeSlider.Value;
    public AudioLevelSampleProvider? AudioLevelMeter => _audioLevelMeter;
    private int _lastTrackChangeDirection = 1;
    public int LastTrackChangeDirection => _lastTrackChangeDirection;

    // Измеритель считает, пока он нужен хотя бы одному потребителю: окну Now Playing или острову.
    private bool _nowPlayingWantsAudioLevel, _islandWantsAudioLevel;

    public void SetAudioLevelMeterEnabled(bool enabled)
    {
        _nowPlayingWantsAudioLevel = enabled;
        ApplyAudioLevelMeterEnabled();
    }

    public void SetIslandAudioLevelWanted(bool wanted)
    {
        _islandWantsAudioLevel = wanted;
        ApplyAudioLevelMeterEnabled();
    }

    private bool AudioLevelMeterWanted => _nowPlayingWantsAudioLevel || _islandWantsAudioLevel;

    private void ApplyAudioLevelMeterEnabled()
    {
        if (_audioLevelMeter is not null) _audioLevelMeter.Enabled = AudioLevelMeterWanted;
    }

    // Для мини-плеера: узнать режим повтора сразу при открытии, до первого RepeatModeChanged (как трек и состояние
    // воспроизведения в конструкторе MiniPlayerWindow).
    public string CurrentRepeatModeName => _repeatMode.ToString();

    // Зеркальный аналог CurrentRepeatModeName для перемешивания — см. ShuffleStateChanged.
    public bool CurrentIsShuffleEnabled => _shuffleSession.IsEnabled;

    // Нужен мини-плееру для варианта "Избранное" второй кнопки (UpdateFavoriteSecondaryButtonVisual): какой трек проверять;
    // null, пока ничего не загружено (первый запуск без сохранённого трека).
    public string? CurrentTrackPath => _currentTrackPath;

    // Пути Windows нечувствительны к регистру: один и тот же файл из разных плейлистов мог не опознаться как текущий трек.
    private static bool PathEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void SettingsCheckpointTimer_Tick(object? sender, EventArgs e)
    {
        if (_isExiting) return;
        // Проба и отпечаток обходят весь плейлист: на UI-потоке это раз в секунду съедало кадры при больших библиотеках.
        FireAndForget(Task.Run(() => SettingsManager.SaveIfChangedAsync(_settings)), "SaveSettingsCheckpointAsync");
    }

    // Запуск с файлом из Проводника: восстановление плейлиста идёт в конструкторе и не должно загружать последний трек.
    private readonly bool _skipLastTrackRestore;

    public MainWindow(bool skipLastTrackRestore = false)
    {
        _skipLastTrackRestore = skipLastTrackRestore;
        StartupTrace.Mark("window-ctor-begin");
        // Field-инициализатор не может ссылаться на _random (CS0236 — нестатическое поле), поэтому здесь, а не в объявлении поля.
        _shuffleSession = new ShuffleSession(_random)
        {
            ModeProvider = () => _settings.ShuffleMode,
            PlayCountProvider = PlayCountManager.GetCount,
            FavoriteProvider = FavoritesManager.IsFavorite
        };

        // Должно быть до InitializeComponent(): SvgPathIcon читает IconPacks.Current при первом построении дерева; дальнейшую
        // смену пака применяет IconPackContext, здесь только начальное значение.
        IconPacks.Initialize(_settings.IconPack);

        // Пружинные компоненты (переключатели, списки, меню) читают «Снизить движение» из этих же настроек.
        SpringMotion.ReduceMotionCheck = area => area is null ? _settings.ReduceMotion : AccessibilityPreferences.ShouldReduceMotion(_settings, area);

        // То же самое для Icon окна (см. AppIconContext, на который биндится Icon в XAML).
        _settings.AppIcon = AppIcons.Initialize(_settings.AppIcon);
        LyricsService.ApplyExtraSourceSettings(_settings);

        // Установщик и обновление пересоздают ярлыки со значком по умолчанию (Spotlight) — возвращаем выбранный пользователем.
        if (AppIcons.Current != AppIcons.Default)
            BackgroundTask.FireAndForget(ShortcutIconSync.SyncAsync(AppIcons.Current), "ShortcutIconSync");

        _audioOutputRecoveryService = new(
            _audioOutputRecoveryCoordinator, TimeSpan.FromMilliseconds(OutputRecoveryCooldownMilliseconds));
        StartupTrace.Mark("settings-and-services");
        InitializeComponent();
        StartupTrace.Mark("initialize-component");
        AutomationNames.Set(ProgressSlider, "Позиция воспроизведения");
        AutomationNames.Set(VolumeSlider, "Громкость");
        AutomationNames.Set(PlaybackRateSlider, "Скорость воспроизведения");
        AutomationNames.Set(PlaybackPitchSlider, "Тональность");
        AutomationNames.Set(QueueSortCombo, "Сортировка очереди");
        AccessibilityPreferences.ApplyToWindow(this, _settings);
        ApplyLyricsTextAlignment();
        LyricsPanelSyncedList.ItemsSource = _mainWindowSyncedLyrics;
        _settings.Language = LocalizationService.Initialize(_settings.Language, _isFirstLaunch);
        if (_isFirstLaunch)
            SettingsManager.Save(_settings);
        LocalizationService.Apply(this);
        StartupTrace.Mark("ctor-localization");
        SetTrackUserState(TrackUserState.NoTrack);
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        SettingsIntegrityService.SizeLimitExceeded += OnSettingsSizeLimitExceeded;
        ConfigureSystemTitleBarActions();
        // В этот момент ValueChanged от XAML уже мог сработать, но был проигнорирован до
        // _playbackRateIsReady. Теперь фиксируем единственное исходное значение из JSON.
        _runtimePlaybackRate = NormalizePlaybackRate(_settings.PlaybackSpeed);
        _settings.PlaybackSpeed = _runtimePlaybackRate;
        _playbackRateIsReady = true;

        FavoritesManager.Initialize(_settings.FavoriteTracks, _settings.PinnedFavoriteTracks);
        PlayCountManager.Initialize(_settings.PlayCounts);
        TrackContextMenuActions.Instance.Initialize(_settings.DisabledTrackContextMenuActions);
        MiniPlayerContextMenuActions.Instance.Initialize(_settings.DisabledMiniPlayerContextMenuActions);
        StartGameOverlayDetectionTimer();

        if (_settings.SaveQueueBetweenRestarts)
        {
            _playbackQueue.LoadFrom(_settings.SavedQueue);
            _playbackQueue.PruneMissing();
        }
        QueueItemsList.ItemsSource = _queueDisplayItems;
        UnavailableFilesList.ItemsSource = _unavailableFileRows;
        _playbackQueue.Changed += () =>
        {
            if (_settings.SaveQueueBetweenRestarts)
                _settings.SavedQueue = _playbackQueue.Items.ToList();
            if (_playbackQueue.Count == 0) QueueSortCombo.SelectedIndex = 0;
            if (QueuePopup.IsOpen) RefreshQueueUi();
            QueueDesignRefresh();
        };

        _progressTimer.Tick += ProgressTimer_Tick;
        IsVisibleChanged += (_, _) => SyncProgressUiAfterWindowShown();
        StateChanged += (_, _) => SyncProgressUiAfterWindowShown();
        _playlistSearchDebounceTimer.Tick += PlaylistSearchDebounceTimer_Tick;
        _folderRefreshDebounceTimer.Tick += FolderRefreshDebounceTimer_Tick;
        _discordTrackChangeTimer.Tick += DiscordTrackChangeTimer_Tick;
        _hotkeyTrackStepTimer.Tick += HotkeyTrackStepTimer_Tick;
        _playbackRatePersistenceTimer.Tick += PlaybackRatePersistenceTimer_Tick;
        _settingsCheckpointTimer.Tick += SettingsCheckpointTimer_Tick;
        _systemDefaultEndpointDebounceTimer.Tick += SystemDefaultEndpointDebounceTimer_Tick;

        StartupTrace.Mark("ctor-queue-and-handlers");
        try
        {
            _audioOutputEndpointMonitor = new AudioOutputEndpointMonitor();
            _audioOutputEndpointMonitor.EndpointChanged += AudioOutputEndpointMonitor_EndpointChanged;
        }
        catch (Exception ex)
        {
            // Мониторинг endpoint — улучшение recovery, но его отсутствие не должно мешать
            // запуску плеера или штатному fallback при ошибке вывода.
            Logger.Warn($"Не удалось запустить мониторинг WASAPI-устройств: {ex.Message}");
        }

        // Rich Presence использует те же единые события, что и мини-плеер: это исключает
        // отдельный таймер, опрос UI и расхождение со сменой состояния аудиоустройства.
        TrackInfoChanged += (_, _, _) => QueueDiscordRichPresenceUpdate();
        PlaybackStateChanged += _ => QueueDiscordRichPresenceUpdate();
        ProgressChanged += (_, _) => UpdateDiscordRichPresence(force: false);
        StartupTrace.Mark("ctor-audio-monitor");
        ApplySettingsOnStartup();
        StartupTrace.Mark("ctor-apply-settings");
        _playbackRatePersistenceTimer.Start();
        _settingsCheckpointTimer.Start();
        if (_settings.ResourceWatchdogEnabled) ResourceWatchdog.Start();

        // Намеренно без await: проверка файлов и загрузка последнего трека идут в фоне, окно показывается сразу
        // (см. комментарий над RestoreSavedPlaylistAsync).
        FireAndForget(RestoreSavedPlaylistAsync(), "RestoreSavedPlaylistAsync");

        StateChanged += MainWindow_StateChanged;
        SizeChanged += MainWindow_SizeChanged;

        // Акцент применяем повторно после реальной отрисовки окна (MainWindow_Loaded): при AccentColorMode == "System" на части
        // машин часть элементов не подхватывает акцент, применённый до показа в ApplySettingsOnStartup.
        Loaded += MainWindow_Loaded;

        // Подстраховка для завершения сеанса Windows: OnClosing/OnClosed могут не успеть, а позиция трека, начатого перед
        // выключением, терялась бы до следующего автосохранения (ProgressTimer_Tick).
        System.Windows.Application.Current.SessionEnding += (_, _) => PersistPlaybackAndPlaylistState();
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        foreach (PlaylistFolder folder in _folders)
            folder.RefreshLocalizedSubtitle();
        _favoritesFolder.RefreshLocalizedSubtitle();
        UpdateTrackUserStatePresentation();
    }

    // Первый ApplyAccentColor() идёт до Show(), а WPF-UI 3.0.5 не перечитывает DynamicResource-акцент для части элементов
    // до первой отрисовки (lepoco/wpfui #965/#981): повторяем после первого Loaded и сразу отписываемся.
    private void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // Slider и Popup созданы из XAML раньше, чем применены значения из settings.json (например, 0.75): повторяем
            // после полной загрузки дерева, чтобы поздняя инициализация WPF не вернула 1.0.
            SetPlaybackRate(_settings.PlaybackSpeed, persist: false);
            if (_settings.AccentColorMode == "System") ApplyAccentColor();
        }), DispatcherPriority.Loaded);
    }

    // Полноэкранный режим включается кнопкой "Развернуть" (или двойным кликом по заголовку) — везде WindowState == Maximized,
    // его и отслеживаем.
    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        var fullscreen = WindowState == WindowState.Maximized;
        if (fullscreen != _isFullscreenLayout)
        {
            _isFullscreenLayout = fullscreen;
            ApplyFullscreenLayout(fullscreen);
        }

        // Только главный вид, восстановленный из мини-плеера внешней активацией, возвращает мини-плеер следующим сворачиванием
        // кнопкой панели задач; системная «Свернуть» исключена — она всегда оставляет обычное окно свёрнутым.
        if (WindowState == WindowState.Minimized
            && _returnToMiniOnNextTaskbarMinimize
            && !_isSystemTitleBarMinimize
            && !_isMiniMode)
        {
            _returnToMiniOnNextTaskbarMinimize = false;
            SetPlayerViewMode(PlayerViewMode.Mini);
        }
    }

    // Пересчитываем ширину ContentHost при изменении размера: иначе после растягивания квадратного окна или переноса на
    // другой монитор контент остался бы узким, с пустыми полями.
    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isLibraryView) return;

        if (_isFullscreenLayout || _viewMode == PlayerViewMode.Square)
        {
            UpdateContentMaxWidth();
            // Обложка-баннер вида «Постер» занимает всю ширину контента: при её изменении баннер пересчитывается.
            if (LayoutName == "Poster") ApplyContentScale(true);
        }

        // Расстановка новых видов считается от ширины окна, а размер обложки — ещё и от высоты.
        if (IsStudioDesign && (e.WidthChanged || e.HeightChanged))
            ApplyContentScale(_isFullscreenLayout || _viewMode == PlayerViewMode.Square);

        if (QueuePopup?.IsOpen == true) UpdateQueuePopupWidth();
    }

    private void RestoreStartupContent(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) return;
        IsVisibleChanged -= RestoreStartupContent;
        BodyGrid.Visibility = Visibility.Visible;
    }

    // EnsureHandle создаёт HWND для хоткеев, Now Playing и трея ещё до первого показа окна.
    public void StartupPresent()
    {
        new WindowInteropHelper(this).EnsureHandle();
        StartupTrace.Mark("ensure-handle");

        PlayerViewMode startupMode = ResolveStartupViewMode(out bool? legacyPlaylistVisible);
        bool startsHidden = startupMode == PlayerViewMode.Mini || _settings.StartHiddenInTray;

        // Show()+Hide() нужны ради IsLoaded (иначе иконка в трее не регистрируется); чтобы окно не мелькало, DWM не даём начать
        // композицию: backdrop None, Left/Top за экраном, Minimized, ShowActivated=false, Opacity=0. Видимому старту не нужно.
        if (!IsLoaded && startsHidden)
        {
            double originalOpacity = Opacity;
            bool originalShowActivated = ShowActivated;
            Wpf.Ui.Controls.WindowBackdropType originalBackdrop = WindowBackdropType;

            // WindowStartupLocation=Manual обязателен до Left/Top: иначе CenterScreen из XAML
            // перецентрует окно при Show(), проигнорировав координаты ниже.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            Opacity = 0;
            ShowActivated = false;
            WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.None;
            WindowState = WindowState.Minimized;
            // Заголовок прогревает шрифты WPF для острова. Тело окна измерим при разворачивании.
            BodyGrid.Visibility = Visibility.Collapsed;
            Show();
            StartupTrace.Mark("hidden-show");
            Hide();
            IsVisibleChanged += RestoreStartupContent;

            Opacity = originalOpacity;
            // Show() выше израсходовал CenterScreen из XAML, а Left/Top остались за экраном: центрируем при первом
            // настоящем показе (CenterOnFirstShowIfNeeded), когда известен фактический размер окна.
            _centerOnNextShow = true;
            // WindowState остаётся Minimized: у скрытого окна WPF не меняет состояние HWND, и Normal
            // оставил бы его свёрнутым — Show() не вывел бы окно. Разворачивает WindowState = Normal.
            ShowActivated = originalShowActivated;
            WindowBackdropType = originalBackdrop;
        }

        StartupTrace.Mark("hidden-show-hide");
        RestorePlayerViewMode(startupMode, legacyPlaylistVisible);
        StartupTrace.Mark("restore-view-mode");

        if (_settings.StartHiddenInTray)
        {
            // RestorePlayerViewMode() выше мог уже создать и показать MiniPlayerWindow
            // (EnterMiniMode вызывает Show() безусловно, не зная про эту настройку) — прячем и его.
            _miniPlayerWindow?.Hide();
            _islandWindow?.Hide();

            // Если стартовый вид — мини-плеер, EnterMiniMode уже показал значок в трее —
            // не перезатираем его повторным Show().
            if (!_isMiniMode) _integrations.Tray?.Show("Lumisense");
        }
        else if (!_isMiniMode)
        {
            Show();

            // Обычного Show() иногда недостаточно, чтобы окно оказалось поверх остальных —
            // см. ForceForeground.
            ForceForeground(this);
        }

        StartupTrace.Mark("show-and-foreground");

        // Меню значка на панели задач не нужно к моменту показа окна: пишем его, когда старт уже закончен.
        Dispatcher.BeginInvoke(new Action(RefreshTaskbarJumpList), DispatcherPriority.ContextIdle);

        // Уведомление migration не блокирует построение окна и не появляется в скрытом/мини-старте.
        // Оно срабатывает ровно раз после успешной установки Velopack MSI.
        if (IsVisible)
        {
            Dispatcher.BeginInvoke(new Action(UpdateMigrationGuard.TryShowFirstRunNotice),
                System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        FireAndForget(CheckForUpdatesOnStartupAsync(), "CheckForUpdatesOnStartupAsync");
        FireAndForget(PrefetchOutputDevicesAsync(), "PrefetchOutputDevicesAsync");

        // Обращение к пользователям: сразу после показа окна, не блокируя построение (как уведомление migration выше).
        // При скрытом старте (трей, мини-режим) ждём первого показа главного окна.
        if (!_settings.CommunityDialogDismissed)
        {
            if (IsVisible)
            {
                ScheduleCommunityDialog();
            }
            else
            {
                DependencyPropertyChangedEventHandler? onVisibleChanged = null;
                onVisibleChanged = (_, e) =>
                {
                    if (e.NewValue is not true) return;
                    IsVisibleChanged -= onVisibleChanged;
                    ScheduleCommunityDialog();
                };
                IsVisibleChanged += onVisibleChanged;
            }
        }
    }

    // Windows может не отдать фокус свежему процессу (защита от кражи фокуса, заметно при запуске с закреплённого ярлыка):
    // кратковременный Topmost поднимает окно без постоянного Topmost=true; возвращаем исходное значение Topmost, а не false.
    private static void ForceForeground(Window window)
    {
        if (window.IsActive) return;
        bool wasTopmost = window.Topmost;
        window.Topmost = true;
        window.Topmost = wasTopmost;
        window.Activate();

        // Topmost-моргание и Activate иногда оставляют окно позади чужих: SetForegroundWindow добивает, если право на foreground есть.
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero) SetForegroundWindow(handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // Клик по ярлыку запускает второй процесс, и к его сигналу окно уже потеряло фокус из-за панели задач. Недавняя потеря фокуса значит
    // «окно было впереди» (клик переключает вид), а давняя — «окно лежало позади» (клик должен поднять его, а не сворачивать).
    private const long ForegroundGraceMilliseconds = 2500;
    private long _lastDeactivatedTick = long.MinValue / 2;

    private bool _isDetachingOwnedWindows;

    // Окна, открытые из плеера (настройки, статистика, подбор тегов), принадлежат главному окну, а принадлежащее окно Windows всегда
    // держит над владельцем: клик по значку на панели задач не мог поднять плеер над ними. Когда плеер активируют, такие окна
    // становятся самостоятельными, и плеер поднимается над ними как обычное окно.
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_isDetachingOwnedWindows || !IsEnabled || _isMiniMode) return;

        // Открытый модальный диалог выключает владельца: его не трогаем.
        var owned = OwnedWindows.Cast<Window>().Where(w => w.IsVisible && w.IsEnabled && w is not MiniPlayerWindow).ToList();
        if (owned.Count == 0) return;

        _isDetachingOwnedWindows = true;
        try
        {
            foreach (Window window in owned)
            {
                try
                {
                    window.Owner = null;
                }
                catch (InvalidOperationException)
                {
                    // Окно показано как диалог: владельца сменить нельзя, оно остаётся над плеером.
                }
            }

            ForceForeground(this);
        }
        finally
        {
            _isDetachingOwnedWindows = false;
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        _lastDeactivatedTick = Environment.TickCount64;
        base.OnDeactivated(e);
    }

    // Прогрев layout окна заранее (был WarmUpMainWindowLayout) убран: он переносил блокирующую работу с клика на старт;
    // первый разворот из мини-режима на большой библиотеке может занять время.

    // Окно настроек показывает список устройств вывода из кэша; чтение имён endpoint (COM) делаем заранее, когда старт уже закончен.
    private async System.Threading.Tasks.Task PrefetchOutputDevicesAsync()
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromSeconds(6), _lifetimeCts.Token);
            if (_isExiting) return;

            await AudioOutputDeviceService.TryGetAvailableDevicesAsync();
        }
        catch (System.OperationCanceledException)
        {
            // Выход из приложения: прогревать больше нечего.
        }
    }

    // Тихая проверка на старте: в фоне и с задержкой, чтобы не отвлекать ресурсы от загрузки плейлиста/обложки; не показывает
    // диалог для версии, отклонённой кнопкой "Позже" (SkippedUpdateVersion). Сбой повторяется через 30 с и 5 мин
    // (StartupUpdateCheck); если проверки не удаются больше недели, раз в сутки подсказываем канал Telegram (UpdateCheckHealth).
    private async System.Threading.Tasks.Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromSeconds(3), _lifetimeCts.Token);
            if (_isExiting) return;

            var result = await StartupUpdateCheck.RunAsync(
                UpdateChecker.CheckAsync, StartupUpdateCheck.RetryDelays, System.Threading.Tasks.Task.Delay, _lifetimeCts.Token);
            if (_isExiting) return;

            RecordStartupUpdateCheckOutcome(result);
            if (result.Status == UpdateCheckStatus.Error)
            {
                ShowUpdateCheckFailureHintIfNeeded();
                return;
            }

            if (result.Status != UpdateCheckStatus.UpdateAvailable) return;
            if (result.LatestVersion != null && result.LatestVersion == _settings.SkippedUpdateVersion) return;

            // Старт в трее или мини-режиме: окно ещё не показано, и раньше диалог молча пропускался без повторной
            // попытки (у EXE-копий это единственный автоматический способ узнать о версии). Теперь ждём, пока окно
            // впервые станет видимым, и показываем диалог тогда; при закрытии приложения ожидание отменяется.
            if (!IsVisible)
                await WaitUntilVisibleAsync(_lifetimeCts.Token);
            if (_isExiting || !IsVisible) return;
            var dialog = new UpdateAvailableWindow(result, _settings);
            // Owner можно ставить только на уже показанное окно (актуально, если старт был в
            // мини-режиме — см. StartupPresent, тогда IsVisible всё ещё false).
            if (IsVisible) dialog.Owner = this;
            dialog.ShowDialog();
        }
        catch (OperationCanceledException)
        {
            // Нормальный путь при закрытии окна.
        }
        catch
        {
            // Фоновая необязательная проверка — молча игнорируем любые сбои
        }
    }

    // Ждёт, пока окно впервые станет видимым; продолжение выполняется в UI-потоке, откуда ожидание и начато.
    private async System.Threading.Tasks.Task WaitUntilVisibleAsync(CancellationToken cancellationToken)
    {
        if (IsVisible) return;

        var visible = new System.Threading.Tasks.TaskCompletionSource(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        DependencyPropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.NewValue is true) visible.TrySetResult();
        };

        IsVisibleChanged += handler;
        try
        {
            await visible.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            IsVisibleChanged -= handler;
        }
    }

    private void ScheduleCommunityDialog() =>
        Dispatcher.BeginInvoke(new Action(ShowCommunityDialogIfNeeded), System.Windows.Threading.DispatcherPriority.ContextIdle);

    // Показывается при каждом запуске, пока пользователь не отметит «Не показывать».
    private void ShowCommunityDialogIfNeeded()
    {
        if (_settings.CommunityDialogDismissed || _isExiting || !IsVisible) return;

        try
        {
            var dialog = new CommunityDialog(this);
            dialog.ShowDialog();
            if (!dialog.ShouldStopShowing) return;

            _settings.CommunityDialogDismissed = true;
            FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось показать окно-обращение", ex);
        }
    }

    private void RecordStartupUpdateCheckOutcome(UpdateCheckResult result)
    {
        string now = UpdateCheckHealth.Format(DateTime.UtcNow);
        if (result.Status == UpdateCheckStatus.Error)
        {
            _settings.UpdateCheckFailingSinceUtc ??= now;
        }
        else
        {
            _settings.LastSuccessfulUpdateCheckUtc = now;
            _settings.UpdateCheckFailingSinceUtc = null;
        }

        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    // Не навязчиво: только когда проверки не удаются больше недели, не чаще раза в сутки и только при видимом окне.
    private void ShowUpdateCheckFailureHintIfNeeded()
    {
        DateTime now = DateTime.UtcNow;
        if (!UpdateCheckHealth.ShouldShowFailureHint(now,
                UpdateCheckHealth.Parse(_settings.UpdateCheckFailingSinceUtc),
                UpdateCheckHealth.Parse(_settings.UpdateCheckHintShownUtc)))
            return;
        if (_isExiting || !IsVisible) return;

        _settings.UpdateCheckHintShownUtc = UpdateCheckHealth.Format(now);
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");

        DateTime? lastSuccess = UpdateCheckHealth.Parse(_settings.LastSuccessfulUpdateCheckUtc);
        string lastSuccessText = lastSuccess is { } success
            ? success.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture)
            : "—";
        string message = string.Format(
            LocalizationService.Translate("Не удаётся проверить обновления уже больше недели (последняя успешная проверка: {0}).\n\nЕсли GitHub у вас недоступен, новые версии можно скачать в Telegram-канале {1}. Открыть канал?"),
            lastSuccessText, UpdateCheckHealth.TelegramChannelName);
        if (LocalizedMessageBox.Show(
                this,
                message,
                LocalizationService.Translate("Проверка обновлений"),
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(UpdateCheckHealth.TelegramChannelUrl) { UseShellExecute = true });
        }
        catch
        {
            // Нет браузера по умолчанию — не критично, просто ничего не открылось.
        }
    }

    // Плейлист хранится по группам, а воспроизведение работает с путями файлов, поэтому "плоские" списки считаем на лету
    // из групп (их размер не влияет на производительность заметно).

    // Пока открыт виртуальный плейлист "Избранное" (SetFavoritesViewActive), "Далее"/"Назад"/шафл и автопереход листают именно его,
    // поэтому обе "плоские" версии, от которых зависит навигация, подменяются списком избранного.
    private List<string> FlattenAll()
    {
        if (_allTracksCache != null && _trackCachesAreFavoritesView == _isFavoritesView)
            return _allTracksCache;

        _trackCachesAreFavoritesView = _isFavoritesView;
        _allTracksCache = _isFavoritesView
            ? FavoritesManager.GetAll()
            : _folders.SelectMany(f => f.Tracks).ToList();
        return _allTracksCache;
    }

    private List<string> FlattenActive()
    {
        if (_activeTracksCache != null && _trackCachesAreFavoritesView == _isFavoritesView)
            return _activeTracksCache;

        _trackCachesAreFavoritesView = _isFavoritesView;
        _activeTracksCache = _isFavoritesView
            ? FavoritesManager.GetAll()
            : _folders.Where(f => f.IsEnabled).SelectMany(f => f.Tracks).ToList();
        return _activeTracksCache;
    }

    private string? GetCurrentTrackPath() => _currentTrackPath;

    // Восстанавливает плейлист и последний трек; звук стартует, только если прошлый сеанс играл и автозапуск не запрещён.
    // Без File.Exists по каждому треку (давал "чёрный экран"): устаревшие записи убирает VerifyTrackExistenceInBackgroundAsync.
    private System.Threading.Tasks.Task RestoreSavedPlaylistAsync()
    {
        if (_settings.SavedPlaylistFolders.Count == 0)
        {
            _shuffleSession.RestoreFrom(_settings, [], null);
            _playlistRestoreCompleted = true;
            StartFolderWatchers();
            return System.Threading.Tasks.Task.CompletedTask;
        }

        try
        {
            var foldersThatWereNonEmpty = new HashSet<PlaylistFolder>();

            foreach (var saved in _settings.SavedPlaylistFolders)
            {
                var folder = new PlaylistFolder
                {
                    SourcePath = saved.SourcePath,
                    DisplayName = saved.DisplayName,
                    IsEnabled = saved.IsEnabled,
                    IsLooseFilesBucket = saved.IsLooseFilesBucket,
                    IsExpanded = saved.IsExpanded
                };
                if (saved.Tracks.Count > 0) foldersThatWereNonEmpty.Add(folder);

                folder.Tracks.AddRange(saved.Tracks);
                folder.LoadExcluded(saved.ExcludedTracks ?? new List<string>());
                _folders.Add(folder);
            }

            RefreshPlaylistView();
            RestoreShuffleSessionState();
            _playlistRestoreCompleted = true;
            StartFolderWatchers();
            QueueAllFolderRefreshes();

            // Fire-and-forget — удаление устаревших записей не должно задерживать ни показ
            // плейлиста (уже показан), ни загрузку последнего трека чуть ниже.
            FireAndForget(VerifyTrackExistenceInBackgroundAsync(foldersThatWereNonEmpty), "VerifyTrackExistenceInBackgroundAsync");

            if (_folders.Count == 0) return System.Threading.Tasks.Task.CompletedTask;
            if (string.IsNullOrEmpty(_settings.LastTrackPath)) return System.Threading.Tasks.Task.CompletedTask;
            // Запуск с файлом из Проводника: последний трек не загружаем, иначе он конкурировал бы с открываемым файлом.
            if (_skipLastTrackRestore) return System.Threading.Tasks.Task.CompletedTask;

            var all = FlattenAll();
            if (!all.Contains(_settings.LastTrackPath)) return System.Threading.Tasks.Task.CompletedTask;

            bool resumePlayback = _settings.WasPlayingOnClose && !_settings.NeverAutoPlayLastTrackOnStartup;
            LoadAndPlay(_settings.LastTrackPath, autoPlay: resumePlayback,
                startPosition: TimeSpan.FromSeconds(Math.Max(_settings.LastPositionSeconds, 0)),
                albumArtDirection: AlbumArtTransitionDirection.None,
                changeOrigin: TrackChangeOrigin.SessionRestore);
        }
        catch (Exception ex)
        {
            // Сохраняем исходные данные settings.json нетронутыми: при следующем запуске
            // восстановление можно повторить, а не закрепить пустой список на диске.
            Logger.Error("Не удалось восстановить сохранённый плейлист", ex);
        }

        return System.Threading.Tasks.Task.CompletedTask;
    }

    // Результат фонового обхода нужен и баннеру: повторный File.Exists для каждой строки задерживал первый кадр.
    private async System.Threading.Tasks.Task VerifyTrackExistenceInBackgroundAsync(HashSet<PlaylistFolder> foldersThatWereNonEmpty)
    {
        var foldersToCheck = _folders.ToList();
        var display = _playlistDisplayItems;
        var unavailable = new HashSet<string>(PlaylistPaths.Comparer);
        bool anyChanged = false;
        bool folderWasRemoved = false;

        foreach (var folder in foldersToCheck)
        {
            if (!_folders.Contains(folder)) continue; // папку могли успеть удалить, пока проверяли предыдущую

            var tracksSnapshot = folder.Tracks.ToList();
            if (tracksSnapshot.Count == 0) continue;

            // Файл в недоступной папке (отключённый диск или сетевой ресурс) не удаляем: запись остаётся с пометкой «Файл недоступен».
            var missing = await System.Threading.Tasks.Task.Run(() =>
                tracksSnapshot.AsParallel()
                    .Where(path => !File.Exists(path))
                    .Select(path => (Path: path, Remove: Directory.Exists(Path.GetDirectoryName(path))))
                    .ToList(), _lifetimeCts.Token);

            if (_isExiting) return;
            if (missing.Count == 0 || !_folders.Contains(folder) || _isExiting) continue;

            foreach (var (path, remove) in missing)
            {
                if (remove) anyChanged |= folder.Tracks.Remove(path);
                else unavailable.Add(path);
            }

            // Была непустой, а теперь опустела (все файлы удалены) — убираем саму папку, а не оставляем пустой заголовок
            // (см. foldersThatWereNonEmpty в RestoreSavedPlaylistAsync).
            if (folder.Tracks.Count == 0 && foldersThatWereNonEmpty.Contains(folder))
            {
                _folders.Remove(folder);
                folderWasRemoved = true;
            }
        }

        // folder.Tracks не является источником плоского списка PlaylistFoldersControl (PlaylistTrackRow): точечные изменения
        // не отражаются в нём, нужен один пересбор в конце, и только если что-то изменилось.
        if (anyChanged) RefreshPlaylistView();
        else if (!_isExiting && ReferenceEquals(display, _playlistDisplayItems))
        {
            var favorites = FavoritesManager.GetAll().ToArray();
            await System.Threading.Tasks.Task.Run(() => unavailable.UnionWith(favorites.Where(path => !File.Exists(path))));
            // Пока шёл обход, пользователь мог заменить плейлист и уже получить более свежий баннер.
            if (!_isExiting && ReferenceEquals(display, _playlistDisplayItems))
                RefreshUnavailableFilesBanner(unavailable);
        }
        if (folderWasRemoved) StartFolderWatchers();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        ApplyPlaybackProcessPriority();
        _integrations.InitializeMediaHotKeys(this);
        _integrations.InitializeNowPlayingIntegration(this);
        _integrations.InitializeTrayIcon(this);
    }

    // WPF-UI отдаёт клик по кнопке сворачивания в MinimizeActionOverride; не полагаемся на поведение TitleBar: «Свернуть» уводит главное
    // окно только в панель задач, а в мини-плеер — лишь отдельная кнопка/пункт вида или повторная активация ярлыка.
    private void ConfigureSystemTitleBarActions()
    {
        AppTitleBar.MinimizeActionOverride = (_, window) =>
        {
            _isSystemTitleBarMinimize = true;
            // Пользователь явно выбрал обычное сворачивание, поэтому одноразовый маршрут
            // возврата в мини-плеер больше не должен срабатывать позже.
            _returnToMiniOnNextTaskbarMinimize = false;
            try
            {
                window.SetCurrentValue(Window.WindowStateProperty, WindowState.Minimized);
            }
            finally
            {
                _isSystemTitleBarMinimize = false;
            }
        };
    }

    // Явная реализация IIntegrationHost — доступ только через ссылку на интерфейс.
    void IIntegrationHost.RestoreFromTray() => RestoreFromTray();

    private void RestoreFromTray()
    {
        // Базовый NotifyIconService после OnLeftClick сам делает WindowState=Normal и Show(): у скрытого Minimized-окна это
        // рассинхронизирует WindowState и HWND (окно только в панели задач), поэтому разворачиваем до него.
        if (!IsVisible && Dispatcher.CheckAccess())
        {
            Show();
            WindowState = WindowState.Normal;
            CenterOnFirstShowIfNeeded();
        }

        Dispatcher.BeginInvoke(() =>
        {
            // Если активен мини-плеер, главное окно скрыто (EnterMiniMode): обычный Show() показал бы его поверх мини-плеера, поэтому
            // разворачиваем тем же путём, что кнопка "развернуть" мини-плеера (он закрывается, основное окно поднимается).
            if (_isMiniMode)
            {
                ExitMiniMode();
                return;
            }

            Show();
            WindowState = WindowState.Normal;
            CenterOnFirstShowIfNeeded();
            SyncPlaylistToCurrentTrackAfterShow();
            ForceForeground(this);
            _integrations.Tray?.Hide();
        });
    }

    void IIntegrationHost.ExitApplicationCompletely() => ExitApplicationCompletely();

    private void ExitApplicationCompletely()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isExiting = true;
            Close();
        });
    }

    // Из App при повторном запуске ярлыка (App.OnStartup/WaitForToggleSignal): в отличие от RestoreFromTray это переключение —
    // мини-плеер → обычное окно, видимое окно → мини-плеер; скрытое в трее или свёрнутое лишь восстанавливается, без мини-режима.
    public void ToggleMiniOrMainFromExternalActivation()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isMiniMode)
            {
                ExitMiniMode(returnToMiniOnNextTaskbarMinimize: true);
                return;
            }

            if (Visibility != Visibility.Visible || WindowState == WindowState.Minimized)
            {
                if (Visibility != Visibility.Visible)
                    Show();

                WindowState = WindowState.Normal;
                CenterOnFirstShowIfNeeded();
                SyncPlaylistToCurrentTrackAfterShow();
                ForceForeground(this);
                _integrations.Tray?.Hide();
                return;
            }

            bool wasForeground = IsActive || Environment.TickCount64 - _lastDeactivatedTick < ForegroundGraceMilliseconds;
            if (!wasForeground)
            {
                ForceForeground(this);
                return;
            }

            SetPlayerViewModeByName("Mini");
        });
    }

    private void ApplySettingsOnStartup()
    {
        _isApplyingStartupSettings = true;
        UpdateChannel.IncludeBeta = _settings.IncludeBetaUpdates;
        try
        {
            ApplicationThemeManager.Apply(_settings.IsLightThemeResolved() ? ApplicationTheme.Light : ApplicationTheme.Dark);
            ApplyAccentColor();
            ApplyWindowBackdrop();
            ApplyProgressBarStyle();
            ApplySliderStyle();
            ApplyToggleStyle();
            ApplyCardStyle();

            if (_settings.AlwaysOnTop)
                Topmost = true;

            if (_settings.RememberVolume)
                VolumeSlider.Value = Math.Clamp(_settings.SavedVolume, 0.0, 1.0);

            SetPlaybackRate(_settings.PlaybackSpeed, persist: false);
            PlaybackPitchSlider.Value = Math.Clamp(_settings.PlaybackPitchSemitones, -12.0, 12.0);
            PlaybackPitchValueText.Text = FormatPlaybackPitch(PlaybackPitchSlider.Value);
            ApplyPlaybackPitchLive(PlaybackPitchSlider.Value);

            // На старте состояние кнопки шаффла нужно применить без очистки истории: сама
            // история будет отфильтрована и восстановлена после загрузки плейлиста.
            SetShuffleEnabled(_settings.IsShuffleEnabled, resetSessionHistory: false);
            SetRepeatMode(Enum.TryParse<RepeatMode>(_settings.RepeatMode, out var savedRepeatMode)
                ? savedRepeatMode
                : RepeatMode.Off);
        }
        finally
        {
            _isApplyingStartupSettings = false;
        }
    }

    // Вид полосы воспроизведения (AppSettings.ProgressBarStyle): на старте и из окна настроек на открытом плеере; ProgressSlider
    // всегда остаётся источником позиции/перемотки, переключается только видимое (см. MainWindow.xaml, ProgressWaveform).
    public void ApplyProgressBarStyle()
    {
        bool isWaveform = _settings.ProgressBarStyle == "Waveform";
        bool isMaterial = _settings.ProgressBarStyle == "Material";

        // Вид самого ползунка полосы задаётся только этой настройкой, а не общим «Видом ползунков».
        SliderAppearance.SetOverride(ProgressSlider, _settings.ProgressBarStyle == "MaterialSlider");

        ProgressSlider.Visibility = isWaveform || isMaterial ? Visibility.Collapsed : Visibility.Visible;
        ProgressWaveform.Visibility = isWaveform ? Visibility.Visible : Visibility.Collapsed;
        ProgressMaterial.Visibility = isMaterial ? Visibility.Visible : Visibility.Collapsed;
        ProgressMaterial.IsAnimationEnabled = !AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Progress);
        ProgressMaterial.IsWaving = _isPlaying;

        _nowPlayingWindow?.ApplyProgressBarStyle();
        ApplyProgressAppearance();

        if (isWaveform)
            FireAndForget(EnsureWaveformForCurrentTrackAsync(), "EnsureWaveformForCurrentTrackAsync");
    }

    // Вид всех Slider (AppSettings.SliderStyle): шаблоны подписаны на SliderAppearance, поэтому открытые окна обновляются сами.
    public void ApplySliderStyle() => SliderAppearance.Instance.Apply(_settings.SliderStyle);

    public void ApplyToggleStyle() => ToggleAppearance.Instance.Apply(_settings.ToggleStyle);

    public void ApplyCardStyle() => CardAppearance.Instance.Apply(_settings.CardStyle);

    // Считает (или берёт из кэша) волну загруженного трека: из LoadAndPlay при режиме "Waveform" и из ApplyProgressBarStyle
    // при переключении на него на уже играющем треке.
    private async Task EnsureWaveformForCurrentTrackAsync(Task<WaveformGenerator.CachedPeaks?>? combined = null)
    {
        string? filePath = _currentTrackPath;
        _waveformCts?.Cancel();

        if (filePath == null)
        {
            ProgressWaveform.Peaks = null;
            _waveformCts = null;
            return;
        }

        _waveformCache.TryGetValue(filePath, out var cached);
        // Пока считаем — показываем заглушку, а не форму волны предыдущего трека.
        ProgressWaveform.Peaks = null;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _waveformCts = cts;

        try
        {
            var result = await WaveformGenerator.ResolveAsync(filePath, cached, combined, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // Защита от устаревшего результата даже при изменении pipeline в будущем.
            if (!PathEquals(_currentTrackPath, filePath) || !ReferenceEquals(_waveformCts, cts)) return;

            if (result != null)
            {
                _waveformCache[filePath] = result;
                TouchWaveformCache(filePath);
                while (_waveformCacheOrder.Count > WaveformCacheLimit)
                {
                    string evicted = _waveformCacheOrder.First!.Value;
                    _waveformCacheOrder.RemoveFirst();
                    _waveformCacheNodes.Remove(evicted);
                    _waveformCache.Remove(evicted);
                }
            }
            ProgressWaveform.Peaks = result?.Values;
            _settingsWindow?.RefreshProgressPreview();
        }
        catch (OperationCanceledException)
        {
            // Новый трек или shutdown отменил расчёт; результат больше не нужен.
        }
        catch (Exception ex)
        {
            Logger.Error($"Не удалось построить waveform для файла: {filePath}", ex);
        }
        finally
        {
            if (ReferenceEquals(_waveformCts, cts)) _waveformCts = null;
            cts.Dispose();
        }
    }

    // Вызывается и при cache hit, иначе часто переслушиваемый трек вытеснялся бы как в FIFO.
    private void TouchWaveformCache(string filePath)
    {
        if (_waveformCacheNodes.TryGetValue(filePath, out var node))
            _waveformCacheOrder.Remove(node);

        _waveformCacheNodes[filePath] = _waveformCacheOrder.AddLast(filePath);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowSettingsWindow();

    private void StatisticsButton_Click(object sender, RoutedEventArgs e) => ShowStatisticsWindow();

    // Окно статистики (или уже открытое, как ShowSettingsWindow) — отдельное, не страница настроек: данные строятся асинхронно
    // (чтение тегов, StatisticsWindow.LoadAsync) и логически не относятся к настройкам.
    public void ShowStatisticsWindow()
    {
        if (_statisticsWindow == null)
        {
            _statisticsWindow = new StatisticsWindow(_settings);
            _statisticsWindow.Closed += (_, _) => _statisticsWindow = null;
            _statisticsWindow.Show();
        }
        else
        {
            _statisticsWindow.Activate();
        }
    }

    // Открывает окно настроек (или активирует уже открытое); отдельный публичный метод, чтобы вызывать его не только по кнопке —
    // например, при закрытии списка изменений (ShowChangelogWindow).
    public void ShowSettingsWindow(string? section = null)
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_settings, this, section);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            // Остров не берёт фокус, и окно, открытое из его меню, иначе остаётся под чужими окнами.
            ForceForeground(_settingsWindow);
        }
        else
        {
            // Окно уже открыто или спрятано после закрытия (см. SettingsWindow.OnClosing), возможно на другой странице
            // (например, "Мини-плеер" из меню мини-плеера): переключаем страницу и на существующем окне, а не только при создании.
            _settingsWindow.ShowAgain(section);
            ForceForeground(_settingsWindow);
        }
    }

    private ChangelogWindow? _changelogWindow;

    // Список изменений и настройки не открыты одновременно: открытие списка закрывает настройки, закрытие — открывает их
    // заново (вызывается из SettingsWindow.ChangelogButton_Click). Без Owner: окно с владельцем всегда поверх него,
    // и главное окно нельзя было вывести выше списка; при выходе список закрывается явно (OnClosed).
    public void ShowChangelogWindow()
    {
        if (_changelogWindow == null)
        {
            _changelogWindow = new ChangelogWindow(_settings);
            _changelogWindow.Closed += (_, _) =>
            {
                _changelogWindow = null;
                if (!_isExiting) ShowSettingsWindow("About");
            };
            _changelogWindow.Show();
        }
        else
        {
            _changelogWindow.Activate();
        }

        _settingsWindow?.Close();
    }

    // Now Playing разворачивается на весь экран и заменяет главное окно: пока он открыт, главное окно скрыто (иначе оно оставалось
    // бы за ним и появлялось при переключении окон или на соседнем мониторе), а после закрытия возвращается на прежнее место.
    private bool _mainHiddenForNowPlaying;

    public void ShowNowPlayingWindow()
    {
        if (_nowPlayingWindow is null)
        {
            if (IsVisible && !_isMiniMode && WindowState != WindowState.Minimized)
            {
                Hide();
                _mainHiddenForNowPlaying = true;
            }

            _nowPlayingWindow = new NowPlayingWindow(this);
            _nowPlayingWindow.Closed += (_, _) =>
            {
                _nowPlayingWindow = null;
                _islandWindow?.SetNowPlayingOpen(false);
                RestoreMainWindowAfterNowPlaying();
            };
            _nowPlayingWindow.Show();
            _nowPlayingWindow.BringToFront();
            _islandWindow?.SetNowPlayingOpen(true);
        }
        else
        {
            _nowPlayingWindow.BringToFront();
        }
    }

    private void RestoreMainWindowAfterNowPlaying()
    {
        if (!_mainHiddenForNowPlaying) return;

        _mainHiddenForNowPlaying = false;

        // При выходе из приложения окно не возвращается; в мини-режиме главное окно и должно оставаться скрытым.
        if (_isExiting || _isMiniMode || IsVisible) return;

        Show();
        SyncPlaylistToCurrentTrackAfterShow();
        Activate();
    }

    private void ShowNowPlayingMenuItem_Click(object sender, RoutedEventArgs e) => ShowNowPlayingWindow();

    private bool _isPlaylistVisible = true;
    private double _heightBeforeHidingPlaylist;

    // 680 — как задан MinHeight окна в XAML; новому виду (крупнее обложка) нужен запас, иначе плейлист сжимается.
    private double MinHeightWithPlaylist => IsClassicLayout ? 720 : 680;

    // Квадратный вид использует крупный стиль (ApplyContentScale): без запаса сверх MinHeightWithPlaylist всё, что не влезло
    // в 680px, отнимало бы место у плейлиста вплоть до его исчезновения; запас оставляет видимыми несколько треков.
    private double SquareMinHeightWithPlaylist => IsClassicLayout ? 900 : 860;

    public bool IsTrackContextMenuActionDisabled(string actionId) =>
        TrackContextMenuActions.Instance.IsDisabled(actionId);

    // Изменение тут же поднимает Epoch у TrackContextMenuActions.Instance, поэтому даже
    // созданные строки плейлиста пересчитывают Visibility без пересборки всего списка.
    public void SetTrackContextMenuActionDisabled(string actionId, bool disabled)
    {
        TrackContextMenuActions.Instance.SetDisabled(actionId, disabled);
        _settings.DisabledTrackContextMenuActions = TrackContextMenuActions.Instance.GetDisabledActionIds();
    }

    public bool IsMiniPlayerContextMenuActionDisabled(string actionId) =>
        MiniPlayerContextMenuActions.Instance.IsDisabled(actionId);

    // Epoch поднимается сразу, уже открытое (или следующее открытое) контекстное меню
    // мини-плеера пересчитывает Visibility без пересборки MiniPlayerWindow.
    public void SetMiniPlayerContextMenuActionDisabled(string actionId, bool disabled)
    {
        MiniPlayerContextMenuActions.Instance.SetDisabled(actionId, disabled);
        _settings.DisabledMiniPlayerContextMenuActions = MiniPlayerContextMenuActions.Instance.GetDisabledActionIds();
    }

    // Ctrl+Z на уровне окна: фокус между удалением и отменой мог уйти куда угодно; в текстовом поле не перехватываем —
    // там это отмена ввода.
    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F11)
        {
            ShowNowPlayingWindow();
            e.Handled = true;
            return;
        }

        bool isCtrl = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control);
        if (!isCtrl || e.Key != System.Windows.Input.Key.Z) return;
        if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (_playlistDeleteUndoStack.Count == 0) return;

        e.Handled = true;
        _playlistDeleteUndoStack.Pop().Invoke();
    }

    private void CheckUnavailableFilesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        List<string> unavailablePaths = GetUnavailablePlaylistPaths();

        if (unavailablePaths.Count == 0)
        {
            LocalizedMessageBox.Show(
                this,
                LocalizationService.Translate("Все файлы плейлиста доступны."),
                LocalizationService.Translate("Недоступные файлы"),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        string message = string.Format(
            LocalizationService.Translate("Недоступных файлов: {0}\n\nУбрать все такие записи из плейлиста и избранного?"),
            unavailablePaths.Count);
        if (LocalizedMessageBox.Show(
                this,
                message,
                LocalizationService.Translate("Недоступные файлы"),
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
        {
            return;
        }

        RemoveUnavailableEntries(unavailablePaths);
    }

    // Убирает записи с этими путями из плейлиста, избранного и очереди (файлов на диске это не касается).
    private void RemoveUnavailableEntries(IReadOnlyCollection<string> paths)
    {
        var toRemove = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (PlaylistFolder folder in _folders)
            folder.Tracks.RemoveAll(toRemove.Contains);

        foreach (string missingFavorite in FavoritesManager.GetAll().Where(toRemove.Contains).ToList())
            FavoritesManager.SetFavorite(missingFavorite, false);

        _playbackQueue.PruneMissing();
        RefreshPlaylistView();
        if (_isFavoritesView) RefreshFavoritesTrackList();
    }

    private void FindDuplicatesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var paths = _folders
            .Where(folder => !folder.IsFavoritesGroup)
            .SelectMany(folder => folder.Tracks)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count < 2)
        {
            LocalizedMessageBox.Show(
                this,
                LocalizationService.Translate("В плейлисте мало треков для поиска дубликатов."),
                LocalizationService.Translate("Поиск дубликатов"),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
            return;
        }

        // Окно не модальное: поиск идёт в фоне, а плеер остаётся доступным.
        new DuplicatesWindow(this, paths).Show();
    }

    private void BrowseLibraryMenuItem_Click(object sender, RoutedEventArgs e) => EnterLibraryView();

    // «Играть» из библиотеки: первый трек стартует сразу, остальные становятся очередью «Играть следующим».
    internal void PlayAlbumFromLibrary(IReadOnlyList<string> paths, bool continueCurrent = false)
    {
        if (paths.Count == 0) return;

        string? resumePath = continueCurrent && _audioFile != null ? _currentTrackPath : null;
        if (_playbackQueue.PrepareAlbum(paths, resumePath))
        {
            if (!_isPlaying) FireAndForget(TogglePlaybackAsync(), nameof(TogglePlaybackAsync));
            return;
        }

        LoadAndPlay(paths[0]);
    }

    internal void QueueFromLibrary(IEnumerable<string> paths, bool next)
    {
        if (next) _playbackQueue.PlayNext(paths);
        else _playbackQueue.AddToEnd(paths);
    }

    internal void ToggleFavoriteFromLibrary(string path) => ToggleFavoriteAndRefresh(path);

    internal string? CurrentTrackPathForDialogs => _currentTrackPath;

    // Файлы уже ушли в корзину: убираем их из всех плейлистов и избранного, как при удалении одного трека.
    internal void RemoveDeletedTracks(IReadOnlyCollection<string> deletedPaths)
    {
        var deleted = new HashSet<string>(deletedPaths, StringComparer.OrdinalIgnoreCase);
        foreach (var folder in _folders)
            folder.Tracks.RemoveAll(deleted.Contains);
        foreach (string path in deleted)
            FavoritesManager.SetFavorite(path, false);

        RefreshPlaylistView();
        if (_isFavoritesView) RefreshFavoritesTrackList();
        PersistPlaybackAndPlaylistState();
    }

    private List<string> GetUnavailablePlaylistPaths() => _folders
        .SelectMany(folder => folder.Tracks)
        .Concat(FavoritesManager.GetAll())
        .Where(path => !File.Exists(path))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private void RefreshUnavailableFilesBanner(HashSet<string>? unavailable = null)
    {
        if (UnavailableFilesBanner is null || UnavailableFilesCountText is null) return;

        var regularRows = _folders
            .SelectMany(folder => folder.Tracks.Select((path, index) => new PlaylistTrackRow
            {
                Folder = folder,
                FilePath = path,
                IndexInFolder = index + 1
            }));
        var favoriteRows = FavoritesManager.GetAll().Select((path, index) => new PlaylistTrackRow
        {
            Folder = _favoritesFolder,
            FilePath = path,
            IndexInFolder = index + 1
        });
        var rows = regularRows
            .Concat(favoriteRows)
            .Where(row => unavailable?.Contains(row.FilePath) ?? !row.IsFileAvailable)
            .GroupBy(row => row.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        _unavailableFileRows.Clear();
        foreach (PlaylistTrackRow row in rows)
            _unavailableFileRows.Add(row);

        int unavailableCount = _unavailableFileRows.Count;
        UnavailableFilesBanner.Visibility = unavailableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UnavailableFilesCountText.Text = string.Format(
            LocalizationService.Translate("Недоступные: {0}"),
            unavailableCount);
        if (unavailableCount == 0)
            SetUnavailableFilesListOpen(false);
    }

    private void UnavailableFilesDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_unavailableFileRows.Count == 0) return;
        SetUnavailableFilesListOpen(UnavailableFilesList.Visibility != Visibility.Visible);
    }

    // Список недоступных файлов раскрывается внутри баннера, а не отдельным окном: оно не может оказаться вне плеера.
    private void SetUnavailableFilesListOpen(bool open)
    {
        UnavailableFilesList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        string hint = LocalizationService.Translate(open ? "Нажмите, чтобы скрыть список" : "Нажмите, чтобы показать файлы");
        UnavailableFilesHintText.Text = hint;
        UnavailableFilesDetailsButton.ToolTip = hint;
    }

    private void RemoveUnavailableTrackButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PlaylistTrackRow row }) return;

        RemoveUnavailableEntries([row.FilePath]);
    }

    private void GoToUnavailableTrackButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PlaylistTrackRow row }) return;

        SetUnavailableFilesListOpen(false);
        if (row.Folder.IsFavoritesGroup)
            SetFavoritesViewActive(true);
        else if (_isFavoritesView)
            SetFavoritesViewActive(false);

        if (!row.Folder.IsExpanded)
            row.Folder.IsExpanded = true;
        RefreshPlaylistView();
        Dispatcher.BeginInvoke(new Action(() => HighlightAndScrollToTrack(row.Folder, row.FilePath)),
            DispatcherPriority.Loaded);
    }

    // Карточка показывается после готовности метаданных и обложки по политике (каждый трек, только старт или ручной выбор);
    // возобновление той же композиции этот метод не вызывает.
    private void ShowTrackChangeToast(TrackChangeOrigin origin, bool autoPlay)
    {
        if (!_settings.ShowTrackChangeToast || !ShouldShowTrackChangeToast(origin, autoPlay)) return;
        // В мини-плеере «Остров» карточку о смене трека показывает сам остров: системное уведомление по желанию скрывается.
        if (_settings.IslandHideSystemToast && _isMiniMode && UsesIslandStyle) return;

        _trackChangeToastController.Show(TrackTitleText.Text, TrackArtistText.Text, CurrentArtBrush,
            _settings.IsLightThemeResolved(), ToastMonitorResolver.Resolve(_settings, GetPlayerWindowScreen), _settings, EffectiveGameOverlayCompatibilityEnabled, ResolveToastTint());
    }

    // Монитор окна плеера для автоматического выбора: главное окно, пока оно на экране, иначе мини-плеер, иначе главное окно,
    // спрятанное в трей или свёрнутое (по его прежним границам). Без этого при свёрнутом плеере уведомление уходило на основной монитор.
    private System.Windows.Forms.Screen? GetPlayerWindowScreen()
    {
        bool mainShown = IsVisible && WindowState != WindowState.Minimized;
        if (!mainShown && _miniPlayerWindow is { IsVisible: true, WindowState: not WindowState.Minimized } mini)
            return ScreenOfWindow(mini, parked: false);
        if (!mainShown && _islandWindow is { IsVisible: true } island)
            return ScreenOfWindow(island, parked: false);

        return ScreenOfWindow(this, parked: !mainShown);
    }

    private static System.Windows.Forms.Screen? ScreenOfWindow(Window window, bool parked)
    {
        try
        {
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return null;
            if (!parked) return System.Windows.Forms.Screen.FromHandle(handle);

            // RestoreBounds — границы до сворачивания в DIP; в пиксели переводим масштабом окна.
            Rect bounds = window.RestoreBounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top)
                || ToastMonitorResolver.IsParkedPosition(bounds.Left, bounds.Top))
                return null;

            DpiScale dpi = VisualTreeHelper.GetDpi(window);
            var center = new System.Drawing.Point(
                (int)Math.Round((bounds.Left + bounds.Width / 2) * dpi.DpiScaleX),
                (int)Math.Round((bounds.Top + bounds.Height / 2) * dpi.DpiScaleY));
            return System.Windows.Forms.Screen.FromPoint(center);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // Цвет карточки по AppSettings.TrackChangeToastColorMode. "Cover" берётся из обложки текущего трека на момент показа
    // (карточка показывается после готовности обложки); если из неё не удалось получить цвет, остаётся фон по теме.
    private Color? ResolveToastTint() => _settings.TrackChangeToastColorMode switch
    {
        "Cover" => _currentAlbumArt is null ? null : ExtractCoverAccentColor(_currentAlbumArt),
        "Accent" => GetResolvedAccentColor(),
        "Custom" => ToastColorCalculator.TryParse(_settings.TrackChangeToastColorHex),
        _ => null
    };

    // Окно настроек просит показать карточку для перетаскивания; если она оказалась на другом мониторе, чем выбранный
    // для уведомлений, запоминаем и его, иначе доли свободной области относились бы к чужому экрану.
    public void PickToastPosition(Action<ToastPositionPickResult?> completed)
    {
        var screen = ToastMonitorResolver.Resolve(_settings, GetPlayerWindowScreen);
        _trackChangeToastController.PickPosition(
            LocalizationService.Translate("Перетащите карточку"), LocalizationService.Translate("Двойной клик — сохранить"),
            CurrentArtBrush, _settings.IsLightThemeResolved(), screen, _settings, EffectiveGameOverlayCompatibilityEnabled, ResolveToastTint(), result =>
            {
                if (result is { } picked && picked.MonitorDeviceName != screen.DeviceName)
                    _settings.TrackChangeToastMonitor = picked.MonitorDeviceName;
                completed(result);
            });
    }

    // Предпросмотр из настроек: настоящая карточка с текущими параметрами. Без загруженного трека берутся образцы текстов,
    // чтобы размер, ширину и выравнивание можно было проверить и без воспроизведения.
    public void PreviewTrackChangeToast()
    {
        bool hasTrack = _currentTrackPath != null;
        _trackChangeToastController.Show(
            hasTrack ? TrackTitleText.Text : LocalizationService.Translate("Название трека"),
            hasTrack ? TrackArtistText.Text : LocalizationService.Translate("Исполнитель"),
            hasTrack ? CurrentArtBrush : null,
            _settings.IsLightThemeResolved(), ToastMonitorResolver.Resolve(_settings, GetPlayerWindowScreen), _settings, EffectiveGameOverlayCompatibilityEnabled, ResolveToastTint());
    }

    private bool ShouldShowTrackChangeToast(TrackChangeOrigin origin, bool autoPlay) =>
        _settings.TrackChangeToastPolicy switch
        {
            "PlaybackOnly" => autoPlay,
            "ManualOnly" => origin == TrackChangeOrigin.User,
            _ => true // EveryTrackChange
        };

    // Вызывается из окна настроек сразу после того, как пользователь записал новую
    // комбинацию клавиш (или очистил старую) — применяет её без перезапуска приложения
    public IReadOnlyList<HotkeyBinding> ReapplyHotkeys() =>
        _integrations.HotKeys?.ApplyCustomHotkeys(_settings) ?? Array.Empty<HotkeyBinding>();

    public void ExternalPlayPause() => PlayPauseButton_Click(this, new RoutedEventArgs());
    public void ExternalNext() => PlayNextTrack();
    public void ExternalPrev() => PrevButton_Click(this, new RoutedEventArgs());
    public void ExternalChangeVolume(double delta) => ChangeVolumeBy(delta);
    public void ExternalToggleRepeat() => RepeatButton_Click(this, new RoutedEventArgs());
    public void ExternalToggleShuffle() => ShuffleButton_Click(this, new RoutedEventArgs());
    public void ExternalToggleMute() => ToggleMute();

    // Для "второй кнопки" мини-плеера в режиме "Избранное" (MiniPlayerWindow.SecondaryButton_Click): тот же метод, что у сердечка
    // в плейлисте (ToggleFavoriteAndRefresh), но путь — текущий трек; ничего не делает, если ничего не загружено.
    public void ExternalToggleFavoriteCurrentTrack()
    {
        if (_currentTrackPath != null) ToggleFavoriteAndRefresh(_currentTrackPath);
    }

    // Перетаскивание ползунков: Slider с IsHitTestVisible="False" только рисует, а мышь обрабатывает прозрачный Border поверх него —
    // перетаскивание идёт плавно из любой точки трека без конфликтов с логикой Thumb.

    private bool _isDraggingProgressOverlay;
    private bool _isDraggingVolumeOverlay;

    // Раз в ~30 секунд игры сохраняем трек/позицию: при аварийном завершении позиция потеряется
    // не более чем на ~30 секунд (пауза, смена трека и выход сохраняют сразу, см. PersistPlaybackAndPlaylistState).
    private static readonly TimeSpan AutoSaveInterval = TimeSpan.FromSeconds(30);
    private readonly Stopwatch _autoSaveStopwatch = new();

    // Обновляет Rich Presence единым снимком аудиосостояния; длительность и позиция берутся только из AudioFileReader,
    // поэтому Discord не зависит от текстовых полей UI.
    private void UpdateDiscordRichPresence(bool force)
    {
        if (_discordTrackChangePending) return;

        var audioFile = _audioFile;
        _discordRichPresence.Update(
            _settings,
            CurrentTitle,
            CurrentArtist,
            _isPlaying,
            audioFile?.CurrentTime.TotalSeconds ?? 0,
            audioFile?.TotalTime.TotalSeconds ?? 0,
            audioFile != null && !string.IsNullOrWhiteSpace(_currentTrackPath),
            force);
    }

    // Отправка всегда отложена: пока грузится трек, плеер числится на паузе, а лишнее обновление Discord отбрасывает вместе
    // со следующим. Публикуется состояние на момент отправки, не чаще DiscordTrackChangeMinInterval.
    private void QueueDiscordRichPresenceUpdate()
    {
        if (_discordTrackChangeTimer.IsEnabled) return;

        TimeSpan wait = DiscordTrackChangeMinInterval - (DateTime.UtcNow - _discordTrackChangeAtUtc);
        _discordTrackChangePending = true;
        _discordTrackChangeTimer.Interval = wait > DiscordSettleDelay ? wait : DiscordSettleDelay;
        _discordTrackChangeTimer.Start();
    }

    private void DiscordTrackChangeTimer_Tick(object? sender, EventArgs e)
    {
        _discordTrackChangeTimer.Stop();
        _discordTrackChangePending = false;
        _discordTrackChangeAtUtc = DateTime.UtcNow;
        UpdateDiscordRichPresence(force: true);
    }

    // Вызывается SettingsWindow сразу после изменения включения, Application ID или параметров
    // приватности. При выключении менеджер сам очищает активность и освобождает Discord IPC.
    public void ApplyDiscordRichPresenceSettingsLive()
    {
        UpdateDiscordRichPresence(force: true);
    }

    // Живо применяет только тему/акцент/подложку после импорта .lumi или сброса; остальное (хоткеи, эквалайзер, трей,
    // мини-плеер) читается при старте подсистем, поэтому SettingsWindow предлагает перезапуск.
    public void ApplyImportedSettingsLive()
    {
        LyricsService.ApplyExtraSourceSettings(_settings);
        ApplicationThemeManager.Apply(_settings.IsLightThemeResolved() ? ApplicationTheme.Light : ApplicationTheme.Dark);
        ApplyAccentColor();
        ApplyWindowBackdrop();
        _miniPlayerWindow?.ApplyArtworkProgressVisibility();
        _miniPlayerWindow?.ApplyArtworkProgressThickness();
        _miniPlayerWindow?.ApplyArtworkProgressColor();
        _miniPlayerWindow?.ApplyArtworkStyle();
        ApplyDiscordRichPresenceSettingsLive();
        TrackContextMenuActions.Instance.Initialize(_settings.DisabledTrackContextMenuActions);
        MiniPlayerContextMenuActions.Instance.Initialize(_settings.DisabledMiniPlayerContextMenuActions);
        ApplyPlaybackRateLive(_settings.PlaybackSpeed);
        ApplyPlaybackPitchLive(_settings.PlaybackPitchSemitones);
        IconPacks.SetCurrent(_settings.IconPack);
        AppIcons.SetCurrent(_settings.AppIcon);
    }

}
