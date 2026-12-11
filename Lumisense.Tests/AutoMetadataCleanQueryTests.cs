using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class AutoMetadataCleanQueryTests
{
    [Theory]
    [InlineData("CAKEBOY", "CAKEBOY - ИЛЛЮЗИЯ", "CAKEBOY", "ИЛЛЮЗИЯ")]
    [InlineData("CAKEBOY", "ИЛЛЮЗИЯ - CAKEBOY", "CAKEBOY", "ИЛЛЮЗИЯ")]
    [InlineData("", "CAKEBOY - ИЛЛЮЗИЯ", "CAKEBOY", "ИЛЛЮЗИЯ")]
    [InlineData("Artist", "Song (Official Video)", "Artist", "Song")]
    [InlineData("Artist - Topic", "Song [Lyrics]", "Artist", "Song")]
    [InlineData("Artist", "Song | Official Audio", "Artist", "Song")]
    public void CleanQuery_RemovesDuplicatedArtistAndNoise(string artist, string title, string expectedArtist, string expectedTitle)
    {
        var (cleanArtist, cleanTitle) = AutoMetadataService.CleanQuery(artist, title);

        Assert.Equal(expectedArtist, cleanArtist);
        Assert.Equal(expectedTitle, cleanTitle);
    }

    [Fact]
    public void CleanQuery_KeepsDashInsideTitleWhenArtistDiffers()
    {
        var (artist, title) = AutoMetadataService.CleanQuery("Other", "Left - Right");

        Assert.Equal("Other", artist);
        Assert.Equal("Left - Right", title);
    }

    [Fact]
    public void CleanQuery_KeepsFeaturingAndRemixMarkers()
    {
        var (_, title) = AutoMetadataService.CleanQuery("Artist", "Song (feat. Guest) (Remix)");

        Assert.Equal("Song (feat. Guest) (Remix)", title);
    }
}
