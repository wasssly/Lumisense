using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DrawingColor = System.Drawing.Color;

namespace Lumisense;

public partial class QuickColorPicker : UserControl
{
    private static readonly List<int> RecentColors = [];
    private static readonly int[] ColorsRgb =
    [
        0x0078D4, 0x8764B8, 0xE3008C, 0xE81123, 0xFF8C00, 0xFFB900, 0x107C10, 0x00B7C3,
        0xEF5675, 0xFF9843, 0xF5CE55, 0x48C78E, 0x31C5CE, 0x4789FA, 0x9365ED, 0xDD60C8,
        0xAF2749, 0xBD581C, 0xB28D24, 0x18805D, 0x137D93, 0x2357BE, 0x6136AC, 0x9E318B,
        0xFFFFFF, 0xD6DAE4, 0xAFB6C7, 0x858EA1, 0x656E81, 0x414758, 0x212433, 0x000000
    ];

    private Action<string>? _apply;
    private AppSettings? _settings;
    private bool _expanded;
    private int _current = -1;

    public QuickColorPicker()
    {
        InitializeComponent();
        Custom.ToolTip = LocalizationService.Translate("Выбрать цвет…");
        More.ToolTip = LocalizationService.Translate("Палитра");
        Dropper.ToolTip = LocalizationService.Translate("Перетащите пипетку на нужный цвет");
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshColors(); };
    }

    internal void Configure(AppSettings settings, string? hex, Action<string> apply, int fallback = 0x0078D4)
    {
        _settings = settings;
        _apply = apply;
        var color = ToastColorCalculator.TryParse(hex);
        int rgb = color is { } c ? c.R << 16 | c.G << 8 | c.B : fallback;
        if (_current == rgb) return;
        _current = rgb;
        if (IsVisible) RefreshColors();
    }

    private void RefreshColors()
    {
        if (_current < 0) return;
        Recent.Children.Clear();
        foreach (int rgb in RecentColors.Prepend(_current).Concat(ColorsRgb).Distinct().Take(5))
            Recent.Children.Add(Swatch(rgb, rgb == _current));
        if (!_expanded) return;
        Swatches.Children.Clear();
        foreach (int rgb in ColorsRgb) Swatches.Children.Add(Swatch(rgb, rgb == _current));
    }

    private Wpf.Ui.Controls.Button Swatch(int rgb, bool selected)
    {
        var color = DrawingColor.FromArgb(rgb | unchecked((int)0xFF000000));
        var button = new Wpf.Ui.Controls.Button
        {
            Width = 26, Height = 26, Padding = new Thickness(0), Margin = new Thickness(2),
            CornerRadius = new CornerRadius(13), ToolTip = $"#{rgb:X6}",
            Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B)),
            BorderThickness = new Thickness(selected ? 3 : 1)
        };
        if (selected) button.SetResourceReference(Control.BorderBrushProperty, "TextFillColorPrimaryBrush");
        button.Click += (_, _) => Pick(color);
        return button;
    }

    private void Pick(DrawingColor color)
    {
        int rgb = color.ToArgb() & 0xFFFFFF;
        RecentColors.Remove(rgb);
        RecentColors.Insert(0, rgb);
        if (RecentColors.Count > 5) RecentColors.RemoveAt(5);
        _current = rgb;
        RefreshColors();
        _apply?.Invoke($"#{rgb:X6}");
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        _expanded = !_expanded;
        Palette.IsEnabled = _expanded;
        if (_expanded) RefreshColors();
        Transition(Palette, HeightProperty, _expanded ? 128 : 0);
        Transition(Arrow, RotateTransform.AngleProperty, _expanded ? 180 : 0);

        void Transition(IAnimatable target, DependencyProperty property, double value)
        {
            var obj = (DependencyObject)target;
            double from = (double)obj.GetValue(property);
            target.BeginAnimation(property, null);
            obj.SetValue(property, value);
            if (_settings != null && !AccessibilityPreferences.ShouldReduceMotion(_settings, AnimationAreas.SettingsWindow))
                target.BeginAnimation(property, new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(230))
                {
                    FillBehavior = FillBehavior.Stop,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
    }

    private void Custom_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new FluentColorWindow(_current) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
            Pick(DrawingColor.FromArgb(255, DrawingColor.FromArgb(dialog.Rgb)));
    }

    private void Picker_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Dropper.IsMouseCaptured) return;
        Dropper.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Dropper_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Dropper.Focus();
        if (Dropper.CaptureMouse()) Dropper.Cursor = Cursors.Cross;
    }

    private void Dropper_LostMouseCapture(object sender, MouseEventArgs e) => Dropper.ClearValue(CursorProperty);

    private void Dropper_Up(object sender, MouseButtonEventArgs e)
    {
        if (!Dropper.IsMouseCaptured) return;
        e.Handled = true;
        var point = Dropper.PointToScreen(e.GetPosition(Dropper));
        Dropper.ReleaseMouseCapture();
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return;
        uint pixel;
        try { pixel = GetPixel(dc, (int)point.X, (int)point.Y); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
        if (pixel != uint.MaxValue)
            Pick(DrawingColor.FromArgb((byte)pixel, (byte)(pixel >> 8), (byte)(pixel >> 16)));
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
}
