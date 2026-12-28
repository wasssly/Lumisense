using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Xunit;
using Colors = System.Windows.Media.Colors;

namespace Lumisense.Tests;

public sealed class PlayerMotionTests
{
    [Fact]
    public void Palette_ReducedMotionExpandsImmediatelyAndAppliesSelectedColor() => StaThread.Run(() =>
    {
        string? picked = null;
        var picker = new QuickColorPicker();
        picker.Configure(new AppSettings { ReduceMotion = true }, "#FF7F50", hex => picked = hex);
        var more = (System.Windows.Controls.Button)picker.FindName("More");
        var palette = (StackPanel)picker.FindName("Palette");
        Assert.False(palette.IsEnabled);
        more.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Assert.True(palette.IsEnabled);
        Assert.True(palette.Height > 0);
        Assert.False(palette.HasAnimatedProperties);
        var recent = (StackPanel)picker.FindName("Recent");
        Assert.Equal(5, recent.Children.Count);
        recent.Children[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Assert.Equal("#FF7F50", picked);
    });

    [Fact]
    public void FluentColor_HexRgbAndInvalidInputStayInSync() => StaThread.Run(() =>
    {
        var dialog = new FluentColorWindow(0x654321);
        try
        {
            var hex = (System.Windows.Controls.TextBox)dialog.FindName("Hex");
            var red = (System.Windows.Controls.TextBox)dialog.FindName("Red");
            var apply = (System.Windows.Controls.Button)dialog.FindName("ApplyButton");
            Assert.Equal("#654321", hex.Text);
            hex.Text = "#00FF20";
            Assert.Equal("0", red.Text);
            red.Text = "256";
            Assert.False(apply.IsEnabled);
            red.Text = "42";
            Assert.True(apply.IsEnabled);
            Assert.Equal("#2AFF20", hex.Text);
            Assert.Equal(0x2AFF20, dialog.Rgb);
            Assert.Equal(Colors.Lime, FluentColorWindow.FromHsv(120, 1, 1));
            Assert.Equal(Colors.Red, FluentColorWindow.FromHsv(360, 1, 1));
        }
        finally { dialog.Close(); }
    });
}
