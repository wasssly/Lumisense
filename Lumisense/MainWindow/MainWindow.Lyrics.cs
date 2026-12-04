using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Lumisense.BackgroundTask;

namespace Lumisense;

// Панель текста песни в главном окне: загрузка (локально + онлайн), синхронный LRC-скролл и анимации строк. Часть partial-класса
// MainWindow — вынесено в отдельный файл только ради размера MainWindow.xaml.cs, без изменения логики и видимости.
public partial class MainWindow
{
    // Панель текста занимает место плейлиста, не создавая второго окна. Отдельный CTS
    // отменяет локальное чтение и онлайн-поиск при смене трека, скрытии панели или закрытии.
    private bool _isLyricsPanelActive;
    private CancellationTokenSource? _mainWindowLyricsCts;
    private string? _mainWindowLyricsTrackPath;
    private LyricsDocument _mainWindowLyrics = LyricsDocument.Empty;
    // Документ как он загружен; _mainWindowLyrics — то, что показано с учётом AppSettings.LyricsDisplayMode.
    private LyricsDocument _mainWindowLyricsSource = LyricsDocument.Empty;
    private readonly ObservableCollection<MainWindowLyricLine> _mainWindowSyncedLyrics = new();

    // У ScrollViewer нет анимируемого DependencyProperty для VerticalOffset: attached-свойство проксирует анимацию в
    // ScrollToVerticalOffset, чтобы LRC-строка двигалась плавно, а не перескакивала.
    private static readonly DependencyProperty AnimatedScrollOffsetProperty = DependencyProperty.RegisterAttached(
        "AnimatedScrollOffset", typeof(double), typeof(MainWindow),
        new PropertyMetadata(0.0, OnAnimatedScrollOffsetChanged));
    private int _activeMainWindowLyricIndex = -2;

    private sealed class MainWindowLyricLine : System.ComponentModel.INotifyPropertyChanged
    {
        private bool _isActive;
        private double _fontSize = 14;
        private double _lineHeight = 23;

        public required TimeSpan Time { get; init; }
        public required string Text { get; init; }
        public SolidColorBrush Foreground { get; } = new(Color.FromRgb(142, 142, 142));
        public ScaleTransform ScaleTransform { get; } = new(1, 1);
        private System.Windows.Media.Effects.DropShadowEffect? _glowEffect;

        // Эффект есть только у активной строки и на время её затухания: WPF рисует элемент с эффектом отдельным проходом
        // даже при Opacity = 0, поэтому на длинной песне по эффекту на каждую строку тормозили прокрутку и анимации.
        public System.Windows.Media.Effects.DropShadowEffect? GlowEffect
        {
            get => _glowEffect;
            private set => Set(ref _glowEffect, value, nameof(GlowEffect));
        }

        // Номер последнего применённого оформления: затухание снимает эффект, только если строку за это время не активировали снова.
        public int GlowVersion { get; set; }

        public System.Windows.Media.Effects.DropShadowEffect AcquireGlow(double blurRadius)
        {
            var effect = _glowEffect ?? new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.White,
                ShadowDepth = 0,
                Opacity = 0
            };
            effect.BlurRadius = blurRadius;
            GlowEffect = effect;
            return effect;
        }

        public void ReleaseGlow() => GlowEffect = null;

        public bool IsActive
        {
            get => _isActive;
            set => Set(ref _isActive, value, nameof(IsActive));
        }

        public double FontSize
        {
            get => _fontSize;
            set => Set(ref _fontSize, value, nameof(FontSize));
        }

        public double LineHeight
        {
            get => _lineHeight;
            set => Set(ref _lineHeight, value, nameof(LineHeight));
        }

        private void Set<T>(ref T field, T value, string propertyName)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    void IIntegrationHost.LyricsPanelButton_Click(object sender, RoutedEventArgs e) => LyricsPanelButton_Click(sender, e);

    private void LyricsPanelButton_Click(object sender, RoutedEventArgs e)
    {
        SetLyricsPanelActive(!_isLyricsPanelActive);
    }

    private void SetLyricsPanelActive(bool active)
    {
        if (active && !_isPlaylistVisible)
            SetPlaylistVisibility(true);

        _isLyricsPanelActive = active;
        bool wasFavoritesView = _isFavoritesView;
        if (active)
        {
            _isFavoritesView = false;
            FavoritesButtonIcon.Icon = "IconHeart";
            IconResources.SetOnAccent(FavoritesButtonIcon, false);
        }

        UpdatePlaylistSurface();
        if (active && wasFavoritesView)
            QueuePlaylistSearch();

        if (active)
            FireAndForget(LoadMainWindowLyricsAsync(_currentTrackPath), "LoadMainWindowLyricsAsync");
        else
            CancelMainWindowLyricsLoad();
    }

    private void CancelMainWindowLyricsLoad()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _mainWindowLyricsCts, null);
        previous?.Cancel();
    }

    private async Task LoadMainWindowLyricsAsync(string? trackPath)
    {
        CancelMainWindowLyricsLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _mainWindowLyricsCts = cts;
        CancellationToken token = cts.Token;
        _mainWindowLyricsTrackPath = trackPath;
        _mainWindowLyrics = LyricsDocument.Empty;
        _mainWindowLyricsSource = LyricsDocument.Empty;
        ApplyMainWindowLyricsLoading();

        try
        {
            // Такое же безопасное автодополнение, как в Now Playing: онлайн-результат берём
            // только при точном совпадении title + artist и сохраняем в соседний LRC/TXT.
            LyricsService.LyricsLoadResult? loaded = await LyricsService.LoadWithAutomaticLookupAsync(
                trackPath, CurrentTitle, CurrentArtist, CurrentTrackDurationSeconds, _settings.LyricsSearchPolicy, token,
                onSearching: () => LyricsPanelSourceText.Text = LocalizationService.Translate("Ищем текст…"),
                isCurrent: () => IsMainWindowLyricsRequestCurrent(trackPath, token));
            if (loaded is null) return;

            SetMainWindowLyrics(loaded.Document);

            // Простой текст показан сразу; синхронный, если он есть в другом запросе или источнике, подменит его позже.
            if (loaded.Document.Kind != LyricsKind.Synced)
            {
                LyricsService.SyncedUpgrade? upgrade = await LyricsService.TryUpgradeToSyncedAsync(
                    trackPath, CurrentTitle, CurrentArtist, CurrentTrackDurationSeconds, _settings.LyricsSearchPolicy, token);
                if (upgrade is not null && IsMainWindowLyricsRequestCurrent(trackPath, token))
                    SetMainWindowLyrics(LyricsService.CreateDocumentFromOnlineResult(upgrade.Result));
            }
        }
        catch (LyricsRateLimitException)
        {
            if (IsMainWindowLyricsRequestCurrent(trackPath, token))
                ApplyMainWindowLyricsEmpty("Поиск временно ограничен");
        }
        catch (OperationCanceledException)
        {
            // Нормально при смене трека, закрытии панели или завершении приложения.
        }
        catch (Exception ex)
        {
            Logger.Error("Не удалось загрузить текст для панели главного окна", ex);
            if (IsMainWindowLyricsRequestCurrent(trackPath, token))
                ApplyMainWindowLyricsEmpty("Текст не найден");
        }
        finally
        {
            if (ReferenceEquals(_mainWindowLyricsCts, cts))
                _mainWindowLyricsCts = null;
            cts.Dispose();
        }
    }

    private bool IsMainWindowLyricsRequestCurrent(string? trackPath, CancellationToken token) =>
        _isLyricsPanelActive && !token.IsCancellationRequested &&
        string.Equals(trackPath, _mainWindowLyricsTrackPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(trackPath, _currentTrackPath, StringComparison.OrdinalIgnoreCase);

    private void ApplyMainWindowLyricsLoading()
    {
        LyricsPanelSkeleton.IsAnimationEnabled = !AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Loading);
        LyricsPanelSkeleton.Visibility = Visibility.Visible;
        _mainWindowSyncedLyrics.Clear();
        _activeMainWindowLyricIndex = -2;
        ResetMainWindowSyncedLyricsScroll();
        LyricsPanelTitleText.Text = LocalizationService.Translate("Текст песни");
        LyricsPanelSourceText.Text = LocalizationService.Translate("Загружаем текст…");
        LyricsPanelText.Text = string.Empty;
        LyricsPanelSyncedList.Visibility = Visibility.Collapsed;
        LyricsPanelScrollViewer.Visibility = Visibility.Visible;
        LyricsPanelEmptyState.Visibility = Visibility.Collapsed;
        LyricsDisplayModeButton.Visibility = Visibility.Collapsed;
    }

    private void SetMainWindowLyrics(LyricsDocument source)
    {
        _mainWindowLyricsSource = source;
        _mainWindowLyrics = LyricsService.ApplyDisplayMode(source, _settings.LyricsDisplayMode);
        ApplyMainWindowLyricsDocument(_mainWindowLyrics);
        UpdateLyricsDisplayModeButton();
    }

    // Кнопка LRC/TXT нужна, только когда у трека есть синхронный текст: у обычного переключать нечего.
    private void UpdateLyricsDisplayModeButton()
    {
        bool plain = _settings.LyricsDisplayMode == "Plain";
        LyricsDisplayModeButton.Visibility = _mainWindowLyricsSource.Kind == LyricsKind.Synced ? Visibility.Visible : Visibility.Collapsed;
        LyricsDisplayModeButton.Content = plain ? "TXT" : "LRC";
        LyricsDisplayModeButton.ToolTip = LocalizationService.Translate(plain ? "Показать синхронный текст" : "Показать обычный текст");
    }

    private void LyricsDisplayModeButton_Click(object sender, RoutedEventArgs e) => ToggleLyricsDisplayMode();

    public void ToggleLyricsDisplayMode()
    {
        _settings.LyricsDisplayMode = _settings.LyricsDisplayMode == "Plain" ? "Synced" : "Plain";
        RefreshLyricsDisplayMode();
        FireAndForget(SettingsManager.SaveAsync(_settings), "SaveSettingsAsync");
    }

    // Перерисовывает уже загруженный текст в обоих окнах после смены режима (кнопка, Now Playing или настройки).
    public void RefreshLyricsDisplayMode()
    {
        if (_isLyricsPanelActive && _mainWindowLyricsSource.Kind != LyricsKind.None)
        {
            SetMainWindowLyrics(_mainWindowLyricsSource);
            UpdateMainWindowSyncedLyrics(TimeSpan.FromSeconds(CurrentPlaybackSeconds), forceScroll: true);
        }

        _nowPlayingWindow?.RefreshLyricsDisplayMode();
    }

    private void ApplyMainWindowLyricsDocument(LyricsDocument document)
    {
        LyricsPanelSkeleton.Visibility = Visibility.Collapsed;
        _mainWindowSyncedLyrics.Clear();
        _activeMainWindowLyricIndex = -2;
        ResetMainWindowSyncedLyricsScroll();
        if (document.Kind == LyricsKind.None)
        {
            ApplyMainWindowLyricsEmpty("Текст не найден");
            return;
        }

        LyricsPanelTitleText.Text = LocalizationService.Translate(document.Kind == LyricsKind.Synced
            ? "Синхронный текст" : "Текст песни");
        LyricsPanelSourceText.Text = LocalizationService.Translate(document.SourceLabel);
        LyricsPanelEmptyState.Visibility = Visibility.Collapsed;

        if (document.Kind == LyricsKind.Synced)
        {
            foreach (LyricLine line in document.Lines)
            {
                var lyricLine = new MainWindowLyricLine { Time = line.Time, Text = line.Text };
                ApplySyncedLyricsLineAppearance(lyricLine, active: false, animate: false);
                _mainWindowSyncedLyrics.Add(lyricLine);
            }

            LyricsPanelText.Text = string.Empty;
            LyricsPanelScrollViewer.Visibility = Visibility.Collapsed;
            LyricsPanelSyncedList.Visibility = Visibility.Visible;

            // Новый документ начинается с первой LRC-строки: прежнюю позицию не считываем, иначе песня визуально открывалась
            // в середине; после layout повторяем ScrollToTop для уже видимого ListBox.
            UpdateMainWindowSyncedLyrics(TimeSpan.Zero, forceScroll: true);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_isLyricsPanelActive && _mainWindowLyrics.Kind == LyricsKind.Synced)
                    ResetMainWindowSyncedLyricsScroll();
            }));
            return;
        }

        LyricsPanelText.Text = document.PlainText;
        LyricsPanelSyncedList.Visibility = Visibility.Collapsed;
        LyricsPanelScrollViewer.Visibility = Visibility.Visible;
        LyricsPanelScrollViewer.ScrollToTop();
    }

    private void ApplyMainWindowLyricsEmpty(string status)
    {
        LyricsPanelSkeleton.Visibility = Visibility.Collapsed;
        _mainWindowSyncedLyrics.Clear();
        _activeMainWindowLyricIndex = -2;
        ResetMainWindowSyncedLyricsScroll();
        LyricsPanelTitleText.Text = LocalizationService.Translate("Текст песни");
        LyricsPanelSourceText.Text = LocalizationService.Translate(status);
        LyricsPanelText.Text = string.Empty;
        LyricsPanelSyncedList.Visibility = Visibility.Collapsed;
        LyricsPanelScrollViewer.Visibility = Visibility.Collapsed;
        LyricsPanelEmptyState.Visibility = Visibility.Visible;
        LyricsDisplayModeButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateMainWindowSyncedLyrics(TimeSpan position, bool forceScroll = false)
    {
        if (!_isLyricsPanelActive || _mainWindowLyrics.Kind != LyricsKind.Synced || _mainWindowSyncedLyrics.Count == 0)
            return;

        int activeIndex = LyricsService.FindActiveLineIndex(_mainWindowLyrics.Lines, position);
        if (!forceScroll && activeIndex == _activeMainWindowLyricIndex)
            return;

        if (_activeMainWindowLyricIndex >= 0 && _activeMainWindowLyricIndex < _mainWindowSyncedLyrics.Count)
        {
            MainWindowLyricLine previousLine = _mainWindowSyncedLyrics[_activeMainWindowLyricIndex];
            previousLine.IsActive = false;
            ApplySyncedLyricsLineAppearance(previousLine, active: false, animate: true);
        }

        _activeMainWindowLyricIndex = activeIndex;
        if (activeIndex < 0 || activeIndex >= _mainWindowSyncedLyrics.Count)
            return;

        MainWindowLyricLine activeLine = _mainWindowSyncedLyrics[activeIndex];
        activeLine.IsActive = true;
        ApplySyncedLyricsLineAppearance(activeLine, active: true, animate: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_isLyricsPanelActive && _activeMainWindowLyricIndex == activeIndex)
                SmoothScrollLyricsToActiveLine(activeLine);
        }));
    }

    private void ResetMainWindowSyncedLyricsScroll()
    {
        System.Windows.Controls.ScrollViewer? scrollViewer = FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsPanelSyncedList);
        if (scrollViewer is null) return;

        _lyricsLineShifter.Cancel();
        scrollViewer.BeginAnimation(AnimatedScrollOffsetProperty, null);
        scrollViewer.ScrollToTop();
    }

    private static void OnAnimatedScrollOffsetChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is System.Windows.Controls.ScrollViewer scrollViewer && args.NewValue is double offset)
            scrollViewer.ScrollToVerticalOffset(offset);
    }

    // Построчный пружинный сдвиг для перехода «Как в Apple Music» в панели текста.
    private readonly LyricsLineSpringShifter _lyricsLineShifter = new();

    private void SmoothScrollLyricsToActiveLine(MainWindowLyricLine activeLine)
    {
        // CanContentScroll=False переводит ScrollViewer в пиксели: ExtentHeight, ViewportHeight и смещение в одной системе
        // координат, и анимация не смешивает индексы элементов с пикселями (прежняя причина скачка в конец).
        LyricsPanelSyncedList.UpdateLayout();
        FrameworkElement? container = LyricsPanelSyncedList.ItemContainerGenerator.ContainerFromItem(activeLine) as FrameworkElement;
        if (container is null)
        {
            LyricsPanelSyncedList.ScrollIntoView(activeLine);
            LyricsPanelSyncedList.UpdateLayout();
            container = LyricsPanelSyncedList.ItemContainerGenerator.ContainerFromItem(activeLine) as FrameworkElement;
            if (container is null) return;
        }

        System.Windows.Controls.ScrollViewer? scrollViewer = FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsPanelSyncedList);
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0 || container.ActualHeight <= 0) return;

        try
        {
            Point itemTop = container.TranslatePoint(new Point(0, 0), LyricsPanelSyncedList);
            itemTop.Y -= _lyricsLineShifter.CurrentShift(container);
            double viewportHeight = Math.Min(scrollViewer.ViewportHeight, LyricsPanelSyncedList.ActualHeight);
            double maxOffset = Math.Max(0, scrollViewer.ExtentHeight - scrollViewer.ViewportHeight);
            string transition = LyricsTransitionStyle.Normalize(_settings.SyncedLyricsTransition);
            double targetOffset = Math.Clamp(
                scrollViewer.VerticalOffset + itemTop.Y - (viewportHeight - container.ActualHeight) * LyricsTransitionStyle.AnchorFraction(transition),
                0, maxOffset);
            double scrollMs = LyricsTransitionStyle.ScrollMs(transition, 360);

            if (scrollMs <= 0 || AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Lyrics))
            {
                _lyricsLineShifter.Cancel();
                scrollViewer.BeginAnimation(AnimatedScrollOffsetProperty, null);
                scrollViewer.ScrollToVerticalOffset(targetOffset);
                return;
            }

            if (transition == LyricsTransitionStyle.AppleMusic)
            {
                // Список прокручивается сразу, а каждая строка сама едет на место пружиной со своей задержкой.
                double delta = targetOffset - scrollViewer.VerticalOffset;
                scrollViewer.BeginAnimation(AnimatedScrollOffsetProperty, null);
                if (Math.Abs(delta) < 0.5) return;

                scrollViewer.ScrollToVerticalOffset(targetOffset);
                int activeIndex = _mainWindowSyncedLyrics.IndexOf(activeLine);
                if (activeIndex < 0 || Math.Abs(delta) > viewportHeight * 1.5)
                {
                    // Далёкий скачок (перемотка): волна по всему списку выглядела бы хаотично.
                    _lyricsLineShifter.Cancel();
                    return;
                }

                _lyricsLineShifter.Shift(
                    LyricsLineSpringShifter.CollectLines(LyricsPanelSyncedList, activeIndex, _mainWindowSyncedLyrics.Count), delta, transition);
                return;
            }

            _lyricsLineShifter.Cancel();

            var animation = new DoubleAnimation(scrollViewer.VerticalOffset, targetOffset,
                new Duration(TimeSpan.FromMilliseconds(scrollMs)))
            {
                EasingFunction = LyricsTransitionStyle.ScrollEase(transition)
            };
            scrollViewer.BeginAnimation(AnimatedScrollOffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
        catch (InvalidOperationException)
        {
            // В момент пересоздания контейнеров ListBox WPF может временно разорвать visual tree.
        }
    }

    private void LyricsPanelSyncedList_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_audioFile is null) return;
        if (System.Windows.Controls.ItemsControl.ContainerFromElement(LyricsPanelSyncedList, e.OriginalSource as DependencyObject)
            is not System.Windows.Controls.ListBoxItem { DataContext: MainWindowLyricLine line })
            return;

        TimeSpan target = line.Time;
        if (_audioFile.TotalTime > TimeSpan.Zero)
            target = target > _audioFile.TotalTime ? _audioFile.TotalTime : target;

        SeekCurrentAudioFile(target);

        // Обновляем полосу и активную строку сразу, не дожидаясь следующего тика таймера.
        _isSyncingProgressFromPlayback = true;
        try
        {
            ProgressSlider.Value = Math.Clamp(target.TotalSeconds, ProgressSlider.Minimum, ProgressSlider.Maximum);
        }
        finally
        {
            _isSyncingProgressFromPlayback = false;
        }
        UpdateMainWindowSyncedLyrics(target, forceScroll: true);
        LyricsPanelSyncedList.SelectedItem = null;
        e.Handled = true;
    }

    // Настройки применяются к уже созданным строкам без перезапуска: активная строка белая, неактивные серые; акцент
    // не используем, чтобы текст оставался нейтральным при любой теме.
    public void ApplySyncedLyricsAppearance()
    {
        if (LyricsTransitionStyle.Normalize(_settings.SyncedLyricsTransition) != LyricsTransitionStyle.AppleMusic)
            _lyricsLineShifter.Cancel();

        ApplyLyricsTextAlignment();
        UpdateCoverForLyrics(_isPlaylistVisible && _isLyricsPanelActive);
        _nowPlayingWindow?.ApplyLyricsAppearance();
        for (int index = 0; index < _mainWindowSyncedLyrics.Count; index++)
            ApplySyncedLyricsLineAppearance(_mainWindowSyncedLyrics[index], index == _activeMainWindowLyricIndex, animate: true);
    }

    private bool _isCoverCollapsedForLyrics;

    // Пока открыта панель «Текст песни», обложка сжимается до нуля, а текст получает её высоту; название, исполнитель и
    // состояние остаются. Включается настройкой HideCoverInLyricsPanel; при «Меньше анимации» — без анимации.
    private void UpdateCoverForLyrics(bool lyricsVisible)
    {
        // В виде «Центр» обложка и так уменьшается до миниатюры при открытом плейлисте, текст песни её не прячет.
        bool collapse = lyricsVisible && _settings.HideCoverInLyricsPanel && !IsStudioDesign;
        if (collapse == _isCoverCollapsedForLyrics) return;
        _isCoverCollapsedForLyrics = collapse;

        // Нулевой масштаб даёт вырожденную матрицу, поэтому анимируем до малого значения и затем скрываем элемент.
        const double collapsed = 0.001;
        double target = collapse ? collapsed : 1.0;
        if (!collapse) AlbumArtContainer.Visibility = Visibility.Visible;

        void Finish()
        {
            AlbumArtCollapseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            AlbumArtCollapseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            AlbumArtCollapseScale.ScaleX = target;
            AlbumArtCollapseScale.ScaleY = target;
            if (_isCoverCollapsedForLyrics == collapse && collapse)
                AlbumArtContainer.Visibility = Visibility.Collapsed;
        }

        if (AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Cover) || !IsLoaded)
        {
            Finish();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(240));
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var scaleX = new DoubleAnimation(AlbumArtCollapseScale.ScaleX, target, duration) { EasingFunction = ease };
        var scaleY = new DoubleAnimation(AlbumArtCollapseScale.ScaleY, target, duration) { EasingFunction = ease };
        scaleY.Completed += (_, _) =>
        {
            // Если за время анимации состояние сменилось обратно, итог уже другой — не затираем его.
            if (_isCoverCollapsedForLyrics == collapse) Finish();
        };
        AlbumArtCollapseScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        AlbumArtCollapseScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
    }

    // Выравнивание текста песни (AppSettings.LyricsTextAlignment): у списка синхронного текста оно задаётся через
    // TextBlock.TextAlignment на ListBox, TextBlock в шаблоне строки наследует его; обычный текст — прямо у TextBlock.
    private void ApplyLyricsTextAlignment()
    {
        TextAlignment alignment = LyricsTextAlignmentMode.ToTextAlignment(_settings.LyricsTextAlignment);
        LyricsPanelSyncedList.SetValue(System.Windows.Controls.TextBlock.TextAlignmentProperty, alignment);
        LyricsPanelText.TextAlignment = alignment;
    }

    private void ApplySyncedLyricsLineAppearance(MainWindowLyricLine line, bool active, bool animate)
    {
        double fontSize = Math.Clamp(_settings.SyncedLyricsFontSize, 12, 20);
        line.FontSize = fontSize;
        line.LineHeight = Math.Max(21, Math.Round(fontSize * 1.58));

        // В панели главного окна выделение — только свечение; подложка, полоска, увеличение и затухание живут в Now Playing.
        // Старые значения Scale/GlowScale безопасно читаются как Glow.
        bool useGlow = active && LyricsHighlightStyle.HasGlow(_settings.SyncedLyricsHighlightEffect);
        Color foreground = active ? Colors.White : Color.FromRgb(142, 142, 142);
        const double scale = 1.0;
        double glowBlur = LyricsHighlightStyle.GlowBlurRadius(_settings.SyncedLyricsGlowStrength);
        double glowOpacity = useGlow ? LyricsHighlightStyle.GlowOpacity(_settings.SyncedLyricsGlowStrength) : 0.0;
        int glowVersion = ++line.GlowVersion;

        if (!animate)
        {
            line.Foreground.BeginAnimation(SolidColorBrush.ColorProperty, null);
            line.Foreground.Color = foreground;
            line.ScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            line.ScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            line.ScaleTransform.ScaleX = scale;
            line.ScaleTransform.ScaleY = scale;
            line.GlowEffect?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
            if (glowOpacity > 0)
                line.AcquireGlow(glowBlur).Opacity = glowOpacity;
            else
                line.ReleaseGlow();
            return;
        }

        string lineTransition = LyricsTransitionStyle.Normalize(_settings.SyncedLyricsTransition);
        double lineMs = LyricsTransitionStyle.LineMs(lineTransition);
        if (lineMs <= 0)
        {
            ApplySyncedLyricsLineAppearance(line, active, animate: false);
            return;
        }

        IEasingFunction easing = LyricsTransitionStyle.LineEase(lineTransition);
        var duration = new Duration(TimeSpan.FromMilliseconds(lineMs * 0.72));
        line.Foreground.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(foreground, duration) { EasingFunction = easing });
        line.ScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(scale, duration) { EasingFunction = easing });
        line.ScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(scale, duration) { EasingFunction = easing });
        if (glowOpacity > 0)
        {
            line.AcquireGlow(glowBlur).BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty,
                new DoubleAnimation(glowOpacity, duration) { EasingFunction = easing });
        }
        else if (line.GlowEffect is { } fadingGlow)
        {
            var fade = new DoubleAnimation(0, duration) { EasingFunction = easing };
            fade.Completed += (_, _) =>
            {
                if (line.GlowVersion == glowVersion) line.ReleaseGlow();
            };
            fadingGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, fade);
        }
    }
}
