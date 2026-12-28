using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Lumisense;

public partial class FluentColorWindow : Wpf.Ui.Controls.FluentWindow
{
    private bool _syncing = true;
    private double _saturation;
    private double _value;

    internal int Rgb { get; private set; }

    internal FluentColorWindow(int rgb)
    {
        InitializeComponent();
        SetColor(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    internal static Color FromHsv(double hue, double saturation, double value)
    {
        double h = hue / 60;
        double c = saturation * value;
        double x = c * (1 - Math.Abs(h % 2 - 1));
        var (r, g, b) = h switch
        {
            < 1 => (c, x, 0d),
            < 2 => (x, c, 0d),
            < 3 => (0d, c, x),
            < 4 => (0d, x, c),
            < 5 => (x, 0d, c),
            _ => (c, 0d, x)
        };
        byte Channel(double component) => (byte)Math.Round((component + value - c) * 255);
        return Color.FromRgb(Channel(r), Channel(g), Channel(b));
    }

    private void SetColor(Color color, object? field = null)
    {
        _syncing = true;
        double max = Math.Max(color.R, Math.Max(color.G, color.B));
        double min = Math.Min(color.R, Math.Min(color.G, color.B));
        _value = max / 255;
        _saturation = max == 0 ? 0 : (max - min) / max;
        if (min != max) Hue.Value = System.Drawing.Color.FromArgb(color.R, color.G, color.B).GetHue();
        Refresh(color, field);
    }

    private void Refresh(Color color, object? field = null)
    {
        _syncing = true;
        Rgb = color.R << 16 | color.G << 8 | color.B;
        HueSurface.Background = new SolidColorBrush(FromHsv(Hue.Value, 1, 1));
        Preview.Background = new SolidColorBrush(color);
        if (field != Hex) Hex.Text = $"#{Rgb:X6}";
        if (field != Red) Red.Text = color.R.ToString();
        if (field != Green) Green.Text = color.G.ToString();
        if (field != Blue) Blue.Text = color.B.ToString();
        PositionMarker();
        ApplyButton.IsEnabled = true;
        _syncing = false;
    }

    private void Fields_Changed(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        Color? color = sender == Hex ? ToastColorCalculator.TryParse(Hex.Text)
            : byte.TryParse(Red.Text, out byte r) && byte.TryParse(Green.Text, out byte g) && byte.TryParse(Blue.Text, out byte b)
                ? Color.FromRgb(r, g, b) : null;
        if (color.HasValue) SetColor(color.Value, sender);
        else ApplyButton.IsEnabled = false;
    }

    private void Hue_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing) Refresh(FromHsv(Hue.Value, _saturation, _value));
    }

    private void PositionMarker()
    {
        Canvas.SetLeft(Marker, _saturation * Spectrum.ActualWidth - Marker.Width / 2);
        Canvas.SetTop(Marker, (1 - _value) * Spectrum.ActualHeight - Marker.Height / 2);
    }

    private void Spectrum_SizeChanged(object sender, SizeChangedEventArgs e) => PositionMarker();

    private void Spectrum_Down(object sender, MouseButtonEventArgs e)
    {
        Spectrum.CaptureMouse();
        Spectrum_Move(sender, e);
    }

    private void Spectrum_Move(object sender, MouseEventArgs e)
    {
        if (!Spectrum.IsMouseCaptured || Spectrum.ActualWidth <= 0 || Spectrum.ActualHeight <= 0) return;
        Point point = e.GetPosition(Spectrum);
        _saturation = Math.Clamp(point.X / Spectrum.ActualWidth, 0, 1);
        _value = Math.Clamp(1 - point.Y / Spectrum.ActualHeight, 0, 1);
        Refresh(FromHsv(Hue.Value, _saturation, _value));
    }

    private void Spectrum_Up(object sender, MouseButtonEventArgs e) => Spectrum.ReleaseMouseCapture();

    private void Apply_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
