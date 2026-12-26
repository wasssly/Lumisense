using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Lumisense;

// Значок «?» рядом с названием настройки: длинное пояснение открывается по наведению или клику.
public sealed partial class HelpHint : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(HelpHint), new PropertyMetadata(string.Empty, (d, _) => ((HelpHint)d).Refresh()));

    // Задержка даёт довести курсор от значка до карточки через поле под тень.
    private readonly DispatcherTimer _closeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Window? _window;

    public HelpHint()
    {
        InitializeComponent();
        Hint.CustomPopupPlacementCallback = PlaceUnderBadge;
        _closeTimer.Tick += (_, _) => Close();
        Loaded += (_, _) =>
        {
            Refresh();
            _window = Window.GetWindow(this);
            if (_window is not null) _window.Deactivated += Window_Deactivated;
        };
        Unloaded += (_, _) =>
        {
            Close();
            if (_window is not null) _window.Deactivated -= Window_Deactivated;
            _window = null;
        };
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    // По центру под значком, то есть под курсором; над значком, когда внизу экрана нет места.
    private static CustomPopupPlacement[] PlaceUnderBadge(Size popup, Size target, Point offset)
    {
        double x = (target.Width - popup.Width) / 2;
        return
        [
            new CustomPopupPlacement(new Point(x, target.Height), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(x, -popup.Height), PopupPrimaryAxis.Horizontal),
        ];
    }

    // Карточки нет в дереве, пока она закрыта, поэтому общий перевод окна её не видит.
    private void Refresh()
    {
        HintText.Text = LocalizationService.Translate(Text);
        AutomationProperties.SetName(Badge, HintText.Text);
    }

    private void Open()
    {
        _closeTimer.Stop();
        if (Hint.IsOpen) return;

        Refresh();
        Hint.IsOpen = true;
    }

    private void Close()
    {
        _closeTimer.Stop();
        Hint.IsOpen = false;
    }

    private void Hint_MouseEnter(object sender, MouseEventArgs e) => Open();

    private void Hint_MouseLeave(object sender, MouseEventArgs e) => _closeTimer.Start();

    private void Badge_Click(object sender, RoutedEventArgs e) => Open();

    private void Badge_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Open();

    private void Badge_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Close();

    private void Badge_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Hint.IsOpen) return;

        e.Handled = true;
        Close();
    }

    // Popup остаётся поверх чужих окон, если переключиться с клавиатуры, не уводя курсор.
    private void Window_Deactivated(object? sender, EventArgs e) => Close();
}
