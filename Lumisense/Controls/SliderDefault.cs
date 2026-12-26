using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Lumisense;

/// <summary>Значение ползунка настроек по умолчанию: метка-точка на дорожке и кнопка «Вернуть значение по умолчанию».
/// Значения задаёт приложение (SettingsSliderDefaults) по x:Name ползунка, поэтому в разметке они не дублируются.
/// Метка и кнопка лежат в шаблоне SettingsAccentSliderStyle (PART_DefaultMarker, PART_DefaultReset, PART_DefaultColumn).</summary>
public static class SliderDefault
{
    private const double ResetColumnWidth = 30;

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.RegisterAttached("Value", typeof(double), typeof(SliderDefault),
            new PropertyMetadata(double.NaN, (d, _) => Refresh(d as Slider)));

    private static readonly DependencyProperty IsWiredProperty =
        DependencyProperty.RegisterAttached("IsWired", typeof(bool), typeof(SliderDefault), new PropertyMetadata(false));

    public static double GetValue(DependencyObject element) => (double)element.GetValue(ValueProperty);

    public static void SetValue(DependencyObject element, double value) => element.SetValue(ValueProperty, value);

    // Значения по умолчанию по x:Name ползунка; приложение задаёт их при запуске (см. SettingsSliderDefaults), чтобы слой Controls не знал о настройках.
    // Ползунок, которого здесь нет, остаётся без метки.
    internal static IReadOnlyDictionary<string, Func<Slider, double>> Defaults { get; private set; } =
        new Dictionary<string, Func<Slider, double>>(StringComparer.Ordinal);

    /// <summary>Подключает метки ко всем ползункам приложения; вызывается один раз при запуске.</summary>
    public static void Initialize(IReadOnlyDictionary<string, Func<Slider, double>> defaults)
    {
        Defaults = defaults;
        EventManager.RegisterClassHandler(typeof(Slider), FrameworkElement.LoadedEvent, new RoutedEventHandler(Slider_Loaded));

        // Slider с IsMoveToPointEnabled сам забирает нажатие в точке клика (и считает его кликом по дорожке), поэтому до кнопки
        // сброса оно не доходит. Обработчик класса производного типа вызывается раньше базового, так что кнопку ловим здесь.
        EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseLeftButtonDownEvent,
            new System.Windows.Input.MouseButtonEventHandler(Slider_PreviewMouseLeftButtonDown));
    }

    private static void Slider_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Источником нажатия может быть не Visual (например, Run внутри текста), поэтому по дереву не поднимаемся:
        // кнопка под курсором — это IsMouseOver, а скрытая кнопка (значение по умолчанию) не принимает мышь вовсе.
        if (sender is not Slider slider ||
            slider.Template?.FindName("PART_DefaultReset", slider) is not Button { IsHitTestVisible: true, IsMouseOver: true }) return;

        Reset(slider);
        e.Handled = true;
    }

    private static void Slider_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Slider slider) return;

        if (double.IsNaN(GetValue(slider)) && !string.IsNullOrEmpty(slider.Name) && Defaults.TryGetValue(slider.Name, out var get))
            SetValue(slider, get(slider));

        if (!(bool)slider.GetValue(IsWiredProperty))
        {
            slider.SetValue(IsWiredProperty, true);
            slider.ValueChanged += (_, _) => Refresh(slider);
            slider.IsVisibleChanged += (_, _) => Refresh(slider);
        }

        Refresh(slider);
    }

    /// <summary>Возвращает ползунок к значению по умолчанию; обработчики настроек получают его как обычное изменение.</summary>
    public static void Reset(Slider slider)
    {
        double value = GetValue(slider);
        if (!double.IsNaN(value)) slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
    }

    internal static bool IsAtDefault(Slider slider, double defaultValue) =>
        Math.Abs(slider.Value - Math.Clamp(defaultValue, slider.Minimum, slider.Maximum)) < Math.Max(slider.Maximum - slider.Minimum, 1) * 1e-6;

    private static void Refresh(Slider? slider)
    {
        if (slider is null || slider.Template is not { } template) return;

        double value = GetValue(slider);
        bool has = !double.IsNaN(value);

        if (template.FindName("PART_DefaultColumn", slider) is ColumnDefinition column)
            column.Width = new GridLength(has ? ResetColumnWidth : 0);

        if (template.FindName("PART_DefaultMarker", slider) is UIElement marker)
            marker.InvalidateVisual();

        if (template.FindName("PART_DefaultReset", slider) is not Button reset) return;

        bool changed = has && !IsAtDefault(slider, value);
        reset.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        reset.Opacity = changed ? 1 : 0;
        reset.IsHitTestVisible = changed;
        reset.IsTabStop = changed;

        if (reset.Tag is not true)
        {
            reset.Tag = true;
            string text = LocalizationService.Translate("Вернуть значение по умолчанию");
            reset.ToolTip = text;
            System.Windows.Automation.AutomationProperties.SetName(reset, text);
        }
    }
}

/// <summary>Рисует под дорожкой точку значения по умолчанию, пока она не пересекается с бегунком.
/// Положение считается по фактической раскладке и пересчитывается при её изменении, а не только при смене значения.</summary>
public sealed class SliderDefaultMarker : FrameworkElement
{
    private const double DotRadius = 2.2, DotOffset = 7.5;

    public static readonly DependencyProperty MarkerBrushProperty =
        DependencyProperty.Register(nameof(MarkerBrush), typeof(Brush), typeof(SliderDefaultMarker),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private Point? _drawn;

    public SliderDefaultMarker()
    {
        Loaded += (_, _) =>
        {
            LayoutUpdated -= OnLayoutUpdated;
            LayoutUpdated += OnLayoutUpdated;
        };
        Unloaded += (_, _) => LayoutUpdated -= OnLayoutUpdated;
    }

    public Brush? MarkerBrush
    {
        get => (Brush?)GetValue(MarkerBrushProperty);
        set => SetValue(MarkerBrushProperty, value);
    }

    // Ширина дорожки меняется при смене ширины окна, колонки сброса и страницы; перерисовываем, только если точка сдвинулась.
    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (Locate() != _drawn) InvalidateVisual();
    }

    internal static bool OverlapsHandle(double distance, double handleWidth) =>
        Math.Abs(distance) < handleWidth / 2 + DotRadius;

    private Point? Locate()
    {
        if (TemplatedParent is not Slider { Orientation: Orientation.Horizontal } slider || slider.Maximum <= slider.Minimum) return null;

        double defaultValue = SliderDefault.GetValue(slider);
        if (double.IsNaN(defaultValue)) return null;

        if (slider.Template?.FindName("PART_Track", slider) is not Track { Thumb: { } thumb } track ||
            track.ActualWidth <= 0 || thumb.ActualWidth <= 0) return null;

        double available = track.ActualWidth - thumb.ActualWidth;
        if (available < 0) return null;

        double handleWidth = slider.Template.FindName("PART_MaterialVisual", slider) is MaterialSliderVisual { IsVisible: true } material
            ? material.HandleWidth : thumb.ActualWidth;
        double distance = (SliderSmoothing.ShownValue(slider) - Math.Clamp(defaultValue, slider.Minimum, slider.Maximum))
            / (slider.Maximum - slider.Minimum) * available;
        if (OverlapsHandle(distance, handleWidth)) return null;

        try
        {
            Point origin = track.TransformToVisual(this).Transform(new Point(0, 0));
            double centerY = ActualHeight / 2;
            if (slider.Template.FindName("PART_MilestoneRail", slider) is FrameworkElement { ActualHeight: > 0 } rail)
                centerY = rail.TransformToVisual(this).Transform(new Point(0, 0)).Y + rail.ActualHeight / 2;

            double ratio = (Math.Clamp(defaultValue, slider.Minimum, slider.Maximum) - slider.Minimum) / (slider.Maximum - slider.Minimum);
            return new Point(Math.Round(origin.X + thumb.ActualWidth / 2 + available * ratio, 2), Math.Round(centerY + DotOffset, 2));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        _drawn = Locate();
        if (_drawn is { } center) dc.DrawEllipse(MarkerBrush ?? Brushes.Gray, null, center, DotRadius, DotRadius);
    }
}
