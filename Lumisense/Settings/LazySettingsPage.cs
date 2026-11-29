using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Lumisense;

// Страница настроек, которая разбирается при первом показе, а не при создании окна.
internal interface ILazySettingsPage
{
    void MoveContentTo(Panel host);

    FrameworkElement? FindElement(string name);
}

internal static class LazySettingsPage
{
    // В хост ставится сама страница: привязки ElementName ищут имена в области имён UserControl, и у перенесённых по одному
    // детей строки с Visibility от скрытых элементов оставались пустыми.
    public static void MoveChildren(Panel source, Panel host)
    {
        if (source.Parent is UserControl page && page.Parent is null)
        {
            host.Children.Add(page);
            return;
        }

        var children = source.Children.Cast<UIElement>().ToList();
        source.Children.Clear();
        foreach (UIElement child in children) host.Children.Add(child);
    }
}
