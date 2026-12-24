using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lumisense;

// Меню «Ещё» (три точки): выпадающий список, как в настройках.
public partial class MainWindow
{
    private CustomPopupPlacement[] PlaceMoreDropDown(System.Windows.Size popupSize, System.Windows.Size targetSize, System.Windows.Point offset)
    {
        // Размеры приходят в пикселях устройства, поэтому поле тени и зазор переводятся по масштабу кнопки.
        double scale = MoreActionsButton.ActualWidth > 0 ? targetSize.Width / MoreActionsButton.ActualWidth : 1;
        double x = targetSize.Width - popupSize.Width + MoreMenuSurface.Margin.Right * scale;
        // Второй вариант - над кнопкой, когда внизу экрана нет места.
        return
        [
            new CustomPopupPlacement(new System.Windows.Point(x, targetSize.Height + scale), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new System.Windows.Point(x, -popupSize.Height + 19 * scale), PopupPrimaryAxis.Horizontal),
        ];
    }

    // Вызывается перед открытием: место списка и отметка включённых пунктов.
    private void PrepareMoreMenu()
    {
        MoreActionsPopup.CustomPopupPlacementCallback = PlaceMoreDropDown;
        MarkMoreMenuItem(LyricsPanelButton, _isLyricsPanelActive);
        MarkMoreMenuItem(FavoritesButton, _isFavoritesView);
    }

    private static void MarkMoreMenuItem(FrameworkElement item, bool active)
    {
        if (active) item.Tag = "Active";
        else item.ClearValue(FrameworkElement.TagProperty);
    }

    // Как у ComboBox из WPF-UI: список выезжает сверху и обрезается краем окна Popup.
    private void MoreActionsPopup_Opened(object? sender, EventArgs e)
    {
        if (SpringMotion.Reduced(null)) return;

        var slide = new TranslateTransform();
        MoreMenuSurface.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-90, 0, TimeSpan.FromMilliseconds(167))
        {
            EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut },
        });
    }

    // Как в списке настроек: выбор пункта закрывает меню.
    private void MoreActionsItem_Click(object sender, RoutedEventArgs e) => MoreActionsPopup.IsOpen = false;
}
