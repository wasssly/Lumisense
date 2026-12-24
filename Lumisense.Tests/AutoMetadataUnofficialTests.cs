using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public class AutoMetadataUnofficialTests
{
    [Fact]
    public void ParseYandex_ReadsTrackFields()
    {
        const string json = """
        {"result":{"tracks":{"results":[
          {"title":"Звезда","durationMs":245000,"artists":[{"name":"Кино"}],"albums":[{"title":"Группа крови","year":1988,"trackPosition":{"index":4}}]},
          {"title":"Другое","durationMs":100000,"artists":[{"name":"Кто-то"}],"albums":[]}]}}}
        """;

        var found = AutoMetadataService.ParseYandex(json, "Кино", "Звезда");

        var c = Assert.Single(found);
        Assert.Equal(("Звезда", "Кино", "Группа крови", 1988, 4, 245), (c.Title, c.Artist, c.Album, c.Year, c.TrackNumber, c.DurationSeconds));
        Assert.Equal("Yandex Music", c.Source);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"result\":{}}")]
    [InlineData("{\"result\":{\"tracks\":{\"results\":null}}}")]
    public void ParseYandex_ToleratesMissingParts(string json) =>
        Assert.Empty(AutoMetadataService.ParseYandex(json, "a", "b"));

    private static string YtRow(string title, params string[] runs)
    {
        string second = string.Join(",", runs.Select(r => $"{{\"text\":\"{r}\"}}"));
        return $"{{\"musicResponsiveListItemRenderer\":{{\"flexColumns\":[" +
               $"{{\"musicResponsiveListItemFlexColumnRenderer\":{{\"text\":{{\"runs\":[{{\"text\":\"{title}\"}}]}}}}}}," +
               $"{{\"musicResponsiveListItemFlexColumnRenderer\":{{\"text\":{{\"runs\":[{second}]}}}}}}]}}}}";
    }

    [Fact]
    public void ParseYouTubeMusic_SplitsArtistAlbumAndDuration()
    {
        string json = "{\"contents\":{\"a\":[{\"musicShelfRenderer\":{\"contents\":[" +
                      YtRow("Wonderwall", "Oasis", " • ", "(What's the Story) Morning Glory?", " • ", "4:18") + "," +
                      YtRow("Wonderwall", "Ryan Adams", " • ", "Love Is Hell", " • ", "4:29") + "," +
                      YtRow("Wonderwall", "Oasis", " • ", "1.2M views") +
                      "]}}]}}";

        var found = AutoMetadataService.ParseYouTubeMusic(json, "Oasis", "Wonderwall");

        Assert.Equal(2, found.Count);
        var best = found[0];
        Assert.Equal(("Oasis", "(What's the Story) Morning Glory?", 258, "YouTube Music"), (best.Artist, best.Album, best.DurationSeconds, best.Source));
        Assert.True(best.Score > found[1].Score);
    }

    [Fact]
    public void ParseYouTubeMusic_HandlesSongPrefixAndHours()
    {
        string json = "{\"x\":" + YtRow("Long", "Song", " • ", "A", " & ", "B", " • ", "Alb", " • ", "1:02:03") + "}";

        var c = Assert.Single(AutoMetadataService.ParseYouTubeMusic(json, "A", "Long"));

        Assert.Equal("A, B", c.Artist);
        Assert.Equal("Alb", c.Album);
        Assert.Equal(3723, c.DurationSeconds);
    }

    [Fact]
    public void ParseNetEase_ReadsTrackFields()
    {
        const string json = """
        {"result":{"songs":[{"name":"Get Lucky","dt":369684,"no":8,"publishTime":1368979200000,
          "ar":[{"name":"Daft Punk"},{"name":"Pharrell Williams"}],
          "al":{"name":"Random Access Memories","picUrl":"http://p1.music.126.net/a.jpg"}}]}}
        """;

        var c = Assert.Single(AutoMetadataService.ParseNetEase(json, "Daft Punk", "Get Lucky"));

        Assert.Equal(("Get Lucky", "Daft Punk, Pharrell Williams", "Random Access Memories", 2013, 8, 369),
            (c.Title, c.Artist, c.Album, c.Year, c.TrackNumber, c.DurationSeconds));
        Assert.Equal("https://p1.music.126.net/a.jpg?param=1000y1000", c.CoverUrl);
        Assert.Equal(100, c.Score);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"result\":\"a1b2c3\"}")]
    [InlineData("{\"result\":{\"songs\":null}}")]
    public void ParseNetEase_ToleratesMissingParts(string json) =>
        Assert.Empty(AutoMetadataService.ParseNetEase(json, "a", "b"));

    [Theory]
    [InlineData("Buckshot;fakemink", "Buckshot|fakemink")]
    [InlineData("A feat. B", "A|B")]
    [InlineData("Tyler, The Creator", "Tyler, The Creator")]
    [InlineData("AC/DC", "AC/DC")]
    public void SplitArtists_SplitsOnlySafeSeparators(string artist, string expected)
    {
        Assert.Equal(expected.Split('|'), AutoMetadataService.SplitArtists(artist));
    }

    [Fact]
    public void ImageDimensions_ReadsPngAndJpegHeaders()
    {
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 4, 176, 0, 0, 3, 232];
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xC2, 0, 11, 8, 2, 88, 3, 32, 1, 0, 0, 0];

        Assert.Equal((1200, 1000), AutoMetadataService.ImageDimensions(png));
        Assert.Equal((800, 600), AutoMetadataService.ImageDimensions(jpeg));
        Assert.Equal((0, 0), AutoMetadataService.ImageDimensions([1, 2, 3]));
    }

    [Fact]
    public void SearchSourcesAll_DoesNotIncludeUnofficial()
    {
        Assert.False(AutoMetadataService.SearchSources.All.HasFlag(AutoMetadataService.SearchSources.NetEase));
        Assert.False(AutoMetadataService.SearchSources.All.HasFlag(AutoMetadataService.SearchSources.Yandex));
        Assert.False(AutoMetadataService.SearchSources.All.HasFlag(AutoMetadataService.SearchSources.YouTubeMusic));
    }
}
