using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace Lumisense;

// Под названием настройки, значение которой изменено, появляется метка «По умолчанию: …»; у нетронутых строк её нет.
internal static class SettingsDefaultHint
{
    private static readonly AppSettings Defaults = new();
    private static readonly ConditionalWeakTable<FrameworkElement, Action> Attached = new();

    // Значение элемента должно совпадать со значением свойства: переключатель — bool, список — Tag элемента, ползунок — число.
    public static void Attach(FrameworkElement control, string property, Func<double, string>? format = null)
    {
        if (Attached.TryGetValue(control, out Action? existing))
        {
            existing();
            return;
        }

        object? defaultValue = typeof(AppSettings).GetProperty(property)?.GetValue(Defaults);
        if (defaultValue is null || FindRowGrid(control) is not { } row) return;

        Border? badge = null;
        TextBlock? label = null;
        string? shown = null;
        Func<bool>? isDefault = null;
        Action refresh = () =>
        {
            if (badge is null || label is null || isDefault is null || shown is null) return;

            badge.Visibility = isDefault() ? Visibility.Collapsed : Visibility.Visible;
            label.Text = LocalizationService.Format("По умолчанию: {0}", shown);
        };

        switch (control)
        {
            case ToggleButton toggle when defaultValue is bool flag:
                isDefault = () => (toggle.IsChecked == true) == flag;
                shown = LocalizationService.Translate(flag ? "Включено" : "Выключено");
                toggle.Checked += (_, _) => refresh();
                toggle.Unchecked += (_, _) => refresh();
                break;
            case ComboBox combo when defaultValue is string tag:
                isDefault = () => (combo.SelectedItem as ComboBoxItem)?.Tag as string == tag;
                shown = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == tag)?.Content is string content
                    ? LocalizationService.Translate(content)
                    : null;
                combo.SelectionChanged += (_, _) => refresh();
                break;
            case Slider slider when defaultValue is IConvertible number:
                double expected = number.ToDouble(CultureInfo.InvariantCulture);
                isDefault = () => Math.Abs(slider.Value - expected) < 1e-6;
                shown = format?.Invoke(expected) ?? expected.ToString("0.##", CultureInfo.CurrentCulture);
                slider.ValueChanged += (_, _) => refresh();
                break;
            default:
                return;
        }

        if (shown is null) return;

        (badge, label) = CreateBadge();
        if (!PlaceUnderTitle(row, control, badge)) return;

        Attached.Add(control, refresh);
        refresh();
    }

    // Цвета метки не зависят от акцента: он бывает любым и сливался бы с интерфейсом. Янтарный читается и на тёмной, и на светлой теме.
    private static (Border Badge, TextBlock Label) CreateBadge()
    {
        var label = new TextBlock { FontSize = 12 };
        var badge = new Border
        {
            Child = label,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 4, 0, 0),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed,
        };
        ApplyColors(badge, label);
        badge.Loaded += (_, _) => ApplyColors(badge, label);
        return (badge, label);
    }

    private static void ApplyColors(Border badge, TextBlock label)
    {
        bool light = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Light;
        label.Foreground = new SolidColorBrush(light ? Color.FromRgb(0x8A, 0x5A, 0x00) : Color.FromRgb(0xF2, 0xC1, 0x4E));
        badge.Background = new SolidColorBrush(light ? Color.FromArgb(0x33, 0xE0, 0xA1, 0x00) : Color.FromArgb(0x2E, 0xF2, 0xC1, 0x4E));
    }

    // Строка настройки — Grid прямо внутри Border; ползунок и список могут лежать глубже, в своей вложенной сетке.
    private static Grid? FindRowGrid(FrameworkElement control)
    {
        DependencyObject? current = control;
        while (current is not null)
        {
            DependencyObject? parent = LogicalTreeHelper.GetParent(current);
            if (current is Grid { ColumnDefinitions.Count: >= 2 } grid && parent is Border) return grid;

            current = parent;
        }

        return null;
    }

    // Название лежит в первой колонке: либо уже в StackPanel (с пояснением), либо голым TextBlock, тогда оборачиваем его.
    // Если сам элемент стоит в первой колонке (флажок с подписью), подписывать нечего.
    private static bool PlaceUnderTitle(Grid row, FrameworkElement control, Border badge)
    {
        UIElement? title = row.Children.Cast<UIElement>().FirstOrDefault(child => Grid.GetColumn(child) == 0);
        if (title is null || ReferenceEquals(title, control) || IsInside(title, control)) return false;

        if (title is StackPanel { Orientation: Orientation.Vertical } panel)
        {
            panel.Children.Add(badge);
            return true;
        }

        if (title is not TextBlock text) return false;

        int index = row.Children.IndexOf(text);
        row.Children.RemoveAt(index);
        var wrapper = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(wrapper, 0);
        wrapper.Children.Add(text);
        wrapper.Children.Add(badge);
        row.Children.Insert(index, wrapper);
        return true;
    }

    private static bool IsInside(DependencyObject container, DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = LogicalTreeHelper.GetParent(current))
            if (ReferenceEquals(current, container)) return true;

        return false;
    }
}
