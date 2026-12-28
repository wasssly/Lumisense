using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Плавная прокрутка колесом: вместо скачка на несколько строк смещение догоняет цель за доли секунды.
// Включается на ScrollViewer или на элементе с ним внутри (ListBox и т. п.); у списков нужен ScrollUnit="Pixel".
public static class SmoothScroll
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    // Раздел из AnimationAreas, в настройках которого пользователь может выключить плавную прокрутку именно здесь.
    public static readonly DependencyProperty AreaProperty = DependencyProperty.RegisterAttached(
        "Area", typeof(string), typeof(SmoothScroll), new PropertyMetadata(null));

    public static string? GetArea(DependencyObject element) => (string?)element.GetValue(AreaProperty);

    public static void SetArea(DependencyObject element, string? value) => element.SetValue(AreaProperty, value);

    private const double PixelsPerWheelDelta = 0.9;
    private const double SmoothingSeconds = 0.07; // как у прокрутки окна настроек

    private sealed class State
    {
        public double Target;
        public double Current;
        public bool Running;
        public long LastTicks;
        public double LastSet;
        public bool HasSet;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, State> States = new();

    private static void OnEnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not UIElement element) return;

        element.PreviewMouseWheel -= OnPreviewMouseWheel;
        if ((bool)e.NewValue) element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is DependencyObject root) TryScroll(root, e);
    }

    // Окна, которые сами перехватывают колесо (например над выпадающим списком внутри строки), передают его сюда:
    // иначе часть событий уходит в обычную прокрутку и сбивает анимацию, текст дёргается.
    public static bool TryScroll(DependencyObject root, MouseWheelEventArgs e)
    {
        ScrollViewer? viewer = root as ScrollViewer ?? FindScrollViewer(root);
        return viewer is not null && Scroll(viewer, e, GetArea(root), PixelsPerWheelDelta, allowTransform: !viewer.CanContentScroll);
    }

    // false — прокрутка здесь выключена (системой, «Снизить движение» или галочкой раздела): колесо остаётся за вызывающим.
    public static bool Scroll(ScrollViewer viewer, MouseWheelEventArgs e, string? area, double pixelsPerDelta, bool allowTransform = false)
    {
        if (!SystemParameters.ClientAreaAnimation || SpringMotion.Reduced(area)) return false;
        if (viewer.ScrollableHeight <= 0) return false;

        State state = States.GetOrCreateValue(viewer);
        // Список с физической прокруткой (вся раскладка уже построена): сдвиг считает поток отрисовки, а не UI-поток.
        if (allowTransform && viewer.Content is UIElement content)
        {
            ScrollWithTransform(viewer, content, state, -e.Delta * pixelsPerDelta);
            e.Handled = true;
            return true;
        }

        if (!state.Running)
        {
            state.Current = viewer.VerticalOffset;
            state.Target = state.Current;
        }
        state.Target = Math.Clamp(state.Target - e.Delta * pixelsPerDelta, 0, viewer.ScrollableHeight);
        e.Handled = true;

        if (state.Running) return true;

        state.Running = true;
        state.LastTicks = Stopwatch.GetTimestamp();
        void Step(object? s, EventArgs args)
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = (now - state.LastTicks) / (double)Stopwatch.Frequency;
            state.LastTicks = now;

            // Прогресс хранится в дробном виде и не читается обратно из ScrollViewer (округлённое смещение терялось бы),
            // но сама страница ставится на целый физический пиксель: на дробном смещении текст размывается, пока идёт анимация.
            double dpi = VisualTreeHelper.GetDpi(viewer).DpiScaleY;
            // Страницу сдвинул кто-то ещё (например, переход к текущему треку): анимация к старой цели откатила бы её.
            if (state.HasSet && Math.Abs(viewer.VerticalOffset - state.LastSet) > 2)
            {
                state.Running = false;
                state.HasSet = false;
                CompositionTarget.Rendering -= Step;
                return;
            }

            double target = Math.Clamp(state.Target, 0, viewer.ScrollableHeight);
            double difference = target - state.Current;
            if (Math.Abs(difference) < 0.5 || !viewer.IsLoaded)
            {
                viewer.ScrollToVerticalOffset(Math.Round(target * dpi) / dpi);
                state.Running = false;
                state.HasSet = false;
                CompositionTarget.Rendering -= Step;
                return;
            }

            state.Current += difference * (1 - Math.Exp(-seconds / SmoothingSeconds));
            state.LastSet = Math.Round(state.Current * dpi) / dpi;
            state.HasSet = true;
            viewer.ScrollToVerticalOffset(state.LastSet);
        }

        CompositionTarget.Rendering += Step;
        return true;
    }

    internal static double ActiveShift(ScrollViewer viewer) =>
        States.TryGetValue(viewer, out var state) && state.Running &&
        viewer.Content is UIElement { RenderTransform: TranslateTransform shift } ? shift.Y : 0;

    internal static void FollowRow(ScrollViewer viewer, double target, double rowHeight)
    {
        double dpi = VisualTreeHelper.GetDpi(viewer).DpiScaleY;
        target = Math.Clamp(Math.Round(target * dpi) / dpi, 0, viewer.ScrollableHeight);
        double distance = target - viewer.VerticalOffset;
        if (Math.Abs(distance) <= 1) return;
        if (viewer.Content is UIElement content &&
            SystemParameters.ClientAreaAnimation && !SpringMotion.Reduced(AnimationAreas.ScrollPlaylist))
        {
            ScrollWithTransform(viewer, content, States.GetOrCreateValue(viewer), distance, rowHeight);
            return;
        }

        if (States.TryGetValue(viewer, out var state) && state.Running &&
            viewer.Content is UIElement { RenderTransform: TranslateTransform shift })
        {
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            state.Running = false;
        }
        viewer.ScrollToVerticalOffset(target);
    }

    // При дальнем переходе проезд через все строки показал бы пустые участки виртуализированного списка.
    internal static double FollowShift(double distance, double activeShift, double rowHeight) =>
        Math.Abs(distance) > 2 * rowHeight ? Math.CopySign(rowHeight * 0.75, distance) : distance + activeShift;

    private static void ScrollWithTransform(ScrollViewer viewer, UIElement content, State state, double delta, double rowHeight = 0)
    {
        if (content.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
        {
            shift = new TranslateTransform();
            content.RenderTransform = shift;
        }

        if (!state.Running || rowHeight > 0) state.Current = viewer.VerticalOffset;

        double offset = Math.Clamp(state.Current + delta, 0, viewer.ScrollableHeight);
        double distance = offset - state.Current;
        double from = rowHeight > 0 ? FollowShift(distance, shift.Y, rowHeight) : distance + shift.Y;
        bool distant = rowHeight > 0 && Math.Abs(distance) > 2 * rowHeight;
        if (distant)
        {
            var fade = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop };
            content.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        // У виртуализированного списка вне окна и запаса (CacheLength) строк нет: слишком большой сдвиг показал бы пустоту.
        if (viewer.CanContentScroll)
        {
            double maxLag = viewer.ViewportHeight * 0.8;
            from = Math.Clamp(from, -maxLag, maxLag);
        }

        state.Current = offset;
        viewer.ScrollToVerticalOffset(offset);

        var animation = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(distant ? 240 : 320))
        {
            EasingFunction = distant
                ? new SineEase { EasingMode = EasingMode.EaseInOut }
                : new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4 }
        };
        animation.Completed += (_, _) =>
        {
            // Завершение прежней анимации приходит и после замены новой: сбрасываем, только если сдвиг уже дошёл до нуля.
            if (Math.Abs(shift.Y) > 0.01) return;

            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.Y = 0;
            state.Running = false;
        };
        state.Running = true;
        shift.BeginAnimation(TranslateTransform.YProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } nested) return nested;
        }

        return null;
    }
}
