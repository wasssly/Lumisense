using System.Windows;
using System.Windows.Controls;

namespace Lumisense;

internal enum SettingBadgeKind
{
    // Функция ещё дорабатывается: может вести себя неточно.
    Beta,

    // Недавно добавленная настройка; метка временная (см. NewFeatureBadges).
    New,
}

// Маленькая метка рядом с названием настройки: «Бета» или «Новое». Вместо приписки в скобках к названию.
// Для «Новое» нужен Key из NewFeatureBadges: по нему метка скрывается, когда настройку впервые трогают.
internal sealed class SettingBadge : Border
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(SettingBadgeKind), typeof(SettingBadge),
        new PropertyMetadata(SettingBadgeKind.Beta, (d, _) => ((SettingBadge)d).Refresh()));

    public static readonly DependencyProperty KeyProperty = DependencyProperty.Register(
        nameof(Key), typeof(string), typeof(SettingBadge),
        new PropertyMetadata(null, (d, _) => ((SettingBadge)d).Refresh()));

    private readonly TextBlock _label = new() { FontSize = 11, FontWeight = FontWeights.SemiBold };

    public SettingBadge()
    {
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(6, 1, 6, 2);
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        Child = _label;

        Loaded += (_, _) =>
        {
            NewFeatureBadges.Changed += Refresh;
            Refresh();
        };
        Unloaded += (_, _) => NewFeatureBadges.Changed -= Refresh;
    }

    public SettingBadgeKind Kind
    {
        get => (SettingBadgeKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public string? Key
    {
        get => (string?)GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }

    private void Refresh()
    {
        bool isNew = Kind == SettingBadgeKind.New;
        _label.Text = LocalizationService.Translate(isNew ? "Новое" : "Бета");

        if (isNew)
        {
            SetResourceReference(BackgroundProperty, "AccentFillColorDefaultBrush");
            _label.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
        }
        else
        {
            SetResourceReference(BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            _label.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        }

        // Заголовок свёрнутого блока перечисляет ключи всех своих настроек: метка видна, пока новой остаётся хотя бы одна.
        Visibility = isNew && Key is { } keys && !keys.Split(',').Any(NewFeatureBadges.IsActive) ? Visibility.Collapsed : Visibility.Visible;
    }
}
