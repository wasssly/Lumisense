using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class AutoMetadataTests
{
    [Fact]
    public void Defaults_KeepExperimentalFeatureOff()
    {
        var settings = new AppSettings();

        Assert.False(settings.AutoMetadataEnabled);
        Assert.False(settings.AutoMetadataFingerprint);
    }

    [Theory]
    [InlineData(@"C:\m\05. Artist - Song name.mp3", "Artist", "Song name")]
    [InlineData(@"C:\m\Only_Title.flac", "", "Only Title")]
    public void GuessFromFileName_SplitsArtistAndTitle(string path, string artist, string title)
    {
        var guess = AutoMetadataService.GuessFromFileName(path);

        Assert.Equal(artist, guess.Artist);
        Assert.Equal(title, guess.Title);
    }

    [Fact]
    public void ParseMusicBrainz_ReadsArtistAlbumYearAndSortsByScore()
    {
        const string json = """
        {"recordings":[
          {"id":"r1","score":70,"title":"Low","artist-credit":[{"name":"A"}],"releases":[]},
          {"id":"r2","score":100,"title":"Song","artist-credit":[{"name":"X","joinphrase":" & "},{"name":"Y"}],
           "releases":[{"id":"rel1","title":"Album","date":"2019-05-01","media":[{"track":[{"number":"3"}]}]}]}
        ]}
        """;

        var list = AutoMetadataService.ParseMusicBrainz(json);

        Assert.Equal(2, list.Count);
        Assert.Equal("Song", list[0].Title);
        Assert.Equal("X & Y", list[0].Artist);
        Assert.Equal("Album", list[0].Album);
        Assert.Equal(2019, list[0].Year);
        Assert.Equal(3, list[0].TrackNumber);
        Assert.Equal("rel1", list[0].ReleaseId);
    }

    [Fact]
    public void ParseAcoustId_ConvertsScoreToPercent()
    {
        const string json = """
        {"results":[{"score":0.93,"recordings":[{"title":"T","artists":[{"name":"Art"}],
          "releases":[{"id":"rel","title":"Alb","date":{"year":2020}}]}]}]}
        """;

        var list = AutoMetadataService.ParseAcoustId(json);

        Assert.Single(list);
        Assert.Equal(93, list[0].Score);
        Assert.Equal(2020, list[0].Year);
    }
}
