using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using WpfGrid = System.Windows.Controls.Grid;
using WpfPanel = System.Windows.Controls.Panel;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Lumisense;

// Вид «Центр»: те же элементы окна, расставленные иначе. Всё, что меняется
// поверх общего расчёта ApplyContentScale, запоминается и откатывается перед следующим расчётом.
public partial class MainWindow
{
    private readonly List<Action> _designUndo = [];
    private bool _designRefreshQueued;
    private bool _designEventsAttached;
    private bool _isDesignSearchOpen;
    private string? _appliedLayout;

    // Виды с крупной обложкой, которую плейлист подменяет собой, выезжая снизу.
    private bool IsStudioDesign => LayoutName == "Center";

    private void ResetStudioDesign()
    {
        for (int i = _designUndo.Count - 1; i >= 0; i--) _designUndo[i]();
        _designUndo.Clear();
    }

    private void SetDesign(DependencyObject target, DependencyProperty property, object value)
    {
        object previous = target.ReadLocalValue(property);
        _designUndo.Add(() =>
        {
            if (previous == DependencyProperty.UnsetValue) target.ClearValue(property);
            else target.SetValue(property, previous);
        });
        target.SetValue(property, value);
    }

    private void MoveDesign(FrameworkElement element, WpfPanel target)
    {
        var parent = element.Parent as WpfPanel;
        int index = parent?.Children.IndexOf(element) ?? -1;
        parent?.Children.Remove(element);
        target.Children.Add(element);
        _designUndo.Add(() =>
        {
            target.Children.Remove(element);
            parent?.Children.Insert(Math.Min(index, parent.Children.Count), element);
        });
    }

    private void SetMargin(FrameworkElement element, double left, double top, double right, double bottom) =>
        SetDesign(element, FrameworkElement.MarginProperty, new Thickness(left, top, right, bottom));

    private double DesignArtSize(bool big)
    {
        if (_isPlaylistVisible) return 56;

        // Обложка занимает то, что остаётся от высоты окна после названия, полосы, кнопок, громкости и нижней кнопки.
        double height = ActualHeight > 0 ? ActualHeight : MinHeightWithPlaylist;
        double limit = Math.Min(big ? 400 : 320, DesignContentWidth() - 80);
        return Math.Clamp(height - DesignChromeHeight(big), 200, Math.Max(200, limit));
    }

    // Высота всего, что стоит вокруг обложки, включая заголовок окна. Меньше настоящей нельзя: нижняя кнопка «Дальше»
    // окажется в строке, которая ниже неё, и её верх обрежется.
    private static double DesignChromeHeight(bool big) => big ? 452 : 432;

    // Высота, которую обложка не заняла из-за ограничения по ширине: делится между обложкой и полосой, а не копится под кнопкой.
    private double DesignSpareHeight(double artSize, bool big)
    {
        if (_isPlaylistVisible) return 0;

        double height = ActualHeight > 0 ? ActualHeight : MinHeightWithPlaylist;
        return Math.Clamp(height - DesignChromeHeight(big) - artSize, 0, 140);
    }

    private double DesignContentWidth() => Math.Min(ActualWidth > 0 ? ActualWidth : DefaultWindowWidth, ContentHost.MaxWidth);

    private void ApplyStudioDesign(bool big, double artSize)
    {
        if (!IsStudioDesign) return;

        AttachDesignEvents();
        bool open = _isPlaylistVisible;
        bool collapsed = !open;
        double width = DesignContentWidth();
        double scale = big ? 1.15 : 1.0;

        MoveTrackTextTo(CompactInfoHost);
        CompactInfoHost.Visibility = Visibility.Visible;
        SetDesign(TrackTitleText, System.Windows.Controls.TextBlock.FontSizeProperty,
            (open ? 18.0 : 28.0) * scale);
        SetDesign(TrackTitleText, System.Windows.Controls.TextBlock.FontWeightProperty, FontWeights.Bold);
        SetDesign(TrackArtistText, System.Windows.Controls.TextBlock.FontSizeProperty, (open ? 13.0 : 14.0) * scale);
        SetDesign(TrackArtistText, System.Windows.Controls.TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        if (_trackUserState != TrackUserState.Error) SetDesign(TrackStateBadge, UIElement.VisibilityProperty, Visibility.Collapsed);
        if (open) AlbumArtIcon.Size = 24;

        double side = collapsed ? 32 : 24;
        double textWidth;
        if (collapsed)
        {
            AlbumArtPanel.Orientation = WpfOrientation.Vertical;
            AlbumArtPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            double spare = DesignSpareHeight(artSize, big);
            AlbumArtPanel.Margin = new Thickness(0, 12 + spare * 0.4, 0, 0);
            // Справа от названия остаётся место под кнопку «в избранное», слева столько же, чтобы текст стоял по центру.
            textWidth = width - side * 2 - 96;
            SetMargin(CompactInfoHost, 0, 18, 0, 0);
            SetDesign(CompactInfoHost, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            // MoveTrackTextTo прижимает текст влево, а по центру он встаёт только на всю ширину блока.
            foreach (FrameworkElement text in new FrameworkElement[] { TrackTitleText, TrackArtistText })
                SetDesign(text, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            SetDesign(TrackTitleText, System.Windows.Controls.TextBlock.TextAlignmentProperty, TextAlignment.Center);
            SetDesign(TrackArtistText, System.Windows.Controls.TextBlock.TextAlignmentProperty, TextAlignment.Center);
        }
        else
        {
            AlbumArtPanel.Orientation = WpfOrientation.Horizontal;
            AlbumArtPanel.HorizontalAlignment = HorizontalAlignment.Left;
            AlbumArtPanel.Margin = new Thickness(side, 8, 0, 0);
            SetMargin(CompactInfoHost, open ? 12 : 16, 0, 0, 0);
            // Справа от названия стоят либо кнопка «в избранное», либо (открытый плейлист) три кнопки управления.
            textWidth = width - side * 2 - artSize - (open ? 12 + 160 : 16 + 48);
        }

        textWidth = Math.Max(80, textWidth);
        SetDesign(CompactInfoHost, FrameworkElement.WidthProperty, textWidth);
        SetDesign(CompactInfoHost, FrameworkElement.MaxWidthProperty, textWidth);
        SetDesign(TrackTitleText, FrameworkElement.MaxWidthProperty, textWidth);
        SetDesign(TrackArtistText, FrameworkElement.MaxWidthProperty, textWidth);

        TrackLikeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        TrackLikeButton.VerticalAlignment = collapsed ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        TrackLikeButton.Margin = new Thickness(0, 0, side - 6, 0);
        _designUndo.Add(() => TrackLikeButton.Visibility = Visibility.Collapsed);

        SetMargin(ProgressRow, side, open ? 10 : 16 + DesignSpareHeight(artSize, big) * 0.3, side, 0);
        ShowForDesign(DesignBackdrop);
        _designUndo.Add(() =>
        {
            DesignSheet.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
            DesignSheet.ClearValue(System.Windows.Controls.Border.BorderBrushProperty);
            DesignSheet.ClearValue(System.Windows.Controls.Border.BorderThicknessProperty);
        });
        ApplyStudioControls(open, collapsed, big, width - side * 2, DesignSpareHeight(artSize, big));
        ApplyStudioVolumeRow(open, side);
        ApplyStudioPlaylist(open, collapsed);
        UpdateDesignTint();
        RefreshDesignInfo();
    }

    private void ApplyStudioControls(bool open, bool collapsed, bool big, double available, double spareHeight)
    {
        double scale = big ? 1.15 : 1.0;
        double sideSize = 40 * scale;
        double step = (open ? 40 : 48) * scale;
        double play = (open ? 48 : 68) * scale;
        double gap = collapsed ? 18 : open ? 4 : 12;

        ShuffleButton.Width = ShuffleButton.Height = RepeatButton.Width = RepeatButton.Height = sideSize;
        PrevButton.Width = PrevButton.Height = NextButton.Width = NextButton.Height = step;
        PlayPauseButton.Width = PlayPauseButton.Height = play;

        foreach (FrameworkElement button in new FrameworkElement[] { PrevButton, PlayPauseButton, NextButton })
            SetMargin(button, gap / 2, 0, gap / 2, 0);

        if (open)
        {
            SetDesign(ControlsCapsule, WpfGrid.RowProperty, 1);
            SetDesign(ControlsCapsule, FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            SetDesign(ControlsCapsule, FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            ControlsCapsule.Margin = new Thickness(0, 8, 18, 0);
        }
        else
        {
            // Перемешивание и повтор прижаты к краям ряда, остальное стоит по центру.
            double spread = Math.Max(0, (available - sideSize * 2 - step * 2 - play - gap * 3) / 2);
            // В капсуле кнопки стоят вплотную друг к другу, а не разъезжаются к краям окна.
            if (collapsed) spread = 0;
            SetMargin(ShuffleButton, 0, 0, spread + gap / 2, 0);
            SetMargin(RepeatButton, spread + gap / 2, 0, 0, 0);
            foreach (System.Windows.Controls.Button button in new[] { ShuffleButton, RepeatButton })
            {
                if (button.Parent is WpfPanel parent) parent.Children.Remove(button);
                button.Visibility = Visibility.Visible;
            }

            ControlsPanel.Children.Insert(0, ShuffleButton);
            ControlsPanel.Children.Add(RepeatButton);
            ControlsCapsule.Margin = new Thickness(0, 12 + spareHeight * 0.3, 0, 4);
        }

        if (collapsed) ApplyDesignCapsule();
        ApplyControlButtonsStyle();
    }

    private void ApplyDesignCapsule()
    {
        SetDesign(ControlsCapsule, System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(40));
        SetDesign(ControlsCapsule, System.Windows.Controls.Border.PaddingProperty, new Thickness(12, 6, 12, 6));
        if (!_settings.CenterControlsBackground) return;

        SetDesign(ControlsCapsule, System.Windows.Controls.Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)));
        SetDesign(ControlsCapsule, System.Windows.Controls.Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)));
        SetDesign(ControlsCapsule, System.Windows.Controls.Border.BorderThicknessProperty, new Thickness(1));
    }

    private void ApplyStudioVolumeRow(bool open, double side)
    {
        if (open)
        {
            SetDesign(VolumeRow, UIElement.VisibilityProperty, Visibility.Collapsed);
            return;
        }

        SetMargin(VolumeRow, side - 4, 0, side - 6, 8);
        SetDesign(VolumeRow.ColumnDefinitions[1], System.Windows.Controls.ColumnDefinition.WidthProperty, GridLength.Auto);
        SetDesign(VolumeRow.ColumnDefinitions[3], System.Windows.Controls.ColumnDefinition.WidthProperty,
            new GridLength(1, GridUnitType.Star));
        SetDesign(VolumeSliderHost, FrameworkElement.WidthProperty, 140.0);

        foreach (Wpf.Ui.Controls.Button button in new[] { MiniModeButton, SettingsButton })
        {
            MoveDesign(button, VolumeToolsPanel);
            SetDesign(button, FrameworkElement.WidthProperty, 36.0);
            SetDesign(button, FrameworkElement.HeightProperty, 36.0);
            SetMargin(button, 2, 0, 0, 0);
            MakeFlatButton(button);
        }
    }

    private void MakeFlatButton(Wpf.Ui.Controls.Button button)
    {
        SetDesign(button, Wpf.Ui.Controls.Button.AppearanceProperty, ControlAppearance.Transparent);
        SetDesign(button, System.Windows.Controls.Control.BorderThicknessProperty, new Thickness(0));
        SetDesign(button, System.Windows.Controls.Control.PaddingProperty, new Thickness(0));
        button.Visibility = Visibility.Visible;
    }

    private void ApplyStudioPlaylist(bool open, bool collapsed)
    {
        // Редкие действия уезжают в меню «Ещё», в шапке остаются поиск, добавление и само меню.
        foreach (var (button, text) in new[]
                 { (FavoritesButton, "Избранное"), (StatisticsButton, "Статистика"), (ClearPlaylistButton, "Очистить") })
        {
            MoveDesign(button, MoreActionsItemsPanel);
            SetDesign(button, FrameworkElement.WidthProperty, 136.0);
            SetDesign(button, FrameworkElement.HeightProperty, 32.0);
            SetMargin(button, 0, 4, 0, 0);
            SetDesign(button, System.Windows.Controls.Control.PaddingProperty, new Thickness(8, 0, 8, 0));
            SetDesign(button, System.Windows.Controls.ContentControl.ContentProperty, LocalizationService.Translate(text));
        }

        MoreActionsButton.Visibility = Visibility.Visible;
        MakeFlatButton(MoreActionsButton);
        SetDesign(AddButton, System.Windows.Controls.ContentControl.ContentProperty, null!);
        SetDesign(AddButton, FrameworkElement.WidthProperty, 32.0);
        SetDesign(AddButton, FrameworkElement.HeightProperty, 32.0);
        MakeFlatButton(AddButton);
        DesignSearchButton.Visibility = Visibility.Visible;
        _designUndo.Add(() => DesignSearchButton.Visibility = Visibility.Collapsed);

        PlaylistBorder.Background = Brushes.Transparent;
        _designUndo.Add(() => PlaylistBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
            "ControlFillColorDefaultBrush"));
        SetMargin(PlaylistBorder, 14, 0, 10, 8);
        SetMargin(PlaylistHeaderRow, 24, open ? 30 : 8, 16, 4);

        if (open)
        {
            ShowForDesign(DesignSheet);
            ShowForDesign(DesignSheetHandle);
            SetDesign(TogglePlaylistButton, UIElement.VisibilityProperty, Visibility.Collapsed);
        }

        if (collapsed)
        {
            ShowForDesign(NextUpButton);
            SetDesign(PlaylistHeaderRow, UIElement.VisibilityProperty, Visibility.Collapsed);
        }

        UpdatePlaylistSurface();
    }

    private void ShowForDesign(UIElement element)
    {
        element.Visibility = Visibility.Visible;
        _designUndo.Add(() => element.Visibility = Visibility.Collapsed);
    }

    // Включённые «Перемешать» и «Повтор» в этих видах отмечаются цветом значка, а не заливкой кнопки.
    private void ApplyStudioToggleLook()
    {
        if (!IsStudioDesign) return;

        MarkToggle(ShuffleButton, ShuffleIcon, _shuffleSession.IsEnabled);
        MarkToggle(RepeatButton, RepeatButton.Icon as SvgPathIcon, _repeatMode != RepeatMode.Off);

    }

    private static void MarkToggle(Wpf.Ui.Controls.Button button, SvgPathIcon? icon, bool active)
    {
        button.Appearance = ControlAppearance.Transparent;
        button.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        if (icon is null) return;

        if (active) icon.SetResourceReference(SvgPathIcon.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        else icon.ClearValue(SvgPathIcon.ForegroundProperty);
    }

    // Подложка окна и лист плейлиста окрашены цветом обложки (без обложки — акцентом) и мягко гаснут к низу.
    private void UpdateDesignTint()
    {
        if (!IsStudioDesign) return;

        if (!_settings.CenterTintedBackground)
        {
            DesignBackdrop.Background = null;
            DesignSheet.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
            DesignSheet.ClearValue(System.Windows.Controls.Border.BorderBrushProperty);
            DesignSheet.ClearValue(System.Windows.Controls.Border.BorderThicknessProperty);
            return;
        }

        Color color = (_mainArtwork is { } art ? ExtractCoverAccentColor(art) : null) ?? GetResolvedAccentColor();
        Color Tint(byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

        var backdrop = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        backdrop.GradientStops.Add(new GradientStop(Tint(0x70), 0.0));
        backdrop.GradientStops.Add(new GradientStop(Tint(0x28), 0.55));
        backdrop.GradientStops.Add(new GradientStop(Tint(0x0A), 1.0));
        DesignBackdrop.Background = backdrop;

        var edge = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF), 0.0));
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.4));
        DesignSheet.Background = new SolidColorBrush(Tint(0x38));
        DesignSheet.BorderBrush = edge;
        DesignSheet.BorderThickness = new Thickness(1, 1, 1, 0);
    }

    private void AttachDesignEvents()
    {
        if (_designEventsAttached) return;
        _designEventsAttached = true;

        FavoritesChangeNotifier.Instance.PropertyChanged += (_, _) => QueueDesignRefresh();
        MoreActionsItemsPanel.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
            new RoutedEventHandler((_, _) => { if (IsStudioDesign) MoreActionsPopup.IsOpen = false; }), handledEventsToo: true);
    }

    // Откладывается: смена трека, очереди и плейлиста приходит раньше, чем обновлены путь текущего трека и история шаффла.
    private void QueueDesignRefresh()
    {
        if (!IsStudioDesign || _designRefreshQueued) return;
        _designRefreshQueued = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _designRefreshQueued = false;
            if (!_isExiting) RefreshDesignInfo();
        }));
    }

    private void RefreshDesignInfo()
    {
        if (!IsStudioDesign) return;

        bool favorite = _currentTrackPath is { } path && FavoritesManager.IsFavorite(path);
        TrackLikeIcon.Icon = favorite ? "IconHeartFilled" : "IconHeart";
        if (favorite) TrackLikeIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
        else TrackLikeIcon.ClearValue(SvgPathIcon.ForegroundProperty);

        UpdateDesignHeaderText();

        if (!IsStudioDesign || _isPlaylistVisible) return;

        string? next = PeekUpcomingTrack();
        NextUpText.Text = next is null ? "—" : Path.GetFileNameWithoutExtension(next);
    }

    private void UpdateDesignHeaderText()
    {
        if (!IsStudioDesign || _isLyricsPanelActive) return;

        int count = _isFavoritesView ? FavoritesManager.GetAll().Count : _folders.Sum(folder => folder.Tracks.Count);
        PlaylistHeaderText.Text = $"{LocalizationService.Translate(_isFavoritesView ? "Избранное" : "Плейлист")} · {count}";
    }

    // Только показывает следующий трек: очередь не расходуется, а в шаффле берётся тот же трек, что сыграет «Следующий».
    private string? PeekUpcomingTrack()
    {
        if (_playbackQueue.PeekNext() is { } queued) return queued;

        List<string> active = FlattenActive();
        if (active.Count == 0) return null;

        if (_shuffleSession.IsEnabled)
        {
            if (_currentTrackPath is not { } current) return null;
            _shuffleSession.PlanNeighbors(active, current, 1);
            return _shuffleSession.PeekNeighbor(current, 1);
        }

        int position = PlaylistPaths.IndexOf(active, _currentTrackPath);
        return active[(position + 1) % active.Count];
    }

    private void TrackLikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrackPath is not { } path) return;

        HeartAnimation.HeartAnchor? anchor = HeartAnimation.Capture(TrackLikeButton, this);
        ToggleFavoriteAndRefresh(path);
        if (FavoritesManager.IsFavorite(path))
            HeartAnimation.Play(anchor, _settings.FavoriteHeartAnimation,
                AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Heart));
    }

    private void DesignSearchButton_Click(object sender, RoutedEventArgs e)
    {
        _isDesignSearchOpen = !_isDesignSearchOpen;
        // Спрятанное поле не должно продолжать фильтровать список.
        if (!_isDesignSearchOpen) PlaylistSearchBox.Text = string.Empty;
        UpdatePlaylistSurface();
        if (_isDesignSearchOpen)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => PlaylistSearchBox.Focus()));
    }

    private void NextUpButton_Click(object sender, RoutedEventArgs e) => SetPlaylistVisibility(true);

    private void DesignSheetHandle_Click(object sender, RoutedEventArgs e) => SetPlaylistVisibility(false);

    // Плоские строки плейлиста этих видов включаются через общий признак шаблона; список пересобирается, чтобы сменить стиль строк.
    private void ApplyDesignRowStyle()
    {
        bool flat = IsStudioDesign;
        if (PlaylistRowAppearance.Instance.IsFlat == flat) return;

        PlaylistRowAppearance.Instance.IsFlat = flat;
        FavoritesTrackListView.ItemContainerStyle =
            (Style)FindResource(flat ? "FlatTrackListViewItemStyle" : "SearchableTrackListViewItemStyle");
        if (!flat && _isDesignSearchOpen) _isDesignSearchOpen = false;
        RefreshPlaylistView();
        if (_isFavoritesView) RefreshFavoritesTrackList();
    }
}
