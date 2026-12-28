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

// Воспроизведение: загрузка и запуск трека (LoadAndPlay), окончание трека, пауза/возобновление, стоп, fade при смене.
// Вынесено из MainWindow.xaml.cs только ради навигации, логика и порядок вызовов не менялись.
public partial class MainWindow
{
    // Запуск через FireAndForget, а не async void: ошибки загрузки должны попадать в лог.
    private void LoadAndPlay(string filePath, bool autoPlay = true, TimeSpan? startPosition = null,
        AlbumArtTransitionDirection albumArtDirection = AlbumArtTransitionDirection.Next,
        TrackChangeOrigin changeOrigin = TrackChangeOrigin.User, bool preserveShuffleSession = false,
        bool preservePendingPlaybackState = false)
        => FireAndForget(
            LoadAndPlayAsync(filePath, autoPlay, startPosition, albumArtDirection, changeOrigin,
                preserveShuffleSession, preservePendingPlaybackState),
            nameof(LoadAndPlayAsync));

    private long _loadRequest;

    private async Task LoadAndPlayAsync(string filePath, bool autoPlay, TimeSpan? startPosition,
        AlbumArtTransitionDirection albumArtDirection, TrackChangeOrigin changeOrigin,
        bool preserveShuffleSession, bool preservePendingPlaybackState)
    {
        long request = ++_loadRequest;
        TrackTagCache.CancelPendingPrefetch();
        // Даже проверка существования файла может ждать пробуждения диска.
        bool exists = await Task.Run(() => File.Exists(filePath));
        if (request != _loadRequest || _isExiting) return;
        if (!exists)
        {
            if (changeOrigin == TrackChangeOrigin.SessionRestore) return;
            if (!preservePendingPlaybackState)
            {
                HandleMissingTrackFile();
                return;
            }

            string? replacement = await ResolveMissingNavigationAsync(filePath, request, albumArtDirection,
                changeOrigin == TrackChangeOrigin.Automatic);
            if (replacement is null) return;
            filePath = replacement;
            if (_hotkeyTrackNavigationCursor != null) _hotkeyTrackNavigationCursor = replacement;
            autoPlay = _isPlaying;
        }

        autoPlay = ResolveAutoPlay(autoPlay, preservePendingPlaybackState);
        DisarmGapless();

        var previousGain = Interlocked.Exchange(ref _replayGainCts, null);
        previousGain?.Cancel();

        AudioPlaybackCoordinator.LoadOperation operation;
        try
        {
            operation = await _audioPlaybackCoordinator.BeginTrackLoadAsync(_lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        int generation = operation.Generation;
        PreparedTrack? prepared = null;
        Task<PreparedTrack>? preparationTask = null;
        var performance = new TrackLoadPerformanceMeasurement(_settings.TrackLoadTraceEnabled);

        try
        {
            // _isPlaying ещё true: предыдущий трек слышен, пока идёт fade-out. См. комментарий у TrackUserState.
            SetTrackUserState(TrackUserState.Loading);

            preparationTask = StartTrackPreparation(filePath, operation.CancellationToken, startPosition);

            await FadeOutBeforeTrackChangeAsync(operation.CancellationToken);
            performance.MarkStage("fade-out");
            if (!operation.IsCurrent || _isExiting)
                return;

            try
            {
                prepared = await preparationTask;
            }
            finally
            {
                // После await результат либо передан prepared, либо fault/cancellation уже
                // наблюдаются текущей цепочкой. Фоновая очистка нужна только при раннем exit.
                preparationTask = null;
            }
            performance.MarkStage("wait-prepared-audio-and-metadata");

            operation.CancellationToken.ThrowIfCancellationRequested();
            if (!operation.IsCurrent || _isExiting)
                return;

            PreparedTrack loaded = AttachPreparedTrack(prepared);
            prepared = null;

            ApplyLoadedTrack(loaded, filePath, albumArtDirection, changeOrigin, preserveShuffleSession, performance);
            performance.MarkStage("apply-track-art");

            ApplyInitialPosition(loaded.StartPosition);
            performance.MarkStage("apply-position");

            // Скрытая панель текста ничего не делает в фоне; если она открыта, новая композиция отменяет прошлый запрос и
            // грузит свой LRC/TXT/кэш или точное онлайн-совпадение.
            if (_isLyricsPanelActive)
                FireAndForget(LoadMainWindowLyricsAsync(filePath), "LoadMainWindowLyricsAsync");

            StartOutputChain(generation, performance);
            ApplyPlaybackStartState(autoPlay, filePath);
            if (changeOrigin == TrackChangeOrigin.SessionRestore)
            {
                // После первого запуска WASAPI даём окну обработать ввод до анализа трека и прокрутки списка.
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                if (!operation.IsCurrent || _isExiting || _currentTrackPath != filePath) return;
            }
            StartTrackAnalysis(filePath);
            SchedulePrefetchNeighbors();

            // Причина и факт запуска передаются политике уведомлений явно: так автопереход,
            // выбор трека на паузе и восстановление сессии не маскируются друг под друга.
            ShowTrackChangeToast(changeOrigin, autoPlay);
            ScrollPlaylistToCurrentTrack();
            performance.MarkStage("ready");
            performance.Complete(succeeded: true);
        }
        catch (OperationCanceledException)
        {
            // A newer track request or application shutdown superseded this load.
        }
        catch (Exception ex)
        {
            performance.MarkStage("failed");
            performance.Complete(succeeded: false);
            if (operation.IsCurrent && !_isExiting)
                HandleTrackLoadFailure(filePath, ex);
        }
        finally
        {
            prepared?.Dispose();
            if (preparationTask is not null)
            {
                // При отмене во время fade задача могла создать AudioFileReader, но ещё не вернуться: дожидаемся её и освобождаем result,
                // чтобы быстрые Next/Previous не держали handle устаревшего запроса.
                FireAndForget(DisposeUnusedPreparedTrackAsync(preparationTask), "DisposeUnusedPreparedTrackAsync");
            }
            if (operation.IsCurrent)
                _pendingNavigationAutoPlay = false;
            operation.Dispose();
        }
    }

    private Task<PreparedTrack> StartTrackPreparation(string filePath, CancellationToken cancellationToken, TimeSpan? startPosition = null)
    {
        // Готовим граф следующего трека, пока текущий поток доигрывает fade/drain; новый WasapiPlayer не создаём —
        // endpoint останавливается только после нулевого хвоста в его буфере.
        double volumeSliderValue = VolumeSlider.Value;
        bool replayGainEnabled = _settings.ReplayGainEnabled;
        bool equalizerEnabled = _settings.EqualizerEnabled;
        double[] equalizerGains = (double[])_settings.EqualizerBandGainsDb.Clone();
        double playbackSpeed = _runtimePlaybackRate;
        double playbackPitch = Math.Clamp(_settings.PlaybackPitchSemitones, -12.0, 12.0);
        bool traceTrackPreparation = _settings.TrackLoadTraceEnabled;
        return _trackPreparationService.PrepareAsync(
            filePath,
            new TrackPreparationOptions(
                volumeSliderValue,
                _settings.UseLogarithmicVolume,
                replayGainEnabled,
                equalizerEnabled,
                equalizerGains,
                playbackSpeed,
                playbackPitch,
                traceTrackPreparation,
                _settings.ReplayGainAlbumMode,
                _settings.ReplayGainPreampDb,
                startPosition),
            cancellationToken);
    }

    private PreparedTrack AttachPreparedTrack(PreparedTrack prepared)
    {
        _audioFile = prepared.AudioFile;
        _tempoProvider = prepared.TempoProvider;
        ApplyPlaybackRateToCurrentStream();
        _equalizer = prepared.Equalizer;
        _replayGainFactor = prepared.ReplayGainFactor;
        _sourceBitDepth = prepared.SourceBitDepth;
        _sourceLossless = prepared.SourceLossless;
        return prepared;
    }

    private ChainParts BuildChain(EqualizerSampleProvider equalizer) =>
        PlaybackChain.Build(equalizer, new ChainOptions(
            GetAutoEqProfile(),
            _settings.EqualizerEnabled,
            _settings.PlaybackChannelMode == "Mono",
            _settings.PlaybackBalance,
            _settings.StereoWidthPercent,
            _settings.CrossfeedPercent,
            _settings.LoudnessCompensationPercent,
            ComputeAudioFileVolume(VolumeSlider.Value, 1.0)));

    private void AssignChain(ChainParts chain)
    {
        _channelMode = chain.ChannelMode;
        _parametricEq = chain.ParametricEq;
        _stereoImage = chain.StereoImage;
        _loudness = chain.Loudness;
        _masterVolume = chain.Master;
    }

    private void StartOutputChain(int generation, TrackLoadPerformanceMeasurement performance)
    {
        var chain = BuildChain(_equalizer!);
        AssignChain(chain);
        _gapless = new GaplessSampleProvider(chain.Master, RemainingFramesOf(_audioFile!, chain.Master.WaveFormat.SampleRate),
            () => _runtimePlaybackRate);
        _gapless.Switched += OnGaplessSwitched;
        _gapless.PreviousFinished += OnGaplessPreviousFinished;
        (_limiter, _audioLevelMeter) = PlaybackChain.BuildOutput(_gapless, _settings.LimiterEnabled, AudioLevelMeterWanted);
        var fadeIn = new SmoothFadeSampleProvider(_audioLevelMeter, initiallySilent: true);
        fadeIn.BeginFadeIn(70);
        _activeFade = fadeIn;
        var dither = new DitherSampleProvider(fadeIn);
        InitializeOutputDevice(dither);
        _dither = dither;
        ConfigureDither(dither);
        RefreshOutputPrecision();
        _settingsWindow?.RefreshOutputDeviceRuntimeStatus();
        performance.MarkStage("initialize-output");
        _outputDevice!.PlaybackStopped += OutputDevice_PlaybackStopped;
        ReapplySavedPlaybackRateAfterTrackReady(generation);
    }

    private void HandleMissingTrackFile()
    {
        LocalizedMessageBox.Show(
            this,
            LocalizationService.Translate("Не удалось открыть трек: файл недоступен."),
            LocalizationService.Translate("Недоступные файлы"),
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Warning);
        RefreshPlaylistView();
        if (_isFavoritesView) RefreshFavoritesTrackList();
        _pendingNavigationAutoPlay = false;
    }

    private bool ResolveAutoPlay(bool autoPlay, bool preservePendingPlaybackState)
    {
        // FadeOutBeforeTrackChangeAsync останавливает промежуточный output и сбрасывает _isPlaying: при быстром Next/Previous
        // следующая заявка читала false и грузила последний трек на паузе, поэтому сохраняем исходное намерение пользователя.
        if (preservePendingPlaybackState)
        {
            if (_pendingNavigationAutoPlay)
                autoPlay = true;
            else
                _pendingNavigationAutoPlay = autoPlay;
        }
        else
        {
            _pendingNavigationAutoPlay = false;
        }

        return autoPlay;
    }

    private void ApplyLoadedTrack(PreparedTrack loaded, string filePath, AlbumArtTransitionDirection albumArtDirection,
        TrackChangeOrigin changeOrigin, bool preserveShuffleSession, TrackLoadPerformanceMeasurement? performance = null)
    {
        var audioFile = _audioFile!;
        _currentTrackTaggedTitle = loaded.Title;
        _currentTrackTaggedArtist = loaded.Artist;
        _currentTrackAlbum = loaded.Album;
        var metadata = FileNameNormalizer.ResolveArtistAndTitle(
            filePath, _currentTrackTaggedArtist, _currentTrackTaggedTitle, "—");
        SetTrackInfoText(metadata.Title, metadata.Artist);
        TotalTimeText.Text = PlaybackTimeFormat.Format(audioFile.TotalTime);
        ProgressSlider.Maximum = Math.Max(audioFile.TotalTime.TotalSeconds, 0.01);
        if (_currentTrackPath != null && !PlaylistPaths.Equal(_currentTrackPath, filePath))
            ResourceWatchdog.Current?.RecordTrackChange();
        _currentTrackPath = filePath;
        _gaplessRejection = default;
        CacheTrackBadgeInfo(filePath, audioFile.WaveFormat.SampleRate, loaded.BitrateKbps);
        // Ручной выбор строки — новая отправная точка обычного шаффла, иначе «Следующий» продолжил бы старую историю и вернул
        // пройденную последовательность; кнопки, hotkey и автопереход явно передают preserveShuffleSession=true.
        if (!preserveShuffleSession && changeOrigin == TrackChangeOrigin.User)
        {
            _shuffleSession.StartStandardSession(filePath);
        }
        _shuffleSession.CommitShown(filePath);

        _halfPlayCounted = false;
        _actuallyPlayedSeconds = 0;
        _lastTickPositionSeconds = -1;
        // Стадии разделены, чтобы по журналу было видно, что именно в смене трека иногда занимает десятки миллисекунд на потоке интерфейса.
        performance?.MarkStage("apply-track-ui");
        ApplyPreparedAlbumArt(loaded, albumArtDirection);
    }

    private void ApplyInitialPosition(TimeSpan position)
    {
        var audioFile = _audioFile!;
        if (_playlistRestoreCompleted) QueueTrackChangePersist();

        ProgressSlider.Value = position.TotalSeconds;
        CurrentTimeText.Text = PlaybackTimeFormat.Format(position);
        ProgressWaveform.Progress = audioFile.TotalTime.TotalSeconds > 0
            ? position.TotalSeconds / audioFile.TotalTime.TotalSeconds
            : 0;
        long started = Stopwatch.GetTimestamp();
        _integrations.NowPlaying?.UpdateTrackInfo(TrackTitleText.Text, TrackArtistText.Text);
        long afterSystemControls = Stopwatch.GetTimestamp();
        RaiseTrackInfoChanged(TrackTitleText.Text, TrackArtistText.Text, CurrentArtBrush);
        RaiseProgressChanged(position.TotalSeconds, audioFile.TotalTime.TotalSeconds);
        long finished = Stopwatch.GetTimestamp();

        double systemMs = Stopwatch.GetElapsedTime(started, afterSystemControls).TotalMilliseconds;
        double windowsMs = Stopwatch.GetElapsedTime(afterSystemControls, finished).TotalMilliseconds;
        if (systemMs + windowsMs > 40)
            Logger.Warn($"Применение позиции трека: системные медиа-кнопки {systemMs:0} мс, окна и интеграции {windowsMs:0} мс");
    }

    private void ApplyPlaybackStartState(bool autoPlay, string filePath)
    {
        if (autoPlay)
        {
            _outputDevice!.Play();
            _shuffleSession.MarkPlayed(filePath);
            _isPlaying = true;
            UpdateCoverSpin();
            PlayPauseButton.Icon = MakePlayPauseIcon("IconPause");
            _progressTimer.Start();
            _playbackClock.Start();
            _integrations.NowPlaying?.SetPlaybackStatus(Windows.Media.MediaPlaybackStatus.Playing);
            RaisePlaybackStateChanged(true);
        }
        else
        {
            _isPlaying = false;
            UpdateCoverSpin();
            PlayPauseButton.Icon = MakePlayPauseIcon("IconPlay");
            _integrations.NowPlaying?.SetPlaybackStatus(Windows.Media.MediaPlaybackStatus.Paused);
            RaisePlaybackStateChanged(false);
        }

        SetTrackUserState(autoPlay ? TrackUserState.Playing : TrackUserState.Paused);
    }

    private void HandleTrackLoadFailure(string filePath, Exception ex)
    {
        StopPlayback();
        DisposeOutputDeviceSafely();
        _currentTrackPath = null;
        _replayGainFactor = 1.0;
        SetTrackInfoText("Файл не выбран", "—");
        TotalTimeText.Text = "00:00";
        ResetAlbumArtPlaceholder(AlbumArtTransitionDirection.None);
        SetTrackUserState(TrackUserState.Error);
        if (!_isExiting)
            PlaybackErrorExperience.Show(this, filePath, ex);
    }

    private static async Task DisposeUnusedPreparedTrackAsync(Task<PreparedTrack> task)
    {
        try
        {
            (await task.ConfigureAwait(false)).Dispose();
        }
        catch (OperationCanceledException)
        {
            // Обычный исход при следующем запросе Next/Previous.
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось завершить отменённую подготовку трека: {ex.Message}");
        }
    }

    // Подсветка — обычное выделение строки (ListViewItem.IsSelected): при смене трека выставляем SelectedItem, разворачиваем
    // группу и прокручиваем список к строке.

    private void ScrollPlaylistToCurrentTrack()
    {
        var (folder, path) = FindFolderOfCurrentTrack();

        if (folder != null && !folder.IsExpanded)
        {
            folder.IsExpanded = true;

            // Строка появится в плоском списке (PlaylistTrackRow) только после пересборки (RefreshPlaylistView), поэтому разворачивание
            // требует явного пересбора.
            RefreshPlaylistView();
        }

        // Пересборка ItemsSource выше применяется к раскладке не сразу — ждём завершения
        // текущего цикла раскладки/рендера, прежде чем искать строку трека в списке.
        // Смена трека зовёт это из нескольких мест подряд; одного прохода после отрисовки обложки и текста достаточно.
        if (_playlistScrollPending) return;
        _playlistScrollPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _playlistScrollPending = false;
            // Трек мог смениться, пока шаг ждал очереди, поэтому строка ищется заново.
            var (currentFolder, currentPath) = FindFolderOfCurrentTrack();
            HighlightAndScrollToTrack(currentFolder, currentPath);
        }), DispatcherPriority.Background);
    }

    private (PlaylistFolder? Folder, string? Path) FindFolderOfCurrentTrack()
    {
        var path = _currentTrackPath;
        if (string.IsNullOrEmpty(path)) return (null, path);

        PlaylistFolder? folder = _isFavoritesView
            ? (_favoritesFolder.Tracks.Contains(path) ? _favoritesFolder : null)
            : _folders.FirstOrDefault(f => f.Tracks.Contains(path));
        return (folder, path);
    }

    private bool _playlistScrollPending;

    private void HighlightAndScrollToTrack(PlaylistFolder? folder, string? trackPath)
    {
        var listView = _isFavoritesView ? FavoritesTrackListView : PlaylistFoldersControl;

        if (folder == null || trackPath == null)
        {
            listView.SelectedIndex = -1;
            return;
        }

        long started = Stopwatch.GetTimestamp();
        PlaylistTrackRow? row = null;
        foreach (var item in listView.Items)
        {
            if (item is PlaylistTrackRow candidate && ReferenceEquals(candidate.Folder, folder) && PathEquals(candidate.FilePath, trackPath))
            {
                row = candidate;
                break;
            }
        }

        if (row == null)
        {
            listView.SelectedIndex = -1;
            return;
        }

        long found = Stopwatch.GetTimestamp();
        var previous = listView.SelectedItem as PlaylistTrackRow;
        listView.SelectedItem = row;
        long selected = Stopwatch.GetTimestamp();
        listView.IsVisibleChanged -= PlaylistBecameVisible;
        if (listView.IsVisible)
            ScrollToPlaylistRow(listView, row, previous);
        else
            listView.IsVisibleChanged += PlaylistBecameVisible;

        if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 40)
            Logger.Warn($"Прокрутка плейлиста: поиск строки {Stopwatch.GetElapsedTime(started, found).TotalMilliseconds:0} мс, выделение {Stopwatch.GetElapsedTime(found, selected).TotalMilliseconds:0} мс, прокрутка {Stopwatch.GetElapsedTime(selected).TotalMilliseconds:0} мс");
    }

    private void PlaylistBecameVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListView { IsVisible: true } listView) return;
        listView.IsVisibleChanged -= PlaylistBecameVisible;
        if (listView.SelectedItem is PlaylistTrackRow row)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => ScrollToPlaylistRow(listView, row));
    }

    private void ScrollToPlaylistRow(System.Windows.Controls.ListView listView, PlaylistTrackRow row, PlaylistTrackRow? previous = null)
    {
        if (!listView.IsVisible || !ReferenceEquals(listView.SelectedItem, row)) return;
        if (!IsStudioDesign)
        {
            if (!IsRowFullyVisible(listView, row)) listView.ScrollIntoView(row);
            return;
        }

        if (listView.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement { IsArrangeValid: true, ActualHeight: > 0 })
        {
            CenterRowInList(listView, row);
            return;
        }

        // Между папками заголовки немного меняют шаг. Сначала целимся в центр, после раскладки уточняем смещение.
        var anchor = previous == null ? null : listView.ItemContainerGenerator.ContainerFromItem(previous) as FrameworkElement;
        if (anchor is not { IsArrangeValid: true, ActualHeight: > 0 })
            anchor = FindVisualChild<System.Windows.Controls.VirtualizingStackPanel>(listView)?.Children
                .OfType<System.Windows.Controls.ListViewItem>()
                .FirstOrDefault(item => item.Content is PlaylistTrackRow && item.IsArrangeValid && item.ActualHeight > 0);

        int anchorIndex = anchor == null ? -1 : listView.ItemContainerGenerator.IndexFromContainer(anchor);
        if (anchor != null && anchorIndex >= 0 &&
            FindVisualChild<System.Windows.Controls.ScrollViewer>(listView) is { ViewportHeight: > 0 } viewer &&
            anchor.IsDescendantOf(viewer))
        {
            int steps = listView.SelectedIndex - anchorIndex;
            double top = anchor.TranslatePoint(new Point(), viewer).Y - SmoothScroll.ActiveShift(viewer);
            double stride = anchor.ActualHeight + anchor.Margin.Top + anchor.Margin.Bottom;
            double target = ProjectedPlaylistOffset(viewer.VerticalOffset, top, steps, anchor.ActualHeight,
                stride, viewer.ViewportHeight, viewer.ScrollableHeight);
            SmoothScroll.FollowRow(viewer, target, stride);
        }
        else listView.ScrollIntoView(row);

        // Виртуализированная строка появится после раскладки WPF. UpdateLayout здесь блокировал смену трека.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () =>
        {
            if (!IsStudioDesign || !listView.IsVisible || !ReferenceEquals(listView.SelectedItem, row)) return;
            if (listView.ItemContainerGenerator.ContainerFromItem(row) == null)
                listView.ScrollIntoView(row);
            else
                CenterRowInList(listView, row);
        });
    }

    // ScrollIntoView на виртуализированном списке стоит 60-120 мс даже когда строка уже на экране.
    private static bool IsRowFullyVisible(System.Windows.Controls.ListView listView, object row)
    {
        if (listView.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container) return false;
        if (FindVisualChild<System.Windows.Controls.ScrollViewer>(listView) is not { ViewportHeight: > 0 } scroller) return false;
        if (!container.IsDescendantOf(scroller)) return false;

        double top = container.TranslatePoint(new Point(0, 0), scroller).Y;
        return top >= 0 && top + container.ActualHeight <= scroller.ViewportHeight;
    }

    // ScrollIntoView ставит строку к краю списка, и при перемешивании список прыгает то вверх, то вниз: ставим её по центру.
    private static void CenterRowInList(System.Windows.Controls.ListView listView, object row)
    {
        if (listView.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container) return;
        if (FindVisualChild<System.Windows.Controls.ScrollViewer>(listView) is not { ViewportHeight: > 0 } scroller) return;

        if (!container.IsDescendantOf(scroller)) return;
        double top = container.TranslatePoint(new Point(0, 0), scroller).Y;
        double offset = CenteredPlaylistOffset(scroller.VerticalOffset, top - SmoothScroll.ActiveShift(scroller), container.ActualHeight, scroller.ViewportHeight, scroller.ScrollableHeight);
        SmoothScroll.FollowRow(scroller, offset, container.ActualHeight + container.Margin.Top + container.Margin.Bottom);
    }

    internal static double ProjectedPlaylistOffset(double offset, double top, int steps, double height, double stride, double viewport, double limit) =>
        CenteredPlaylistOffset(offset, top + steps * stride, height, viewport, limit);

    internal static double CenteredPlaylistOffset(double offset, double rowTop, double rowHeight, double viewport, double scrollableHeight) =>
        Math.Clamp(offset + rowTop - (viewport - rowHeight) / 2, 0, scrollableHeight);

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;

            var descendant = FindVisualChild<T>(child);
            if (descendant != null) return descendant;
        }
        return null;
    }

    private void SetTrackInfoText(string title, string artist)
    {
        TrackTitleText.Text = title;
        TrackArtistText.Text = artist;
        QueueDesignRefresh();
    }

    private void SetTrackUserState(TrackUserState state)
    {
        if (!_playbackStateMachine.TryTransitionTo(state))
        {
            Logger.Warn($"Недопустимый переход состояния воспроизведения: {_playbackStateMachine.Current} → {state}");
            return;
        }

        _trackUserState = _playbackStateMachine.Current;
        UpdateTrackUserStatePresentation();

        // Карточка «Фактическое устройство» в настройках показывает состояние вывода (Воспроизводится/На паузе/Остановлен),
        // а раньше обновлялась только при открытии вывода, до Play(), и застывала на «Остановлен» при играющем треке.
        if (_settingsWindow?.IsLoaded == true)
            _settingsWindow.RefreshOutputDeviceRuntimeStatus();
    }

    private void UpdateTrackUserStatePresentation()
    {
        (string textKey, string hintKey) = _trackUserState switch
        {
            TrackUserState.Loading => (LocalizationKey.TrackStateLoading, LocalizationKey.TrackStateLoadingHint),
            TrackUserState.Playing => (LocalizationKey.TrackStatePlaying, LocalizationKey.TrackStatePlayingHint),
            TrackUserState.Paused => (LocalizationKey.TrackStatePaused, LocalizationKey.TrackStatePausedHint),
            TrackUserState.Stopped => (LocalizationKey.TrackStateStopped, LocalizationKey.TrackStateStoppedHint),
            TrackUserState.Error => (LocalizationKey.TrackStateError, LocalizationKey.TrackStateErrorHint),
            _ => (LocalizationKey.TrackStateNoTrack, LocalizationKey.TrackStateNoTrackHint)
        };

        string stateText = LocalizationService.Get(textKey);
        string stateHint = LocalizationService.Get(hintKey);
        string? infoText = _trackUserState is TrackUserState.Playing or TrackUserState.Paused or TrackUserState.Stopped
            ? GetTrackBadgeInfoText(stateText)
            : null;

        TrackStateText.Text = infoText ?? stateText;
        // В режимах с информацией о файле состояние остаётся доступным во всплывающей подсказке.
        TrackStateText.ToolTip = infoText == null ? stateHint : $"{stateText}. {stateHint}";
        TrackStateBadge.Opacity = _trackUserState == TrackUserState.Error ? 1.0 : 0.82;
        // В новых видах подписи состояния нет, но ошибку открытия трека всё равно нужно показать.
        if (IsStudioDesign)
            TrackStateBadge.Visibility = _trackUserState == TrackUserState.Error ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CacheTrackBadgeInfo(string filePath, int sampleRateHz, int bitrateKbps)
    {
        _currentTrackExtensionText = TrackBadgeFormatter.Extension(filePath);
        _currentTrackQualityText = TrackBadgeFormatter.Quality(bitrateKbps, sampleRateHz);
        _currentTrackBitrateText = TrackBadgeFormatter.Bitrate(bitrateKbps);
        _currentTrackSampleRateText = TrackBadgeFormatter.SampleRate(sampleRateHz);
        try
        {
            _currentTrackFileSizeText = TrackBadgeFormatter.FileSize(new FileInfo(filePath).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _currentTrackFileSizeText = null;
        }
    }

    // null — режим "State" или для файла нет нужных данных: подпись остаётся обычным состоянием.
    private string? GetTrackBadgeInfoText(string stateText) => _settings.TrackStateBadgeMode switch
    {
        "Extension" => _currentTrackExtensionText,
        "Quality" => _currentTrackQualityText,
        "FileSize" => _currentTrackFileSizeText,
        "Custom" => TrackBadgeFormatter.Join(
            _settings.TrackStateBadgeShowState ? stateText : null,
            _settings.TrackStateBadgeShowExtension ? _currentTrackExtensionText : null,
            _settings.TrackStateBadgeShowBitrate ? _currentTrackBitrateText : null,
            _settings.TrackStateBadgeShowSampleRate ? _currentTrackSampleRateText : null,
            _settings.TrackStateBadgeShowFileSize ? _currentTrackFileSizeText : null),
        _ => null
    };

    private void OutputDevice_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // Сохраняем generation и путь именно остановившегося reader: callback приходит с audio thread, а Dispatcher может
        // выполнить его уже после быстрой загрузки следующего трека.
        int generation = _audioPlaybackCoordinator.CurrentGeneration;
        string? stoppedPath = _currentTrackPath;
        Exception? playbackError = e.Exception;
        if (_isExiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        try
        {
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_isExiting || generation != _audioPlaybackCoordinator.CurrentGeneration ||
                        !string.Equals(stoppedPath, _currentTrackPath, StringComparison.Ordinal))
                        return;

                    Exception? failure = playbackError;
                    if (failure is not null && IsExclusiveEndOfStreamBufferError(failure))
                    {
                        // NAudio 3.x в эксклюзивном режиме на конце потока отдаёт Release(0, Silent), и драйвер отвечает AUDCLNT_E_BUFFER_SIZE_ERROR.
                        // Трек дочитан — это обычное окончание, а не сбой: восстановление перезапускало бы трек и подменяло устройство.
                        Logger.Info($"Эксклюзивный режим: драйвер отклонил release пустого буфера в конце трека ({failure.Message}); считаем трек завершённым.");
                        failure = null;
                    }

                    if (failure is not null)
                    {
                        RecoverOutputDeviceAfterFailure(failure, resumePlayback: _isPlaying);
                        return;
                    }

                    if (_audioFile != null && _audioFile.TotalTime - _audioFile.CurrentTime <= TimeSpan.FromMilliseconds(750))
                        HandleTrackFinishedNaturally();
                }
                catch (Exception ex)
                {
                    Logger.Error("Ошибка обработки завершения воспроизведения в Dispatcher callback", ex);
                }
            });
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            // Dispatcher закрывается одновременно с audio callback.
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось поставить PlaybackStopped callback в Dispatcher", ex);
        }
    }

    // AUDCLNT_E_BUFFER_SIZE_ERROR, пришедший, когда reader уже дочитан до конца (тот же порог, что у естественного окончания ниже).
    private bool IsExclusiveEndOfStreamBufferError(Exception error) =>
        error.HResult == unchecked((int)0x88890016) &&
        _audioFile != null && _audioFile.TotalTime - _audioFile.CurrentTime <= TimeSpan.FromMilliseconds(750);

    private void HandleTrackFinishedNaturally()
    {
        string? currentPath = GetCurrentTrackPath();
        if (currentPath == null) return;

        // Повтор одного трека уступает только доступным трекам очереди.
        _playbackQueue.PruneMissing();
        if (_playbackQueue.Count > 0)
        {
            PlayNextTrack(TrackChangeOrigin.Automatic);
            return;
        }

        switch (_repeatMode)
        {
            case RepeatMode.One:
                // Повторяем тот же самый трек с начала
                LoadAndPlay(currentPath, changeOrigin: TrackChangeOrigin.Automatic);
                break;

            case RepeatMode.All:
                PlayNextTrack(TrackChangeOrigin.Automatic);
                break;

            case RepeatMode.Off:
            default:
                // Историю могли очистить во время воспроизведения. Завершение трека учитываем только для текущего круга.
                _shuffleSession.MarkPlayedInRound(currentPath);
                if (IsLastTrackOfRound(currentPath, GetAvailableActiveTracks()))
                {
                    _shuffleSession.ResetRound();
                    StopPlayback();
                }
                else
                {
                    PlayNextTrack(TrackChangeOrigin.Automatic);
                }
                break;
        }
    }

    void IIntegrationHost.PlayPauseButton_Click(object sender, RoutedEventArgs e) => PlayPauseButton_Click(sender, e);

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        => FireAndForget(TogglePlaybackAsync(), nameof(TogglePlaybackAsync));

    private async Task TogglePlaybackAsync()
    {
        // Признак готового источника — _audioFile, а не _outputDevice: WasapiPlayer создаётся для текущего источника и
        // освобождается при StopPlayback, так что наличие output ничего не значит.
        if (_audioFile == null)
        {
            var active = FlattenActive();
            if (active.Count > 0)
            {
                LoadAndPlay(active[0]);
            }
            return;
        }

        // Pause/Play у WASAPI нельзя запускать параллельно: быстрый второй клик мог попасть в смену состояния endpoint и оборвать
        // ненулевой sample, поэтому запоминаем лишь чётность дополнительных переключений и выполняем её после fade.
        if (_playPauseTransitionInProgress)
        {
            _playPausePendingToggle = !_playPausePendingToggle;
            return;
        }
        _playPauseTransitionInProgress = true;
        AudioPlaybackCoordinator.ExclusiveLease? audioLease = null;

        try
        {
            audioLease = await _audioPlaybackCoordinator.EnterExclusiveAsync(_lifetimeCts.Token);
            if (_isPlaying)
                await PausePlaybackAsync();
            else
                ResumePlayback();
        }
        catch (OperationCanceledException)
        {
            // A track load or application shutdown owns the audio graph at the moment.
        }
        finally
        {
            audioLease?.Dispose();
            _playPauseTransitionInProgress = false;
            if (_playPausePendingToggle)
            {
                _playPausePendingToggle = false;
                await Dispatcher.InvokeAsync(
                    () => FireAndForget(TogglePlaybackAsync(), nameof(TogglePlaybackAsync)));
            }
        }
    }

    private async Task PausePlaybackAsync()
    {
        IWavePlayer? output = _outputDevice;
        SmoothFadeSampleProvider? fade = _activeFade;
        if (fade is not null)
        {
            fade.BeginFadeOut(PlayPauseFadeMilliseconds);
            // Даём audio-thread записать нулевой хвост до Pause. Ожидание короче
            // обычной человеческой реакции и не меняет позицию трека.
            await Task.Delay(PlayPauseFadeMilliseconds + PlayPauseFadeSafetyMilliseconds);
        }

        if (!ReferenceEquals(output, _outputDevice) || !_isPlaying) return;

        try
        {
            output?.Pause();
        }
        catch (Exception ex)
        {
            // Устройство могло исчезнуть во время работы (отключили наушники, упал драйвер): не выдаём «На паузе» за факт,
            // оставляем состояние воспроизведения и показываем ошибку с подсказкой в индикаторе трека.
            RecoverOutputDeviceAfterFailure(ex, resumePlayback: true);
            return;
        }

        _isPlaying = false;
        _pausedAt = Stopwatch.GetTimestamp();
        UpdateCoverSpin();
        PlayPauseButton.Icon = MakePlayPauseIcon("IconPlay");
        FlushPlaybackClock();

        // Последняя синхронизация позиции — и таймер на паузе не нужен: перемотка на паузе публикует позицию сама
        // (SeekCurrentAudioFile), а ResumePlayback запускает таймер снова. Раньше он будил UI-поток 4 раза в секунду зря.
        ProgressTimer_Tick(null, EventArgs.Empty);
        _progressTimer.Stop();
        _integrations.NowPlaying?.SetPlaybackStatus(Windows.Media.MediaPlaybackStatus.Paused);
        RaisePlaybackStateChanged(false);
        SetTrackUserState(TrackUserState.Paused);

        // На паузе часто и надолго оставляют трек, не закрывая плеер вовсе — сохраняем
        // позицию сразу же, а не ждём следующего реального закрытия (см. PersistPlaybackAndPlaylistState).
        PersistPlaybackAndPlaylistState(asyncSave: true);
    }

    private long _pausedAt;

    private void ResumePlayback()
    {
        IWavePlayer? output = _outputDevice;
        _activeFade?.BeginFadeIn(PlayPauseFadeMilliseconds);

        try
        {
            if (output is null) return;
            output.Play();
        }
        catch (Exception ex)
        {
            // См. комментарий у Pause() выше — та же защита от падения из-за проблем с
            // самим устройством вывода, а не с плеером как таковым.
            RecoverOutputDeviceAfterFailure(ex, resumePlayback: true);
            return;
        }

        if (_currentTrackPath is { } path) _shuffleSession.MarkPlayed(path);
        _isPlaying = true;
        UpdateCoverSpin();
        PlayPauseButton.Icon = MakePlayPauseIcon("IconPause");
        _progressTimer.Start();
        _playbackClock.Start();
        _integrations.NowPlaying?.SetPlaybackStatus(Windows.Media.MediaPlaybackStatus.Playing);
        RaisePlaybackStateChanged(true);
        SetTrackUserState(TrackUserState.Playing);
        if (Stopwatch.GetElapsedTime(_pausedAt) > DiskSleepPause) WakeNeighborDisks();
    }

    void IIntegrationHost.StopButton_Click(object sender, RoutedEventArgs e) => StopButton_Click(sender, e);

    private void StopButton_Click(object sender, RoutedEventArgs e) => StopPlayback();

    private const int TrackChangeFadeOutMilliseconds = 24;
    private const int TrackChangeDrainSafetyMilliseconds = 8;
    private const int PlayPauseFadeMilliseconds = 18;
    private const int PlayPauseFadeSafetyMilliseconds = 10;

    private async Task FadeOutBeforeTrackChangeAsync(CancellationToken token)
    {
        SmoothFadeSampleProvider? activeFade = _activeFade;
        IWavePlayer? activeOutput = _outputDevice;
        if (activeFade is not null && _isPlaying && ReferenceEquals(activeFade, _fadingOutProvider))
        {
            // Повторный BeginFadeOut начинает затухание с полной громкости: при зажатом Next на уже затихшем треке это громкий щелчок.
            token.ThrowIfCancellationRequested();
            await Task.Delay(Math.Max(GetTrackChangeDrainDelayMilliseconds(activeOutput), TrackChangeDrainSafetyMilliseconds), token);
        }
        else if (activeFade is not null && _isPlaying)
        {
            _fadingOutProvider = activeFade;
            // BeginFadeOut применяется на следующем Read audio thread: фиксированная пауза 30 ms могла вызвать Stop до записи нулевого
            // хвоста в WASAPI buffer (щелчок на части endpoint). Ждём сигнал тишины и даём буферу доиграть silent tail.
            var fadeOutCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler fadeOutHandler = (_, _) => fadeOutCompleted.TrySetResult(true);
            activeFade.FadeOutComplete += fadeOutHandler;
            try
            {
                activeFade.BeginFadeOut(TrackChangeFadeOutMilliseconds);
                // FadeOutComplete приходит с audio thread; если output уже paused/stopped, 350-ms timeout замедлял Next/Previous,
                // поэтому ждём расчётный путь: buffer, 24-ms fade и запас — endpoint уже играет тишину, и Stop не обрывает sample.
                int fallbackDelayMilliseconds = GetTrackChangeFadeFallbackDelayMilliseconds(activeOutput);
                Task completed = await Task.WhenAny(
                    fadeOutCompleted.Task,
                    Task.Delay(fallbackDelayMilliseconds, token));
                token.ThrowIfCancellationRequested();

                if (completed == fadeOutCompleted.Task)
                {
                    int drainDelayMilliseconds = GetTrackChangeDrainDelayMilliseconds(activeOutput);
                    if (drainDelayMilliseconds > 0)
                        await Task.Delay(drainDelayMilliseconds, token);
                }
                // else: FadeOutComplete не пришёл — ожидаемо при заполненном вперёд WASAPI-буфере, drain выше это уже покрывает.
            }
            finally
            {
                activeFade.FadeOutComplete -= fadeOutHandler;
            }
        }

        StopPlayback(disposeOnly: true);
    }

    private static int GetTrackChangeFadeFallbackDelayMilliseconds(IWavePlayer? outputDevice)
    {
        int drainDelayMilliseconds = GetTrackChangeDrainDelayMilliseconds(outputDevice);
        if (drainDelayMilliseconds == 0)
            drainDelayMilliseconds = WasapiRequestedLatencyMilliseconds + TrackChangeDrainSafetyMilliseconds;

        return Math.Clamp(
            drainDelayMilliseconds + TrackChangeFadeOutMilliseconds,
            TrackChangeFadeOutMilliseconds + TrackChangeDrainSafetyMilliseconds,
            WasapiRequestedLatencyMilliseconds * 2 + TrackChangeFadeOutMilliseconds + TrackChangeDrainSafetyMilliseconds);
    }

    private static int GetTrackChangeDrainDelayMilliseconds(IWavePlayer? outputDevice)
    {
        try
        {
            if (outputDevice is WasapiPlayer wasapiPlayer)
            {
                double milliseconds = wasapiPlayer.CurrentLatency.TotalMilliseconds + TrackChangeDrainSafetyMilliseconds;
                return Math.Clamp((int)Math.Ceiling(milliseconds), TrackChangeDrainSafetyMilliseconds,
                    WasapiRequestedLatencyMilliseconds * 3);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось получить текущую задержку WASAPI перед сменой трека: {ex.Message}");
        }

        return 0;
    }

    private void StopPlayback(bool disposeOnly = false)
    {
        // Явный Stop отменяет незавершённую цепочку Next/Previous. Внутренний Stop между
        // треками передаёт disposeOnly: true и не трогает новый запрос загрузки.
        if (!disposeOnly)
        {
            _loadRequest++;
            TrackTagCache.CancelPendingPrefetch();
            _audioPlaybackCoordinator.CancelCurrentLoad();
            _pendingNavigationAutoPlay = false;
        }

        StopProgressTimerAndAnimation();
        DisarmGapless();
        _gapless = null;

        // Stop()/Dispose() поднимают PlaybackStopped и при естественном завершении, и при ручной остановке: без предварительной отписки
        // автопереключение из OutputDevice_PlaybackStopped вызывалось бы повторно для старого _audioFile, и автопереход работал через раз.
        if (_outputDevice != null)
            _outputDevice.PlaybackStopped -= OutputDevice_PlaybackStopped;

        // WasapiPlayer нельзя безопасно переинициализировать после Init для следующего источника.
        // После Stop сразу освобождаем output и endpoint перед следующим источником.
        long stopStarted = Stopwatch.GetTimestamp();
        long stopped;
        try
        {
            _outputDevice?.Stop();
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось корректно остановить устройство вывода", ex);
        }
        finally
        {
            stopped = Stopwatch.GetTimestamp();
            DisposeOutputDeviceSafely();
        }

        long outputDisposed = Stopwatch.GetTimestamp();
        try
        {
            _audioFile?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось освободить AudioFileReader", ex);
        }
        finally
        {
            _tempoProvider = null;
            _audioFile = null;
        }
        DisposeGaplessPreviousFile();
        long finished = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(stopStarted, finished).TotalMilliseconds >= 60)
            Logger.Warn($"Остановка аудио: Stop {Stopwatch.GetElapsedTime(stopStarted, stopped).TotalMilliseconds:0} мс, " +
                        $"освобождение устройства {Stopwatch.GetElapsedTime(stopped, outputDisposed).TotalMilliseconds:0} мс, " +
                        $"освобождение файлов {Stopwatch.GetElapsedTime(outputDisposed, finished).TotalMilliseconds:0} мс");
        _equalizer = null;
        _parametricEq = null;
        _audioLevelMeter = null;
        _channelMode = null;
        _stereoImage = null;
        _loudness = null;
        _masterVolume = null;
        _limiter = null;
        _activeFade = null;
        _isPlaying = false;
        UpdateCoverSpin();

        if (!disposeOnly)
        {
            ProgressSlider.Value = 0;
            CurrentTimeText.Text = "00:00";
            ProgressWaveform.Peaks = null;
            PlayPauseButton.Icon = MakePlayPauseIcon("IconPlay");
            _integrations.NowPlaying?.SetPlaybackStatus(Windows.Media.MediaPlaybackStatus.Stopped);
            RaisePlaybackStateChanged(false);
            _discordRichPresence.ClearAndDispose();
            SetTrackUserState(TrackUserState.Stopped);
        }
    }
}
