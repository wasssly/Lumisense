using System.Collections;
using System.Reflection;
using System.Windows;

namespace Lumisense;

// Метка «Изменено: N» на свёрнутом блоке «Дополнительно»: сколько его настроек отличается от значений по умолчанию.
internal static class AdvancedSettingsSummary
{
    private static readonly AppSettings Defaults = new();

    public static int CountChanged(AppSettings settings, IEnumerable<string> properties)
    {
        int changed = 0;
        foreach (string name in properties)
        {
            PropertyInfo? property = typeof(AppSettings).GetProperty(name);
            if (property is not null && !SameValue(property.GetValue(settings), property.GetValue(Defaults))) changed++;
        }

        return changed;
    }

    // В раскрытом блоке значения видны сами, поэтому метка нужна только свёрнутому.
    public static void Refresh(System.Windows.Controls.Expander expander, FrameworkElement badge, System.Windows.Controls.TextBlock text,
        AppSettings settings, IEnumerable<string> properties)
    {
        int changed = expander.IsExpanded ? 0 : CountChanged(settings, properties);
        badge.Visibility = changed > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (changed > 0) text.Text = LocalizationService.Format("Изменено: {0}", changed);
    }

    private static bool SameValue(object? left, object? right)
    {
        if (left is string || right is string || left is not IEnumerable || right is not IEnumerable) return Equals(left, right);

        return ((IEnumerable)left).Cast<object?>().SequenceEqual(((IEnumerable)right).Cast<object?>());
    }
}
