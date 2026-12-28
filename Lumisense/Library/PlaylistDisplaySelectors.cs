using System.Windows;
using System.Windows.Controls;

namespace Lumisense;

public class PlaylistListView : ListView
{
    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        // WPF может пропустить селектор, если при переработке контейнера у него уже есть локальный стиль.
        if (element is ListViewItem row && ItemContainerStyleSelector is { } selector)
            row.Style = selector.SelectStyle(item, this);
    }
}

public sealed class PlaylistDisplayItemContainerStyleSelector : StyleSelector
{
    public override Style? SelectStyle(object? item, DependencyObject container)
    {
        if (container is not FrameworkElement element) return base.SelectStyle(item, container);

        return item switch
        {
            PlaylistFolder => (Style)element.FindResource("PlaylistFolderHeaderContainerStyle"),
            PlaylistTrackRow => (Style)element.FindResource(
                PlaylistRowAppearance.Instance.IsFlat ? "FlatPlaylistTrackContainerStyle" : "SearchableTrackListViewItemStyle"),
            _ => base.SelectStyle(item, container)
        };
    }
}
