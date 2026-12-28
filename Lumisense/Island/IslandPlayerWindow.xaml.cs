using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lumisense;

// Мини-плеер «остров»: капсула у верхнего края экрана, при смене трека на несколько секунд раскрывается в карточку.
// Клик или вытягивание вниз открывает плеер, вытягивание за нижний край вверх сворачивает. Форму ведут пружины,
// содержимое видов подгоняется под неё и переходит с размытием.
internal partial class IslandPlayerWindow : Window
{
    private readonly record struct Shape(double Width, double Height, double Radius);
    private readonly record struct CoverSpot(double Left, double Top, double Size);

    private enum Grab { None, Held, Pull, Lean }

    private enum State { Compact, Toast, Open, Volume, Menu, Drop }

    private const double HostWidth = 640;
    private const double MinPill = 24, MinScale = 0.01;
    private const double BodyStrokeThickness = 1.5;
    private const double CompactMaxHeight = 40;
    private const double ShadowFadeHeight = 50;
    private const double HoverScale = 1.07, PressedScale = 0.93, PressedOpenScale = 0.975;
    private const double MinViewScale = 0.5, MaxViewScale = 1.15;
    private const double FadeOutScale = 0.9, FadeInScale = 0.86;
    private const double DragThreshold = 5, DragFollow = 0.9, MaxPull = 96, MaxLean = 44;
    private const double PullWidening = 0.4, PullRounding = 0.3, LeanStretch = 0.6;
    private const double PullToOpen = 42, LeanToSkip = 40;
    // Высота нижней полосы раскрытого острова, за которую его можно свернуть, и длина нужного для этого протягивания.
    private const double CollapseZone = 56, PushToClose = 42;
    private const double PausedCoverScale = 0.85, CoverRadiusRatio = 0.22, RoundCoverRadiusRatio = 0.5;
    private const double RepeatDragDistance = 14, LyricRowHeight = 40;
    private const double AwayMargin = 30;
    private const double VolumeMax = 0.999, VolumeMin = 0.001, VolumeOvershoot = 7, VolumeOvershootSquash = 0.22, VolumeTrackWidth = 162;
    private static readonly TimeSpan OvershootHold = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan VolumeDuration = TimeSpan.FromMilliseconds(1300);
    private static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan KeepOnTopInterval = TimeSpan.FromSeconds(1);

    private static readonly Shape CompactShape = new(210, 34, 17);
    // Круглый вид свёрнутого острова: той же высоты, что капсула, но без текста, только обложка.
    private static readonly Shape CircleShape = new(34, 34, 17);
    // Notch Nook: свёрнутая форма висит на верхнем краю экрана; радиус относится только к нижним углам.
    private static readonly Shape NotchShape = new(200, 34, 14);
    private const double NotchEar = 12;
    private static readonly TimeSpan NotchHoverDelay = TimeSpan.FromMilliseconds(280);
    private static readonly Shape ToastShape = new(340, 68, 30);
    private static readonly Shape OpenShape = new(420, 184, 38);
    private static readonly Shape OpenLyricsShape = new(464, 424, 38);
    private const double MenuWidth = 284, MenuPadding = 22;
    private static readonly Shape VolumeShape = new(250, 34, 17);
    private static readonly Shape DropShape = new(320, 78, 34);
    private static readonly CoverSpot CompactCover = new(7, 6, 22);
    private static readonly CoverSpot CircleCover = new(2, 2, 30);
    private static readonly CoverSpot ToastCover = new(12, 12, 44);
    private static readonly CoverSpot OpenCover = new(16, 16, 96);
    private static readonly TimeSpan SettingsOpenDelay = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(3.2);

    // Со строкой песни в свёрнутом острове карточка уступает место тексту раньше: по таймеру или, как только строка пошла,
    // но не раньше ToastLyricMinMs, чтобы название успело прочитаться.
    private static readonly TimeSpan ToastDurationWithLyrics = TimeSpan.FromSeconds(2.2);
    private const long ToastLyricMinMs = 1000;
    private static readonly TimeSpan CoverSlide = TimeSpan.FromMilliseconds(560);
    private static readonly TimeSpan FadeInDelay = TimeSpan.FromMilliseconds(70);
    // Eleven persistent lyric rows: five visible and three overscan rows on either side.
    // The complete canvas slides as one surface; the buffer keeps lines populated during rapid LRC updates.
    private static readonly double[] LyricOpacity = [0.02, 0.06, 0.12, 0.25, 0.5, 1.0, 0.5, 0.25, 0.12, 0.06, 0.02];
    private const int LyricSlotCount = 11;
    private const int LyricCenterSlot = 5;
    private const int LyricFirstVisibleSlot = 3;
    private const int LyricLastVisibleSlot = 7;
    private const int LyricBrowseSlideLines = 12;
    private const double LyricBaseLineHeight = 18.0;
    private const double LyricActiveScale = 1.08;
    private const double LyricNeighbourScale = 1.0;
    private const double LyricFarScale = 0.97;
    private const double LyricExitScale = 0.96;
    private static readonly TimeSpan LyricSlide = TimeSpan.FromMilliseconds(330);
    private static readonly TimeSpan LyricScaleIn = TimeSpan.FromMilliseconds(330);
    private static readonly TimeSpan LyricScaleOut = TimeSpan.FromMilliseconds(300);
    private static readonly Color DefaultRim = Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DimBrush = CreateDimBrush();

    // One animated scalar drives both the uniform render scale and reciprocal LineHeight.
    // This keeps the visible distance between baselines constant at every animation frame.
    private static readonly DependencyProperty LyricVisualScaleProperty = DependencyProperty.RegisterAttached(
        "LyricVisualScale", typeof(double), typeof(IslandPlayerWindow),
        new PropertyMetadata(1.0, OnLyricVisualScaleChanged));
    private static readonly DependencyProperty LyricVisualLineCountProperty = DependencyProperty.RegisterAttached(
        "LyricVisualLineCount", typeof(int), typeof(IslandPlayerWindow), new PropertyMetadata(1));

    private static void OnLyricVisualScaleChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not FrameworkElement element) return;

        double scale = Math.Clamp((double)e.NewValue, 0.9, 1.15);
        if (element.RenderTransform is not ScaleTransform transform)
        {
            transform = new ScaleTransform(scale, scale);
            element.RenderTransform = transform;
        }
        else
        {
            transform.ScaleX = scale;
            transform.ScaleY = scale;
        }

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        if (element is TextBlock text)
        {
            double lineHeight = LyricBaseLineHeight / scale;
            int lineCount = Math.Max(1, (int)text.GetValue(LyricVisualLineCountProperty));
            // TextBlock's outer height is fixed at 40 DIP. Compensate its inner padding
            // as well as LineHeight so WPF never re-centres the TextBlock in its row.
            double verticalPadding = Math.Max(0, (40.0 - lineCount * lineHeight) / 2.0);
            text.LineHeight = lineHeight;
            text.Padding = new Thickness(14, verticalPadding, 14, verticalPadding);
        }
    }

    private readonly IMiniPlayerHost _host;
    private readonly SpringValue _width = NewSpring(CompactShape.Width, 330, 22);
    private readonly SpringValue _height = NewSpring(CompactShape.Height, 220, 22);
    private readonly SpringValue _radius = NewSpring(CompactShape.Radius, 300, 24);
    private readonly SpringValue _scale = NewSpring(1, 320, 20, 0.0005, 0.01);
    private readonly SpringValue _lean = NewSpring(0, 230, 15);
    private readonly SpringValue _coverLeft = NewSpring(CompactCover.Left, 220, 22);
    private readonly SpringValue _coverTop = NewSpring(CompactCover.Top, 220, 22);
    private readonly SpringValue _coverSize = NewSpring(CompactCover.Size, 220, 22);
    private readonly SpringValue _coverScale = NewSpring(1, 240, 25, 0.0005, 0.01);
    private readonly SpringValue _away = NewSpring(0, 260, 28);
    private readonly SpringValue _overshoot = NewSpring(0, 420, 18);
    private readonly SpringValue[] _springs;
    // Eleven persistent rows are recycled only while outside the clipped viewport. A single
    // TranslateTransform moves the entire canvas, so every visible baseline shares one motion.
    private TextBlock[] _lyricLines;
    private Grid[] _lyricRows;
    private readonly TranslateTransform _lyricsShift = new();
    private readonly SpringValue _lyricShiftSpring = new()
    {
        Stiffness = 520, DampingRatio = 0.9, RestDistance = 0.02, RestVelocity = 0.05
    };
    private SpringValue[] _lyricOpacitySprings = [];
    private SpringValue[] _lyricScaleSprings = [];
    private SpringTrack? _lyricMotionTrack;
    private bool _lyricSlideActive;
    // Logical center currently represented by the row slots. It remains unchanged
    // while a slide is in flight, allowing a new LRC target to retarget the same spring.
    private int _lyricBaseLine = int.MinValue;
    private readonly DispatcherTimer _collapseTimer = new();
    private readonly DispatcherTimer _hoverOpenTimer = new() { Interval = NotchHoverDelay };
    private readonly DispatcherTimer _toastTimer = new() { Interval = ToastDuration };
    private readonly DispatcherTimer _volumeTimer = new() { Interval = VolumeDuration };
    private readonly DispatcherTimer _awayTimer = new();
    private readonly DispatcherTimer _overshootTimer = new() { Interval = OvershootHold };
    private readonly Dictionary<TextBlock, string> _pendingText = new();
    private readonly DispatcherTimer _keepTimer = new(DispatcherPriority.Background) { Interval = KeepOnTopInterval };
    private ForegroundChangeWatcher? _foregroundWatcher;
    private readonly DispatcherTimer _foregroundRecheckTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly FrameworkElement[] _views;
    private readonly SolidColorBrush _rimBrush = new(DefaultRim);

    // Полоса прогресса трека по контуру свёрнутого острова: доля трека, текущий прямоугольник острова и длина его контура.
    private double _progressRatio;
    private Rect _pillRect;
    private double _pillRadius;
    private bool _pillIsNotch;
    private double _rimLength;
    private Rect _rimBounds;
    private double _rimRadius;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    private State _state = State.Compact, _volumeReturn = State.Compact;
    private bool _userHidden, _fullscreenHidden, _nowPlayingHidden;
    private TimeSpan _loadedAt;
    private bool _hovered, _pressed, _morphing, _isPlaying, _isSeeking, _loopRunning, _playbackShown;
    private Grab _grab;
    private Point _grabStart;
    private double _pull, _push, _leanDrag, _lastRatio, _repeatDragStart;
    private bool _grabbedBottom;
    private long _hoverBlockedUntil;
    private bool _lyricsShown, _repeatClickSuppressed;
    private int _lyricsLine;

    // Колесо листает строки, не трогая воспроизведение; через BrowseHold выбор возвращается к играющей строке.
    private static readonly TimeSpan BrowseHold = TimeSpan.FromSeconds(3);
    private readonly DispatcherTimer _browseTimer = new() { Interval = BrowseHold };
    private int _playingLine;
    private int _browseRemainder;
    private bool _browsing;
    private LyricsDocument _lyrics = LyricsDocument.Empty;
    // Варианты для кнопки «Другой вариант» (как в окне Now Playing): известные совпадения по убыванию качества.
    private readonly List<OnlineLyricsResult> _lyricsVariants = [];
    private string? _lyricsVariantsPath;
    private int _lyricsVariantIndex = -1;
    private bool _lyricsVariantsLrcLibLoaded, _lyricsVariantsExtraLoaded, _lyricsVariantBusy;
    private string? _lyricsPath, _seekLinesPath;
    private CancellationTokenSource? _seekLinesCts;
    private CancellationTokenSource? _lyricsCts;
    // Поиск текста идёт: его не сбрасывают ни сворачивание острова, ни повторное раскрытие.
    private bool _lyricsLoading;
    // Сколько остров ждёт синхронный текст, прежде чем показать найденный простой.
    private static readonly TimeSpan SyncedUpgradeGrace = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan[] LyricsRetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];
    private Brush _accentBrush = Brushes.White;
    private string _lastTitle = "";
    private Brush? _shownArt;
    private readonly RectangleGeometry _coverClip = new();
    private readonly System.Windows.Controls.Viewbox _vinyl = BuildVinyl();
    private bool _spinning;
    private System.Windows.Controls.Border? _coverLayer;
    private double _clipSize = -1, _clipRadius = -1;
    private TimeSpan _lastFrame = TimeSpan.MinValue;

    public IslandPlayerWindow(IMiniPlayerHost host)
    {
        _host = host;
        InitializeComponent();
        OpenVolumeIcon.Foreground = OpenVolumeText.Foreground = _openVolumeBrush;
        _springs = [_width, _height, _radius, _scale, _lean, _coverLeft, _coverTop, _coverSize, _coverScale, _away, _overshoot];
        _views = [CompactView, ToastView, VolumeView, OpenView, MenuView, DropView];
        _lyricLines = [LyricLine0, LyricLine1, LyricLine2, LyricLine3, LyricLine4, LyricLine5,
            LyricLine6, LyricLine7, LyricLine8, LyricLine9, LyricLine10];
        _lyricRows = [LyricSlot0, LyricSlot1, LyricSlot2, LyricSlot3, LyricSlot4, LyricSlot5,
            LyricSlot6, LyricSlot7, LyricSlot8, LyricSlot9, LyricSlot10];
        _lyricOpacitySprings = new SpringValue[LyricSlotCount];
        _lyricScaleSprings = new SpringValue[LyricSlotCount];
        var lyricMotionSprings = new SpringValue[1 + LyricSlotCount * 2];
        lyricMotionSprings[0] = _lyricShiftSpring;
        for (int i = 0; i < LyricSlotCount; i++)
        {
            _lyricOpacitySprings[i] = new SpringValue
            {
                Value = LyricOpacity[i], Target = LyricOpacity[i],
                Stiffness = 580, DampingRatio = 0.94, RestDistance = 0.001, RestVelocity = 0.01
            };
            _lyricScaleSprings[i] = new SpringValue
            {
                Value = LyricScaleForSlot(i), Target = LyricScaleForSlot(i),
                Stiffness = 620, DampingRatio = 0.92, RestDistance = 0.0005, RestVelocity = 0.004
            };
            lyricMotionSprings[1 + i] = _lyricOpacitySprings[i];
            lyricMotionSprings[1 + LyricSlotCount + i] = _lyricScaleSprings[i];
        }
        _lyricMotionTrack = new SpringTrack(ApplyLyricMotion, lyricMotionSprings)
        {
            FullRate = true,
            Settled = CompleteLyricMotion
        };
        LyricsLines.RenderTransform = _lyricsShift;
        ReadAlongHost.RenderTransform = Transform.Identity;
        Canvas.SetTop(ReadAlongHost, 0);
        Panel.SetZIndex(ReadAlongHost, 0);
        for (int i = 0; i < LyricSlotCount; i++)
        {
            TextBlock line = _lyricLines[i];
            line.RenderTransformOrigin = new Point(0.5, 0.5);
            line.RenderTransform = new ScaleTransform(1, 1);
            line.SetValue(LyricVisualScaleProperty, LyricScaleForSlot(i));
            Canvas.SetTop(_lyricRows[i], i * LyricRowHeight);
            Panel.SetZIndex(_lyricRows[i], 1);
        }
        LyricsPanel.IsVisibleChanged += (_, _) =>
        {
            if (!LyricsPanel.IsVisible) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => LyricsLines.UpdateLayout()));
        };
        _browseTimer.Tick += (_, _) => EndLyricsBrowse();
        // Every recycled row keeps its click handler; LyricRow_Click checks the row's current
        // Canvas.Top so hit testing remains correct after the slot arrays rotate.
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            Grid cell = _lyricRows[slot];
            cell.Background = Brushes.Transparent;
            cell.PreviewMouseLeftButtonDown += (_, e) => LyricRow_Click(cell, e);
        }
        CoverHost.Children.Add(_vinyl);
        ApplyLyricStyles();
        // Текст при смене трека гаснет и появляется со сдвигом; сдвиг лежит на самом TextBlock.
        foreach (var block in new[] { CompactTitle, ToastTitle, ToastArtist, OpenTitle, OpenArtist })
            block.RenderTransform = new TranslateTransform();
        foreach (var view in _views)
        {
            view.RenderTransformOrigin = new Point(0.5, 0.5);
            view.RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(1, 1), new ScaleTransform(1, 1), new TranslateTransform() }
            };
        }
        RimLine.Stroke = _rimBrush;
        RenderOptions.SetBitmapScalingMode(CoverHost, BitmapScalingMode.HighQuality);

        CompactIndicator.Level = () => _host.AudioLevelMeter?.NormalizedLevel ?? 0;
        CompactIndicator.Spectrum = bands => _host.AudioLevelMeter?.ReadSpectrum(bands) ?? false;
        OpenIndicator.Level = CompactIndicator.Level;
        OpenIndicator.Spectrum = CompactIndicator.Spectrum;
        IslandBackdropLayer.Spectrum = CompactIndicator.Spectrum;
        IslandBackdropLayer.Rounding = OpenShape.Radius;
        SetupMenuSliders();
        _hoverOpenTimer.Tick += (_, _) =>
        {
            // Таймер продолжает тикать, пока не пройдёт пауза после сворачивания жестом.
            if (Environment.TickCount64 < _hoverBlockedUntil) return;
            _hoverOpenTimer.Stop();
            if (_hovered && _state == State.Compact && _grab == Grab.None && NotchHoverOpens) SetState(State.Open);
        };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (IsCardOpen && !_hovered && _grab == Grab.None && !_lyricsShown && !_dragActive) SetState(State.Compact);
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            if (_state == State.Toast && _grab == Grab.None) SetState(State.Compact);
        };
        _volumeTimer.Tick += (_, _) =>
        {
            _volumeTimer.Stop();
            if (_state == State.Volume) SetState(_volumeReturn);
        };
        _awayTimer.Tick += (_, _) =>
        {
            _awayTimer.Stop();
            _userHidden = false;
            UpdateAway();
        };
        _keepTimer.Tick += KeepTimer_Tick;
        _foregroundRecheckTimer.Tick += (_, _) =>
        {
            _foregroundRecheckTimer.Stop();
            KeepTimer_Tick(null, EventArgs.Empty);
        };
        _overshootTimer.Tick += (_, _) =>
        {
            _overshootTimer.Stop();
            _overshoot.Target = 0;
            StartLoop();
        };
        InitializeDrop();
        SourceInitialized += (_, _) => ApplyNoActivateStyle();
        Loaded += (_, _) =>
        {
            PositionOnMonitor();
            RefreshAccent();
            ApplySettingsLive();
            ApplyViewStateInstantly();
            _keepTimer.Start();
            _foregroundWatcher = new ForegroundChangeWatcher(Dispatcher, OnForegroundChanged);
            StartDropWatch();
            _loadedAt = _clock.Elapsed;
            if (_host.CurrentTrackPath is null)
            {
                // При восстановлении трек часто готов к первому кадру. Не создаём перед ним временную обложку и заголовок.
                _initialTrackUpdate = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    _initialTrackUpdate = null;
                    UpdateTrackInfo(_host.CurrentTitle, _host.CurrentArtist, _host.CurrentArtBrush, announce: _host.CurrentTrackPath is not null);
                });
            }
            else
            {
                UpdateTrackInfo(_host.CurrentTitle, _host.CurrentArtist, _host.CurrentArtBrush, announce: false);
            }
            UpdatePlayback(_host.PlaybackState.Current);
            ApplyShape();
        };
        // Перенесённый руками остров при смене DPI остаётся где стоит: возврат на место его снова утащил бы вверх по центру.
        DpiChanged += (_, _) =>
        {
            if (!_movedByUser && !_moveMode) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(PositionOnMonitor));
        };

        _host.TrackInfoChanged += OnTrackInfoChanged;
        _host.UpcomingArtChanged += OnUpcomingArtChanged;
        _host.OutputDeviceChanged += OnOutputDeviceChanged;
        DeviceIcon.Icon = AudioOutputKindClassifier.IconKey(_host.CurrentOutputKind);
        _host.PlaybackState.Changed += OnPlaybackChanged;
        _host.VolumeChanged += OnHostVolumeChanged;
        _host.RepeatModeChanged += OnRepeatModeChanged;
        _host.ShuffleStateChanged += OnShuffleStateChanged;
        FavoritesChangeNotifier.Instance.PropertyChanged += OnFavoritesChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Closed += OnWindowClosed;
    }

    private static Brush CreateDimBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        brush.Freeze();
        return brush;
    }

    // Пружины размеров и положений считаются в пикселях: остановка на 0,15 px от цели и со скоростью до 3 px/с не видна глазу, зато
    // тянущийся хвост (до секунды) уже не держит вид и текст на дробном масштабе и смещении.
    private static SpringValue NewSpring(double value, double stiffness, double damping, double rest = 0.15, double restVelocity = 3)
    {
        var spring = new SpringValue { Value = value, Target = value, RestDistance = rest, RestVelocity = restVelocity };
        Tune(spring, stiffness, damping);
        return spring;
    }

    // Жёсткость и демпфирование заданы как у обычной пружины с трением; SpringValue хранит коэффициент демпфирования.
    private static void Tune(SpringValue spring, double stiffness, double damping)
    {
        spring.Stiffness = stiffness;
        spring.DampingRatio = damping / (2 * Math.Sqrt(stiffness));
    }

    private static double DampingOf(SpringValue spring) => spring.DampingRatio * 2 * Math.Sqrt(spring.Stiffness);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _initialTrackUpdate?.Abort();
        _initialTrackUpdate = null;
        _host.TrackInfoChanged -= OnTrackInfoChanged;
        _host.UpcomingArtChanged -= OnUpcomingArtChanged;
        _host.SetIslandUpcomingArtWanted(false);
        _host.OutputDeviceChanged -= OnOutputDeviceChanged;
        _host.PlaybackState.Changed -= OnPlaybackChanged;
        _host.VolumeChanged -= OnHostVolumeChanged;
        _host.RepeatModeChanged -= OnRepeatModeChanged;
        _host.ShuffleStateChanged -= OnShuffleStateChanged;
        FavoritesChangeNotifier.Instance.PropertyChanged -= OnFavoritesChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        CancelLyricsLoad();
        StopLyricMotion();
        _host.SetIslandAudioLevelWanted(false);
        _collapseTimer.Stop();
        _hoverOpenTimer.Stop();
        _toastTimer.Stop();
        _volumeTimer.Stop();
        _awayTimer.Stop();
        _overshootTimer.Stop();
        _keepTimer.Stop();
        _foregroundRecheckTimer.Stop();
        _foregroundWatcher?.Dispose();
        _foregroundWatcher = null;
        ShutdownDrop();
        StopLoop();
    }

    private AppSettings Settings => _host.Settings;

    private bool ReduceMotion => AccessibilityPreferences.ShouldReduceMotion(Settings, AnimationAreas.Island) || _host.EffectiveGameOverlayCompatibilityEnabled;

    private double UserScale => Math.Clamp(Settings.IslandScalePercent, 80, 120) / 100.0;

    // ----- Положение окна -----

    // Позиция задаётся в пикселях через SetWindowPos: Left/Top в DIP зависят от DPI монитора, на котором окно оказалось
    // до первого показа, и на смешанных DPI остров уезжал бы с центра.
    public void PositionOnMonitor()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (screens.Length == 0) return;

        var screen = IslandMonitorResolver.Pick(screens, Settings.IslandMonitor, s => s.DeviceName, s => s.Primary);
        var area = screen.WorkingArea;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var dpi = VisualTreeHelper.GetDpi(this);
        int widthPx = (int)Math.Round(Width * dpi.DpiScaleX);
        int x = area.Left + (area.Width - widthPx) / 2;
        SetWindowPos(handle, IntPtr.Zero, x, area.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        _movedByUser = false;
    }

    // ----- Временное перемещение -----

    // Зажатая клавиша (Ctrl, Alt или Shift, по настройке) и перетаскивание левой кнопкой уносят остров в другое место экрана,
    // например чтобы не закрывал вкладки. Положение нигде не сохраняется: двойной клик с клавишей, смена монитора или экрана
    // в настройках и перезапуск возвращают остров на место.
    private int MoveKeyCode => Settings.IslandMoveKey switch
    {
        "Alt" => 0x12,
        "Shift" => 0x10,
        _ => 0x11,
    };

    private bool _moveMode, _movedByUser, _moveShifted;
    private NativePoint _moveCursorStart;
    private (int X, int Y, int Width) _moveWindowStart;

    private void Island_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((GetAsyncKeyState(MoveKeyCode) & 0x8000) == 0) return;

        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            PositionOnMonitor();
            return;
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetCursorPos(out _moveCursorStart) || !GetWindowRect(handle, out NativeRect rect)) return;
        if (!Island.CaptureMouse()) return;

        _moveWindowStart = (rect.Left, rect.Top, rect.Right - rect.Left);
        _moveShifted = false;
        _moveMode = true;
    }

    private void MoveIslandWithCursor()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetCursorPos(out NativePoint cursor)) return;

        // Остров не уносится за край: центр окна остаётся на мониторе под курсором, а верх — выше его нижнего края.
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y)).WorkingArea;
        int x = _moveWindowStart.X + cursor.X - _moveCursorStart.X;
        int y = _moveWindowStart.Y + cursor.Y - _moveCursorStart.Y;
        x = Math.Clamp(x, area.Left - _moveWindowStart.Width / 2, area.Right - _moveWindowStart.Width / 2);
        y = Math.Clamp(y, area.Top, area.Bottom - 80);
        SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        _moveShifted = true;
    }

    private void EndIslandMove()
    {
        _moveMode = false;
        if (_moveShifted) _movedByUser = true;
        if (Island.IsMouseCaptured) Island.ReleaseMouseCapture();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PositionOnMonitor));

    // Остров не должен забирать фокус у игры или редактора: клики по нему работают и без активации окна.
    private void ApplyNoActivateStyle()
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        int style = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    public void ApplyOverlayCompatibilityLive(bool enabled)
    {
        if (enabled) SnapToTargets();
        UpdateEqualizerState();
    }

    public void RefreshAccent()
    {
        var brush = new SolidColorBrush(_host.GetResolvedAccentColor());
        brush.Freeze();
        CompactIndicator.Fill = OpenIndicator.Fill = brush.Color;
        DeviceIcon.Foreground = brush;
        MenuSpeedSlider.Accent = MenuPitchSlider.Accent = brush.Color;
        SeekSegments.Accent = brush.Color;
        IslandBackdropLayer.Tint(brush.Color);
        Color glow = brush.Color;
        CoverGlowCore.Color = Color.FromArgb(0xFF, glow.R, glow.G, glow.B);
        CoverGlowMid.Color = Color.FromArgb(0xA0, glow.R, glow.G, glow.B);
        CoverGlowEdge.Color = Color.FromArgb(0, glow.R, glow.G, glow.B);
        _accentBrush = brush;
        RefreshControlStates();
        UpdateRim();
    }

    // Применяет настройки острова на лету: масштаб, отступ, полоски, обводку и режим эффектов.
    public void ApplySettingsLive()
    {
        IslandOffset.Y = TopGap + (Math.Abs(_away.Value) < 0.05 ? 0 : _away.Value);
        UpdateAway(true);
        CompactView.Width = ShapeOf(State.Compact).Width;
        ToastView.Width = ShapeOf(State.Toast).Width;
        SizeOpenView();
        IslandBackdropLayer.Rounding = ShapeOf(State.Open).Radius;
        OpenIndicator.Visibility = Settings.IslandShowEqualizer ? Visibility.Visible : Visibility.Collapsed;
        if (Settings.IslandCompactLyricsAuto != _compactLyricsAutoApplied)
        {
            _compactLyricsAutoApplied = Settings.IslandCompactLyricsAuto;
            if (_compactLyricsAutoApplied) EnableCompactLyrics();
        }
        CompactIndicator.Shape = OpenIndicator.Shape = Enum.TryParse(Settings.IslandEqualizerStyle, out IslandEqualizerStyle equalizerStyle) ? equalizerStyle : IslandEqualizerStyle.Center;
        CompactIndicator.Algorithm = OpenIndicator.Algorithm = Enum.Parse<IslandLevelAlgorithm>(LevelFollower.NormalizeName(Settings.IslandEqualizerLevel));
        MenuSpeedSlider.Zoom = MenuPitchSlider.Zoom = UserScale;
        CompactIndicator.Visibility = ShowBarsInCompact ? Visibility.Visible : Visibility.Collapsed;
        DeviceIcon.Visibility = ShowDeviceInCompact ? Visibility.Visible : Visibility.Collapsed;
        CompactTitle.Visibility = CompactTitleRoll.Visibility = IsCircle ? Visibility.Collapsed : Visibility.Visible;
        IslandBackdropLayer.Mode = Settings.IslandBackdrop switch
        {
            "Glow" => IslandBackdrop.Layers.Glow,
            "Matrix" => IslandBackdrop.Layers.Matrix,
            "Wave" => IslandBackdrop.Layers.Wave,
            "Aura" => IslandBackdrop.Layers.Aura,
            _ => IslandBackdrop.Layers.None,
        };
        bool segments = Settings.IslandSeekStyle == "Segments";
        SeekSegments.Visibility = segments ? Visibility.Visible : Visibility.Collapsed;
        RefreshSeekLines();
        SeekTrack.Visibility = SeekFill.Visibility = segments ? Visibility.Collapsed : Visibility.Visible;
        if (!Settings.IslandTrackToast && _state == State.Toast) SetState(State.Compact);
        UpdateRim();
        UpdateRings();
        ApplyRingProgress();
        UpdateEqualizerState();
        ApplyMenuRows();
        RefreshControlStates();
        UpdateTargets();
        if (!_loopRunning) ApplyShape();
    }

    // ----- Кольца прогресса -----

    private const double RingSize = 34, RingGap = 8, RingInset = 5, RingThickness = 3;
    private bool _ringsShown;

    // Кольца видны только у свёрнутого острова в покое; в Notch Nook их нет: форма висит на верхнем краю экрана.
    private bool RingsActive => Settings.IslandRingSide != "Off" && !IsNotch && _state == State.Compact && !_morphing;

    private void UpdateRings()
    {
        bool active = RingsActive;
        if (active)
        {
            double top = (_pillRect.Height - RingSize) / 2;
            Canvas.SetLeft(RingLeft, _pillRect.Left - RingGap - RingSize);
            Canvas.SetLeft(RingRight, _pillRect.Right + RingGap);
            Canvas.SetTop(RingLeft, top);
            Canvas.SetTop(RingRight, top);
            RingLeft.Visibility = Settings.IslandRingSide == "Left" ? Visibility.Visible : Visibility.Collapsed;
            RingRight.Visibility = Settings.IslandRingSide == "Right" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (active == _ringsShown) return;

        _ringsShown = active;
        RingLayer.BeginAnimation(OpacityProperty, null);
        if (active)
        {
            ApplyRingProgress();
            RingLayer.Visibility = Visibility.Visible;
            if (ReduceMotion) RingLayer.Opacity = 1;
            else RingLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            return;
        }

        if (ReduceMotion || RingLayer.Visibility != Visibility.Visible)
        {
            RingLayer.Opacity = 0;
            RingLayer.Visibility = Visibility.Collapsed;
            return;
        }

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120));
        fade.Completed += (_, _) =>
        {
            if (_ringsShown) return;

            RingLayer.BeginAnimation(OpacityProperty, null);
            RingLayer.Opacity = 0;
            RingLayer.Visibility = Visibility.Collapsed;
        };
        RingLayer.BeginAnimation(OpacityProperty, fade);
    }

    private void ApplyRingProgress()
    {
        if (RingLayer.Visibility != Visibility.Visible && !_ringsShown) return;

        double ratio = Math.Clamp(_progressRatio, 0, 1);
        SetRingArc(RingLeftArc, ratio);
        SetRingArc(RingRightArc, ratio);
    }

    // Длины штриха считаются в толщинах линии; Ellipse рисует обводку внутрь своей рамки.
    private void SetRingArc(System.Windows.Shapes.Ellipse arc, double ratio)
    {
        double circumference = Math.PI * (RingSize - 2 * RingInset - RingThickness);
        // При нулевой доле круглый колпачок рисовал бы точку; на паузе дуга тускнеет.
        arc.Opacity = ratio < 0.002 ? 0 : _isPlaying ? 1 : 0.55;
        arc.StrokeDashArray = new DoubleCollection { circumference * ratio / RingThickness, circumference / RingThickness + 1 };
    }

    // ----- Полоса прогресса -----

    // Полоса видна только у свёрнутого острова в покое; в Notch Nook её нет: верхняя сторона контура лежит на краю экрана.
    private bool ProgressRimActive => Settings.IslandProgressRim && !IsNotch && _state == State.Compact && !_morphing;

    private void UpdateProgressRimShape()
    {
        if (!ProgressRimActive)
        {
            if (ProgressRim.Visibility != Visibility.Collapsed) ProgressRim.Visibility = Visibility.Collapsed;
            return;
        }

        // Линия целиком лежит внутри силуэта (а не наполовину снаружи), как и обводка тела: у конца прогресса нет выступа за край острова.
        double inset = ProgressRim.StrokeThickness / 2;
        var line = new Rect(_pillRect.X + inset, _pillRect.Y + inset, Math.Max(0, _pillRect.Width - 2 * inset), Math.Max(0, _pillRect.Height - 2 * inset));
        double radius = Math.Max(0, _pillRadius - inset);
        if (_rimBounds != line || _rimRadius != radius || ProgressRim.Data == null)
        {
            var outline = IslandOutline.Create(line, radius, fromTopCenter: true);
            ProgressRim.Data = outline;
            _rimLength = OutlineLength(outline);
            _rimBounds = line;
            _rimRadius = radius;
        }
        ProgressRim.Visibility = Visibility.Visible;
        ApplyProgressRimDash();
    }

    // Пунктир с одним штрихом длиной в пройденную долю контура: длины в WPF считаются в толщинах линии.
    private void ApplyProgressRimDash()
    {
        if (ProgressRim.Visibility != Visibility.Visible || _rimLength <= 0) return;

        double ratio = Math.Clamp(_progressRatio, 0, 1);
        double thickness = ProgressRim.StrokeThickness;
        // При нулевой доле круглый колпачок рисовал бы точку.
        ProgressRim.Opacity = ratio < 0.002 ? 0 : 1;
        double length = _rimLength / thickness;
        if (ProgressRim.StrokeDashArray is { Count: 2 } dash && dash[0] == length * ratio && dash[1] == length) return;
        ProgressRim.StrokeDashArray = new DoubleCollection { length * ratio, length };
    }

    private static double OutlineLength(Geometry geometry)
    {
        double total = 0;
        foreach (PathFigure figure in geometry.GetFlattenedPathGeometry().Figures)
        {
            Point previous = figure.StartPoint;
            foreach (PathSegment segment in figure.Segments)
            {
                IEnumerable<Point> points = segment switch
                {
                    PolyLineSegment poly => poly.Points,
                    LineSegment line => [line.Point],
                    _ => [],
                };
                foreach (Point point in points)
                {
                    total += (point - previous).Length;
                    previous = point;
                }
            }

            if (figure.IsClosed) total += (figure.StartPoint - previous).Length;
        }

        return total;
    }

    // Обводка берёт цвет акцента, пока что-то играет; иначе — нейтральная.
    private void UpdateRim()
    {
        var accent = _host.GetResolvedAccentColor();
        var target = Settings.IslandAccentRim && _isPlaying ? Color.FromArgb(0xC0, accent.R, accent.G, accent.B) : DefaultRim;
        ProgressRim.Stroke = new SolidColorBrush(Color.FromArgb(0xE6, accent.R, accent.G, accent.B));
        RingLeftArc.Stroke = RingRightArc.Stroke = ProgressRim.Stroke;
        if (ReduceMotion)
        {
            _rimBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _rimBrush.Color = target;
            return;
        }

        _rimBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(target, TimeSpan.FromMilliseconds(450)));
    }

    // ----- Состояния -----
    // Ширина свёрнутого, раскрытого острова и карточки трека меняется настройкой; меню и громкость остаются прежними.
    private double WidthFactor => Math.Clamp(Settings.IslandWidthPercent, 80, 130) / 100.0;

    private bool IsCircle => Settings.IslandShape == "Circle";

    private bool IsNotch => Settings.IslandShape == "Notch";

    // Раскрытие по наведению — часть вида Notch Nook; отдельная настройка позволяет оставить раскрытие по клику.
    private bool NotchHoverOpens => IsNotch && Settings.IslandNotchHoverOpen;

    // Notch Nook прижат к верхнему краю экрана, поэтому отступ сверху в нём не применяется.
    private double TopGap => IsNotch ? 0 : Math.Clamp(Settings.IslandTopGap, 0, 40);


    private Shape ShapeOf(State state)
    {
        // Ширина и подгонка под строку текста песни относятся к капсуле; круг всегда остаётся кругом.
        if (state == State.Compact && IsCircle) return CircleShape;

        var shape = BaseShapeOf(state);
        if (!IsNotch) shape = shape with { Radius = shape.Radius * CornerScale };
        double width = shape.Width * WidthFactor;
        // Длинное название трека раскрывает остров шире: содержимое вместе с названием получает ту же прибавку.
        if (state == State.Open) width = Math.Max(width, OpenContentWidth);
        // Со строкой текста песни свёрнутый остров растёт ровно под неё.
        if (state == State.Compact && _compactLyricsWidth is { } fitted) width = Math.Max(width, fitted);
        return state is State.Compact or State.Toast or State.Open ? shape with { Width = width } : shape;
    }

    // Настройка «Скругление углов острова» (50–130 %): во сколько раз меняется радиус; у капсулы он и так равен половине высоты.
    private double CornerScale => Settings.IslandCornerRadiusPercent / 100.0;

    private Shape BaseShapeOf(State state) => state switch
    {
        State.Toast => ToastShape,
        State.Open => _lyricsShown ? OpenLyricsShape : OpenShape,
        State.Volume => VolumeShape,
        State.Drop => DropShape,
        State.Menu => new Shape(MenuWidth, _menuHeight, 30),
        _ => IsNotch ? NotchShape : CompactShape
    };

    private CoverSpot SpotOf(State state) => state switch
    {
        State.Toast => ToastCover,
        State.Open => OpenSpot(),
        _ => IsCircle ? CircleCover : CompactCover
    };

    // Содержимое раскрытого острова стоит по центру и при расширении под текст песни не едет, поэтому обложка сдвигается на половину прироста ширины.
    private CoverSpot OpenSpot() => OpenCover with { Left = OpenCover.Left + (ShapeOf(State.Open).Width - OpenContentWidth) / 2 };

    // Ширина содержимого раскрытого острова не зависит от названия: длинный текст обрезается.
    private double OpenContentWidth => OpenShape.Width * WidthFactor;

    // Размер раскрытого вида: он сразу нужной ширины и высоты (как в версии 1.24.0), растёт форма острова; содержимое держит ширину без текста.
    private void SizeOpenView()
    {
        var shape = ShapeOf(State.Open);
        OpenView.Width = shape.Width;
        OpenView.Height = shape.Height;
        OpenContent.Width = OpenContentWidth;
    }

    private FrameworkElement ViewOf(State state) => state switch
    {
        State.Toast => ToastView,
        State.Open => OpenView,
        State.Volume => VolumeView,
        State.Drop => DropView,
        State.Menu => MenuView,
        _ => CompactView
    };

    private void SetState(State next)
    {
        if (_state == next) return;

        if (next == State.Menu) ApplyMenuRows();
        if (next == State.Open) ShowOpenVolume(_host.CurrentVolume);
        // Текст песни, оставленный включённым при сворачивании, возвращается вместе с раскрытым островом.
        if (next == State.Open && _compactLyricsOn && !_lyricsShown) SetLyricsShown(true);

        var from = ShapeOf(_state);
        var to = ShapeOf(next);
        _state = next;
        if (next != State.Open && _lyricsShown)
        {
            // Включённый текст остаётся включённым и для следующих треков, даже если у этого нашёлся только простой (или никакой):
            // свёрнутый остров показывает строки синхронного текста, когда он есть. Поиск, который ещё идёт, не сбрасывается.
            _compactLyricsOn = true;
            SetLyricsShown(false, keepLoading: _lyricsLoading);
        }
        if (next == State.Menu) RefreshMenuText();
        if (next is State.Menu or State.Open)
        {
            // Возврат масштаба пружиной двигал бы текст меню и значок громкости на каждом кадре раскрытия.
            _scale.Value = 1;
            _scale.Velocity = 0;
        }

        // Растущая форма движется мягче и с небольшим перелётом, сжимающаяся — быстрее и жёстче.
        bool growing = to.Width * to.Height >= from.Width * from.Height;
        Tune(_width, growing ? 330 : 260, growing ? 22 : 27);
        Tune(_height, growing ? 220 : 400, growing ? 22 : 33);
        // Карточка при смене трека раскрывается спокойнее, чем плеер по клику: почти без перелёта.
        if (next == State.Toast)
        {
            Tune(_width, 300, 28);
            Tune(_height, 240, 27);
        }
        foreach (var spring in new[] { _coverLeft, _coverTop, _coverSize }) Tune(spring, _height.Stiffness, DampingOf(_height));

        BeginMorph();
        SwitchView(ViewOf(next));
        if (next == State.Open) UpdatePlayback(LiveSnapshot());
        if (next == State.Compact) UpdateCompactLyric(_host.CurrentPlaybackSeconds, animate: false);
        UpdateEqualizerState();
        UpdateCoverScaleTarget();
        _toastTimer.Stop();
        _collapseTimer.Stop();
        _volumeTimer.Stop();
        if (next == State.Toast) StartToastTimer();
        else if ((next == State.Open || next == State.Menu) && !_hovered && Settings.IslandAutoCollapse && !_lyricsShown) StartCollapseTimer();
        UpdateTargets();
    }

    // Кеш в битмап на время анимации не используется: при его снятии текст перерисовывался с другим сглаживанием и «дёргался».
    // Время сворачивания берётся из настроек при каждом запуске, чтобы изменение действовало сразу.
    private void StartToastTimer()
    {
        _toastTimer.Interval = _compactLyricsOn ? ToastDurationWithLyrics : ToastDuration;
        _toastShownAt = Environment.TickCount64;
        _toastTimer.Start();
    }

    private long _toastShownAt;

    // Пока включён текст песни, карточка с названием не ждёт таймер: как только у трека пошла строка синхронного текста,
    // остров сворачивается в неё (таймер остаётся запасным вариантом, если текста нет или он ещё ищется).
    private void TryEndToastForLyric(double positionSeconds)
    {
        if (_state != State.Toast || _grab != Grab.None || !CompactLyricsActive) return;
        if (!string.Equals(_lyricsPath, _host.CurrentTrackPath, StringComparison.OrdinalIgnoreCase)) return;
        if (Environment.TickCount64 - _toastShownAt < ToastLyricMinMs) return;

        int active = LyricsService.FindActiveLineIndex(_lyrics.Lines, TimeSpan.FromSeconds(positionSeconds));
        if (active < 0 || active >= _lyrics.Lines.Count || string.IsNullOrWhiteSpace(_lyrics.Lines[active].Text)) return;

        _toastTimer.Stop();
        SetState(State.Compact);
    }

    private void StartCollapseTimer()
    {
        _collapseTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(Settings.IslandCollapseSeconds, 1, 15));
        _collapseTimer.Start();
    }

    // Смена ширины под строку песни: форма меняется без движения содержимого.
    private bool _quietMorph;

    private readonly RectangleGeometry _compactTextClip = new();

    private void ResetCompactFollow()
    {
        CompactSideShift.X = 0;
        CompactTextHost.Clip = null;
    }

    private void BeginMorph(bool quiet = false)
    {
        if (_quietMorph && !quiet) ResetCompactFollow();
        _morphing = true;
        _quietMorph = quiet;
    }

    private void UpdateTargets()
    {
        var shape = ShapeOf(_state);
        var spot = SpotOf(_state);
        bool compact = _state == State.Compact;
        double pull = RubberBand(_pull + _attractPull, MaxPull);
        double leanRaw = _leanDrag + _attractLean;
        double lean = Math.Sign(leanRaw) * RubberBand(Math.Abs(leanRaw), MaxLean);
        bool dragging = _grab is Grab.Pull or Grab.Lean;

        _width.Target = shape.Width + pull * PullWidening + Math.Abs(lean) * LeanStretch;
        _height.Target = shape.Height + pull - RubberBand(_push, MaxPull);
        _radius.Target = shape.Radius + pull * PullRounding;
        _lean.Target = lean;
        _coverLeft.Target = spot.Left;
        _coverTop.Target = spot.Top + pull / 2;
        _coverSize.Target = spot.Size;
        if (dragging) TuneForDrag(true);

        _scale.Target = dragging || ReduceMotion ? 1 : _pressed ? (compact ? PressedScale : PressedOpenScale) : _hovered && compact && !IsNotch ? HoverScale : 1;

        if (ReduceMotion) SnapToTargets();
        else StartLoop();
    }

    // Чем дальше тянут, тем слабее отклик: растяжение быстро замедляется у предела.
    private static double RubberBand(double distance, double limit) => limit * (1 - 1 / (distance * DragFollow / limit + 1));

    private void TuneForDrag(bool tight)
    {
        Tune(_width, tight ? 900 : 300, tight ? 60 : 21);
        Tune(_height, tight ? 900 : 300, tight ? 60 : 21);
        Tune(_radius, tight ? 900 : 300, tight ? 60 : 30);
        Tune(_lean, tight ? 900 : 230, tight ? 60 : 15);
        foreach (var spring in new[] { _coverLeft, _coverTop, _coverSize }) Tune(spring, tight ? 900 : 300, tight ? 60 : 21);
    }

    // В раскрытом плеере обложка уменьшается на паузе и «пружинит» обратно при возобновлении.
    private void UpdateCoverScaleTarget()
    {
        double to = _state == State.Volume || _state == State.Menu || _state == State.Drop ? 0 : _state == State.Open && !_isPlaying ? PausedCoverScale : 1;
        if (to == _coverScale.Target) return;

        bool lively = _state == State.Open && to == 1;
        Tune(_coverScale, lively ? 260 : 240, lively ? 13 : 25);
        _coverScale.Target = to;
        if (ReduceMotion) SnapToTargets();
        else StartLoop();
    }

    // ----- Кадровый цикл -----

    private void StartLoop()
    {
        if (_loopRunning) return;

        _loopRunning = true;
        _lastFrame = TimeSpan.MinValue;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopLoop()
    {
        if (!_loopRunning) return;

        _loopRunning = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private long _stallLoggedAt;
    private TimeSpan _gcPauseAtLastFrame;

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs args || args.RenderingTime == _lastFrame) return;

        double delta = _lastFrame == TimeSpan.MinValue ? 1.0 / 60 : (args.RenderingTime - _lastFrame).TotalSeconds;
        _lastFrame = args.RenderingTime;

        // Провалы кадров попадают в журнал (не чаще раза в секунду): по ним видно, на каком виде остров зависает и виновата ли сборка мусора.
        TimeSpan gcPause = GC.GetTotalPauseDuration();
        if (delta > 0.1 && Environment.TickCount64 - _stallLoggedAt > 1000)
        {
            _stallLoggedAt = Environment.TickCount64;
            Logger.Warn($"Остров: кадр занял {delta * 1000:0} мс (вид {_state}), из них сборка мусора {(gcPause - _gcPauseAtLastFrame).TotalMilliseconds:0} мс");
        }

        _gcPauseAtLastFrame = gcPause;

        if (ShouldSettleToast(_state == State.Toast, delta))
        {
            SnapToTargets();
            return;
        }

        bool moving = false;
        foreach (var spring in _springs) moving |= spring.Step(delta);
        ApplyShape();
        if (moving) return;

        EndMorph();
        StopLoop();
    }

    // После долгой блокировки WPF не растягиваем остаток короткого раскрытия на следующие кадры.
    internal static bool ShouldSettleToast(bool toast, double seconds) => toast && seconds >= 0.25;

    private void SnapToTargets()
    {
        foreach (var spring in _springs)
        {
            spring.Value = spring.Target;
            spring.Velocity = 0;
        }
        _morphing = true;
        ApplyShape();
        EndMorph();
        StopLoop();
        ApplyViewStateInstantly();
    }

    private void ApplyViewStateInstantly()
    {
        var current = ViewOf(_state);
        foreach (var view in _views)
        {
            bool isCurrent = view == current;
            view.BeginAnimation(OpacityProperty, null);
            view.Opacity = isCurrent ? 1 : 0;
            view.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            view.IsHitTestVisible = isCurrent;
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleXProperty, null);
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleYProperty, null);
            FadeScaleOf(view).ScaleX = FadeScaleOf(view).ScaleY = 1;
        }
    }

    // ----- Форма -----

    private void ApplyShape()
    {
        double w = Math.Max(_width.Value, MinPill), h = Math.Max(_height.Value, MinPill);
        double r = Math.Clamp(_radius.Value, 0, Math.Min(w, h) / 2);
        var pill = new Rect((HostWidth - w) / 2, 0, w, h);

        // Масштаб, наклон и обложка могут продолжать анимацию при неизменном контуре.
        bool notch = IsNotch;
        if (_pillRect != pill || _pillRadius != r || _pillIsNotch != notch)
        {
            _pillIsNotch = notch;
            var outline = notch ? IslandOutline.CreateNotch(pill, r, NotchEar) : IslandOutline.Create(pill, r);
            Body.Data = outline;
            Host.Clip = outline;
            // Обводка шла бы светлой линией по верхнему краю экрана, поэтому в Notch Nook её нет.
            double stroke = notch ? 0 : BodyStrokeThickness;
            if (RimLine.StrokeThickness != stroke) RimLine.StrokeThickness = stroke;
            RimLine.Data = stroke > 0
                ? IslandOutline.Create(new Rect(pill.X + stroke / 2, pill.Y + stroke / 2, Math.Max(0, pill.Width - stroke), Math.Max(0, pill.Height - stroke)), Math.Max(0, r - stroke / 2))
                : Geometry.Empty;
            _pillRect = pill;
            _pillRadius = r;

            double shadow = Math.Clamp((h - CompactMaxHeight) / ShadowFadeHeight, 0, 1);
            ShadowFar.Data = ShadowNear.Data = outline;
            ShadowFar.Opacity = shadow * 0.10;
            ShadowNear.Opacity = shadow * 0.16;
        }
        UpdateProgressRimShape();
        UpdateRings();

        FitViews(w, h);
        double scale = Math.Max(Math.Abs(_scale.Value - 1) < 0.0015 ? 1 : _scale.Value, MinScale) * UserScale;
        IslandScale.ScaleX = scale;
        IslandScale.ScaleY = scale;
        // Остаток пружины в доли пикселя сдвигал бы текст на полпикселя и размывал его.
        IslandLean.X = Math.Abs(_lean.Value) < 0.05 ? 0 : _lean.Value;
        IslandOffset.Y = TopGap + _away.Value;
        UpdateDeviceIconCounterScale(CurrentViewScale());

        double size = Math.Max(_coverSize.Value, 1);
        double radiusRatio = Settings.IslandRoundCover ? RoundCoverRadiusRatio : CoverRadiusRatio;

        // Насколько обложка «раскрыта» (0 у свёрнутого острова, 1 у раскрытого): варианты вида обложки нужны только там.
        double openness = Math.Clamp((size - 56) / 32, 0, 1);
        string coverStyle = openness > 0 ? Settings.IslandOpenCoverStyle : "Plain";
        if (coverStyle == "Vinyl") radiusRatio += (RoundCoverRadiusRatio - radiusRatio) * openness;
        // Обложка в круге круглая, а при раскрытии острова плавно возвращается к обычной форме: пока она растёт от 30 до 44 px.
        if (IsCircle) radiusRatio = RoundCoverRadiusRatio + (radiusRatio - RoundCoverRadiusRatio) * Math.Clamp((size - CircleCover.Size) / 14, 0, 1);
        double radius = size * radiusRatio;
        if (Math.Abs(size - _clipSize) > 0.05 || Math.Abs(radius - _clipRadius) > 0.05)
        {
            _clipSize = size;
            _clipRadius = radius;
            CoverHost.Width = CoverHost.Height = size;
            _coverClip.Rect = new Rect(0, 0, size, size);
            _coverClip.RadiusX = _coverClip.RadiusY = radius;
            if (CoverHost.Clip != _coverClip) CoverHost.Clip = _coverClip;
        }
        double push = Math.Max(_overshoot.Value, -VolumeOvershoot);
        VolumeStretch.ScaleX = 1 + push / VolumeTrackWidth;
        VolumeStretch.ScaleY = 1 - push / VolumeOvershoot * VolumeOvershootSquash;
        CoverScale.ScaleX = CoverScale.ScaleY = Math.Max(_coverScale.Value, MinScale);
        Canvas.SetLeft(CoverHost, pill.Left + _coverLeft.Value);
        Canvas.SetTop(CoverHost, _coverTop.Value);
        ApplyCoverStyle(coverStyle, openness, size, radius);
    }

    // Вид обложки в раскрытом острове: «Стопка» — две уменьшенные тусклые копии, выглядывающие сверху; «Свечение» — мягкое пятно цвета обложки под ней;
    // «Пластинка» — круглая обложка с бороздками и осью, которая крутится, пока играет музыка. Всё проявляется по мере раскрытия острова.
    private void ApplyCoverStyle(string style, double openness, double size, double radius)
    {
        double drawn = size * CoverScale.ScaleX, cx = Canvas.GetLeft(CoverHost) + size / 2, cy = Canvas.GetTop(CoverHost) + size / 2;

        // Вне раскрытого вида скругление даёт только обрезка CoverHost; остаток радиуса от прерванной смены обложки делал её круглой.
        if (_state != State.Open && _coverLayer is { } cover && cover.CornerRadius != default)
        {
            cover.BeginAnimation(StackRadiusProperty, null);
            cover.CornerRadius = new CornerRadius(0);
        }

        // Копии меньше обложки и поднимаются выше, чем на половину разницы размеров, иначе их верх оказался бы за обложкой: ближняя выглядывает на ~6 %,
        // дальняя на ~12 % её высоты.
        bool stack = style == "Stack";
        if (stack != _upcomingWanted)
        {
            _upcomingWanted = stack;
            _host.SetIslandUpcomingArtWanted(stack);
            if (stack) RefreshStackArt();
        }

        PlaceStackLayer(CoverStackBack1, stack && _stackExists[0], drawn * 0.9, cx, cy - drawn * 0.11, radius * 0.9 * drawn / size, openness);
        PlaceStackLayer(CoverStackBack2, stack && _stackExists[1], drawn * 0.8, cx, cy - drawn * 0.22, radius * 0.8 * drawn / size, openness);

        bool glow = style == "Glow";
        CoverGlow.Visibility = glow ? Visibility.Visible : Visibility.Collapsed;
        if (glow)
        {
            // Ползунок «Яркость свечения обложки»: сила 0,3–1,5 делает пятно ярче (до предела полной непрозрачности) и шире.
            double strength = Settings.IslandCoverGlowPercent / 100.0, span = drawn * (2.2 + 0.7 * strength);
            CoverGlow.Width = CoverGlow.Height = span;
            Canvas.SetLeft(CoverGlow, cx - span / 2);
            Canvas.SetTop(CoverGlow, cy - span / 2);
            CoverGlow.Opacity = Math.Min(1, 0.85 * strength) * openness;
        }

        _vinyl.Opacity = style == "Vinyl" ? openness : 0;
        UpdateVinylSpin();
    }

    // «Стопка» показывает обложки следующих по очереди треков: ближний позади главной обложки, за ним следующий. Нет такого трека
    // (конец очереди) — слоя нет; у трека нет обложки или она ещё грузится — серая заглушка.
    private bool _upcomingWanted;
    private static readonly Brush NoCoverPlate = Frozen(Color.FromRgb(0x3C, 0x3C, 0x44));
    private static readonly Brush NoCoverPlateFar = Frozen(Color.FromRgb(0x30, 0x30, 0x36));
    private static readonly Brush StackPlateRim = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly Brush StackNoteBrush = Frozen(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
    // Затемнение слоя стопки — чёрная вуаль, глубину задаёт её прозрачность: у ближнего 0,4, у дальнего 0,6 (вуаль 0,6 × множитель).
    private static readonly Brush StackDim = Frozen(Color.FromArgb(0x99, 0, 0, 0));
    private const double NearDim = 0.4 / 0.6;

    // Нота рисуется готовой замороженной геометрией, а не SvgPathIcon: иконка собирается асинхронно, и при смене трека нота
    // на мгновение стояла в другом месте и перескакивала.
    private static readonly Geometry NoteGeometry = FrozenGeometry(
        "M215.38,14.54A12,12,0,0,0,205.09,12.36l-128,32A12,12,0,0,0,68,56V159.35A40,40,0,1,0,92,196V113.37l104-26v40A40,40,0,1,0,220,164V24A12,12,0,0,0,215.38,14.54ZM52,212a16,16,0,1,1,16-16A16,16,0,0,1,52,212ZM92,88.63V65.37l104-26V62.63ZM180,180a16,16,0,1,1,16-16A16,16,0,0,1,180,180Z");

    private static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    // Плашка без обложки: нота по центру, около 40 % стороны, масштабируется вместе с обложкой.
    private static Grid NoCoverNote()
    {
        var box = new System.Windows.Shapes.Path
        {
            Data = NoteGeometry,
            Fill = StackNoteBrush,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        var grid = new Grid { IsHitTestVisible = false };
        foreach (var length in new[] { 3.0, 4.0, 3.0 })
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(length, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(length, GridUnitType.Star) });
        }

        Grid.SetRow(box, 1);
        Grid.SetColumn(box, 1);
        grid.Children.Add(box);
        return grid;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly bool[] _stackExists = new bool[2];

    private void OnUpcomingArtChanged()
    {
        if (_upcomingWanted) RefreshStackArt();
    }

    // Смена обложек в стопке. Вперёд содержимое известно сразу: ближний слой получает обложку дальнего и едет из его позиции, а дальний
    // выезжает из-за ближнего; так слои двигаются синхронно с главной обложкой, не дожидаясь, пока придёт обновлённый список «следующих».
    // Пока список не обновился, слои держат это сдвинутое содержимое (_staleGuard), а потом тихо подменяются настоящим.
    private readonly ImageSource?[] _stackArts = new ImageSource?[2];
    private object? _staleGuard;
    private long _stackShiftUntil;
    private int _stackShiftDirection = 1;

    private System.Windows.Controls.Border[] StackLayers => [CoverStackBack1, CoverStackBack2];

    private void RefreshStackArt()
    {
        if (!_upcomingWanted) return;

        var upcoming = _host.GetUpcomingArt(2);
        if (_staleGuard is not null)
        {
            // Список ещё прежний (ближняя обложка та же, что была до смены): не затираем сдвинутое содержимое.
            object? first = upcoming.Count > 0 && upcoming[0].Exists ? (object?)upcoming[0].Art ?? "none" : null;
            if (ReferenceEquals(first, _staleGuard) && Environment.TickCount64 < _stackShiftUntil) return;
            _staleGuard = null;
        }

        bool changed = false;
        for (int i = 0; i < 2; i++)
        {
            bool exists = i < upcoming.Count && upcoming[i].Exists;
            ImageSource? art = exists ? upcoming[i].Art : null;
            if (exists != _stackExists[i] || !ReferenceEquals(art, _stackArts[i])) changed = true;
            _stackExists[i] = exists;
            _stackArts[i] = art;
            ApplyStackLayer(i);
        }

        if (!_loopRunning) ApplyShape();

        // Назад содержимое слоёв заранее неизвестно: сдвиг запускается, когда оно пришло.
        if (changed && _stackShiftDirection < 0 && Environment.TickCount64 < _stackShiftUntil && _state == State.Open && !ReduceMotion)
        {
            _stackShiftUntil = 0;
            PlayStackShift(forward: false);
        }
    }

    // Слои непрозрачны, глубину стопки даёт затемнение: дальняя обложка темнее ближней.
    private void ApplyStackLayer(int i)
    {
        if (!_stackExists[i]) return;

        var layer = StackLayers[i];
        if (_stackArts[i] is { } art)
        {
            var brush = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            layer.Background = brush;
            layer.BorderThickness = new Thickness(0);
            layer.Child = new System.Windows.Controls.Border { Background = StackDim, Opacity = i == 0 ? NearDim : 1 };
        }
        else
        {
            // Нет обложки (или она ещё грузится): та же плашка с нотой, что и у главной обложки.
            layer.Background = i == 0 ? NoCoverPlate : NoCoverPlateFar;
            layer.BorderBrush = StackPlateRim;
            layer.BorderThickness = new Thickness(1);
            layer.Child = NoCoverNote();
        }
    }

    // Следующий трек стал текущим: ближний слой занимает содержимое дальнего, остальное придёт со списком.
    private void ShiftStackForward()
    {
        if (!_stackExists[1]) return;

        _staleGuard = _stackArts[0] is { } near ? near : _stackExists[0] ? "none" : null;
        _stackArts[0] = _stackArts[1];
        _stackExists[0] = true;
        ApplyStackLayer(0);
        ApplyShape();
        PlayStackShift(forward: true);
    }

    private void PlayStackShift(bool forward)
    {
        double drawn = _clipSize * CoverScale.ScaleX;
        if (drawn <= 0) return;

        double step = drawn * 0.11;
        // Колода: слои закрывают друг друга, поэтому прозрачность не нужна. Вперёд ближний слой поднимается из позиции дальнего и светлеет,
        // дальний с небольшим запозданием появляется сверху и тоже едет вниз; назад — наоборот, слои уходят вглубь и темнеют.
        if (forward)
        {
            ShiftStackLayer(CoverStackBack1, -step, 1, 1, 0);
            ShiftStackLayer(CoverStackBack2, -step, 1, null, 50);
            // Дальний слой появляется сверху и проявляется, а не выезжает снизу: вся колода едет вниз, как главная обложка.
            if (CoverStackBack2.Visibility == Visibility.Visible)
                CoverStackBack2.BeginAnimation(OpacityProperty, new DoubleAnimation(0, CoverStackBack2.Opacity, TimeSpan.FromMilliseconds(420)) { EasingFunction = AppleMotion.Decelerate });
        }
        else
        {
            ShiftStackLayer(CoverStackBack1, step, 1, 0, 0);
            ShiftStackLayer(CoverStackBack2, step, 1, NearDim, 50);
        }
    }

    private static void ShiftStackLayer(System.Windows.Controls.Border layer, double fromY, double fromScale, double? dimFrom, double delayMs)
    {
        if (layer.Visibility != Visibility.Visible) return;

        if (layer.RenderTransform is not TransformGroup group || group.Children.Count != 2)
        {
            group = new TransformGroup { Children = { new ScaleTransform(1, 1), new TranslateTransform() } };
            layer.RenderTransformOrigin = new Point(0.5, 0.5);
            layer.RenderTransform = group;
        }

        var scale = (ScaleTransform)group.Children[0];
        var move = (TranslateTransform)group.Children[1];
        var duration = TimeSpan.FromMilliseconds(620);
        var wait = TimeSpan.FromMilliseconds(delayMs);

        // До своей очереди слой стоит на стартовой позиции, а не на конечной (иначе при задержке он мигнул бы на месте), а после анимации
        // значение остаётся конечным.
        move.Y = fromY;
        scale.ScaleX = scale.ScaleY = fromScale;
        var slide = new DoubleAnimation(fromY, 0, duration) { BeginTime = wait, EasingFunction = AppleMotion.Snappy, FillBehavior = FillBehavior.Stop };
        slide.Completed += (_, _) => move.Y = 0;
        move.BeginAnimation(TranslateTransform.YProperty, slide);
        var grow = new DoubleAnimation(fromScale, 1, duration) { BeginTime = wait, EasingFunction = AppleMotion.Snappy, FillBehavior = FillBehavior.Stop };
        grow.Completed += (_, _) => scale.ScaleX = scale.ScaleY = 1;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);

        // Вуаль меняется вместе с движением: без этого слой на старте был бы темнее или светлее, чем обложка, из которой он «вырос».
        if (dimFrom is { } from && layer.Child is System.Windows.Controls.Border dim)
            dim.BeginAnimation(OpacityProperty, new DoubleAnimation(from, dim.Opacity, duration) { BeginTime = wait, EasingFunction = AppleMotion.Decelerate });
    }

    private static void PlaceStackLayer(System.Windows.Controls.Border layer, bool shown, double size, double cx, double cy, double radius, double opacity)
    {
        layer.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown) return;

        layer.Width = layer.Height = size;
        if (layer.Child is System.Windows.Controls.Border dim) dim.CornerRadius = new CornerRadius(radius);
        layer.CornerRadius = new CornerRadius(radius);
        layer.Opacity = opacity;
        Canvas.SetLeft(layer, cx - size / 2);
        Canvas.SetTop(layer, cy - size / 2);
    }

    // Пластинка вращается, пока остров раскрыт и музыка играет; при паузе замедляется и замирает (докручивает на несколько градусов).
    // В любом другом виде обложки угол возвращается к нулю сразу, иначе обложка осталась бы повёрнутой.
    private void UpdateVinylSpin()
    {
        bool vinyl = Settings.IslandOpenCoverStyle == "Vinyl";
        if (!vinyl)
        {
            if (_spinning || CoverSpin.Angle != 0)
            {
                _spinning = false;
                CoverSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                CoverSpin.Angle = 0;
            }

            return;
        }

        bool want = _state == State.Open && _isPlaying && !ReduceMotion;
        if (want == _spinning) return;

        _spinning = want;
        double angle = CoverSpin.Angle;
        CoverSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        CoverSpin.Angle = angle;
        if (want)
            CoverSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(angle, angle + 360, TimeSpan.FromSeconds(7)) { RepeatBehavior = RepeatBehavior.Forever });
        else if (!ReduceMotion)
            CoverSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(angle, angle + 36, TimeSpan.FromMilliseconds(900)) { EasingFunction = AppleMotion.Decelerate });
    }

    // Бороздки (кольца), этикетка с отверстием и ось: рисуются в квадрате 100×100 и растягиваются на обложку.
    private static System.Windows.Controls.Viewbox BuildVinyl()
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 100, Height = 100 };
        void Ring(double inset, string stroke, double thickness, string? fill = null)
        {
            var ellipse = new System.Windows.Shapes.Ellipse
            {
                Width = 100 - 2 * inset,
                Height = 100 - 2 * inset,
                Stroke = (Brush)new BrushConverter().ConvertFromString(stroke)!,
                StrokeThickness = thickness,
                Fill = fill is null ? null : (Brush)new BrushConverter().ConvertFromString(fill)!,
            };
            Canvas.SetLeft(ellipse, inset);
            Canvas.SetTop(ellipse, inset);
            canvas.Children.Add(ellipse);
        }

        Ring(6, "#26000000", 0.8);
        Ring(14, "#1FFFFFFF", 0.6);
        Ring(22, "#26000000", 0.8);
        Ring(30, "#1FFFFFFF", 0.6);
        Ring(41, "#40FFFFFF", 0.8, "#FF0A0A0A");
        Ring(47.5, "#00000000", 0, "#FF2A2A2A");
        var overlay = new System.Windows.Controls.Viewbox { Stretch = Stretch.Uniform, Child = canvas, Opacity = 0, IsHitTestVisible = false };
        System.Windows.Controls.Panel.SetZIndex(overlay, 100);
        return overlay;
    }

    // Пока форма меняется, вид подгоняется под неё: уменьшается и сдвигается, чтобы не вылезать за края.
    private void FitViews(double w, double h)
    {
        if (!_morphing) return;

        foreach (var view in _views)
        {
            // Меню и плеер открывает рост формы, а не масштаб: масштабируемые значки и текст дрожат.
            if (view.Visibility != Visibility.Visible || IsSteady(view) || view == ToastView) continue;

            // Смена ширины под строку песни: вид уже конечной ширины и стоит на месте (без масштаба и без раскладки на каждом кадре),
            // форма лишь открывает его; окно текста обрезается по текущей ширине формы, значки у правого края едут за краем.
            if (_quietMorph && view == CompactView)
            {
                double gap = (w - view.Width) / 2;
                double pixel = VisualTreeHelper.GetDpi(this).DpiScaleX;
                CompactSideShift.X = Math.Round(gap * pixel) / pixel;
                _compactTextClip.Rect = new Rect(-gap, 0, Math.Max(0, w - CompactTextHost.Margin.Left - CompactTextHost.Margin.Right), view.Height);
                if (CompactTextHost.Clip is null) CompactTextHost.Clip = _compactTextClip;
                double vertical = h / view.Height;
                var steady = FitScaleOf(view);
                bool unit = Math.Abs(vertical - 1) < ViewScaleSnap;
                steady.ScaleX = steady.ScaleY = unit ? 1 : Math.Clamp(vertical, MinViewScale, MaxViewScale);
                OffsetOf(view).Y = unit ? SnapToDevice((h - view.Height) / 2) : (h - view.Height) / 2;
                continue;
            }

            double scale = Math.Clamp(Math.Min(w / view.Width, h / view.Height), MinViewScale, MaxViewScale);
            // Хвост пружины даёт масштаб 0,999… и сдвиг в доли пикселя: текст в это время мылился до самой остановки формы. Рядом с единицей
            // вид стоит ровно, а сдвиг ложится на целый пиксель устройства.
            if (Math.Abs(scale - 1) < ViewScaleSnap) scale = 1;
            var fit = FitScaleOf(view);
            fit.ScaleX = fit.ScaleY = scale;
            OffsetOf(view).Y = scale == 1 ? SnapToDevice((h - view.Height) / 2) : (h - view.Height) / 2;
        }
    }

    private const double ViewScaleSnap = 0.004;

    // Ближайшая координата, которая после масштаба окна падает на целый пиксель экрана.
    private double SnapToDevice(double value)
    {
        double pixel = VisualTreeHelper.GetDpi(this).DpiScaleY * Math.Max(IslandScale.ScaleY, MinScale);
        return Math.Round(value * pixel) / pixel;
    }

    private void EndMorph()
    {
        if (!_morphing || _grab == Grab.Pull) return;

        _morphing = false;
        if (_quietMorph) ResetCompactFollow();
        _quietMorph = false;
        foreach (var view in _views)
        {
            FitScaleOf(view).ScaleX = FitScaleOf(view).ScaleY = 1;
            OffsetOf(view).Y = 0;
        }
        UpdateProgressRimShape();
        UpdateRings();
    }

    // Движение формы передаёт растяжение трансформом: его считает поток отрисовки, в отличие от размытия, которое
    // в прозрачном окне стоило кадров. Масштаб меняется на единицы процентов, поэтому текст остаётся чётким.
    // Виды с мелким текстом и значками не масштабируются при раскрытии: их открывает только рост формы с обрезкой.
    private bool IsSteady(FrameworkElement view) => view == MenuView || view == OpenView;

    // Карточка трека тоже не масштабируется при раскрытии: масштаб вместе с формой размывал название и исполнителя.
    private bool KeepsScale(FrameworkElement view) => IsSteady(view) || view == ToastView;

    private static ScaleTransform FadeScaleOf(FrameworkElement view) => (ScaleTransform)((TransformGroup)view.RenderTransform).Children[0];
    private static ScaleTransform FitScaleOf(FrameworkElement view) => (ScaleTransform)((TransformGroup)view.RenderTransform).Children[1];
    private static TranslateTransform OffsetOf(FrameworkElement view) => (TranslateTransform)((TransformGroup)view.RenderTransform).Children[2];

    // ----- Смена видов -----

    private void SwitchView(FrameworkElement next)
    {
        if (ReduceMotion)
        {
            ApplyViewStateInstantly();
            return;
        }

        foreach (var view in _views)
            if (view != next && view.Visibility == Visibility.Visible) FadeOut(view);
        FadeIn(next);
        TrackDeviceIconScale();
    }

    // Значку задаётся обратный масштаб острова и вида, чтобы его размер не менялся; положение выравнивается (см. SnapToPixels).
    private bool _deviceIconTracking;

    // Отслеживание нужно и когда свёрнутый вид появляется, и когда он уходит (остров раскрывается): в обоих случаях его масштаб
    // меняется на каждом кадре.
    private void TrackDeviceIconScale()
    {
        if ((DeviceIcon.Visibility != Visibility.Visible && CompactIndicator.Visibility != Visibility.Visible)
            || CompactView.Visibility != Visibility.Visible || _deviceIconTracking) return;

        _deviceIconTracking = true;
        CompositionTarget.Rendering += OnDeviceIconRendering;
    }

    // Масштаб вида, пока идёт его появление или подгонка; когда вид устоялся (и не отслеживается), он равен 1.
    private double CurrentViewScale() =>
        _deviceIconTracking ? FadeScaleOf(CompactView).ScaleX * FitScaleOf(CompactView).ScaleX : 1;

    private void UpdateDeviceIconCounterScale(double viewScale)
    {
        double hover = Math.Max(_scale.Value, MinScale);
        double total = hover * viewScale;
        // Остаток пружины в доли процента не компенсируется: иначе значок размывался бы дробным масштабом.
        double counter = Math.Abs(total - 1) < 0.002 ? 1 : 1 / Math.Max(total, 0.05);
        DeviceIconCounterScale.ScaleX = DeviceIconCounterScale.ScaleY = counter;
        // Столбики эквалайзера тоже не растягиваются вместе с островом при наведении: дробный масштаб делал бы их шире и мутнее.
        CompactIndicatorCounterScale.ScaleX = CompactIndicatorCounterScale.ScaleY = counter;
        SnapToPixels(DeviceIcon, DeviceIconSnap, total * UserScale);
        SnapToPixels(CompactIndicator, CompactIndicatorSnap, total * UserScale);
    }

    // Значок выравнивается по физическому пикселю: при дробном положении его тонкие линии мерцают.
    // Вызывается после записи всех трансформаций острова; сдвиг делится на масштаб предков.
    private void SnapToPixels(FrameworkElement element, TranslateTransform snap, double ancestorScale)
    {
        snap.X = snap.Y = 0;
        if (!element.IsVisible || ancestorScale < 0.05) return;

        try
        {
            Point origin = element.TransformToAncestor(this).Transform(new Point(0, 0));
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double shiftX = Math.Round(origin.X * dpi.DpiScaleX) / dpi.DpiScaleX - origin.X;
            double shiftY = Math.Round(origin.Y * dpi.DpiScaleY) / dpi.DpiScaleY - origin.Y;
            snap.X = shiftX / ancestorScale;
            snap.Y = shiftY / ancestorScale;
        }
        catch (InvalidOperationException)
        {
            // Значок ещё не в визуальном дереве окна: поправка не нужна.
        }
    }

    private void OnDeviceIconRendering(object? sender, EventArgs e)
    {
        double view = FadeScaleOf(CompactView).ScaleX * FitScaleOf(CompactView).ScaleX;
        bool settled = (DeviceIcon.Visibility != Visibility.Visible && CompactIndicator.Visibility != Visibility.Visible) || CompactView.Visibility != Visibility.Visible
            || (!_morphing && Math.Abs(view - 1) < 0.002);
        UpdateDeviceIconCounterScale(settled ? 1 : view);
        if (!settled) return;

        CompositionTarget.Rendering -= OnDeviceIconRendering;
        _deviceIconTracking = false;
    }

    private void FadeOut(FrameworkElement view)
    {
        view.IsHitTestVisible = false;

        if (!KeepsScale(view))
        {
            var shrink = new DoubleAnimation(FadeOutScale, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        }

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            // Вид мог успеть вернуться (быстрая смена состояний подряд): тогда его не прячем.
            if (view == ViewOf(_state)) return;
            view.Visibility = Visibility.Collapsed;
        };
        view.BeginAnimation(OpacityProperty, fade);
    }

    private void FadeIn(FrameworkElement view)
    {
        bool fresh = view.Visibility != Visibility.Visible || view.Opacity < 0.05;
        view.Visibility = Visibility.Visible;
        view.IsHitTestVisible = true;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (!KeepsScale(view))
        {
            var grow = new DoubleAnimation(1, TimeSpan.FromMilliseconds(380)) { BeginTime = FadeInDelay, EasingFunction = ease };
            if (fresh) grow.From = FadeInScale;
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            FadeScaleOf(view).BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        }
        if (fresh && IsSteady(view) && !ReduceMotion)
        {
            // Элементы списка проявляются по очереди и чуть всплывают снизу, сам вид быстро становится видимым.
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(100)));
            // В меню строки только проявляются: при подъёме на доли пикселя дрожали значки и ползунки скорости и тона.
            if (view == OpenView)
                Reveal([OpenTitleStack, OpenSeekRow, LeftSideButton, RightSideButton, OpenTransport, OpenIndicator], lift: true);
            else
                Reveal(MenuRows.Cast<UIElement>().ToArray(), lift: false);
            return;
        }

        view.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(240)) { BeginTime = FadeInDelay });
    }

    private static readonly TimeSpan RevealStagger = TimeSpan.FromMilliseconds(38), RevealRun = TimeSpan.FromMilliseconds(520), RevealShow = TimeSpan.FromMilliseconds(280);
    private const double RevealRise = 9;

    // Элементы появляются по очереди: ждут своей очереди прозрачными, затем растворяются и поднимаются на место.
    private void Reveal(IReadOnlyList<UIElement> elements, bool lift)
    {
        var ease = AppleMotion.Decelerate;
        var wait = FadeInDelay;
        foreach (var element in elements)
        {
            if (element.Visibility != Visibility.Visible) continue;

            var show = Delayed(0, 1, wait, RevealShow, AppleMotion.Standard);
            show.Completed += (_, _) => element.BeginAnimation(OpacityProperty, null);
            element.BeginAnimation(OpacityProperty, show);

            // Мелкие значки и эквалайзер только проявляются: плавный сдвиг на доли пикселя виден как дрожание.
            var move = !lift || element is System.Windows.Controls.Button or IslandIndicator || element == OpenSeekRow ? null : element.RenderTransform as TranslateTransform;
            if (move is null && lift && element is not System.Windows.Controls.Button and not IslandIndicator && element != OpenSeekRow && element.RenderTransform == Transform.Identity)
                element.RenderTransform = move = new TranslateTransform();
            if (move is { IsFrozen: false })
            {
                var rise = Delayed(RevealRise, 0, wait, RevealRun, ease);
                var target = move;
                rise.Completed += (_, _) => target.BeginAnimation(TranslateTransform.YProperty, null);
                move.BeginAnimation(TranslateTransform.YProperty, rise);
            }

            wait += RevealStagger;
        }
    }

    private static DoubleAnimationUsingKeyFrames Delayed(double from, double to, TimeSpan wait, TimeSpan run, IEasingFunction? ease)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = wait + run };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(wait)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(wait + run), ease));
        return animation;
    }

    // ----- Указатель -----

    private void Island_MouseEnter(object sender, MouseEventArgs e)
    {
        _hovered = true;
        _collapseTimer.Stop();
        if (NotchHoverOpens && _state == State.Compact && _grab == Grab.None) _hoverOpenTimer.Start();
        UpdateTargets();
    }

    private void Island_MouseLeave(object sender, MouseEventArgs e)
    {
        _hovered = _pressed = false;
        _hoverOpenTimer.Stop();
        UpdateTargets();
        // Раскрытое наведением Notch Nook сворачивается само, даже если автосворачивание выключено.
        if (IsCardOpen && (Settings.IslandAutoCollapse || NotchHoverOpens) && !_lyricsShown) StartCollapseTimer();
    }

    private void Island_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = true;
        if (Island.CaptureMouse())
        {
            _grab = Grab.Held;
            _grabStart = e.GetPosition(this);
            _grabbedBottom = IsCardOpen && e.GetPosition(Island).Y >= _height.Value - CollapseZone;
        }
        UpdateTargets();
    }

    private void Island_MouseMove(object sender, MouseEventArgs e)
    {
        if (_moveMode)
        {
            MoveIslandWithCursor();
            return;
        }

        if (_grab == Grab.None) return;

        Vector moved = e.GetPosition(this) - _grabStart;
        if (_grab == Grab.Held)
        {
            if (Math.Abs(moved.X) < DragThreshold && Math.Abs(moved.Y) < DragThreshold) return;
            _grab = Math.Abs(moved.X) > Math.Abs(moved.Y) ? Grab.Lean : Grab.Pull;
            if (_grab == Grab.Pull) BeginMorph();
        }

        // Свёрнутый остров вытягивается вниз, а раскрытый и меню подталкиваются вверх только за нижнюю полосу.
        if (_grab == Grab.Pull)
        {
            _pull = IsCardOpen ? 0 : Math.Max(moved.Y, 0) / UserScale;
            _push = _grabbedBottom ? Math.Max(-moved.Y, 0) / UserScale : 0;
        }
        else _leanDrag = moved.X / UserScale;

        // Вытянули достаточно: раскрываем сразу, не дожидаясь отпускания кнопки, и дальше движение курсора раскрытие не прерывает.
        if (_grab == Grab.Pull && _pull >= PullToOpen && !IsCardOpen)
        {
            _pressed = false;
            ReleaseGrab();
            SetState(State.Open);
        }
        else if (_grab == Grab.Pull && _push >= PushToClose && IsCardOpen)
        {
            _pressed = false;
            ReleaseGrab();
            // Курсор после жеста часто проезжает по капсуле: без паузы Notch Nook тут же раскрылся бы снова.
            _hoverBlockedUntil = Environment.TickCount64 + 800;
            SetState(State.Compact);
        }

        UpdateTargets();
    }

    private void Island_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_moveMode)
        {
            EndIslandMove();
            e.Handled = true;
            return;
        }

        if (!_pressed) return;

        _pressed = false;
        var grab = _grab;
        double pulled = _pull, leant = _leanDrag;
        ReleaseGrab();

        switch (grab)
        {
            case Grab.Held when _state == State.Open && Settings.IslandCoverPreview && IsOverCover(e):
                _host.ShowCoverPreview(this);
                break;
            case Grab.Held:
                SetState(IsCardOpen ? State.Compact : State.Open);
                break;
            case Grab.Pull when pulled >= PullToOpen && !IsCardOpen:
                SetState(State.Open);
                break;
            case Grab.Lean when Math.Abs(leant) >= LeanToSkip:
                bool toNext = (leant < 0) != Settings.IslandSwipeInverted;
                Skip(toNext ? 1 : -1);
                break;
        }

        UpdateTargets();
    }

    private bool IsOverCover(MouseEventArgs e)
    {
        var point = e.GetPosition(CoverHost);
        return point.X >= 0 && point.Y >= 0 && point.X <= CoverHost.ActualWidth && point.Y <= CoverHost.ActualHeight;
    }

    private void Island_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_moveMode)
        {
            EndIslandMove();
            return;
        }

        if (_grab == Grab.None) return;

        _pressed = false;
        ReleaseGrab();
        UpdateTargets();
    }

    private void ReleaseGrab()
    {
        _grab = Grab.None;
        _pull = _push = _leanDrag = 0;
        TuneForDrag(false);
        BeginMorph();
        if (Island.IsMouseCaptured) Island.ReleaseMouseCapture();
    }

    // Когда значок подтолкнули нажатием на кнопку: тот же переход трека, пришедший позже, второй раз его не толкает.
    private long _nudgedAt;

    private void Skip(int direction)
    {
        _nudgedAt = Environment.TickCount64;
        Nudge(direction > 0 ? NextNudge : PrevNudge, direction);
        if (direction > 0) _host.ExternalNext();
        else _host.ExternalPrev();
    }

    // Значок переключения «подталкивается» в сторону движения и возвращается пружиной с лёгким отскоком.
    private void Nudge(TranslateTransform transform, int direction)
    {
        if (ReduceMotion) return;

        var bump = new DoubleAnimationUsingKeyFrames();
        bump.KeyFrames.Add(new EasingDoubleKeyFrame(direction * 7, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))) { EasingFunction = AppleMotion.Decelerate });
        bump.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(560))) { EasingFunction = AppleMotion.Lively });
        transform.BeginAnimation(TranslateTransform.XProperty, bump);
    }

    // ----- Данные трека -----

    private DispatcherOperation? _initialTrackUpdate;

    private void OnTrackInfoChanged(string title, string artist, Brush? art)
    {
        if (_initialTrackUpdate is null) UpdateTrackInfo(title, artist, art, announce: true);
    }

    // Некорректный Unicode (одиночный суррогат в теге) не должен ронять остров: тогда текст остаётся как есть.
    private static string ComposeText(string text)
    {
        try
        {
            return text.Normalize(System.Text.NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    private void UpdateTrackInfo(string title, string artist, Brush? art, bool announce)
    {
        long started = Stopwatch.GetTimestamp();
        _trackInfoStages.Clear();
        _trackInfoStageStart = started;
        UpdateTrackInfoCore(title, artist, art, announce);
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (ms > 25) Logger.Warn($"Остров: обновление трека заняло {ms:0} мс (вид {_state}): {string.Join(", ", _trackInfoStages.Select(stage => $"{stage.Name} {stage.Ms:0} мс"))}");
    }

    private readonly List<(string Name, double Ms)> _trackInfoStages = new(9);
    private long _trackInfoStageStart;

    private void MarkTrackInfoStage(string name)
    {
        long now = Stopwatch.GetTimestamp();
        _trackInfoStages.Add((name, Stopwatch.GetElapsedTime(_trackInfoStageStart, now).TotalMilliseconds));
        _trackInfoStageStart = now;
    }

    private void UpdateTrackInfoCore(string title, string artist, Brush? art, bool announce)
    {
        // Теги бывают в разложенном виде (й = и + знак краткости): приводим к обычному, чтобы буква не распадалась на части при анимации и переносе.
        title = ComposeText(title);
        artist = ArtistCredits.ForDisplay(ComposeText(artist));

        bool newTrack = title.Length > 0 && title != _lastTitle;
        _lastTitle = title;

        // Анимируется только текст того вида, который сейчас на экране; остальные меняются мгновенно, пока скрыты.
        bool live = announce && !ReduceMotion;
        bool showToast = announce && newTrack && Settings.IslandTrackToast && !IsAway
            && !(Settings.IslandQuietInGames && _host.EffectiveGameOverlayCompatibilityEnabled);
        if (_compactLyricsOn && _host.CurrentTrackPath != _lyricsPath)
        {
            _lyrics = LyricsDocument.Empty;
            _lyricsLine = int.MinValue;
            StopLyricMotion();
            _lyricBaseLine = int.MinValue;
            ClearReadAlong();
        }

        string compactText = CompactText(_host.CurrentPlaybackSeconds);
        if (CompactTitle.Text != compactText) StopCompactMarquee();
        RollText(CompactTitle, CompactTitleRoll, compactText, live && _state == State.Compact && !showToast, Settings.IslandWordRoll, default,
            // При закрытии карточки UpdateCompactLyric измерит уже актуальную строку.
            showToast && _state is State.Compact or State.Toast ? null : () => FitCompactWidth(compactText),
            CompactRollWidth, inDelayMs: CompactGrowDelay);
        MarkTrackInfoStage("строка свёрнутого");
        RollText(ToastTitle, ToastTitleRoll, title, live && _state == State.Toast, Settings.IslandWordRoll, default, null, ToastTitleWidth);
        MarkTrackInfoStage("название карточки");
        // Исполнитель только гаснет и проявляется на месте: вертикальный сдвиг размывал текст и дёргал строку при серии переключений.
        SwapText(ToastArtist, artist, live && _state == State.Toast, TimeSpan.FromMilliseconds(45), slide: false);
        RollText(OpenTitle, OpenTitleRoll, title, live && _state == State.Open, Settings.IslandWordRoll, default, null, OpenTitle.ActualWidth, inDelayMs: CompactGrowDelay);
        SwapText(OpenArtist, artist, live && _state == State.Open, TimeSpan.FromMilliseconds(45), slide: false, inDelayMs: CompactGrowDelay);
        MarkTrackInfoStage("раскрытый вид");

        // Трек переключили не кнопкой острова (горячая клавиша, другое окно): значок в раскрытом острове подталкивается так же.
        int skipped = _host.LastTrackChangeDirection;
        if (newTrack && live && _state == State.Open && skipped != 0 && Environment.TickCount64 - _nudgedAt > 800)
            Nudge(skipped > 0 ? NextNudge : PrevNudge, Math.Sign(skipped));

        MarkTrackInfoStage("значки");
        if (!ReferenceEquals(art, _shownArt) || _coverLayer is null)
        {
            _shownArt = art;
            ShowCover(art, _host.LastTrackChangeDirection, animate: announce && !ReduceMotion);
        }

        MarkTrackInfoStage("обложка");
        // Очередь сдвинулась: стопка показывает обложки уже других следующих треков (даже если обложка у альбома та же).
        if (newTrack)
        {
            _stackShiftDirection = _host.LastTrackChangeDirection >= 0 ? 1 : -1;
            bool shiftStack = live && _state == State.Open && _upcomingWanted;
            _stackShiftUntil = shiftStack ? Environment.TickCount64 + 1500 : 0;
            if (shiftStack && _stackShiftDirection > 0) ShiftStackForward();
            RefreshStackArt();
        }

        MarkTrackInfoStage("стопка");
        RefreshControlStates();
        if (_state == State.Open) UpdatePlayback(LiveSnapshot());
        MarkTrackInfoStage("состояние");
        RefreshSeekLines();
        MarkTrackInfoStage("сегменты");
        if ((_lyricsShown || _compactLyricsOn) && _host.CurrentTrackPath != _lyricsPath) StartLyricsLoad();

        MarkTrackInfoStage("текст");
        // Состояние воспроизведения при смене трека может прийти позже названия, поэтому «играет» здесь не проверяется.
        if (!showToast) return;

        // Новый трек: свёрнутый остров на пару секунд раскрывается в карточку, раскрытый плеер остаётся как есть.
        if (_state == State.Compact)
        {
            SetState(State.Toast);
            RollIn(ToastTitle, ToastTitleRoll, title, live && Settings.IslandWordRoll, ToastTitleWidth);
        }
        else if (_state == State.Toast)
        {
            _toastTimer.Stop();
            StartToastTimer();
        }
    }

    // Старый текст уходит вверх и гаснет, новый выезжает снизу; замена происходит, пока текст невидим, поэтому без скачка раскладки.
    // applied вызывается, когда новый текст уже стоит на месте (сразу или после исчезновения старого).
    // Ширина строки названия в карточке: до первой раскладки ActualWidth у скрытой карточки равна нулю.
    private double ToastTitleWidth => Math.Max(0, ToastView.Width - 94);

    // Карточка только что раскрылась: название выезжает по буквам. Текст в TextBlock уже заменён, пока карточка была скрыта.
    private static void RollIn(TextBlock block, WordRollLayer layer, string text, bool enabled, double availableWidth)
    {
        string? display = enabled ? WordRollLayer.Fit(text, block, availableWidth) : null;
        if (display is null) return;

        block.BeginAnimation(OpacityProperty, null);
        block.Text = text;
        layer.Show(text, display, block, null, animate: true);
    }

    private void RollText(TextBlock block, WordRollLayer layer, string text, bool animate, bool rollEnabled, TimeSpan delay, Action? applied,
        double availableWidth, double outMs = 120, double inMs = 260, bool slide = true, double slideMs = -1, Func<double>? inDelayMs = null, bool ghost = true)
    {
        bool rolled = layer.Active;
        string? display = animate && rollEnabled ? WordRollLayer.Fit(text, block, availableWidth) : null;
        if (display is null)
        {
            layer.Clear();
            block.BeginAnimation(OpacityProperty, null);
            block.Opacity = 1;
            SwapText(block, text, animate, delay, applied, outMs, inMs, slide, slideMs, inDelayMs, ghost);
            return;
        }

        if ((rolled ? layer.FullText : block.Text) == text)
        {
            applied?.Invoke();
            return;
        }

        _pendingText.Remove(block);
        string previous = block.Text;
        block.Text = text;
        block.BeginAnimation(OpacityProperty, null);
        string? previousDisplay = rolled || string.IsNullOrEmpty(previous)
            ? null
            : WordRollLayer.Fit(previous, block, availableWidth) ?? previous;
        layer.Show(text, display, block, previousDisplay, animate: true);
        applied?.Invoke();
    }

    private const double SlideDistance = 6;

    private readonly Dictionary<TextBlock, TextGhostAdorner> _ghosts = new();

    private void RemoveGhost(TextBlock block, TextGhostAdorner? only = null)
    {
        if (!_ghosts.TryGetValue(block, out TextGhostAdorner? ghost) || (only is not null && !ReferenceEquals(ghost, only))) return;

        _ghosts.Remove(block);
        AdornerLayer.GetAdornerLayer(block)?.Remove(ghost);
    }

    // Смена с перекрытием: старый текст гаснет в адорнере, а новый уже проявляется в самом блоке. Раньше строка сначала гасла целиком, потом
    // появлялась новая, и между ними была пустота, из-за которой смена выглядела сухой. Без слоя адорнеров или без видимого старого текста
    // возвращает false, и работает прежняя последовательная смена.
    private bool TrySwapWithGhost(TextBlock block, TranslateTransform move, string text, TimeSpan delay, Action? applied, double inMs, double slideMs, Func<double>? inDelayMs)
    {
        if (!block.IsLoaded || block.ActualWidth <= 0 || string.IsNullOrEmpty(block.Text)) return false;

        AdornerLayer? layer = AdornerLayer.GetAdornerLayer(block);
        if (layer is null) return false;

        _pendingText.Remove(block);
        RemoveGhost(block);
        double shownOpacity = block.Opacity, shownY = move.Y;
        if (shownOpacity > 0.02)
        {
            var ghost = new TextGhostAdorner(block, block.Text, block.ActualWidth, shownOpacity, shownY);
            layer.Add(ghost);
            _ghosts[block] = ghost;
            ghost.Play(GhostFadeMs, SlideDistance, delay, AppleMotion.Standard, () => RemoveGhost(block, ghost));
        }

        block.Text = text;
        applied?.Invoke();

        // Остров ещё растёт под эту строку: она проявляется, когда форма почти доросла. Начало чуть позже старта ухода, чтобы тексты
        // перекрывались, а не лежали друг на друге с полной яркостью.
        var wait = delay + TimeSpan.FromMilliseconds((inDelayMs?.Invoke() ?? 0) + GhostLeadMs);
        block.BeginAnimation(OpacityProperty, null);
        block.Opacity = 0;
        move.BeginAnimation(TranslateTransform.YProperty, null);
        move.Y = SlideDistance;
        var easeOut = AppleMotion.Decelerate;
        move.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(SlideDistance, 0, TimeSpan.FromMilliseconds(slideMs > 0 ? slideMs : inMs * 0.85)) { BeginTime = wait, EasingFunction = easeOut });
        var reveal = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(inMs * 1.2)) { BeginTime = wait, EasingFunction = easeOut };
        // Часы после показа снимаются: удерживающая анимация оставляла бы текст в «анимированной» отрисовке и он выглядел бы мягче.
        reveal.Completed += (_, _) =>
        {
            block.BeginAnimation(OpacityProperty, null);
            block.Opacity = 1;
            move.BeginAnimation(TranslateTransform.YProperty, null);
            move.Y = 0;
        };
        block.BeginAnimation(OpacityProperty, reveal);
        return true;
    }

    private const double GhostFadeMs = 190, GhostLeadMs = 50;

    private void SwapText(TextBlock block, string text, bool animate, TimeSpan delay, Action? applied = null, double outMs = 120, double inMs = 260, bool slide = true, double slideMs = -1, Func<double>? inDelayMs = null, bool ghost = true)
    {
        var move = (TranslateTransform)block.RenderTransform;
        if (!animate)
        {
            _pendingText.Remove(block);
            block.BeginAnimation(OpacityProperty, null);
            move.BeginAnimation(TranslateTransform.YProperty, null);
            block.Text = text;
            block.Opacity = 1;
            move.Y = 0;
            applied?.Invoke();
            return;
        }

        if (block.Text == text)
        {
            applied?.Invoke();
            return;
        }

        if (slide && ghost && TrySwapWithGhost(block, move, text, delay, applied, inMs, slideMs, inDelayMs)) return;

        _pendingText[block] = text;
        var easeIn = AppleMotion.Accelerate;
        // Сдвиг плавный и короткий: старая строка чуть уходит вверх, пока гаснет, новая приходит снизу на те же 6 px. Движение кончается раньше
        // проявления (0,75 длительности), чтобы последние доли пикселя проходили на ещё полупрозрачном тексте и не были видны как «шаг».
        // Привязка к целым пикселям (как было раньше) давала ступенчатое, дёрганое движение.
        if (slide)
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-SlideDistance, TimeSpan.FromMilliseconds(outMs)) { BeginTime = delay, EasingFunction = easeIn });

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(outMs)) { BeginTime = delay, EasingFunction = easeIn };
        fade.Completed += (_, _) =>
        {
            if (!_pendingText.Remove(block, out string? latest)) return;

            block.Text = latest;
            applied?.Invoke();
            var easeOut = AppleMotion.Decelerate;
            // Остров ещё растёт под эту строку: она проявляется, когда форма почти доросла, а не раскрывается из центра.
            var wait = TimeSpan.FromMilliseconds(inDelayMs?.Invoke() ?? 0);
            // До начала задержанной анимации свойство возвращается к базовому значению: пока строка ждёт, она должна быть невидима.
            block.Opacity = 0;
            if (slide)
                move.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(SlideDistance, 0, TimeSpan.FromMilliseconds(slideMs > 0 ? slideMs : inMs * 0.75)) { BeginTime = wait, EasingFunction = easeOut });
            var reveal = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(inMs)) { BeginTime = wait, EasingFunction = easeOut };
            // Закончившаяся анимация, удерживающая значение, остаётся на элементе и держит текст в «анимированной» отрисовке: после показа
            // часы снимаются, а свойства получают конечные значения, как у обычного неподвижного текста.
            reveal.Completed += (_, _) =>
            {
                if (_pendingText.ContainsKey(block)) return;
                block.BeginAnimation(OpacityProperty, null);
                block.Opacity = 1;
                move.BeginAnimation(TranslateTransform.YProperty, null);
                move.Y = 0;
            };
            block.BeginAnimation(OpacityProperty, reveal);
        };
        block.BeginAnimation(OpacityProperty, fade);
    }

    // Смена обложки («Колода»: новая накрывает прежнюю, «Лента»: обе едут одной лентой на пружине).
    // Радиус скругления слоя делится на масштаб, чтобы при сжатии углы выглядели прежними.
    private static readonly DependencyProperty StackRadiusProperty = DependencyProperty.RegisterAttached(
        "StackRadius", typeof(double), typeof(IslandPlayerWindow),
        new PropertyMetadata(0.0, (d, e) =>
        {
            if (d is System.Windows.Controls.Border border) border.CornerRadius = new CornerRadius((double)e.NewValue);
        }));

    private void ShowCover(Brush? art, int direction, bool animate)
    {
        var old = _coverLayer;
        // При быстром переключении незавершённые переходы не должны удерживать старые обложки.
        for (int i = CoverHost.Children.Count - 1; i >= 0; i--)
        {
            var child = CoverHost.Children[i];
            if (child != old && child != _vinyl) CoverHost.Children.RemoveAt(i);
        }
        var scale = new ScaleTransform(1, 1);
        var move = new TranslateTransform();
        var layer = new System.Windows.Controls.Border
        {
            Background = art ?? NoCoverPlate,
            Child = art is null ? NoCoverNote() : null,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup { Children = { scale, move } },
        };
        _coverLayer = layer;

        if (!animate || old is null || CoverHost.ActualWidth <= 0)
        {
            CoverHost.Children.Clear();
            CoverHost.Children.Add(layer);
            CoverHost.Children.Add(_vinyl);
            return;
        }

        var oldGroup = (TransformGroup)old.RenderTransform;
        var oldScale = (ScaleTransform)oldGroup.Children[0];
        var oldMove = (TranslateTransform)oldGroup.Children[1];
        double width = CoverHost.ActualWidth, side = direction < 0 ? -1 : 1;
        static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

        // «Стопка»: вперёд текущая уходит вниз поверх следующей, та поднимается из стопки; назад зеркально.
        // Время и кривые одинаковы в обе стороны; скругление не меняется (радиус делится на масштаб, см. StackRadius).
        if (_state == State.Open && Settings.IslandOpenCoverStyle == "Stack")
        {
            double height = CoverHost.ActualHeight, radius = _clipRadius;
            bool forward = direction >= 0;
            const double StackPeek = 0.11, StackScale = 0.9, TuckScale = 0.96;
            const double MoveMs = 620, FadeDelayMs = 280, FadeMs = 300;
            // Вперёд уходящая обложка не гаснет, а целиком выезжает за границу окна (с запасом на сжатие), иначе у края остаётся полоска.
            // Мягкая кривая вместо пружины: на такой длине пружинный старт выглядел рывком.
            const double ExitDepth = 1.2;
            var moveEase = AppleMotion.Snappy;
            layer.CornerRadius = old.CornerRadius = new CornerRadius(radius);
            void Resize(System.Windows.Controls.Border target, ScaleTransform transform, double from, double to)
            {
                var animation = new DoubleAnimation(from, to, Ms(MoveMs)) { EasingFunction = moveEase };
                transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
                transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
                var corners = new DoubleAnimation(radius / from, radius / to, Ms(MoveMs)) { EasingFunction = moveEase };
                // В покое скругление даёт обрезка CoverHost; свой радиус слоя после анимации снимаем, чтобы он не расходился с ней при смене размера.
                corners.Completed += (_, _) =>
                {
                    target.BeginAnimation(StackRadiusProperty, null);
                    target.CornerRadius = new CornerRadius(0);
                };
                target.BeginAnimation(StackRadiusProperty, corners);
            }

            void Leave()
            {
                var fadeOut = new DoubleAnimation(0, Ms(FadeMs)) { BeginTime = Ms(FadeDelayMs), EasingFunction = AppleMotion.Accelerate };
                fadeOut.Completed += (_, _) => CoverHost.Children.Remove(old);
                old.BeginAnimation(OpacityProperty, fadeOut);
            }

            if (forward)
            {
                // Новая лежит под уходящей: уходящая закрывает её, пока не сдвинется.
                CoverHost.Children.Insert(Math.Max(0, CoverHost.Children.IndexOf(old)), layer);

                var exit = new DoubleAnimation(oldMove.Y, height * ExitDepth, Ms(MoveMs)) { EasingFunction = AppleMotion.Standard };
                exit.Completed += (_, _) => CoverHost.Children.Remove(old);
                oldMove.BeginAnimation(TranslateTransform.YProperty, exit);
                Resize(old, oldScale, 1, TuckScale);

                // Новая обложка встаёт на место ближнего слоя стопки: стартует из его позы (выше, размер 0,9, затемнена вуалью) и без
                // прозрачности плавно выходит в полный вид. Раньше она стартовала крупной и полупрозрачной и «появлялась» вместо переезда.
                var veilScale = new ScaleTransform(1, 1);
                var veilMove = new TranslateTransform();
                var veil = new System.Windows.Controls.Border
                {
                    Background = StackDim,
                    Opacity = NearDim,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new TransformGroup { Children = { veilScale, veilMove } },
                };
                CoverHost.Children.Insert(Math.Min(CoverHost.Children.Count, CoverHost.Children.IndexOf(layer) + 1), veil);
                veil.CornerRadius = new CornerRadius(radius);

                var rise = new DoubleAnimation(-height * StackPeek, 0, Ms(MoveMs)) { EasingFunction = moveEase };
                move.BeginAnimation(TranslateTransform.YProperty, rise);
                Resize(layer, scale, StackScale, 1);

                veilMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-height * StackPeek, 0, Ms(MoveMs)) { EasingFunction = moveEase });
                Resize(veil, veilScale, StackScale, 1);
                var lighten = new DoubleAnimation(NearDim, 0, Ms(MoveMs * 0.85)) { EasingFunction = AppleMotion.Decelerate };
                lighten.Completed += (_, _) => CoverHost.Children.Remove(veil);
                veil.BeginAnimation(OpacityProperty, lighten);
            }
            else
            {
                oldMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(oldMove.Y, -height * StackPeek, Ms(MoveMs)) { EasingFunction = moveEase });
                Resize(old, oldScale, 1, StackScale);
                Leave();

                CoverHost.Children.Add(layer);
                var arrive = new DoubleAnimation(height * 0.85, 0, Ms(MoveMs)) { EasingFunction = moveEase };
                // Свой радиус слоя после анимации снимается, как и вперёд: иначе он оставался бы радиусом раскрытой обложки, и у свёрнутого
                // острова обложка становилась круглой.
                arrive.Completed += (_, _) => layer.CornerRadius = new CornerRadius(0);
                move.BeginAnimation(TranslateTransform.YProperty, arrive);
                layer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(FadeDelayMs)) { EasingFunction = AppleMotion.Decelerate });
            }

            return;
        }

        if (Settings.IslandCoverTransition == "Ribbon")
        {
            double shift = width * 1.06 * side;
            var leave = new DoubleAnimation(oldMove.X, -shift, Ms(560)) { EasingFunction = AppleMotion.Snappy };
            leave.Completed += (_, _) => CoverHost.Children.Remove(old);
            oldMove.BeginAnimation(TranslateTransform.XProperty, leave);
            var shrink = new DoubleAnimation(0.94, Ms(560)) { EasingFunction = AppleMotion.Snappy };
            oldScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            oldScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);

            CoverHost.Children.Add(layer);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(shift, 0, Ms(560)) { EasingFunction = AppleMotion.Snappy });
            var grow = new DoubleAnimation(0.94, 1, Ms(560)) { EasingFunction = AppleMotion.Snappy };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            return;
        }

        var sink = new DoubleAnimation(0.9, Ms(520)) { EasingFunction = AppleMotion.Decelerate };
        oldScale.BeginAnimation(ScaleTransform.ScaleXProperty, sink);
        oldScale.BeginAnimation(ScaleTransform.ScaleYProperty, sink);
        var fade = new DoubleAnimation(0, Ms(520)) { EasingFunction = AppleMotion.Standard };
        fade.Completed += (_, _) => CoverHost.Children.Remove(old);
        old.BeginAnimation(OpacityProperty, fade);

        CoverHost.Children.Add(layer);
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(width * side, 0, Ms(540)) { EasingFunction = AppleMotion.Snappy });
    }

    private void OnPlaybackChanged(PlaybackSnapshot snapshot) => UpdatePlayback(snapshot);

    private PlaybackSnapshot LiveSnapshot() => _host.PlaybackState.Current with
    {
        PositionSeconds = _host.CurrentPlaybackSeconds,
        DurationSeconds = _host.CurrentTrackDurationSeconds,
    };

    private string? _lastSnapshotPath;
    private double _lastSnapshotSeconds = -1;
    private long _lastSnapshotTick;
    private bool _lastSnapshotPlaying;

    // Скачок позиции больше чем на 1,5 с на том же треке — перемотка.
    private bool DetectPositionJump(PlaybackSnapshot snapshot)
    {
        long now = Environment.TickCount64;
        bool jumped = false;
        if (_lastSnapshotSeconds >= 0 && string.Equals(_lastSnapshotPath, snapshot.TrackPath, StringComparison.OrdinalIgnoreCase))
        {
            double expected = _lastSnapshotSeconds + (_lastSnapshotPlaying ? (now - _lastSnapshotTick) / 1000.0 : 0);
            jumped = Math.Abs(snapshot.PositionSeconds - expected) > 1.5;
        }

        _lastSnapshotPath = snapshot.TrackPath;
        _lastSnapshotSeconds = snapshot.PositionSeconds;
        _lastSnapshotTick = now;
        _lastSnapshotPlaying = snapshot.IsPlaying;
        return jumped;
    }

    private void UpdatePlayback(PlaybackSnapshot snapshot)
    {
        if (_isPlaying != snapshot.IsPlaying || !_playbackShown)
        {
            bool animate = _playbackShown && _state == State.Open && !ReduceMotion;
            _isPlaying = snapshot.IsPlaying;
            _playbackShown = true;
            PlayGlyph.SetPlaying(_isPlaying, animate);
            UpdateVinylSpin();
            UpdateEqualizerState();
            UpdateCoverScaleTarget();
            UpdateRim();
            if (_state == State.Menu) RefreshMenuText();
        }

        // Перемотка показывается сразу, без анимации смены строки.
        bool jumped = DetectPositionJump(snapshot);
        if (_compactLyricsOn && _state == State.Compact) UpdateCompactLyric(snapshot.PositionSeconds, animate: !jumped);
        else if (_state == State.Toast) TryEndToastForLyric(snapshot.PositionSeconds);

        _progressRatio = snapshot.ProgressRatio;
        ApplyProgressRimDash();
        ApplyRingProgress();

        // Пока остров не раскрыт, элементы плеера не видны: обновлять их на каждый снимок значит зря гонять раскладку.
        if (_state != State.Open || _isSeeking) return;

        _lastRatio = snapshot.ProgressRatio;
        if (_lyricsShown)
        {
            UpdateLyricLine(snapshot.PositionSeconds, animate: !jumped);
            UpdateReadAlong(snapshot.PositionSeconds);
        }
        SeekSegments.SetDuration(snapshot.DurationSeconds);
        ElapsedText.Text = FormatTime(snapshot.PositionSeconds);
        RemainingText.Text = "–" + FormatTime(Math.Max(0, snapshot.DurationSeconds - snapshot.PositionSeconds));
        UpdateSeekFill(_lastRatio);
    }

    private static string FormatTime(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
    }

    private void UpdateSeekFill(double ratio)
    {
        SeekFill.Width = Math.Max(0, SeekHost.ActualWidth * Math.Clamp(ratio, 0, 1));
        SeekSegments.Ratio = ratio;
    }

    private void SeekHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSeekFill(_lastRatio);

    // ----- Перемотка -----

    private double RatioFromMouse(MouseEventArgs e)
    {
        if (SeekHost.ActualWidth <= 0) return 0;

        double x = e.GetPosition(SeekHost).X;
        if (SeekSegments.Visibility == Visibility.Visible) x = SeekSegments.Snap(x);
        return Math.Clamp(x / SeekHost.ActualWidth, 0, 1);
    }

    private void SeekHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isSeeking = true;
        SeekHost.CaptureMouse();
        _lastRatio = RatioFromMouse(e);
        UpdateSeekFill(_lastRatio);
        e.Handled = true;
    }

    private void SeekHost_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isSeeking) SeekSegments.SetPointer(null);
    }

    private void SeekHost_MouseMove(object sender, MouseEventArgs e)
    {
        SeekSegments.SetPointer(e.GetPosition(SeekHost).X);
        if (!_isSeeking) return;

        _lastRatio = RatioFromMouse(e);
        UpdateSeekFill(_lastRatio);
    }

    private void SeekHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeeking) return;

        _isSeeking = false;
        SeekHost.ReleaseMouseCapture();
        _host.ExternalSeekRatio(RatioFromMouse(e));
        e.Handled = true;
    }

    // ----- Кнопки и меню -----

    private void PrevButton_Click(object sender, RoutedEventArgs e) => Skip(-1);
    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _host.ExternalPlayPause();
    private void NextButton_Click(object sender, RoutedEventArgs e) => Skip(1);

    // ----- Средняя кнопка, колесо, меню -----

    private bool IsAway => _userHidden || _fullscreenHidden || _nowPlayingHidden;

    // Now Playing занимает весь экран, и остров поверх него не нужен.
    public void SetNowPlayingOpen(bool isOpen)
    {
        if (_nowPlayingHidden == isOpen) return;

        _nowPlayingHidden = isOpen;
        UpdateAway();
    }

    // Плеер и меню — раскрытые карточки: они одинаково сворачиваются и не вытягиваются вниз.
    private bool IsCardOpen => _state == State.Open || _state == State.Menu;

    private void Island_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;

        e.Handled = true;
        HideTemporarily();
    }

    private void HideTemporarily()
    {
        _userHidden = true;
        _awayTimer.Stop();
        _awayTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(Settings.IslandHideSeconds, 3, 60));
        _awayTimer.Start();
        UpdateAway();
    }

    // Остров уезжает за верхний край, если его спрятали вручную или поверх развёрнуто чужое полноэкранное окно, и возвращается пружиной.
    private void UpdateAway(bool force = false)
    {
        double gap = TopGap;
        double target = IsAway ? -(OpenLyricsShape.Height * UserScale + gap + AwayMargin) : 0;
        if (!force && target == _away.Target) return;

        bool leaving = IsAway;
        Tune(_away, leaving ? 260 : 200, leaving ? 28 : 20);
        _away.Target = target;
        if (leaving) SetState(State.Compact);
        if (ReduceMotion) SnapToTargets();
        else StartLoop();
    }

    // Игра после разворачивания меняет размер окна уже после события, поэтому проверка повторяется ещё раз чуть позже.
    private void OnForegroundChanged()
    {
        KeepTimer_Tick(null, EventArgs.Empty);
        _foregroundRecheckTimer.Stop();
        _foregroundRecheckTimer.Start();
    }

    // Окно с другим Z-порядком могло перекрыть остров, поэтому «поверх всех» подтверждается раз в секунду.
    private void KeepTimer_Tick(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        bool fullscreen = ForegroundFullscreen.CoversMonitorOf(handle);
        if (fullscreen != _fullscreenHidden)
        {
            _fullscreenHidden = fullscreen;
            UpdateAway();
        }
        if (!fullscreen) SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private const int VkShift = 0x10, VkControl = 0x11, VkAlt = 0x12;

    // Окно острова не берёт фокус, поэтому события клавиш до него не доходят: состояние клавиш спрашиваем у Windows напрямую.
    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private void Island_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (IsAway || e.Delta == 0) return;

        // Alt + колесо над всем островом листает текст песни (если включено); без клавиш колесо меняет громкость.
        if (IsKeyDown(VkAlt) && BrowseLyrics(e.Delta))
        {
            e.Handled = true;
            return;
        }

        // Shift + колесо перематывает трек (отключается в настройках); громкость при этом не трогается.
        if (Settings.IslandWheelSeek && IsKeyDown(VkShift))
        {
            e.Handled = true;
            SeekByWheel(e.Delta);
            return;
        }

        e.Handled = true;
        bool up = e.Delta > 0;
        double before = _host.CurrentVolume;
        if (up ? before >= VolumeMax : before <= VolumeMin)
        {
            // Упёрлись в предел: полоска упруго растягивается в сторону прокрутки и возвращается.
            VolumeTrack.RenderTransformOrigin = new Point(up ? 0 : 1, 0.5);
            _overshoot.Target = VolumeOvershoot;
            _overshootTimer.Stop();
            _overshootTimer.Start();
            if (ReduceMotion) _overshoot.Target = 0;
            else StartLoop();
            ShowVolume(before);
            return;
        }

        _host.ExternalChangeVolume((up ? 1 : -1) * PlaybackSteps.Volume);
        ShowVolume(_host.CurrentVolume);
    }

    // Громкость меняют клавиши, главное окно или загрузка настроек: при старте событие приходит сразу, его не показываем.
    private void OnHostVolumeChanged(double level)
    {
        ShowOpenVolume(level);
        if (!Settings.IslandExternalVolume || IsAway || !IsLoaded || _clock.Elapsed - _loadedAt < StartupQuiet) return;

        ShowVolume(level);
    }

    // В раскрытом острове громкость показана всегда (слева от эквалайзера); при изменении индикатор ненадолго ярче.
    private static readonly Color OpenVolumeRest = Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF);
    private readonly SolidColorBrush _openVolumeBrush = new(OpenVolumeRest);

    private void ShowOpenVolume(double level, bool flash = false)
    {
        level = Math.Clamp(level, 0, 1);
        OpenVolumeText.Text = ((int)Math.Round(level * 100)).ToString();
        OpenVolumeIcon.Icon = level <= 0 ? "IconSpeakerMute" : level < 0.5 ? "IconSpeaker" : "IconSpeaker2";
        if (!flash || ReduceMotion) return;

        var show = new ColorAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1900) };
        show.KeyFrames.Add(new LinearColorKeyFrame(Colors.White, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        show.KeyFrames.Add(new LinearColorKeyFrame(Colors.White, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1500))));
        show.KeyFrames.Add(new LinearColorKeyFrame(OpenVolumeRest, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1900))));
        _openVolumeBrush.BeginAnimation(SolidColorBrush.ColorProperty, show);
    }

    private void ShowVolume(double level)
    {
        if (_state == State.Drop) return;

        level = Math.Clamp(level, 0, 1);
        string percent = ((int)Math.Round(level * 100)).ToString();
        string icon = level <= 0 ? "IconSpeakerMute" : level < 0.5 ? "IconSpeaker" : "IconSpeaker2";

        // В раскрытом плеере форма не меняется: рядом с кнопками на пару секунд появляется маленький индикатор.
        if (_state == State.Open)
        {
            ShowOpenVolume(level, flash: true);
            return;
        }

        bool entering = _state != State.Volume;
        VolumeText.Text = percent;
        VolumeIcon.Icon = icon;

        if (entering || ReduceMotion)
        {
            VolumeFill.BeginAnimation(WidthProperty, null);
            VolumeFill.Width = VolumeFillWidth(level);
        }
        else
        {
            VolumeFill.BeginAnimation(WidthProperty, new DoubleAnimation(VolumeFillWidth(level), TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        if (entering)
        {
            _volumeReturn = State.Compact;
            SetState(State.Volume);
        }
        _volumeTimer.Stop();
        _volumeTimer.Start();
    }

    // Не уже толщины полосы, чтобы начало оставалось ровным круглым концом.
    private static double VolumeFillWidth(double level) => Math.Max(5, Math.Clamp(level, 0, 1) * VolumeTrackWidth);

    private void Island_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_state != State.Menu)
        {
            ApplyMenuRows();
            if (_visibleMenuRows == 0) return;
        }

        SetState(_state == State.Menu ? State.Compact : State.Menu);
    }

    private int _visibleMenuRows = 10;
    private double _menuHeight = 280;

    private IEnumerable<FrameworkElement> MenuRows => MenuStack.Children.OfType<FrameworkElement>();

    // Пункты, скрытые в настройках, убираются из меню, а его высота подгоняется под оставшиеся.
    private void ApplyMenuRows()
    {
        ContextMenuOrdering.Apply(MenuStack, ContextMenuOrdering.Effective(Settings, ContextMenuOrdering.Island));
        var hidden = Settings.DisabledIslandMenuActions ?? [];
        int visible = 0;
        double rowsHeight = 0;
        foreach (var row in MenuRows)
        {
            bool show = row.Tag is not string id || !hidden.Contains(id);
            row.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) continue;

            visible++;
            rowsHeight += row.Height;
        }

        // Строки бывают разной высоты (пункты и двустрочные ползунки), поэтому высота меню — сумма видимых строк.
        _visibleMenuRows = visible;
        _menuHeight = Math.Max(rowsHeight, 42) + MenuPadding;
        MenuView.Height = _menuHeight;
    }

    private void RefreshMenuText()
    {
        MenuPlayText.Text = LocalizationService.Translate(_isPlaying ? "Пауза" : "Продолжить");
        MenuPlayIcon.Icon = _isPlaying ? "IconPause" : "IconPlay";
        MenuNextText.Text = LocalizationService.Translate("Следующий трек");
        MenuPreviousText.Text = LocalizationService.Translate("Предыдущий трек");
        MenuHideText.Text = LocalizationService.Translate("Скрыть остров");
        MenuExpandText.Text = LocalizationService.Translate("Развернуть плеер");
        MenuSettingsText.Text = LocalizationService.Translate("Настройки острова");
        MenuNowPlayingText.Text = LocalizationService.Translate("Now Playing (полный экран)");
        MenuOverlayText.Text = LocalizationService.Translate("Совместимость с играми и оверлеем");
        RefreshMenuTuning();
    }

    // Скорость и тон в меню острова — ползунки: правая кнопка возвращает обычное значение, колесо двигает на шаг.
    private void SetupMenuSliders()
    {
        MenuSpeedSlider.Minimum = 0.5;
        MenuSpeedSlider.Maximum = 2.0;
        MenuSpeedSlider.Step = MenuSpeedSlider.WheelStep = 0.05;
        MenuSpeedSlider.Default = 1.0;
        MenuSpeedSlider.ValueEdited += value =>
        {
            _host.SetPlaybackRateFromMiniPlayer(Math.Round(value, 2));
            RefreshMenuTuning();
        };

        MenuPitchSlider.Minimum = -12;
        MenuPitchSlider.Maximum = 12;
        MenuPitchSlider.Step = MenuPitchSlider.WheelStep = 1;
        MenuPitchSlider.Default = 0;
        MenuPitchSlider.ValueEdited += value =>
        {
            _host.SetPlaybackPitchFromMiniPlayer(value);
            RefreshMenuTuning();
        };
    }

    private void RefreshMenuTuning()
    {
        MenuSpeedText.Text = $"{LocalizationService.Translate("Скорость")} {Settings.PlaybackSpeed:0.00}×";
        MenuPitchText.Text = $"{LocalizationService.Translate("Тон")} {Settings.PlaybackPitchSemitones:+0.#;-0.#;0}";
        MenuSpeedSlider.Value = Settings.PlaybackSpeed;
        MenuPitchSlider.Value = Settings.PlaybackPitchSemitones;
        MenuOverlayCheck.Opacity = Settings.GameOverlayCompatibilityMode ? 1 : 0.18;
    }

    private void MenuNowPlaying_Click(object sender, RoutedEventArgs e)
    {
        SetState(State.Compact);
        _host.ShowNowPlayingWindow();
    }

    private void MenuOverlay_Click(object sender, RoutedEventArgs e)
    {
        Settings.GameOverlayCompatibilityMode = !Settings.GameOverlayCompatibilityMode;
        _host.ApplyMiniPlayerOverlayCompatibilityLive(_host.EffectiveGameOverlayCompatibilityEnabled);
        BackgroundTask.FireAndForget(SettingsManager.SaveAsync(Settings), "IslandOverlaySave");
        RefreshMenuTuning();
    }

    private void MenuPlayPause_Click(object sender, RoutedEventArgs e) => _host.ExternalPlayPause();

    private void MenuNext_Click(object sender, RoutedEventArgs e) => Skip(1);

    private void MenuPrevious_Click(object sender, RoutedEventArgs e) => Skip(-1);

    private void MenuHide_Click(object sender, RoutedEventArgs e) => HideTemporarily();

    private void MenuExpand_Click(object sender, RoutedEventArgs e) => _host.ExitMiniMode();

    private void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        SetState(State.Compact);

        // Окно настроек блокирует поток интерфейса и рвёт покадровую подстройку значка, поэтому ждём, пока остров устоится (не дольше SettingsSettleLimit).
        long deadline = Environment.TickCount64 + (long)SettingsSettleLimit.TotalMilliseconds;
        var timer = new DispatcherTimer { Interval = ReduceMotion ? TimeSpan.Zero : SettingsOpenDelay };
        timer.Tick += (_, _) =>
        {
            if (IsLoaded && !ReduceMotion && !IsCompactSettled() && Environment.TickCount64 < deadline)
            {
                timer.Interval = SettingsSettlePoll;
                return;
            }

            timer.Stop();
            if (IsLoaded) _host.ShowSettingsWindow("Island");
        };
        timer.Start();
    }

    private static readonly TimeSpan SettingsSettleLimit = TimeSpan.FromMilliseconds(1200), SettingsSettlePoll = TimeSpan.FromMilliseconds(40);

    // Остров закончил и изменение формы, и подстройку значка устройства; свёрнутый вид ещё и появление (масштаб и прозрачность).
    // Если остров успел раскрыться снова (например, наведением в Notch Nook), ждать появления свёрнутого вида не нужно.
    private bool IsCompactSettled() =>
        !_morphing && !_deviceIconTracking
        && (_state != State.Compact
            || (CompactView.Visibility == Visibility.Visible && CompactView.Opacity > 0.99 && Math.Abs(FadeScaleOf(CompactView).ScaleX - 1) < 0.005));

    // ----- Боковые кнопки: избранное, повтор, текст песни -----

    private static string SideMode(string? value, string fallback) => value is "Favorite" or "Repeat" or "Lyrics" ? value : fallback;

    private string ModeOf(System.Windows.Controls.Button button) => ReferenceEquals(button, LeftSideButton)
        ? SideMode(Settings.IslandLeftButton, "Favorite")
        : SideMode(Settings.IslandRightButton, "Lyrics");

    private void RefreshControlStates()
    {
        RefreshSide(LeftSideButton, LeftSideIcon, LeftSideDot);
        RefreshSide(RightSideButton, RightSideIcon, RightSideDot);
    }

    private void RefreshSide(System.Windows.Controls.Button button, SvgPathIcon icon, System.Windows.Shapes.Ellipse dot)
    {
        string function = ModeOf(button);
        bool active;
        switch (function)
        {
            case "Favorite":
                active = _host.CurrentTrackPath is { } path && FavoritesManager.IsFavorite(path);
                icon.Icon = active ? "IconHeartFilled" : "IconHeart";
                break;
            case "Repeat":
                string mode = _host.CurrentRepeatModeName;
                active = mode != "Off";
                icon.Icon = mode == "One" ? "IconRepeatOne" : "IconRepeatAll";
                break;
            default:
                active = _lyricsShown;
                icon.Icon = "IconLyrics";
                break;
        }

        icon.Foreground = active ? _accentBrush : DimBrush;
        dot.Fill = _accentBrush;
        dot.Opacity = function == "Repeat" && _host.CurrentIsShuffleEnabled ? 1 : 0;
    }

    private void OnFavoritesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshControlStates();

    private void OnRepeatModeChanged(string mode) => RefreshControlStates();

    private void OnShuffleStateChanged(bool enabled) => RefreshControlStates();

    private void SideButton_Click(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        switch (ModeOf(button))
        {
            case "Favorite":
            {
                var anchor = HeartAnimation.Capture(button, this);
                _host.ExternalToggleFavoriteCurrentTrack();
                if (_host.CurrentTrackPath is { } path && FavoritesManager.IsFavorite(path))
                    HeartAnimation.Play(anchor, Settings.FavoriteHeartAnimation, AccessibilityPreferences.ShouldReduceMotion(Settings, AnimationAreas.Heart));
                break;
            }
            case "Repeat":
                // После вытягивания кнопки отпускание мыши тоже даёт Click: он не должен менять повтор.
                if (_repeatClickSuppressed) _repeatClickSuppressed = false;
                else _host.ExternalToggleRepeat();
                break;
            default:
                // Выключение текста кнопкой убирает его и из свёрнутого острова.
                if (_lyricsShown) _compactLyricsOn = false;
                SetLyricsShown(!_lyricsShown);
                break;
        }
    }

    private void SideButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ModeOf((System.Windows.Controls.Button)sender) != "Repeat") return;

        e.Handled = true;
        _host.ExternalToggleShuffle();
    }

    private void SideButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _repeatDragStart = e.GetPosition(this).Y;
        _repeatClickSuppressed = false;
    }

    private void SideButton_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _repeatClickSuppressed) return;
        if (ModeOf((System.Windows.Controls.Button)sender) != "Repeat") return;
        if (Math.Abs(e.GetPosition(this).Y - _repeatDragStart) < RepeatDragDistance) return;

        _repeatClickSuppressed = true;
        _host.ExternalToggleShuffle();
    }

    // ----- Текст песни -----

    // При тексте остров раскрывается шире и заметно длиннее; из раскрытого вида выходим без текста.
    private void SetLyricsShown(bool shown, bool keepLoading = false)
    {
        if (_lyricsShown == shown) return;

        _lyricsShown = shown;

        // Остров раскрывается под текст как в версии 1.24.0: вид сразу нужного размера, а растёт форма: и вширь, и вниз (пружины того перехода, что был до этого).
        SizeOpenView();
        _collapseTimer.Stop();
        RefreshControlStates();

        // Сам текст проявляется одним из двух способов (настройка «Анимация открытия текста песни»): простым (как в 1.24.0) или каскадом.
        bool simple = ClassicLyricsOpen;
        double shownOpacity = LyricsPanel.Opacity;
        LyricsPanel.BeginAnimation(OpacityProperty, null);
        if (LyricsPanel.RenderTransform is not TranslateTransform rise) LyricsPanel.RenderTransform = rise = new TranslateTransform();
        rise.BeginAnimation(TranslateTransform.YProperty, null);
        rise.Y = 0;

        if (shown && simple)
        {
            LyricsPanel.Visibility = Visibility.Visible;
            LyricsSpotlight.BeginAnimation(OpacityProperty, null);
            LyricsSpotlight.Opacity = 0;
            if (ReduceMotion) LyricsPanel.Opacity = 1;
            else
                LyricsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(160) });
            StartLyricsLoad();
        }
        else if (shown)
        {
            LyricsPanel.Visibility = Visibility.Visible;
            PlayLyricsSpotlight();
            if (ReduceMotion) LyricsPanel.Opacity = 1;
            else
            {
                // Текст проявляется чуть позже роста формы и слегка поднимается снизу.
                var delay = TimeSpan.FromMilliseconds(120);
                LyricsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(340)) { BeginTime = delay, EasingFunction = AppleMotion.Standard });
                rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(600)) { BeginTime = delay, EasingFunction = AppleMotion.Decelerate });
            }
            StartLyricsLoad();
        }
        else
        {
            if (!keepLoading) CancelLyricsLoad();
            if (simple || ReduceMotion || shownOpacity < 0.05)
            {
                LyricsPanel.Visibility = Visibility.Collapsed;
                LyricsPanel.Opacity = 0;
            }
            else
            {
                // Текст гаснет, пока форма ещё сжимается, а не исчезает за один кадр.
                LyricsPanel.Opacity = shownOpacity;
                var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(190)) { EasingFunction = AppleMotion.Accelerate };
                fadeOut.Completed += (_, _) =>
                {
                    if (_lyricsShown) return;

                    LyricsPanel.BeginAnimation(OpacityProperty, null);
                    LyricsPanel.Visibility = Visibility.Collapsed;
                    LyricsPanel.Opacity = 0;
                };
                LyricsPanel.BeginAnimation(OpacityProperty, fadeOut);
            }
        }

        if (_state != State.Open) return;

        // Закрытый текст возвращает обычное автосворачивание, если курсор уже ушёл.
        if (!shown && !_hovered && Settings.IslandAutoCollapse) StartCollapseTimer();
        BeginMorph();
        UpdateTargets();
    }


    // Открытие текста песни: форма и мягкий прожектор раскрываются, затем строки появляются каскадом
    // через opacity и равномерный scale. Индивидуального вертикального подъёма у строк нет.
    private void PlayLyricsSpotlight()
    {
        var scale = (ScaleTransform)LyricsSpotlight.RenderTransform;
        LyricsSpotlight.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (ReduceMotion)
        {
            LyricsSpotlight.Opacity = 1;
            scale.ScaleX = scale.ScaleY = 1;
            return;
        }

        var delay = TimeSpan.FromMilliseconds(160);
        LyricsSpotlight.Opacity = 0;
        scale.ScaleX = scale.ScaleY = 0.5;
        LyricsSpotlight.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(700)) { BeginTime = delay, EasingFunction = AppleMotion.Standard });
        var grow = new DoubleAnimation(0.5, 1, TimeSpan.FromMilliseconds(900)) { BeginTime = delay, EasingFunction = AppleMotion.Snappy };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    private bool ClassicLyricsOpen => Settings.IslandLyricsOpenAnimation == "Classic";

    private void PlayLyricsCascade()
    {
        if (ClassicLyricsOpen || ReduceMotion || _state != State.Open || LyricsPanel.Visibility != Visibility.Visible) return;

        int[] order = [LyricCenterSlot, LyricCenterSlot - 1, LyricCenterSlot + 1,
            LyricCenterSlot - 2, LyricCenterSlot + 2, LyricCenterSlot - 3, LyricCenterSlot + 3,
            LyricCenterSlot - 4, LyricCenterSlot + 4, LyricCenterSlot - 5, LyricCenterSlot + 5];
        for (int step = 0; step < order.Length; step++)
        {
            int slot = order[step];
            TextBlock line = _lyricLines[slot];
            double targetOpacity = LyricOpacity[slot];
            double targetScale = LyricScaleForSlot(slot);
            TimeSpan delay = TimeSpan.FromMilliseconds(150 + step * 38);

            StopAndCommit(line, UIElement.OpacityProperty);
            StopAndCommit(line, LyricVisualScaleProperty);
            line.Opacity = 0;
            line.SetValue(LyricVisualScaleProperty, 0.94);
            line.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, targetOpacity, LyricSlide)
                {
                    BeginTime = delay,
                    EasingFunction = AppleMotion.Standard
                });
            line.BeginAnimation(LyricVisualScaleProperty,
                new DoubleAnimation(0.94, targetScale, LyricScaleIn)
                {
                    BeginTime = delay,
                    EasingFunction = AppleMotion.Snappy
                });
        }
    }

    private void StartLyricsLoad()
    {
        // Текст этого трека уже ищется: повторный запуск (остров раскрыли, кнопку нажали снова) только сбросил бы поиск с начала.
        if (_lyricsLoading && _lyricsCts is not null && string.Equals(_host.CurrentTrackPath, _lyricsPath, StringComparison.OrdinalIgnoreCase)) return;

        CancelLyricsLoad();
        _lyricsCts = new CancellationTokenSource();
        _lyricsPath = _host.CurrentTrackPath;
        _lyricsLoading = true;
        _lyrics = LyricsDocument.Empty;
        LyricsVariantText.Text = "";
        ShowLyricsStatus("Ищем текст…", loading: true);
        BackgroundTask.FireAndForget(LoadLyricsAsync(_lyricsPath, _lyricsCts.Token), "IslandLyrics");
    }

    private void CancelLyricsLoad()
    {
        _lyricsCts?.Cancel();
        _lyricsCts = null;
        _lyricsLoading = false;
    }

    // Поиск дошёл до конца и не был отменён.
    private void FinishLyricsLoad() => _lyricsLoading = false;

    // Тот же порядок, что в панели главного окна: локальный текст, затем автоподбор только при точном совпадении.
    private async Task LoadLyricsAsync(string? path, CancellationToken token)
    {
        try
        {
            LyricsService.LyricsLoadResult loaded = await LookupLyricsWithRetryAsync(path, token);
            if (token.IsCancellationRequested || !string.Equals(path, _lyricsPath, StringComparison.OrdinalIgnoreCase)) return;

            if (loaded.Lookup is { Best: { } exact } lookup)
            {
                // Остальные совпадения запоминаем: если первым нашёлся простой текст, кнопка предложит синхронный.
                ResetLyricsVariants(path);
                _lyricsVariants.AddRange(lookup.Matches);
                _lyricsVariantIndex = Math.Max(0, _lyricsVariants.IndexOf(exact));
                _lyricsVariantsLrcLibLoaded = true;
                _lyricsVariantsExtraLoaded = lookup.Matches.Any(match => match.Source != "LRCLIB");
                UpdateLyricsVariantText();
            }

            // В свёрнутом острове видны только строки синхронного текста, поэтому простой не считается удачей: синхронный ищется
            // сразу и первые секунды ждётся, чтобы не показать простой, который тут же сменится; не успел — показывается простой.
            Task<LyricsService.SyncedUpgrade?>? upgradeSearch = loaded.Document.Kind != LyricsKind.Synced ? RequestSyncedUpgradeAsync(path, token) : null;
            if (upgradeSearch is not null)
            {
                await Task.WhenAny(upgradeSearch, Task.Delay(SyncedUpgradeGrace, token));
                if (token.IsCancellationRequested) return;
            }

            if (path is not null && upgradeSearch is { IsCompletedSuccessfully: true, Result: { } early } && IsCurrentTrack(path))
            {
                ApplySyncedUpgrade(path, early);
                return;
            }

            ShowLyrics(LyricsService.ApplyDisplayMode(loaded.Document, Settings.LyricsDisplayMode));
            if (upgradeSearch is not null)
            {
                LyricsService.SyncedUpgrade? late = await upgradeSearch;
                if (path is not null && late is not null && !token.IsCancellationRequested && IsCurrentTrack(path)) ApplySyncedUpgrade(path, late);
            }
        }
        catch (LyricsRateLimitException)
        {
            if (!token.IsCancellationRequested) ShowLyricsStatus("Поиск временно ограничен");
        }
        catch (OperationCanceledException)
        {
            // Нормально при смене трека или закрытии текста.
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось загрузить текст для острова", ex);
            if (!token.IsCancellationRequested) ShowLyricsStatus("Текст не найден");
        }
        finally
        {
            if (!token.IsCancellationRequested) FinishLyricsLoad();
        }
    }

    // Сбой сети или лимит сервиса чаще временные, а пустой результат мог быть из-за недоступного сервиса: пока текст нужен,
    // поиск повторяется с паузой, а не оставляет «Текст не найден» до ручного нажатия. Без автоподбора повторять нечего.
    private async Task<LyricsService.LyricsLoadResult> LookupLyricsWithRetryAsync(string? path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            bool canRetry = path is not null && Settings.LyricsSearchPolicy == "AutoExact" && attempt < LyricsRetryDelays.Length;
            try
            {
                LyricsService.LyricsLoadResult loaded = (await LyricsService.LoadWithAutomaticLookupAsync(
                    path, _host.CurrentTitle, _host.CurrentArtist, _host.PlaybackState.Current.DurationSeconds,
                    Settings.LyricsSearchPolicy, token))!;

                // Пустой результат повторяют один раз: два одинаковых промаха подряд уже похожи на трек без текста.
                if (loaded.Document.Kind != LyricsKind.None || !canRetry || attempt > 0) return loaded;
            }
            catch (Exception ex) when (canRetry && ex is not OperationCanceledException && !token.IsCancellationRequested)
            {
                Logger.Warn($"Текст для острова: поиск не удался, повтор через {LyricsRetryDelays[attempt].TotalSeconds:0} с: {ex.Message}");
            }

            await Task.Delay(LyricsRetryDelays[attempt], token);
        }
    }

    // Общий поиск синхронного текста (LyricsService): по всем запросам LRCLIB и включённым источникам; null — его нет.
    private Task<LyricsService.SyncedUpgrade?> RequestSyncedUpgradeAsync(string? path, CancellationToken token) =>
        path is null
            ? Task.FromResult<LyricsService.SyncedUpgrade?>(null)
            : LyricsService.TryUpgradeToSyncedAsync(
                path, _host.CurrentTitle, _host.CurrentArtist, _host.PlaybackState.Current.DurationSeconds, Settings.LyricsSearchPolicy, token);

    private void ApplySyncedUpgrade(string path, LyricsService.SyncedUpgrade upgrade)
    {
        ResetLyricsVariants(path);
        _lyricsVariants.AddRange(upgrade.Ranked);
        _lyricsVariantIndex = Math.Max(0, _lyricsVariants.IndexOf(upgrade.Result));
        _lyricsVariantsLrcLibLoaded = _lyricsVariantsExtraLoaded = true;
        UpdateLyricsVariantText();
        ShowLyrics(LyricsService.ApplyDisplayMode(LyricsService.CreateDocumentFromOnlineResult(upgrade.Result), Settings.LyricsDisplayMode));
    }

    private bool IsCurrentTrack(string path) => string.Equals(path, _host.CurrentTrackPath, StringComparison.OrdinalIgnoreCase);

    // Пока текст ищется, вместо надписи бежит мерцание (если оно включено в настройках).
    private void ShowLyricsStatus(string text, bool loading = false)
    {
        StopLyricMotion();
        _lyricsLine = int.MinValue;
        _lyricBaseLine = int.MinValue;
        LyricsLines.Visibility = LyricsScroll.Visibility = Visibility.Collapsed;
        ClearReadAlong();
        bool shimmer = loading && Settings.IslandLyricsShimmer;
        LyricsShimmer.Visibility = shimmer ? Visibility.Visible : Visibility.Collapsed;
        LyricsStatus.Visibility = shimmer ? Visibility.Collapsed : Visibility.Visible;
        LyricsStatus.Text = LocalizationService.Translate(text);
    }

    private void ShowLyrics(LyricsDocument document)
    {
        bool synced = document.Kind == LyricsKind.Synced && document.Lines.Count > 0;
        bool plain = !synced && !string.IsNullOrWhiteSpace(document.PlainText);
        if (!synced && !plain)
        {
            ShowLyricsStatus("Текст не найден");
            return;
        }

        _lyrics = document;
        _lyricsLine = int.MinValue;
        StopLyricMotion();
        _lyricBaseLine = int.MinValue;
        EndLyricsBrowse(follow: false);
        ClearReadAlong();
        if (synced && Settings.IslandSeekStyle == "Segments") SeekSegments.SetLines(document.Lines.Select(line => line.Time.TotalSeconds).ToArray());
        LyricsStatus.Visibility = LyricsShimmer.Visibility = Visibility.Collapsed;
        LyricsLines.Visibility = synced ? Visibility.Visible : Visibility.Collapsed;
        LyricsScroll.Visibility = plain ? Visibility.Visible : Visibility.Collapsed;
        if (plain)
        {
            LyricsPlain.Text = document.PlainText.Trim();
            LyricsScroll.ScrollToTop();
        }
        else
        {
            UpdateLyricLine(_host.PlaybackState.Current.PositionSeconds);
            PlayLyricsCascade();
        }

        if (_compactLyricsOn && _state == State.Compact) UpdateCompactLyric(_host.CurrentPlaybackSeconds);
        else if (_state == State.Toast) TryEndToastForLyric(_host.CurrentPlaybackSeconds);
    }

    // ----- Текст песни в свёрнутом острове -----

    // Текст песни включён для свёрнутого острова; строки видны, только когда у трека есть синхронный текст (CompactLyricsActive).
    private bool _compactLyricsOn;
    private bool _compactLyricsAutoApplied;

    // Настройка «показывать сразу»: то же состояние, что даёт боковая кнопка текста, только без нажатия.
    private void EnableCompactLyrics()
    {
        _compactLyricsOn = true;
        if (_host.CurrentTrackPath != _lyricsPath) StartLyricsLoad();
        else if (_state == State.Compact) UpdateCompactLyric(_host.CurrentPlaybackSeconds);
    }

    // Без синхронного текста (простой, поиск ещё идёт, у трека его нет) остров остаётся обычной ширины, а текст всё равно ищется
    // для следующих треков.
    private bool CompactLyricsActive => _compactLyricsOn && _lyrics.Kind == LyricsKind.Synced && _lyrics.Lines.Count > 0;
    private double? _compactLyricsWidth;
    private const double CompactTextPadding = 41 * 2 + 14, CompactLyricsMaxWidth = 600;

    // Ширина, в которую должен влезть катающийся текст свёрнутого острова: со строкой песни остров расширяется до предела.
    private double CompactRollWidth => CompactFitsText ? CompactLyricsMaxWidth - CompactTextPadding : CompactTextHost.ActualWidth;

    // Свёрнутый остров подгоняет ширину не только под строку песни, но и под название трека: длинное не обрезается многоточием.
    // Круг остаётся кругом, а Notch Nook привязан к вырезу, поэтому для названия не растёт.
    private bool CompactFitsText => CompactLyricsActive || (!IsCircle && !IsNotch);

    // Строка по текущему времени, а в паузах между строками и без текста — название трека.
    private string CompactText(double positionSeconds)
    {
        if (_compactLyricsOn && _lyrics.Kind == LyricsKind.Synced && _lyrics.Lines.Count > 0)
        {
            int active = LyricsService.FindActiveLineIndex(_lyrics.Lines, TimeSpan.FromSeconds(positionSeconds));
            if (active >= 0 && active < _lyrics.Lines.Count && !string.IsNullOrWhiteSpace(_lyrics.Lines[active].Text))
                return _lyrics.Lines[active].Text.Trim();
        }

        return _lastTitle;
    }

    private void UpdateCompactLyric(double positionSeconds, bool animate = true)
    {
        if (_state != State.Compact) return;

        string text = CompactText(positionSeconds);
        string shown = _pendingText.TryGetValue(CompactTitle, out string? pending) ? pending : CompactTitle.Text;
        // Строка сменяется мягко: старая гаснет, остров плавно меняет ширину, новая проявляется уже в нужной ширине.
        if (shown != text)
        {
            StopCompactMarquee();
            // Длинная строка не обрезается многоточием, а прокручивается, поэтому без слов-«катков».
            bool overflow = CompactOverflow(text) > 1;
            RollText(CompactTitle, CompactTitleRoll, text, animate && !ReduceMotion, Settings.IslandLyricsWordRoll && !overflow, default,
                () =>
                {
                    FitCompactWidth(text);
                    StartCompactMarquee(text, positionSeconds);
                }, CompactRollWidth, outMs: 150, inMs: 340, inDelayMs: CompactGrowDelay, ghost: false);
        }
        else FitCompactWidth(text);
    }

    // Пока остров заметно растёт, новая строка ждёт: к её появлению форма уже почти на месте.
    private double CompactGrowDelay() => _width.Target - _width.Value > 8 ? 150 : 0;

    // Ширина по самому блоку названия: так учитываются шрифт и подстановка шрифтов.
    private double MeasureCompactText(string text) => MeasureTextWidth(text, CompactTitle);

    private static double MeasureTextWidth(string text, TextBlock like)
    {
        if (text.Length == 0) return 0;

        var probe = new TextBlock
        {
            Text = text,
            FontFamily = like.FontFamily,
            FontSize = like.FontSize,
            FontStyle = like.FontStyle,
            FontWeight = like.FontWeight,
            FontStretch = like.FontStretch,
            TextWrapping = TextWrapping.NoWrap
        };
        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(like));
        probe.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(probe.DesiredSize.Width);
    }

    // Насколько строка шире места под неё в самом широком острове (0, если влезает).
    private double CompactOverflow(string text) =>
        CompactLyricsActive && text.Length > 0 ? MeasureCompactText(text) - CompactRollWidth : 0;

    private const double MarqueeInset = 10, CompactHostMargins = 41 * 2;

    private void StopCompactMarquee()
    {
        if (CompactMarqueeCanvas.Visibility != Visibility.Visible) return;

        CompactMarqueeMove.BeginAnimation(TranslateTransform.XProperty, null);
        CompactMarqueeMove.X = 0;
        CompactMarqueeCanvas.BeginAnimation(OpacityProperty, null);
        CompactMarqueeCanvas.Visibility = Visibility.Collapsed;
        CompactFadeLeft.Visibility = CompactFadeRight.Visibility = Visibility.Collapsed;
        CompactFadeLeft.BeginAnimation(OpacityProperty, null);
        CompactFadeRight.BeginAnimation(OpacityProperty, null);
        CompactTitle.Visibility = IsCircle ? Visibility.Collapsed : Visibility.Visible;
    }

    // Строка показывается с начала и после паузы прокручивается до конца, пока не придёт следующая.
    private void StartCompactMarquee(string text, double positionSeconds)
    {
        if (_state != State.Compact || CompactTitle.Text != text || CompactOverflow(text) <= 1) return;

        StopCompactMarquee();
        CompactMarqueeText.Text = text;
        CompactMarqueeText.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double textWidth = Math.Ceiling(CompactMarqueeText.DesiredSize.Width);

        // Остров к концу раскрывается на всю ширину, поэтому путь считается от неё.
        double distance = textWidth + MarqueeInset * 2 - (CompactLyricsMaxWidth - CompactHostMargins);
        if (distance <= 0) return;

        CompactTitle.Visibility = Visibility.Hidden;
        CompactMarqueeCanvas.Visibility = Visibility.Visible;
        CompactMarqueeCanvas.Opacity = 1;
        // Края окна гаснут только там, где текст реально обрезан: в начале строки слева, а в конце справа чёрной полосы нет.
        CompactFadeLeft.Visibility = CompactFadeRight.Visibility = Visibility.Visible;
        CompactFadeLeft.Opacity = 0;
        CompactFadeRight.Opacity = 1;
        if (ReduceMotion) return;

        // Новая строка проявляется, как и обычная: без этого длинная строка возникала сразу на полной яркости.
        CompactMarqueeCanvas.Opacity = 0;
        CompactMarqueeCanvas.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(340)) { BeginTime = TimeSpan.FromMilliseconds(CompactGrowDelay()), EasingFunction = AppleMotion.Decelerate });

        double window = 8;
        int active = LyricsService.FindActiveLineIndex(_lyrics.Lines, TimeSpan.FromSeconds(positionSeconds));
        if (active >= 0 && active + 1 < _lyrics.Lines.Count)
            window = _lyrics.Lines[active + 1].Time.TotalSeconds - Math.Max(positionSeconds, _lyrics.Lines[active].Time.TotalSeconds);

        const double pause = 0.7;
        double scrollSeconds = Math.Clamp(Math.Min(distance / 45, window - pause - 0.4), 0.6, 12);
        CompactMarqueeMove.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -distance, TimeSpan.FromSeconds(scrollSeconds))
        {
            BeginTime = TimeSpan.FromSeconds(pause),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.HoldEnd
        });

        var ramp = TimeSpan.FromMilliseconds(260);
        CompactFadeLeft.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ramp)
        {
            BeginTime = TimeSpan.FromSeconds(pause), FillBehavior = FillBehavior.HoldEnd
        });
        CompactFadeRight.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, ramp)
        {
            BeginTime = TimeSpan.FromSeconds(pause + Math.Max(0, scrollSeconds - 0.26)), FillBehavior = FillBehavior.HoldEnd
        });
    }

    // Свёрнутый остров расширяется и сужается под показанную строку; без текста песни ширина обычная.
    private void FitCompactWidth(string text)
    {
        double? width = null;
        if (CompactFitsText && text.Length > 0)
        {
            width = Math.Min(MeasureCompactText(text) + CompactTextPadding, CompactLyricsMaxWidth);
        }

        if (_compactLyricsWidth == width || (_compactLyricsWidth is { } old && width is { } now && Math.Abs(old - now) < 1)) return;

        _compactLyricsWidth = width;
        CompactView.Width = ShapeOf(State.Compact).Width;
        if (_state != State.Compact) return;

        // Ширина без перелёта и без долгого хвоста: строка не должна «пружинить» на каждой смене.
        Tune(_width, 340, 37);
        BeginMorph(quiet: true);
        UpdateTargets();
        // Сдвиг значков и окно текста выставляются до первого кадра: иначе на кадр они оказались бы на конечных местах при ещё старой форме.
        ApplyShape();
    }

    // Границы сегментов полосы перемотки берутся из строк синхронного текста трека (только локальный, без онлайн-поиска).
    private void RefreshSeekLines()
    {
        if (Settings.IslandSeekStyle != "Segments") return;

        string? path = _host.CurrentTrackPath;
        if (string.Equals(path, _seekLinesPath, StringComparison.OrdinalIgnoreCase)) return;

        _seekLinesCts?.Cancel();
        _seekLinesPath = path;
        SeekSegments.SetLines([]);
        if (string.IsNullOrWhiteSpace(path)) return;

        _seekLinesCts = new CancellationTokenSource();
        BackgroundTask.FireAndForget(LoadSeekLinesAsync(path, _seekLinesCts.Token), "IslandSeekLines");
    }

    private async Task LoadSeekLinesAsync(string path, CancellationToken token)
    {
        try
        {
            LyricsDocument document = await LyricsService.LoadAsync(path, token);
            if (token.IsCancellationRequested || !string.Equals(path, _seekLinesPath, StringComparison.OrdinalIgnoreCase)) return;

            SeekSegments.SetLines(document.Kind == LyricsKind.Synced ? document.Lines.Select(line => line.Time.TotalSeconds).ToArray() : []);
        }
        catch (OperationCanceledException)
        {
            // Смена трека.
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось прочитать строки текста для полосы перемотки острова", ex);
        }
    }

    // Колесо над простым текстом листает его; если листать нечего, оно по-прежнему меняет громкость острова.
    private void LyricsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (LyricsScroll.ScrollableHeight <= 0)
        {
            Island_MouseWheel(sender, e);
            return;
        }

        LyricsScroll.ScrollToVerticalOffset(Math.Clamp(LyricsScroll.VerticalOffset - e.Delta * 0.5, 0, LyricsScroll.ScrollableHeight));
    }

    private void ResetLyricsVariants(string? path)
    {
        _lyricsVariants.Clear();
        _lyricsVariantsPath = path;
        _lyricsVariantIndex = -1;
        _lyricsVariantsLrcLibLoaded = _lyricsVariantsExtraLoaded = false;
    }

    private void UpdateLyricsVariantText() =>
        LyricsVariantText.Text = _lyricsVariants.Count > 1 && _lyricsVariantIndex >= 0 ? $"{_lyricsVariantIndex + 1}/{_lyricsVariants.Count}" : "";

    private void LyricsVariantButton_Click(object sender, RoutedEventArgs e) =>
        BackgroundTask.FireAndForget(ShowNextLyricsVariantAsync(), nameof(LyricsVariantButton_Click));

    // Переключает трек на следующий найденный текст по кругу и сохраняет его так же, как окно Now Playing.
    private async Task ShowNextLyricsVariantAsync()
    {
        string? path = _host.CurrentTrackPath;
        if (_lyricsVariantBusy || path is null || string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return;
        if (Settings.LyricsSearchPolicy == "LocalOnly")
        {
            ShowLyricsStatus("Онлайн-поиск текста отключён");
            return;
        }

        if (!string.Equals(path, _lyricsVariantsPath, StringComparison.OrdinalIgnoreCase)) ResetLyricsVariants(path);

        CancelLyricsLoad();
        _lyricsCts = new CancellationTokenSource();
        var token = _lyricsCts.Token;
        _lyricsVariantBusy = true;
        _lyricsLoading = true;
        LyricsVariantButton.IsEnabled = false;
        try
        {
            string title = _host.CurrentTitle, artist = _host.CurrentArtist;
            double duration = _host.PlaybackState.Current.DurationSeconds;

            void AddVariants(IReadOnlyList<OnlineLyricsResult> found)
            {
                foreach (var result in found)
                    if (!_lyricsVariants.Any(known => known.Source == result.Source && known.Id == result.Id)) _lyricsVariants.Add(result);
            }

            if (!_lyricsVariantsLrcLibLoaded)
            {
                ShowLyricsStatus("Ищем другие варианты…", loading: true);
                AddVariants(await LyricsService.FindLrcLibVariantsAsync(title, artist, duration, token));
                _lyricsVariantsLrcLibLoaded = true;
            }

            if (_lyricsVariantIndex + 1 >= _lyricsVariants.Count && !_lyricsVariantsExtraLoaded)
            {
                ShowLyricsStatus("Ищем другие варианты…", loading: true);
                AddVariants(await LyricsService.FindExtraVariantsAsync(title, artist, duration, token));
                _lyricsVariantsExtraLoaded = true;
            }

            if (token.IsCancellationRequested || !string.Equals(path, _host.CurrentTrackPath, StringComparison.OrdinalIgnoreCase)) return;

            if (_lyricsVariants.Count == 0 || (_lyricsVariants.Count == 1 && _lyricsVariantIndex == 0))
            {
                // Прежний текст остаётся на экране, если других нет.
                if (_lyrics.Kind == LyricsKind.None) ShowLyricsStatus(_lyricsVariants.Count == 0 ? "Подходящих вариантов не найдено" : "Других вариантов нет");
                else ShowLyrics(LyricsService.ApplyDisplayMode(_lyrics, Settings.LyricsDisplayMode));
                return;
            }

            int next = (_lyricsVariantIndex + 1) % _lyricsVariants.Count;
            await LyricsService.SaveOnlineResultAsync(path, _lyricsVariants[next], token);
            if (token.IsCancellationRequested || !string.Equals(path, _host.CurrentTrackPath, StringComparison.OrdinalIgnoreCase)) return;

            _lyricsVariantIndex = next;
            UpdateLyricsVariantText();
            ShowLyrics(LyricsService.ApplyDisplayMode(LyricsService.CreateDocumentFromOnlineResult(_lyricsVariants[next]), Settings.LyricsDisplayMode));
        }
        catch (LyricsRateLimitException)
        {
            if (!token.IsCancellationRequested) ShowLyricsStatus("Поиск временно ограничен");
        }
        catch (OperationCanceledException)
        {
            // Смена трека или закрытие текста.
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось сменить вариант текста в острове", ex);
            if (!token.IsCancellationRequested) ShowLyricsStatus("Не удалось сменить вариант текста");
        }
        finally
        {
            _lyricsVariantBusy = false;
            LyricsVariantButton.IsEnabled = true;
            if (!token.IsCancellationRequested) FinishLyricsLoad();
        }
    }

    private void UpdateLyricLine(double positionSeconds, bool animate = true)
    {
        if (_lyrics.Kind != LyricsKind.Synced) return;

        int active = LyricsService.FindActiveLineIndex(_lyrics.Lines, TimeSpan.FromSeconds(positionSeconds));
        _playingLine = active;

        if (_browsing)
        {
            MarkPlayingLine();
            return;
        }

        if (active == _lyricsLine) return;

        bool transitionPending = CenterLyricLines(active, animate);
        if (!transitionPending)
        {
            SetupReadAlong(active);
            UpdateReadAlong(positionSeconds);
        }
    }

    // Eleven persistent row elements form a vertical carousel. During a transition their
    // text and layout are not modified: only the parent canvas moves. Three overscan rows on
    // each side keep the viewport filled when multiple timestamps are crossed quickly.
    private bool CenterLyricLines(int center, bool animate)
    {
        if (_lyricSlideActive && center == _lyricsLine) return true;
        if (!_lyricSlideActive && center == _lyricsLine) return false;

        int baseCenter = _lyricBaseLine;
        if (baseCenter == int.MinValue)
        {
            _lyricsLine = center;
            _lyricBaseLine = center;
            StopLyricMotion();
            PopulateLyricRows(center);
            LyricsLines.UpdateLayout();
            MarkPlayingLine();
            return false;
        }

        int delta = center - baseCenter;
        _lyricsLine = center;
        double targetOffset = -delta * LyricRowHeight;
        double currentOffset = _lyricSlideActive ? _lyricShiftSpring.Value : _lyricsShift.Y;
        double remainingDistance = targetOffset - currentOffset;
        // При просмотре колесом строки копятся быстрее, чем доезжают, поэтому предел больше, чем при смене по времени.
        bool canSlide = animate && !ReduceMotion && Math.Abs(delta) <= (_browsing ? LyricBrowseSlideLines : 3)
            && (Math.Abs(remainingDistance) > 0.35 || _lyricSlideActive);

        if (!canSlide)
        {
            StopLyricMotion();
            PopulateLyricRows(center);
            LyricsLines.UpdateLayout();
            MarkPlayingLine();
            return false;
        }

        ClearReadAlong();
        if (!_lyricSlideActive)
        {
            _lyricSlideActive = true;
            _lyricShiftSpring.Value = _lyricsShift.Y;
            _lyricShiftSpring.Velocity = 0;
            _lyricShiftSpring.Target = targetOffset;

            // Capture the current presentation values once when entering spring mode. If the
            // track is already moving, keep both values and velocities; only retarget springs.
            for (int slot = 0; slot < LyricSlotCount; slot++)
            {
                TextBlock line = _lyricLines[slot];
                double opacity = StopAndCommit(line, UIElement.OpacityProperty);
                double scale = StopAndCommit(line, LyricVisualScaleProperty);
                _lyricOpacitySprings[slot].Value = _lyricOpacitySprings[slot].Target = opacity;
                _lyricOpacitySprings[slot].Velocity = 0;
                _lyricScaleSprings[slot].Value = _lyricScaleSprings[slot].Target = scale;
                _lyricScaleSprings[slot].Velocity = 0;
            }
        }

        // A single full-rate spring track applies canvas position, row opacity, and row scale
        // on the same CompositionTarget.Rendering frame. Retargeting changes only Target;
        // current Value and Velocity are preserved, so rapid LRC updates do not restart motion.
        RetargetLyricRows(delta);
        _lyricShiftSpring.Target = targetOffset;
        SpringRunner.Start(_lyricMotionTrack!);
        return true;
    }

    // Подсветка целится не дальше соседней строки: при долгой прокрутке она идёт вместе с опорной строкой.
    private void RetargetLyricRows(int delta)
    {
        int step = Math.Clamp(delta, -1, 1);
        for (int oldSlot = 0; oldSlot < LyricSlotCount; oldSlot++)
        {
            int newSlot = oldSlot - step;
            _lyricOpacitySprings[oldSlot].Target = newSlot >= 0 && newSlot < LyricSlotCount ? LyricOpacity[newSlot] : 0;
            _lyricScaleSprings[oldSlot].Target = newSlot >= 0 && newSlot < LyricSlotCount ? LyricScaleForSlot(newSlot) : LyricExitScale;
        }
    }

    // Опорная строка догоняет движение на ходу: вокруг видимой области остаётся запас строк при любом расстоянии.
    private void FollowLyricScroll()
    {
        int passed = (int)(-_lyricShiftSpring.Value / LyricRowHeight);
        if (passed == 0) return;

        RotateLyricRows(_lyricBaseLine + passed, passed);
        _lyricShiftSpring.Value += passed * LyricRowHeight;
        _lyricShiftSpring.Target += passed * LyricRowHeight;
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            int oldSlot = slot + passed;
            if (oldSlot >= 0 && oldSlot < LyricSlotCount) continue;
            ResetLyricRow(slot);
        }

        RetargetLyricRows(_lyricsLine - _lyricBaseLine);
    }

    private void ResetLyricRow(int slot)
    {
        TextBlock line = _lyricLines[slot];
        line.Opacity = LyricOpacity[slot];
        line.SetValue(LyricVisualScaleProperty, LyricScaleForSlot(slot));
        line.ClearValue(TextBlock.ForegroundProperty);
        _lyricOpacitySprings[slot].Value = _lyricOpacitySprings[slot].Target = LyricOpacity[slot];
        _lyricOpacitySprings[slot].Velocity = 0;
        _lyricScaleSprings[slot].Value = _lyricScaleSprings[slot].Target = LyricScaleForSlot(slot);
        _lyricScaleSprings[slot].Velocity = 0;
    }

    private void ApplyLyricMotion()
    {
        FollowLyricScroll();
        _lyricsShift.Y = _lyricShiftSpring.Value;
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            _lyricLines[slot].Opacity = Math.Clamp(_lyricOpacitySprings[slot].Value, 0, 1);
            _lyricLines[slot].SetValue(LyricVisualScaleProperty, _lyricScaleSprings[slot].Value);
        }
    }

    private void CompleteLyricMotion()
    {
        if (!_lyricSlideActive) return;

        int center = _lyricsLine;
        int delta = center - _lyricBaseLine;
        CommitLyricSlide(center, delta);
        _lyricSlideActive = false;
        _lyricShiftSpring.Value = _lyricShiftSpring.Target = 0;
        _lyricShiftSpring.Velocity = 0;
        _lyricsShift.Y = 0;
        MarkPlayingLine();

        if (!_browsing && Settings.IslandReadAlong)
        {
            SetupReadAlong(center);
            UpdateReadAlong(_host.CurrentPlaybackSeconds);
        }
    }

    private void StopLyricMotion()
    {
        if (_lyricMotionTrack is not null) SpringRunner.Stop(_lyricMotionTrack, finish: false);
        _lyricSlideActive = false;
        _lyricShiftSpring.Value = _lyricShiftSpring.Target = 0;
        _lyricShiftSpring.Velocity = 0;
        _lyricsShift.BeginAnimation(TranslateTransform.YProperty, null);
        _lyricsShift.Y = 0;
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            if (_lyricLines is null || slot >= _lyricLines.Length) continue;
            _lyricOpacitySprings[slot].Velocity = 0;
            _lyricScaleSprings[slot].Velocity = 0;
        }
    }

    private void PopulateLyricRows(int center)
    {
        _lyricBaseLine = center;
        _lyricShiftSpring.Value = _lyricShiftSpring.Target = 0;
        _lyricShiftSpring.Velocity = 0;
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            TextBlock line = _lyricLines[slot];
            StopAndCommit(line, UIElement.OpacityProperty);
            StopAndCommit(line, LyricVisualScaleProperty);
            string text = GetLyricText(center + slot - LyricCenterSlot);
            if (line.Inlines.Count != 0 || !string.Equals(line.Text, text, StringComparison.Ordinal))
                SetLyricText(line, text);

            line.Opacity = LyricOpacity[slot];
            line.SetValue(LyricVisualScaleProperty, LyricScaleForSlot(slot));
            _lyricOpacitySprings[slot].Value = _lyricOpacitySprings[slot].Target = LyricOpacity[slot];
            _lyricOpacitySprings[slot].Velocity = 0;
            _lyricScaleSprings[slot].Value = _lyricScaleSprings[slot].Target = LyricScaleForSlot(slot);
            _lyricScaleSprings[slot].Velocity = 0;
            Canvas.SetTop(_lyricRows[slot], slot * LyricRowHeight);
        }
    }

    private void CommitLyricSlide(int center, int delta)
    {
        RotateLyricRows(center, delta);
        for (int slot = 0; slot < LyricSlotCount; slot++)
        {
            TextBlock line = _lyricLines[slot];
            line.Opacity = LyricOpacity[slot];
            line.SetValue(LyricVisualScaleProperty, LyricScaleForSlot(slot));
            _lyricOpacitySprings[slot].Value = _lyricOpacitySprings[slot].Target = LyricOpacity[slot];
            _lyricOpacitySprings[slot].Velocity = 0;
            _lyricScaleSprings[slot].Value = _lyricScaleSprings[slot].Target = LyricScaleForSlot(slot);
            _lyricScaleSprings[slot].Velocity = 0;
        }

        LyricsLines.UpdateLayout();
    }

    // Переставляет ряды на delta позиций: ушедшие за край переезжают на другой конец и получают новый текст.
    private void RotateLyricRows(int center, int delta)
    {
        TextBlock[] oldLines = (TextBlock[])_lyricLines.Clone();
        Grid[] oldRows = (Grid[])_lyricRows.Clone();
        SpringValue[] oldOpacity = (SpringValue[])_lyricOpacitySprings.Clone();
        SpringValue[] oldScale = (SpringValue[])_lyricScaleSprings.Clone();
        var nextLines = new TextBlock[LyricSlotCount];
        var nextRows = new Grid[LyricSlotCount];
        var nextOpacity = new SpringValue[LyricSlotCount];
        var nextScale = new SpringValue[LyricSlotCount];
        var recycledOldSlots = new Queue<int>(Enumerable.Range(0, LyricSlotCount).Where(oldSlot =>
            Enumerable.Range(0, LyricSlotCount).All(newSlot => newSlot + delta != oldSlot)));

        for (int newSlot = 0; newSlot < LyricSlotCount; newSlot++)
        {
            int oldSlot = newSlot + delta;
            if (oldSlot < 0 || oldSlot >= LyricSlotCount)
                oldSlot = recycledOldSlots.Dequeue();

            TextBlock line = oldLines[oldSlot];
            nextLines[newSlot] = line;
            nextRows[newSlot] = oldRows[oldSlot];
            nextOpacity[newSlot] = oldOpacity[oldSlot];
            nextScale[newSlot] = oldScale[oldSlot];
            Canvas.SetTop(nextRows[newSlot], newSlot * LyricRowHeight);

            string text = GetLyricText(center + newSlot - LyricCenterSlot);
            // Do not rebuild TextBlocks that retained the same lyric while travelling. Rebuilding
            // them would force a fresh text-format pass exactly at the end of every slide and can
            // produce a one-frame baseline change for wrapped lines.
            if (line.Inlines.Count != 0 || !string.Equals(line.Text, text, StringComparison.Ordinal))
                SetLyricText(line, text);
        }

        _lyricLines = nextLines;
        _lyricRows = nextRows;
        _lyricOpacitySprings = nextOpacity;
        _lyricScaleSprings = nextScale;
        _lyricBaseLine = center;
    }

    private string GetLyricText(int index) =>
        index >= 0 && index < _lyrics.Lines.Count ? _lyrics.Lines[index].Text : string.Empty;

    private static double LyricScaleForSlot(int slot) => Math.Abs(slot - LyricCenterSlot) switch
    {
        0 => LyricActiveScale,
        1 => LyricNeighbourScale,
        2 => LyricFarScale,
        _ => LyricExitScale
    };

    private static void SetLyricText(TextBlock block, string text)
    {
        block.Inlines.Clear();
        block.LineHeight = LyricBaseLineHeight;
        block.Padding = new Thickness(14, 0, 14, 0);
        block.Text = text;
        block.UpdateLayout();

        // Count actual WPF visual lines (including automatic wraps). The TextBlock has a
        // constant 40-DIP outer box; only its internal vertical padding is centred.
        int lineCount = 1;
        TextPointer cursor = block.ContentStart;
        while (cursor is not null && cursor.CompareTo(block.ContentEnd) < 0)
        {
            TextPointer? next = cursor.GetLineStartPosition(1, out int moved);
            if (moved <= 0 || next is null || next.CompareTo(block.ContentEnd) >= 0) break;
            lineCount += moved;
            cursor = next;
        }

        block.SetValue(LyricVisualLineCountProperty, Math.Clamp(lineCount, 1, 2));
        double scale = Math.Clamp((double)block.GetValue(LyricVisualScaleProperty), 0.9, 1.15);
        double lineHeight = LyricBaseLineHeight / scale;
        double verticalPadding = Math.Max(0, (40.0 - Math.Clamp(lineCount, 1, 2) * lineHeight) / 2.0);
        block.LineHeight = lineHeight;
        block.Padding = new Thickness(14, verticalPadding, 14, verticalPadding);
    }

    // Reads the current animated value, removes its animation clock and commits that value as base.
    // This is used when transitions overlap so the next one starts from the actual visual state.
    private static double StopAndCommit(UIElement target, DependencyProperty property)
    {
        double value = (double)target.GetValue(property);
        target.BeginAnimation(property, null);
        target.SetValue(property, value);
        return value;
    }

    // Во время просмотра играющая строка (если она в окне и не выбрана) окрашена в цвет акцента.
    private void MarkPlayingLine()
    {
        if (_lyricSlideActive) return;
        for (int i = 0; i < _lyricLines.Length; i++)
        {
            int index = _lyricsLine + i - LyricCenterSlot;
            bool highlight = _browsing && index == _playingLine && index != _lyricsLine;
            if (highlight) _lyricLines[i].Foreground = _accentBrush;
            else _lyricLines[i].ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private bool CanBrowseLyrics => Settings.IslandWheelBrowseLyrics && _state == State.Open && _lyricsShown && _lyrics.Kind == LyricsKind.Synced
        && _lyrics.Lines.Count > 0 && LyricsLines.Visibility == Visibility.Visible;

    private void SeekByWheel(int delta)
    {
        double duration = _host.PlaybackState.Current.DurationSeconds;
        if (duration <= 0) return;

        double target = Math.Clamp(_host.CurrentPlaybackSeconds + (delta > 0 ? 1 : -1) * PlaybackSteps.SeekSeconds, 0, duration);
        _host.ExternalSeekRatio(target / duration);
    }

    // Колесо листает строки синхронного текста: один щелчок — одна строка (дробные шаги тачпада копятся). false — листать нечего.
    private bool BrowseLyrics(int delta)
    {
        if (!CanBrowseLyrics) return false;
        // Строки ещё не выстроены вокруг играющей: листать пока не от чего.
        if (_lyricsLine == int.MinValue) return true;

        _browseRemainder += delta;
        int steps = _browseRemainder / 120;
        if (steps == 0) return true;

        _browseRemainder -= steps * 120;
        int target = Math.Clamp(_lyricsLine - steps, 0, _lyrics.Lines.Count - 1);
        _browseTimer.Stop();
        _browseTimer.Start();
        if (target == _lyricsLine) return true;

        if (!_browsing)
        {
            _browsing = true;
            ClearReadAlong();
        }

        CenterLyricLines(target, animate: true);
        return true;
    }

    // Просмотр закончился (прошло BrowseHold, перемотали или сменился текст): строки возвращаются к играющей.
    private void EndLyricsBrowse(bool follow = true)
    {
        _browseTimer.Stop();
        _browseRemainder = 0;
        if (!_browsing) return;

        _browsing = false;
        MarkPlayingLine();
        if (follow)
        {
            double position = _host.CurrentPlaybackSeconds;
            int active = LyricsService.FindActiveLineIndex(_lyrics.Lines, TimeSpan.FromSeconds(position));
            if (active == _lyricsLine)
            {
                SetupReadAlong(active);
                UpdateReadAlong(position);
            }
            else
            {
                UpdateLyricLine(position);
            }
        }
    }

    // Клик по строке при зажатом Alt, Ctrl или Shift (или сразу после прокрутки) перематывает трек на её начало.
    private void LyricRow_Click(Grid rowCell, MouseButtonEventArgs e)
    {
        if (!CanBrowseLyrics) return;
        if (!_browsing && !IsKeyDown(VkAlt) && !IsKeyDown(VkControl) && !IsKeyDown(VkShift)) return;

        int slot = (int)Math.Round(Canvas.GetTop(rowCell) / LyricRowHeight);
        if (slot < LyricFirstVisibleSlot || slot > LyricLastVisibleSlot) return;
        // Пока строки едут, ячейки ещё расставлены вокруг прежней центральной строки.
        int index = _lyricBaseLine + slot - LyricCenterSlot;
        double duration = _host.PlaybackState.Current.DurationSeconds;
        if (index < 0 || index >= _lyrics.Lines.Count || duration <= 0) return;

        e.Handled = true;
        double start = _lyrics.Lines[index].Time.TotalSeconds;
        _host.ExternalSeekRatio(start / duration);
        EndLyricsBrowse(follow: false);
        UpdateLyricLine(start + 0.05);
    }

    // Без клавиш колесо над строками синхронного текста листает текст.
    private void LyricsLines_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // С Shift колесо отдаётся перемотке (если она включена): событие идёт дальше, к Island_MouseWheel.
        if (Settings.IslandWheelSeek && IsKeyDown(VkShift)) return;

        if (BrowseLyrics(e.Delta)) e.Handled = true;
    }

    private void ApplyLyricStyles()
    {
        StopLyricMotion();
        _lyricBaseLine = _lyricsLine;
        for (int i = 0; i < LyricSlotCount; i++)
        {
            TextBlock line = _lyricLines[i];
            StopAndCommit(line, UIElement.OpacityProperty);
            StopAndCommit(line, LyricVisualScaleProperty);
            line.Opacity = LyricOpacity[i];
            line.SetValue(LyricVisualScaleProperty, LyricScaleForSlot(i));
            _lyricOpacitySprings[i].Value = _lyricOpacitySprings[i].Target = LyricOpacity[i];
            _lyricOpacitySprings[i].Velocity = 0;
            _lyricScaleSprings[i].Value = _lyricScaleSprings[i].Target = LyricScaleForSlot(i);
            _lyricScaleSprings[i].Velocity = 0;
            Canvas.SetTop(_lyricRows[i], i * LyricRowHeight);
        }
    }

    // ----- Устройство вывода -----

    // В круге места нет ни для эквалайзера, ни для значка устройства.
    private bool ShowDeviceInCompact => Settings.IslandCompactShowDevice && !IsCircle;

    // Полоски в свёрнутом виде: на месте значка устройства их нет, а в круге (34 px) они легли бы поверх обложки.
    private bool ShowBarsInCompact => Settings.IslandShowEqualizer && !IsCircle && !ShowDeviceInCompact;

    private void OnOutputDeviceChanged(AudioOutputDeviceInfo info)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => OnOutputDeviceChanged(info)));
            return;
        }

        DeviceIcon.Icon = AudioOutputKindClassifier.IconKey(info.Kind);
        if (!info.Announce || Settings.DeviceConnectStyle != "Island" || IsAway || _dropHot || _dropBusy
            || (Settings.IslandQuietInGames && _host.EffectiveGameOverlayCompatibilityEnabled)
            || _state is not (State.Compact or State.Toast)) return;

        _ = ShowDeviceCardAsync(info);
    }

    // ----- Эквалайзер -----

    // Полоски движутся только пока остров свёрнут и трек играет; в других видах их не видно.
    private void UpdateEqualizerState()
    {
        CompactIndicator.Active = _isPlaying && _state == State.Compact && ShowBarsInCompact && !ReduceMotion;
        OpenIndicator.Active = _isPlaying && _state == State.Open && Settings.IslandShowEqualizer && !ReduceMotion;
        if (ReduceMotion)
        {
            CompactIndicator.Reset();
            OpenIndicator.Reset();
        }

        IslandBackdropLayer.Active = _state == State.Open && !ReduceMotion;

        _host.SetIslandAudioLevelWanted(CompactIndicator.Active || OpenIndicator.Active || IslandBackdropLayer.Active);
    }

    // ----- Win32 -----

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
