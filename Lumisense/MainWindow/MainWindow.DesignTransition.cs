using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Lumisense;

// Вид «Центр»: раскладка меняется сразу, затем каждый элемент плавно доезжает из прежнего места и размера (RenderTransform,
// без пересчёта раскладки). Лист плейлиста выезжает снизу, а при закрытии втягивается в панель «Дальше».
public partial class MainWindow
{
    private sealed class DesignFlipState
    {
        public List<(FrameworkElement Element, Rect Bounds)> Items { get; } = new();
        public double TitleFontSize { get; init; }
        public double IconSize { get; init; }
        public BitmapSource? LeavingSheet { get; init; }
        public Rect LeavingSheetBounds { get; init; }
    }

    private int _designTransitionId;

    // Капсула идёт первой: её сдвиг нужен, чтобы посчитать сдвиг кнопок внутри неё (они едут поверх сдвига капсулы).
    private FrameworkElement[] DesignFlipTargets => new FrameworkElement[]
    {
        AlbumArtContainer, CompactInfoHost, ProgressRow, ControlsCapsule, VolumeRow,
        ShuffleButton, PrevButton, PlayPauseButton, NextButton, RepeatButton, MiniModeButton, SettingsButton, TrackLikeButton,
    };

    private FrameworkElement[] DesignSheetParts => new FrameworkElement[] { DesignSheet, DesignSheetHandle, PlaylistBorder };

    private bool CanPlayDesignTransition() =>
        IsLoaded && !_isMiniMode && WindowState != WindowState.Minimized && ContentHost.ActualWidth > 0 && ContentHost.ActualHeight > 0
        && !AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.Cover);

    private Rect BoundsInBody(FrameworkElement element)
    {
        try
        {
            return element.TransformToAncestor(BodyGrid).TransformBounds(new Rect(element.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return Rect.Empty;
        }
    }

    // Запоминает, где элементы стояли ДО смены раскладки.
    private DesignFlipState BeginDesignTransition(bool opening)
    {
        FinishDesignTransition();

        BitmapSource? sheetImage = null;
        Rect sheetBounds = Rect.Empty;
        if (!opening && DesignSheet.IsVisible)
        {
            sheetBounds = BoundsInBody(DesignSheet);
            sheetImage = CaptureSheetImage(sheetBounds);
        }

        var state = new DesignFlipState
        {
            TitleFontSize = TrackTitleText.FontSize,
            IconSize = AlbumArtIcon.IsVisible ? AlbumArtIcon.ActualWidth : 0,
            LeavingSheet = sheetImage,
            LeavingSheetBounds = sheetBounds,
        };
        foreach (FrameworkElement element in DesignFlipTargets)
        {
            if (!element.IsVisible) continue;
            Rect bounds = BoundsInBody(element);
            if (!bounds.IsEmpty && bounds.Width >= 1 && bounds.Height >= 1) state.Items.Add((element, bounds));
        }
        return state;
    }

    // Уходящий лист плейлиста: картинка только его области; нужна потому, что в свёрнутой раскладке настоящий лист скрыт.
    private BitmapSource? CaptureSheetImage(Rect sheet)
    {
        if (sheet.IsEmpty || sheet.Height < 1) return null;

        try
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int width = (int)Math.Ceiling(ContentHost.ActualWidth * dpi.DpiScaleX);
            int height = (int)Math.Ceiling(ContentHost.ActualHeight * dpi.DpiScaleY);
            var full = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);

            // В снимок должен попасть только сам лист: обложка, кнопки и название в этой области — настоящие элементы, они
            // едут отдельно, и, окажись они на картинке, на экране получились бы двойники.
            var hidden = new List<(UIElement Element, double Opacity)>();
            foreach (UIElement child in BodyGrid.Children)
            {
                if (Array.IndexOf(DesignSheetParts, child) >= 0 || child.Opacity == 0) continue;
                hidden.Add((child, child.Opacity));
                child.Opacity = 0;
            }

            try
            {
                full.Render(ContentHost);
            }
            finally
            {
                foreach (var (element, opacity) in hidden) element.Opacity = opacity;
            }

            int top = Math.Clamp((int)Math.Floor(sheet.Top * dpi.DpiScaleY), 0, height - 1);
            int cropHeight = Math.Clamp((int)Math.Ceiling(sheet.Height * dpi.DpiScaleY), 1, height - top);
            var cropped = new CroppedBitmap(full, new Int32Rect(0, top, width, cropHeight));
            cropped.Freeze();
            return cropped;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Снимок листа плейлиста для анимации не получился: {ex.Message}");
            return null;
        }
    }

    // Снимает все следы перехода и оставляет интерфейс в обычном состоянии.
    private void FinishDesignTransition()
    {
        _designTransitionId++;
        foreach (FrameworkElement element in DesignFlipTargets.Concat(DesignSheetParts).Append(AlbumArtIcon).Append(NextUpButton))
            element.ClearValue(UIElement.RenderTransformProperty);
        NextUpButton.BeginAnimation(UIElement.OpacityProperty, null);
        NextUpButton.ClearValue(UIElement.OpacityProperty);

        DesignTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        DesignTransitionOverlay.Opacity = 1;
        DesignTransitionOverlay.RenderTransform = null;
        DesignTransitionOverlay.Source = null;
        DesignTransitionHost.Clip = null;
        DesignTransitionHost.Visibility = Visibility.Collapsed;
    }

    private void PlayDesignTransition(DesignFlipState? state, bool opening)
    {
        if (state is null) return;

        // Вся тяжёлая раскладка (в том числе строки списка) считается до старта движения.
        UpdateLayout();
        int id = ++_designTransitionId;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(440));
        bool completionAttached = false;

        void Animate(FrameworkElement element, double scale, double dx, double dy)
        {
            var scaleTransform = new ScaleTransform(scale, scale);
            var translate = new TranslateTransform(dx, dy);
            var group = new TransformGroup();
            group.Children.Add(scaleTransform);
            group.Children.Add(translate);
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = group;

            if (Math.Abs(scale - 1) > 0.001)
            {
                var zoom = new DoubleAnimation(scale, 1, duration) { EasingFunction = ease };
                scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
                scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            }

            var moveX = new DoubleAnimation(dx, 0, duration) { EasingFunction = ease };
            var moveY = new DoubleAnimation(dy, 0, duration) { EasingFunction = ease };
            if (!completionAttached)
            {
                completionAttached = true;
                moveY.Completed += (_, _) =>
                {
                    // Быстрый повторный клик уже начал другой переход: его слои трогать нельзя.
                    if (id == _designTransitionId) FinishDesignTransition();
                };
            }
            translate.BeginAnimation(TranslateTransform.XProperty, moveX);
            translate.BeginAnimation(TranslateTransform.YProperty, moveY);
        }

        double titleRatio = TrackTitleText.FontSize > 0 ? state.TitleFontSize / TrackTitleText.FontSize : 1;

        // Сдвиг капсулы: кнопки внутри неё едут вместе с ней, поэтому им достаётся только разница.
        double capsuleDx = 0, capsuleDy = 0;
        double coverScale = 1;

        foreach (var (element, old) in state.Items)
        {
            if (!element.IsVisible) continue;
            Rect now = BoundsInBody(element);
            if (now.IsEmpty || now.Width < 1 || now.Height < 1) continue;

            double scale = 1;
            if (ReferenceEquals(element, CompactInfoHost)) scale = titleRatio;
            // Капсула только сдвигается: её размер в двух видах разный, а масштаб передался бы кнопкам внутри.
            else if (!ReferenceEquals(element, ControlsCapsule) && !ReferenceEquals(element, ProgressRow)
                     && !ReferenceEquals(element, VolumeRow)) scale = old.Width / now.Width;
            scale = Math.Clamp(scale, 0.2, 6);

            double dx = (old.Left + old.Width / 2) - (now.Left + now.Width / 2);
            double dy = (old.Top + old.Height / 2) - (now.Top + now.Height / 2);
            if (ReferenceEquals(element, ControlsCapsule))
            {
                capsuleDx = dx;
                capsuleDy = dy;
            }
            else if (element.IsDescendantOf(ControlsCapsule))
            {
                dx -= capsuleDx;
                dy -= capsuleDy;
            }

            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(scale - 1) < 0.01) continue;
            if (ReferenceEquals(element, AlbumArtContainer)) coverScale = scale;
            Animate(element, scale, dx, dy);
        }

        // Нота на пустой обложке меняет размер вместе с раскладкой, а обложка масштабируется целиком: без поправки нота в начале
        // движения раздувалась бы в размер обложки и «прыгала» в конце. Поправка возвращает ей прежний вид и плавно сводит на нет.
        if (state.IconSize > 0 && AlbumArtIcon.IsVisible && AlbumArtIcon.ActualWidth > 0 && Math.Abs(coverScale - 1) > 0.001)
        {
            double iconScale = Math.Clamp(state.IconSize / AlbumArtIcon.ActualWidth / coverScale, 0.2, 6);
            Animate(AlbumArtIcon, iconScale, 0, 0);
        }

        double bodyHeight = BodyGrid.ActualHeight;
        if (opening)
        {
            // Лист плейлиста выезжает снизу и своим верхом оттесняет остальное вверх.
            Rect sheet = BoundsInBody(DesignSheet);
            double below = sheet.IsEmpty ? bodyHeight * 0.5 : Math.Max(40, bodyHeight - sheet.Top);
            foreach (FrameworkElement part in DesignSheetParts)
                if (part.IsVisible) Animate(part, 1, 0, below);
        }
        else if (state.LeavingSheet is { } image && !state.LeavingSheetBounds.IsEmpty)
        {
            // Уходящий лист «втягивается» в панель «Дальше»: его рамка (края и углы) плавно превращается в рамку панели, а
            // содержимое при этом не сжимается, а просто опускается вместе с верхним краем и обрезается рамкой.
            // Настоящая панель на это время прозрачна и проявляется на месте, куда рамка пришла.
            Rect from = state.LeavingSheetBounds;
            Rect bar = NextUpButton.IsVisible ? BoundsInBody(NextUpButton) : Rect.Empty;
            double width = ContentHost.ActualWidth;
            bool hasBar = !bar.IsEmpty && bar.Width >= 1 && bar.Height >= 1;
            Rect target = hasBar ? bar : new Rect(0, bodyHeight, width, 1);

            var translate = new TranslateTransform(0, 0);
            DesignTransitionHost.Width = width;
            DesignTransitionOverlay.Source = image;
            DesignTransitionOverlay.Height = from.Height;
            DesignTransitionOverlay.Margin = new Thickness(0, from.Top, 0, 0);
            DesignTransitionOverlay.RenderTransform = translate;
            var clip = new RectangleGeometry(from, 24, 24);
            DesignTransitionHost.Clip = clip;
            DesignTransitionHost.Visibility = Visibility.Visible;
            if (hasBar)
            {
                // Содержимое листа плавно перетекает в содержимое панели, пока рамка сжимается: лист гаснет, пока рамка подходит к панели,
                // а панель проявляется, когда рамка почти пришла (она лежит над картинкой и совпадает с рамкой в конце).
                NextUpButton.Opacity = 0;
                var appear = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(190)))
                {
                    BeginTime = TimeSpan.FromMilliseconds(250),
                    EasingFunction = ease,
                };
                NextUpButton.BeginAnimation(UIElement.OpacityProperty, appear);
                var leave = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(230)))
                {
                    BeginTime = TimeSpan.FromMilliseconds(140),
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.HoldEnd,
                };
                DesignTransitionOverlay.Opacity = 1;
                DesignTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, leave);
            }

            clip.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(from, target, duration) { EasingFunction = ease });
            var radius = new DoubleAnimation(24, 16, duration) { EasingFunction = ease };
            clip.BeginAnimation(RectangleGeometry.RadiusXProperty, radius);
            clip.BeginAnimation(RectangleGeometry.RadiusYProperty, radius);
            var slide = new DoubleAnimation(0, target.Top - from.Top, duration) { EasingFunction = ease };
            slide.Completed += (_, _) =>
            {
                if (id == _designTransitionId) FinishDesignTransition();
            };
            translate.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }
}
