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
    [InlineData(true, WindowState.Normal, false, true)]
    [InlineData(true, WindowState.Maximized, false, true)]
    [InlineData(false, WindowState.Normal, false, false)]
    [InlineData(true, WindowState.Minimized, false, false)]
    [InlineData(true, WindowState.Normal, true, false)]
    public void MainCover_AnimatesOnlyOnVisiblePlayer(bool visible, WindowState state, bool mini, bool expected) =>
        Assert.Equal(expected, MainWindow.CanAnimateMainCover(visible, state, mini));

    [Theory]
    [InlineData(true, 0.016, false)]
    [InlineData(true, 0.411, true)]
    [InlineData(false, 0.411, false)]
    public void StalledToast_SettlesWithoutInterruptingOtherViews(bool toast, double seconds, bool expected) =>
        Assert.Equal(expected, IslandPlayerWindow.ShouldSettleToast(toast, seconds));

    [Fact]
    public void PlaylistBars_StopOnPauseOrReducedMotion()
    {
        var row = new PlaylistRowAppearance();
        row.UpdatePlayback(true, false);
        Assert.True(row.AnimatePlayback);
        row.UpdatePlayback(false, false);
        Assert.False(row.AnimatePlayback);
        row.UpdatePlayback(true, true);
        Assert.False(row.AnimatePlayback);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(PlaylistEqualizer.BarHeight(i, 0, false), PlaylistEqualizer.BarHeight(i, 1, false));
            Assert.NotEqual(PlaylistEqualizer.BarHeight(i, 0, true), PlaylistEqualizer.BarHeight(i, 1, true));
            for (int j = 0; j < 100; j++)
                Assert.InRange(PlaylistEqualizer.BarHeight(i, j / 10d, true), 4, 14);
        }
    }

    [Fact]
    public void Roll_RapidReplacementRestoresOnlyLastWholeTitle() => StaThread.Run(() =>
    {
        var source = new TextBlock { Text = "Первый", Opacity = 0 };
        var layer = new WordRollLayer();
        try
        {
            layer.Show(source.Text, source.Text, source, null, true);
            source.Text = "Второй";
            layer.Show(source.Text, source.Text, source, null, true);
            Assert.Equal(1, source.Opacity);
            Assert.NotEmpty(source.TextEffects);
            Assert.Equal("Второй", layer.FullText);
            source.Text = "Финал";
            layer.Show(source.Text, "Фин…", source, null, false);
            Assert.Equal(1, source.Opacity);
            Assert.Empty(layer.Children);
            Assert.Empty(source.TextEffects);
            Assert.Empty(layer.FullText);
        }
        finally { layer.Clear(); }
    });

    [Fact]
    public void Roll_UsesOriginalTextAndWholeGraphemes() => StaThread.Run(() =>
    {
        var source = new TextBlock { Text = "A и\u0306🎧", Opacity = 0 };
        var layer = new WordRollLayer();
        try
        {
            layer.Show(source.Text, source.Text, source, null, true);
            Assert.Empty(layer.Children);
            Assert.Equal(1, source.Opacity);
            Assert.Equal(new[] { (0, 1), (2, 2), (4, 2) },
                source.TextEffects.Select(effect => (effect.PositionStart, effect.PositionCount)).ToArray());
        }
        finally { layer.Clear(); }
        Assert.Empty(source.TextEffects);
        Assert.Equal("A и\u0306🎧", source.Text);
    });

    [Theory]
    [InlineData("Appearance", false)]
    [InlineData("Island", false)]
    [InlineData("MiniPlayer", false)]
    [InlineData("Updates", false)]
    [InlineData("Profile", true)]
    public void Settings_OnlyLightPagesWarmOnHover(string page, bool expected) =>
        Assert.Equal(expected, SettingsWindow.CanWarmOnHover(page));

    [Fact]
    public void Lyrics_ChangingDistanceUsesFixedBlurAndRestoresSteadyGlow() => StaThread.Run(() =>
    {
        var line = new NowPlayingLyricsLine();
        var sharp = (Grid)line.FindName("SharpLayer");
        var layers = (Grid)line.FindName("BlurLayers");
        void Apply(bool glow, double blur, bool animate = false) =>
            line.ApplyVisualState(1, glow, 12, 0.8, blur, 1, false, Colors.Transparent, 28,
                TextAlignment.Center, 12, TimeSpan.FromMilliseconds(300), new CubicEase(), TimeSpan.Zero, animate);

        Apply(false, 2);
        Assert.Equal(0, sharp.Opacity);
        Apply(false, 6, true);
        Assert.Equal(2, layers.Children.Count);
        Assert.All(layers.Children.Cast<Border>(), layer =>
            Assert.True(Assert.IsType<BlurEffect>(layer.Effect).IsFrozen));
        Apply(true, 0);
        Assert.Empty(layers.Children);
        Assert.Equal(1, sharp.Opacity);
        var effect = Assert.IsType<DropShadowEffect>(sharp.Effect);
        Apply(true, 0, true);
        Assert.Same(effect, sharp.Effect);
        Assert.Equal(0.8, effect.Opacity);
        Assert.Equal(12, effect.BlurRadius);
        Apply(false, 0);
        Assert.Null(sharp.Effect);
    });

    [Fact]
    public void Clouds_ResizePreservesTransitionAndBlendIsFrameRateIndependent()
    {
        Assert.Equal(0f, NowPlayingWindow.CloudBlend(0, 1));
        float half = NowPlayingWindow.CloudBlend(1d / 60, 2);
        Assert.InRange(half, 0.01f, 0.1f);
        Assert.Equal(NowPlayingWindow.CloudBlend(1d / 30, 2), 1 - (1 - half) * (1 - half), 5);
        Assert.Equal(1f, NowPlayingWindow.CloudBlend(0.02, 0.01));
    }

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
    public void Roll_SettlesContinuouslyWithoutBaselineOvershoot()
    {
        Assert.Equal(0.315, WordRollLayer.VerticalOffset(0.015, 20, false), 6);
        Assert.Equal(0, WordRollLayer.VerticalOffset(-0.02, 20, false));
        Assert.Equal(-0.315, WordRollLayer.VerticalOffset(-0.015, 20, true), 6);
    }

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

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void CoverTilt_FollowsPointerAtSameRateAcrossDisplays(int fps)
    {
        double value = 0;
        for (int i = 0; i < fps / 10; i++)
            value = AlbumCoverTilt.Follow(value, 1, 1.0 / fps);
        Assert.InRange(value, 0.89, 0.90);
        Assert.Equal(0, AlbumCoverTilt.Follow(value, 0, 0.5));
    }

    [Theory]
    [InlineData(170, 8, false)]
    [InlineData(40, 5, true)]
    [InlineData(140, 6, true)]
    public void CoverTilt_PreservesCornersAndOptionalBadge(int side, int radius, bool badge) => StaThread.Run(() =>
    {
        var host = new Grid();
        host.Children.Add(new Border());
        host.Children.Add(new Border { CornerRadius = new CornerRadius(radius) });
        if (badge) host.Children.Add(new ContentControl());
        host.Measure(new System.Windows.Size(side, side));
        host.Arrange(new Rect(0, 0, side, side));
        var brush = new System.Windows.Media.ImageBrush();
        AlbumCoverTilt.Start(host, brush);
        var viewport = Assert.IsType<Viewport3D>(host.Children[2]);
        var plane = Assert.IsType<System.Windows.Media.Media3D.Viewport2DVisual3D>(viewport.Children[1]);
        var surface = Assert.IsType<Grid>(plane.Visual);
        var image = Assert.IsType<Border>(surface.Children[0]);
        Assert.Equal(new CornerRadius(radius), image.CornerRadius);
        Assert.Same(brush, image.Background);
        if (badge) Assert.IsType<ContentControl>(host.Children[3]);
        host.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Equal(badge ? 3 : 2, host.Children.Count);
        Assert.Equal(1, host.Children[1].Opacity);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CoverTilt_UnloadedOrRecycledTileDropsViewportAndRestoresCover(bool unload) => StaThread.Run(() =>
    {
        var host = new Grid { DataContext = "first" };
        for (int i = 0; i < 3; i++) host.Children.Add(new Border());
        host.Measure(new System.Windows.Size(140, 140));
        host.Arrange(new Rect(0, 0, 140, 140));
        AlbumCoverTilt.Start(host, new System.Windows.Media.ImageBrush());
        var viewport = Assert.IsType<Viewport3D>(host.Children[2]);
        var plane = Assert.IsType<System.Windows.Media.Media3D.Viewport2DVisual3D>(viewport.Children[1]);
        Assert.Equal(2, Assert.IsType<System.Windows.Media.BitmapCache>(plane.CacheMode).RenderAtScale);
        Assert.False(viewport.IsHitTestVisible);
        AlbumCoverTilt.Start(host, new System.Windows.Media.ImageBrush());
        Assert.Equal(4, host.Children.Count);
        Assert.Equal(1, host.Children[3].Opacity);
        if (unload) host.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        else host.DataContext = "second";
        Assert.Equal(3, host.Children.Count);
        Assert.Equal(1, host.Children[1].Opacity);
    });
}
