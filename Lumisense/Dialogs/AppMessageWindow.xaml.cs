using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Lumisense;

// Свой диалог вместо системного MessageBox: тот же набор кнопок и результатов,
// но в стиле WPF UI (Mica, акцентная кнопка по умолчанию, тема приложения).
public partial class AppMessageWindow : FluentWindow
{
    private MessageBoxResult _result;
    private readonly MessageBoxResult _closeResult;

    private AppMessageWindow(string text, string caption, MessageBoxButton button, MessageBoxImage image,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();

        if (string.IsNullOrWhiteSpace(caption)) caption = "Lumisense";
        Title = caption;
        DialogTitleBar.Title = caption;
        MessageText.Text = text;
        ApplyIcon(image);

        var results = button switch
        {
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK }
        };

        // Как у системного окна: Esc и крестик дают Cancel, а без него No или OK.
        _closeResult = Array.IndexOf(results, MessageBoxResult.Cancel) >= 0 ? MessageBoxResult.Cancel
            : Array.IndexOf(results, MessageBoxResult.No) >= 0 ? MessageBoxResult.No
            : MessageBoxResult.OK;
        _result = _closeResult;

        if (Array.IndexOf(results, defaultResult) < 0) defaultResult = results[0];

        Wpf.Ui.Controls.Button? defaultButton = null;
        foreach (var result in results)
        {
            bool isDefault = result == defaultResult;
            var control = new Wpf.Ui.Controls.Button
            {
                Content = ButtonLabel(result),
                MinWidth = 96,
                Margin = new Thickness(ButtonsPanel.Children.Count == 0 ? 0 : 8, 0, 0, 0),
                Appearance = isDefault ? ControlAppearance.Primary : ControlAppearance.Secondary,
                IsDefault = isDefault,
                IsCancel = result == _closeResult && results.Length > 1
            };
            var captured = result;
            control.Click += (_, _) => Finish(captured);
            ButtonsPanel.Children.Add(control);
            if (isDefault) defaultButton = control;
        }

        // SizeToContent у FluentWindow с заголовком в клиентской области оставляет лишнюю высоту, поэтому
        // высоту считаем сами по ширине окна и содержимому.
        if (Content is FrameworkElement root)
        {
            root.Measure(new Size(Width, double.PositiveInfinity));
            // Минимальную и максимальную высоту фиксируем: иначе стиль окна оставляет лишнее пустое место под кнопками.
            Height = Math.Ceiling(root.DesiredSize.Height);
            MinHeight = Height;
            MaxHeight = Height;
        }

        Loaded += (_, _) => defaultButton?.Focus();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { _result = _closeResult; Close(); e.Handled = true; }
        };
    }

    private void ApplyIcon(MessageBoxImage image)
    {
        switch (image)
        {
            case MessageBoxImage.Error:
                MessageIcon.Icon = "IconWarning";
                MessageIcon.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
                break;
            case MessageBoxImage.Warning:
                MessageIcon.Icon = "IconWarning";
                MessageIcon.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
                break;
            case MessageBoxImage.Question:
            case MessageBoxImage.Information:
                MessageIcon.Icon = "IconInfo";
                MessageIcon.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                break;
            default:
                MessageIcon.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private static string ButtonLabel(MessageBoxResult result)
    {
        bool en = LocalizationService.IsEnglish;
        return result switch
        {
            MessageBoxResult.Yes => en ? "Yes" : "Да",
            MessageBoxResult.No => en ? "No" : "Нет",
            MessageBoxResult.Cancel => en ? "Cancel" : "Отмена",
            _ => en ? "OK" : "ОК"
        };
    }

    private void Finish(MessageBoxResult result)
    {
        _result = result;
        Close();
    }

    // Текст уже переведён вызывающим LocalizedMessageBox. Любая ошибка создания окна
    // (например, до загрузки ресурсов при раннем старте) уходит в системный MessageBox.
    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button,
        MessageBoxImage image, MessageBoxResult defaultResult)
    {
        try
        {
            var app = Application.Current;
            if (app == null) throw new InvalidOperationException();
            if (!app.Dispatcher.CheckAccess())
                return app.Dispatcher.Invoke(() => Show(owner, text, caption, button, image, defaultResult));

            var dialog = new AppMessageWindow(text, caption, button, image, defaultResult);
            owner ??= app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible);
            if (owner is { IsVisible: true } && !ReferenceEquals(owner, dialog))
                dialog.Owner = owner;
            else
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.ShowDialog();
            return dialog._result;
        }
        catch (Exception)
        {
            return owner is { IsVisible: true }
                ? System.Windows.MessageBox.Show(owner, text, caption, button, image, defaultResult)
                : System.Windows.MessageBox.Show(text, caption, button, image, defaultResult);
        }
    }
}
