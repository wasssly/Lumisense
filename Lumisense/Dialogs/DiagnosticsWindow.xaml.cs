using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace Lumisense;

// Окно встроенной диагностики: постоянное наблюдение, быстрая проверка, замер по сценарию (как скрипт замеров, но из плеера)
// и долгая проверка утечек с автоматической сменой треков.
internal partial class DiagnosticsWindow : FluentWindow
{
    private const double WatchWarmupMinutes = 30;

    private sealed record RunOutcome(
        IReadOnlyList<ResourceSample> Samples, int InputDetections, string? Failure, UiHitchSummary? Hitches = null, string? Context = null, string? TextReport = null);

    private readonly AppSettings _settings;
    private readonly IDiagnosticsHost _host;
    private bool _isInitializing = true;
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _cts;
    private IReadOnlyList<ResourceSample> _lastSamples = Array.Empty<ResourceSample>();
    private string _lastReport = string.Empty;

    public DiagnosticsWindow(AppSettings settings, IDiagnosticsHost host)
    {
        _settings = settings;
        _host = host;
        InitializeComponent();
        ResourceWatchdogCheckBox.IsChecked = settings.ResourceWatchdogEnabled;
        _isInitializing = false;
        ShowSelectedCheck();
        AutomationNames.Set(ScenarioCombo, "Сценарий проверки");
        AutomationNames.Set(LeakDurationCombo, "Длительность проверки утечек");
        AutomationNames.Set(RunProgress, "Ход проверки");
        WindowSizing.FitToWorkArea(this);
        AccessibilityPreferences.ApplyToWindow(this, settings);
        LocalizationService.Apply(this);

        // Во время замера окно сворачивается: без собственной кнопки на панели задач его нечем вернуть, и оно «теряется».
        ShowInTaskbar = true;
        TaskbarWindowIdentity.AssignWhenSourceReady(this, TaskbarWindowIdentity.Diagnostics);

        foreach (ResourceScenario scenario in ResourceScenarios.All)
        {
            ScenarioCombo.Items.Add(new ComboBoxItem
            {
                Tag = scenario.Key,
                Content = LocalizationService.Translate(scenario.Title)
            });
        }

        ScenarioCombo.SelectedIndex = 0;

        _watchTimer.Tick += (_, _) => RefreshWatch();
        Loaded += (_, _) =>
        {
            RefreshWatch();
            _watchTimer.Start();
        };
        Closed += (_, _) =>
        {
            _watchTimer.Stop();
            _cts?.Cancel();
        };
    }

    private bool IsRunning => _cts is not null;

    // Пункты слева — обычные кнопки WPF UI: Click срабатывает всегда, в отличие от выбора в ListView, который на пунктах
    // с наведением не срабатывал. Выбранный пункт отмечается акцентной полоской и заливкой кнопки.
    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out int index))
            ShowSelectedCheck(index);
    }

    private void ShowSelectedCheck(int index = 0)
    {
        Border[] cards = { WatchCard, QuickCard, ScenarioCard, TourCard, LeakCard, WindowsCard };
        Wpf.Ui.Controls.Button[] buttons = { NavButton0, NavButton1, NavButton2, NavButton3, NavButton4, NavButton5 };
        Border[] bars = { NavBar0, NavBar1, NavBar2, NavBar3, NavBar4, NavBar5 };
        index = Math.Clamp(index, 0, cards.Length - 1);
        for (int i = 0; i < cards.Length; i++)
        {
            cards[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            bars[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            // Фон красим вручную: смена Appearance на лету в WPF-UI обновляет заливку не всегда (см. MiniPlayerWindow.SetAccentButtonActive).
            if (i == index) buttons[i].Background = (System.Windows.Media.Brush)FindResource("ControlFillColorSecondaryBrush");
            else buttons[i].ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        }
    }

    private void RefreshWatch()
    {
        ResourceWatchdog? watchdog = ResourceWatchdog.Current;
        if (watchdog is null)
        {
            WatchText.Text = LocalizationService.Translate("Наблюдение выключено: измерения не собираются.");
            return;
        }

        IReadOnlyList<ResourceSample> samples = watchdog.Samples;
        ResourceSample latest = samples[^1];
        ResourceSummary summary = ResourceTrend.Summarize(samples, WatchWarmupMinutes);
        ResourceAssessment assessment = ResourceTrend.Assess(summary);

        var lines = new List<string>
        {
            LocalizationService.Format("Наблюдение идёт {0} мин. Сейчас: закрытая память {1} МиБ, дескрипторы {2}, GDI-объекты {3}, USER-объекты {4}.",
                Math.Round(latest.Minute), ResourceTrend.Format(latest.PrivateMiB), latest.Handles, latest.GdiObjects, latest.UserObjects)
        };

        switch (assessment.Verdict)
        {
            case ResourceVerdict.SuspectedLeak:
                lines.Add(LocalizationService.Translate("Вывод: возможна утечка"));
                lines.AddRange(assessment.Reasons.Select(reason => "  - " + reason));
                break;
            case ResourceVerdict.Normal:
                lines.Add(LocalizationService.Translate("Вывод: признаков утечки нет"));
                break;
            default:
                lines.Add(LocalizationService.Translate("Для вывода об утечках нужно проработать не менее 50 минут."));
                break;
        }

        WatchText.Text = string.Join(Environment.NewLine, lines);
    }

    private void ResourceWatchdogCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.ResourceWatchdogEnabled = ResourceWatchdogCheckBox.IsChecked == true;
        if (_settings.ResourceWatchdogEnabled) ResourceWatchdog.Start();
        else ResourceWatchdog.Stop();
        RefreshWatch();
        BackgroundTask.FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    private async void QuickButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning)
        {
            _cts?.Cancel();
            return;
        }

        var session = new ResourceSession
        {
            Title = LocalizationService.Translate("Проверка нагрузки"),
            Duration = TimeSpan.FromSeconds(60),
            SampleInterval = TimeSpan.FromSeconds(1),
            LoadMode = true,
            TrackUserInput = true,
            TrackUiHitches = true
        };
        await RunAsync(
            session.Title, warmupMinutes: 0, loadMode: true, QuickButton, minimize: false,
            status: LocalizationService.Translate("Идёт проверка…"),
            async (progress, token) =>
            {
                string context = DescribeContext();
                IReadOnlyList<ResourceSample> samples = await session.RunAsync(null, progress, token);
                return new RunOutcome(samples, session.InputDetections, null, session.Hitches, context);
            });
    }

    private async void ScenarioButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning)
        {
            _cts?.Cancel();
            return;
        }

        string key = (ScenarioCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        ResourceScenario? scenario = ResourceScenarios.All.FirstOrDefault(item => item.Key == key);
        if (scenario is null) return;

        string title = LocalizationService.Translate(scenario.Title);
        System.Windows.MessageBoxResult answer = LocalizedMessageBox.Show(
            LocalizationService.Format("Начать замер «{0}»? Плеер сам переключит режим окна и воспроизведение и вернёт всё как было. На время замера (около 70 секунд) не двигайте мышь, не нажимайте клавиши и не запускайте другие программы. Окна диагностики и настроек свернутся и вернутся с результатом.", title),
            LocalizationService.Translate("Замер по сценарию"),
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Information,
            System.Windows.MessageBoxResult.Yes);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

        await RunAsync(
            title, warmupMinutes: 0, loadMode: true, ScenarioButton, minimize: true,
            status: LocalizationService.Translate("Подготовка: переключаю режим и жду 8 секунд, затем замер…"),
            async (progress, token) =>
            {
                ScenarioResult result = await ResourceScenarioRunner.RunAsync(
                    scenario, _host, progress, token, trackUiHitches: true, describeContext: DescribeContext);
                return new RunOutcome(result.Samples, result.InputDetections, result.FailureReason, result.Hitches, result.Context);
            });
    }

    // Страницы окна настроек в порядке меню; ключи те же, что принимает SettingsWindow.NavigateToPage.
    private static readonly string[] SettingsPageKeys =
    {
        "Appearance", "Window", "Playback", "Progress", "Library", "Cover", "Lyrics", "Integrations",
        "Notifications", "Equalizer", "MiniPlayer", "Island", "Hotkeys", "Profile", "About"
    };

    private async void SettingsTourButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning)
        {
            _cts?.Cancel();
            return;
        }

        SettingsWindow? settingsWindow = System.Windows.Application.Current.Windows.OfType<SettingsWindow>()
            .FirstOrDefault(window => window.IsVisible && window.WindowState != WindowState.Minimized);
        if (settingsWindow is null)
        {
            LocalizedMessageBox.Show(
                LocalizationService.Translate("Откройте окно настроек (оно должно быть развёрнуто) и запустите проход снова."),
                LocalizationService.Translate("Проход по настройкам"),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information,
                System.Windows.MessageBoxResult.OK);
            return;
        }

        const int PauseMs = 450;
        var session = new ResourceSession
        {
            Title = LocalizationService.Translate("Проход по настройкам"),
            Duration = TimeSpan.FromMilliseconds(SettingsPageKeys.Length * 2 * (PauseMs + 250) + 3000),
            SampleInterval = TimeSpan.FromSeconds(1),
            LoadMode = true,
            TrackUserInput = true,
            TrackUiHitches = true
        };

        await RunAsync(
            session.Title, warmupMinutes: 0, loadMode: true, SettingsTourButton, minimize: false,
            status: LocalizationService.Translate("Идёт проход по страницам настроек…"),
            async (progress, token) =>
            {
                string context = DescribeContext();
                Task<string> tour = TourSettingsPagesAsync(settingsWindow, PauseMs, token);
                IReadOnlyList<ResourceSample> samples = await session.RunAsync(null, progress, token);
                string table = await tour;
                return new RunOutcome(samples, session.InputDetections, null, session.Hitches, context + Environment.NewLine + table);
            });
    }

    // Два круга по страницам: первый показывает цену открытия ещё не прогретой страницы, второй — повторного. Время до простоя
    // (ApplicationIdle) — это то, сколько интерфейс реально занят после переключения; в скобках — только обработчик NavItem_Checked.
    private static async Task<string> TourSettingsPagesAsync(SettingsWindow window, int pauseMs, CancellationToken token)
    {
        var first = new Dictionary<string, (double Idle, double Handler, double WriteMiB, int Gen2)>();
        var second = new Dictionary<string, (double Idle, double Handler, double WriteMiB, int Gen2)>();
        for (int round = 0; round < 2; round++)
        {
            foreach (string key in SettingsPageKeys)
            {
                token.ThrowIfCancellationRequested();
                double writeBefore = ResourceSampler.CurrentIoWriteMiB();
                int gen2Before = GC.CollectionCount(2);
                long start = Stopwatch.GetTimestamp();
                window.NavigateToPage(key);
                double handler = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                double idle = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                (round == 0 ? first : second)[key] = (idle, handler, ResourceSampler.CurrentIoWriteMiB() - writeBefore, GC.CollectionCount(2) - gen2Before);
                await Task.Delay(pauseMs, token);
            }
        }

        var text = new System.Text.StringBuilder();
        text.AppendLine();
        text.AppendLine(LocalizationService.Translate("Страницы настроек, мс до простоя (в скобках обработчик): первый заход / повторный"));
        foreach (string key in SettingsPageKeys)
        {
            var a = first[key];
            var b = second[key];
            text.AppendLine(LocalizationService.Format("{0}: {1} ({2}) / {3} ({4}); запись на диск {5} / {6} МиБ, сборок 2-го поколения {7} / {8}", key,
                Math.Round(a.Idle), Math.Round(a.Handler), Math.Round(b.Idle), Math.Round(b.Handler),
                Math.Round(a.WriteMiB, 2), Math.Round(b.WriteMiB, 2), a.Gen2, b.Gen2));
        }

        return text.ToString();
    }

    private async void LeakButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning)
        {
            _cts?.Cancel();
            return;
        }

        int minutes = int.Parse((LeakDurationCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "60");
        bool autoNext = AutoNextCheckBox.IsChecked == true;
        var session = new ResourceSession
        {
            Title = LocalizationService.Translate("Проверка утечек памяти"),
            Duration = TimeSpan.FromMinutes(minutes),
            SampleInterval = TimeSpan.FromSeconds(30),
            NextTrackInterval = autoNext ? TimeSpan.FromSeconds(20) : TimeSpan.Zero,
            WarmupMinutes = Math.Min(10, minutes * 0.2),
            CurrentTrack = () => _host.CurrentTrackPath,
            ForceGcInterval = TimeSpan.FromMinutes(5)
        };
        await RunAsync(
            session.Title, session.WarmupMinutes, loadMode: false, LeakButton, minimize: false,
            status: LocalizationService.Translate("Идёт проверка…"),
            async (progress, token) =>
            {
                string context = DescribeContext() + Environment.NewLine +
                                 $"Playing={_host.IsPlaying}, AutoNext={autoNext}, ForcedGcEveryMinutes=5";
                IReadOnlyList<ResourceSample> samples = await session.RunAsync(autoNext ? _host.NextTrack : null, progress, token);
                if (autoNext)
                {
                    context += Environment.NewLine + LocalizationService.Format("Запросов смены трека: {0}, реально сменилось: {1}",
                        session.NextTrackRequests, samples.Count > 0 ? samples[^1].TrackChanges : 0);
                }

                return new RunOutcome(samples, 0, null, null, context);
            });
    }

    private async void WindowsButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsRunning)
        {
            _cts?.Cancel();
            return;
        }

        const int Cycles = 4;
        await RunAsync(
            LocalizationService.Translate("Закрытие окон"), warmupMinutes: 0, loadMode: true, WindowsButton, minimize: false,
            status: LocalizationService.Translate("Открываю и закрываю окна…"),
            async (progress, token) =>
            {
                IReadOnlyList<WindowLifetimeCheck.Result> results =
                    await WindowLifetimeCheck.RunAsync(_settings, Cycles, token);
                return new RunOutcome(Array.Empty<ResourceSample>(), 0, null, TextReport: WindowLifetimeCheck.BuildReport(results, Cycles));
            });
    }

    // Общая обвязка окна для любой проверки: блокирует остальные кнопки, показывает ход, собирает отчёт.
    private async Task RunAsync(
        string title, double warmupMinutes, bool loadMode, Wpf.Ui.Controls.Button runButton, bool minimize, string status,
        Func<IProgress<(double Fraction, ResourceSample Last)>, CancellationToken, Task<RunOutcome>> work)
    {
        _cts = new CancellationTokenSource();
        Wpf.Ui.Controls.Button[] all = { QuickButton, ScenarioButton, SettingsTourButton, LeakButton, WindowsButton };
        foreach (Wpf.Ui.Controls.Button button in all) button.IsEnabled = button == runButton;
        runButton.Content = LocalizationService.Translate("Остановить");
        CopyButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        ResultBox.Text = string.Empty;
        RunProgress.Value = 0;
        RunProgress.Visibility = Visibility.Visible;
        StatusText.Text = status;

        var progress = new Progress<(double Fraction, ResourceSample Last)>(update =>
        {
            RunProgress.Value = update.Fraction * 100;
            StatusText.Text = LocalizationService.Format("Идёт проверка: {0}%, закрытая память {1} МиБ, смен трека {2}",
                Math.Round(update.Fraction * 100), ResourceTrend.Format(update.Last.PrivateMiB), update.Last.TrackChanges);
        });

        if (minimize)
        {
            MinimizeSettingsWindows();
            WindowState = WindowState.Minimized;
        }

        RunOutcome outcome = new(Array.Empty<ResourceSample>(), 0, null);
        bool cancelled = false;
        try
        {
            outcome = await work(progress, _cts.Token);
            cancelled = _cts.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            // Проверка вспомогательная: сбой в ней не должен ронять плеер.
            Logger.Error("Сбой встроенной диагностики", ex);
            outcome = new RunOutcome(Array.Empty<ResourceSample>(), 0, LocalizationService.Translate("Проверка прервана из-за ошибки"));
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
        }

        if (minimize)
        {
            RestoreSettingsWindows();
            WindowState = WindowState.Normal;
            Activate();
        }

        runButton.Content = LocalizationService.Translate(runButton == ScenarioButton ? "Запустить замер" : runButton == SettingsTourButton ? "Запустить проход" : "Запустить проверку");
        foreach (Wpf.Ui.Controls.Button button in all) button.IsEnabled = true;
        RunProgress.Visibility = Visibility.Collapsed;
        StatusText.Text = outcome.Failure ?? LocalizationService.Translate(cancelled ? "Проверка остановлена" : "Проверка завершена");

        _lastSamples = outcome.Samples;
        _lastReport = outcome.TextReport ?? (outcome.Samples.Count == 0
            ? string.Empty
            : ResourceReport.Build(title, outcome.Samples, warmupMinutes, loadMode, outcome.InputDetections, outcome.Hitches, outcome.Context));
        ResultBox.Text = _lastReport;
        CopyButton.IsEnabled = SaveButton.IsEnabled = _lastReport.Length > 0;
    }

    // Окно настроек остаётся открытым и искажает замер (его слайдеры, страницы и фон тоже живут на этом же потоке),
    // поэтому на время сценарного замера оно сворачивается и потом возвращается в прежнее состояние.
    private readonly List<(Window Window, WindowState State)> _minimizedForRun = new();

    private void MinimizeSettingsWindows()
    {
        _minimizedForRun.Clear();
        foreach (SettingsWindow window in System.Windows.Application.Current.Windows.OfType<SettingsWindow>())
        {
            if (!window.IsVisible || window.WindowState == WindowState.Minimized) continue;

            _minimizedForRun.Add((window, window.WindowState));
            window.WindowState = WindowState.Minimized;
        }
    }

    private void RestoreSettingsWindows()
    {
        foreach ((Window window, WindowState state) in _minimizedForRun)
        {
            if (window.IsLoaded) window.WindowState = state;
        }

        _minimizedForRun.Clear();
    }

    // Что реально работало во время замера: по этим строкам видно, чем объяснить нагрузку (остров, фон, подсветка строк и т. д.).
    private string DescribeContext()
    {
        var lines = new List<string>();
        string[] open = System.Windows.Application.Current.Windows.OfType<Window>()
            .Where(window => window.IsVisible && window.WindowState != WindowState.Minimized)
            .Select(window => window.GetType().Name)
            .Distinct()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        lines.Add("Windows=" + string.Join(", ", open));
        if (_minimizedForRun.Count > 0)
            lines.Add("MinimizedForRun=" + string.Join(", ", _minimizedForRun.Select(item => item.Window.GetType().Name)));

        lines.Add($"MiniPlayerStyle={_settings.MiniPlayerStyle}, MiniPlayerArtworkStyle={_settings.MiniPlayerArtworkStyle}, " +
                  $"MiniPlayerProgressStyle={_settings.MiniPlayerProgressStyle}, MiniPlayerShowProgress={_settings.MiniPlayerShowProgress}, " +
                  $"MiniPlayerShowArtworkProgress={_settings.MiniPlayerShowArtworkProgress}");
        lines.Add($"IslandShape={_settings.IslandShape}, IslandBackdrop={_settings.IslandBackdrop}, IslandProgressRim={_settings.IslandProgressRim}, " +
                  $"IslandRingSide={_settings.IslandRingSide}, IslandBlurTransitions={_settings.IslandBlurTransitions}, IslandMotionBlur={_settings.IslandMotionBlur}");
        lines.Add($"ProgressBarStyle={_settings.ProgressBarStyle}, NowPlayingBackground={_settings.NowPlayingBackground}, " +
                  $"NowPlayingProgressStyle={_settings.NowPlayingProgressStyle}, MainWindowLayout={_settings.MainWindowLayout}");
        lines.Add($"LyricsDisplayMode={_settings.LyricsDisplayMode}, SyncedLyricsHighlightEffect={_settings.SyncedLyricsHighlightEffect}, " +
                  $"SyncedLyricsBlurInactive={_settings.SyncedLyricsBlurInactive}, SyncedLyricsTransition={_settings.SyncedLyricsTransition}");
        lines.Add($"ReduceMotion={_settings.ReduceMotion}, DisabledAnimationAreas={_settings.DisabledAnimationAreas.Count}, Theme={_settings.Theme}");
        return string.Join(Environment.NewLine, lines);
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport.Length == 0) return;

        try
        {
            System.Windows.Clipboard.SetText(_lastReport);
            StatusText.Text = LocalizationService.Translate("Отчёт скопирован");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Буфер обмена может быть занят другой программой: пользователь просто нажмёт ещё раз.
            StatusText.Text = LocalizationService.Translate("Не удалось скопировать: буфер обмена занят");
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport.Length == 0) return;

        try
        {
            string directory = ResourceReport.Save(_lastReport, _lastSamples);
            StatusText.Text = LocalizationService.Format("Отчёт сохранён: {0}", directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Не удалось сохранить отчёт диагностики: {ex.Message}");
            StatusText.Text = LocalizationService.Translate("Не удалось сохранить отчёт");
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumisense", "diagnostics");
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true })?.Dispose();
    }
}
