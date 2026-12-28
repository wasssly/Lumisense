using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using ListViewItem = System.Windows.Controls.ListViewItem;
using System.Xml.Linq;
using Xunit;

namespace Lumisense.Tests;

public sealed class PlaylistScrollTests
{
    private static XDocument LoadWindow([CallerFilePath] string file = "") =>
        XDocument.Load(Path.Combine(Path.GetDirectoryName(file)!, "..", "Lumisense", "MainWindow", "MainWindow.xaml"));

    private sealed class TestPlaylist : PlaylistListView
    {
        internal void Reuse(ListViewItem container, object item) => PrepareContainerForItemOverride(container, item);
    }

    [Fact]
    public void RecycledRow_UsesHeaderAndTrackTemplatesAfterSwitchingTypes() => StaThread.Run(() =>
    {
        var window = LoadWindow();
        var container = new ListViewItem();
        var folder = new PlaylistFolder { DisplayName = "Album" };
        var track = new PlaylistTrackRow { FilePath = "song.wav", Folder = folder, IndexInFolder = 1 };
        var list = new TestPlaylist { ItemContainerStyleSelector = new PlaylistDisplayItemContainerStyleSelector() };
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var style in window.Descendants().Where(node => node.Name.LocalName == "Style"))
        {
            string? key = (string?)style.Attribute(x + "Key");
            var template = style.Elements().FirstOrDefault(node => (string?)node.Attribute("Property") == "ContentTemplate");
            if (key == null || template == null) continue;
            var resource = new Style(typeof(ListViewItem));
            resource.Setters.Add(new Setter(ContentControl.ContentTemplateProperty,
                new DataTemplate { DataType = (string?)template.Attribute("Value") }));
            list.Resources[key] = resource;
        }

        foreach (object item in new object[] { track, folder, track })
        {
            list.Reuse(container, item);
            Assert.Same(item, container.Content);
            Assert.Equal(item == folder ? "{StaticResource PlaylistFolderHeaderTemplate}" : "{StaticResource TrackItemTemplate}",
                container.ContentTemplate.DataType);
        }
    });

    [Theory]
    [InlineData(52000, 0, 39)]
    [InlineData(-52000, 0, -39)]
    [InlineData(-52000, 38, -39)]
    [InlineData(52, 0, 52)]
    [InlineData(104, 0, 104)]
    [InlineData(-6, 39, 33)]
    public void FollowShift_LimitsDistantJumpsAndKeepsLayoutCorrectionsContinuous(
        double distance, double activeShift, double expected) =>
        Assert.Equal(expected, SmoothScroll.FollowShift(distance, activeShift, 52));

    [Theory]
    [InlineData(1, 61158)]
    [InlineData(-1, 61054)]
    [InlineData(60, 64226)]
    [InlineData(-2000, 0)]
    public void FlatPlaylist_PredictsCenterIncludingRowMargins(int steps, double expected) =>
        Assert.Equal(expected, MainWindow.ProjectedPlaylistOffset(61106, 211.5, steps, 50, 52, 473, 100000));

    [Theory]
    [InlineData(0, 20, 0)]
    [InlineData(300, 30, 200)]
    [InlineData(300, 130, 300)]
    [InlineData(300, 230, 400)]
    [InlineData(700, 260, 700)]
    public void CenteredOffset_RespectsViewportAndListBounds(double offset, double rowTop, double expected)
    {
        Assert.Equal(expected, MainWindow.CenteredPlaylistOffset(offset, rowTop, 40, 300, 700));
    }
}
