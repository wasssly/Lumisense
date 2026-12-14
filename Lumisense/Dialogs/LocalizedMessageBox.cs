using System.Windows;

namespace Lumisense;

// Все диалоги проходят через один слой: он переводит текст (окно вне visual tree не переводится обходом)
// и показывает AppMessageWindow в стиле WPF UI вместо системного MessageBox.
public static class LocalizedMessageBox
{
    private static MessageBoxResult Display(Window? owner, string text, string caption, MessageBoxButton button,
        MessageBoxImage icon, MessageBoxResult defaultResult) =>
        AppMessageWindow.Show(owner, LocalizationService.Translate(text), LocalizationService.Translate(caption),
            button, icon, defaultResult);

    public static MessageBoxResult Show(string messageBoxText) =>
        Display(null, messageBoxText, "", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

    public static MessageBoxResult Show(string messageBoxText, string caption) =>
        Display(null, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

    public static MessageBoxResult Show(string messageBoxText, string caption,
        MessageBoxButton button, MessageBoxImage icon) =>
        Display(null, messageBoxText, caption, button, icon, MessageBoxResult.None);

    public static MessageBoxResult Show(string messageBoxText, string caption,
        MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        Display(null, messageBoxText, caption, button, icon, defaultResult);

    public static MessageBoxResult Show(Window owner, string messageBoxText, string caption) =>
        Display(owner, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

    public static MessageBoxResult Show(Window owner, string messageBoxText, string caption,
        MessageBoxButton button, MessageBoxImage icon) =>
        Display(owner, messageBoxText, caption, button, icon, MessageBoxResult.None);

    public static MessageBoxResult Show(Window owner, string messageBoxText, string caption,
        MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
        Display(owner, messageBoxText, caption, button, icon, defaultResult);
}
