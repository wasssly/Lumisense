using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class DiscordCoverArtistMatchTests
{
    [Theory]
    [InlineData("Daft Punk", "Daft Punk — Discovery", true)]
    [InlineData("Daft Punk", "Daft Punk & Pharrell Williams — Random Access Memories", true)]
    [InlineData("Daft Punk & Pharrell", "Daft Punk — Get Lucky", true)]
    [InlineData("Daft Punk", "Justice — Cross", false)]
    [InlineData("", "Anyone — Anything", true)]
    [InlineData("Daft Punk", "", false)]
    public void ArtistMatches_ComparesArtistPartOfLabel(string requested, string label, bool expected)
    {
        Assert.Equal(expected, DiscordCoverArtLookupService.ArtistMatches(requested, label));
    }
}

public sealed class DiscordCoverTitleMatchTests
{
    [Theory]
    [InlineData("Навсегда", "Навсегда", true)]
    [InlineData("Навсегда", "Другая песня\nНавсегда", true)]
    [InlineData("Song (feat. X)", "Song", true)]
    [InlineData("Навсегда", "Другая песня", false)]
    [InlineData("Навсегда", null, false)]
    [InlineData("Неизвестная композиция", "Любая", true)]
    [InlineData("A", "B", false)]
    public void TitleMatches_RequiresSameTrack(string requested, string? tracks, bool expected)
    {
        Assert.Equal(expected, DiscordCoverArtLookupService.TitleMatches(requested, tracks));
    }
}
