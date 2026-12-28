using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Xunit;
using Colors = System.Windows.Media.Colors;

namespace Lumisense.Tests;

public sealed class PlayerMotionTests
{
    [Theory]
    [InlineData("Appearance", false)]
    [InlineData("Island", false)]
    [InlineData("MiniPlayer", false)]
    [InlineData("Updates", false)]
    [InlineData("Profile", true)]
    public void Settings_OnlyLightPagesWarmOnHover(string page, bool expected) =>
        Assert.Equal(expected, SettingsWindow.CanWarmOnHover(page));

    [Fact]
    public void Sidebar_InstantExpansionCancelsPendingCollapse() => StaThread.Run(() =>
    {
        var pane = new Grid { Width = 194 };
        var label = new TextBlock();
        SidebarMotion.Set(pane, 48, true, [label], true);
        Assert.Equal(48d, pane.GetAnimationBaseValue(FrameworkElement.WidthProperty));
        Assert.Equal(0d, label.GetAnimationBaseValue(UIElement.OpacityProperty));
        SidebarMotion.Set(pane, 194, false, [label], false);
        Assert.Equal(194, pane.Width);
        Assert.Equal(1, label.Opacity);
        Assert.False(pane.HasAnimatedProperties);
        Assert.False(label.HasAnimatedProperties);
    });

    [Fact]
    public void Sidebar_HiddenGroupsLeaveNoEmptyRows() => StaThread.Run(() =>
    {
        var title = new TextBlock { Text = "Группа", Padding = new Thickness(10, 14, 10, 5) };
        var space = new System.Windows.Size(180, 90);
        title.Measure(space);
        var originalHeight = title.DesiredSize.Height;
        Assert.True(originalHeight > 0);
        SidebarMotion.CollapseHeight(title, true, false);
        title.Measure(space);
        Assert.Equal(0, title.DesiredSize.Height);
        SidebarMotion.CollapseHeight(title, false, false);
        title.Measure(space);
        Assert.Equal(originalHeight, title.DesiredSize.Height);
    });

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

    [Theory]
    [InlineData(-1, -4)]
    [InlineData(0.5, 0)]
    [InlineData(1.2, 4)]
    public void CoverTilt_ClampsAtEdges(double position, double expected) =>
        Assert.Equal(expected, AlbumCoverTilt.Angle(position));

    [Fact]
    public void CoverTilt_RecycledTileDropsViewportAndRestoresCover() => StaThread.Run(() =>
    {
        var host = new Grid { DataContext = "first" };
        for (int i = 0; i < 3; i++) host.Children.Add(new Border());
        host.Measure(new System.Windows.Size(140, 140));
        host.Arrange(new Rect(0, 0, 140, 140));
        AlbumCoverTilt.Start(host, new System.Windows.Media.ImageBrush());
        Assert.IsType<Viewport3D>(host.Children[2]);
        Assert.Equal(1, host.Children[3].Opacity);
        host.DataContext = "second";
        Assert.Equal(3, host.Children.Count);
        Assert.Equal(1, host.Children[1].Opacity);
    });
}
