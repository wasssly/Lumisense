using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class DiscordCoverArtistMatchTests
{
    [Fact]
    public async Task Archive_OnlyChecksDistinctConfidentMatchesAndSkipsMissingFront()
    {
        string first = Guid.NewGuid().ToString(), second = Guid.NewGuid().ToString();
        AutoMetadataService.Candidate Song(string id, string artist = "Artist", string title = "Song", int score = 99) =>
            new(title, artist, "Album", 2024, 1, id, score, "MusicBrainz");
        var calls = new List<string>();
        const string url = "https://archive.org/example.jpg";
        Task<CoverArtProviders.ArtResult?> Lookup(string id, string label, CancellationToken token)
        {
            calls.Add(id);
            return Task.FromResult<CoverArtProviders.ArtResult?>(id == second ? new(url, url, label, "MusicBrainz") : null);
        }

        string? actual = await DiscordCoverArtLookupService.FindArchiveCoverAsync("Artist", "Song",
            [Song(second, "Other"), Song(second, title: "Song Two"), Song(second, score: 40), Song("invalid"),
             Song(first), Song(first), Song(second)], Lookup, TestContext.Current.CancellationToken);
        Assert.Equal(url, actual);
        Assert.Equal([first, second], calls);
    }

    [Fact]
    public async Task Archive_RejectsInsecureLinksAndLimitsAttempts()
    {
        int calls = 0;
        var recordings = Enumerable.Range(0, 4).Select(_ => new AutoMetadataService.Candidate(
            "Song", "Artist", "", 0, 0, Guid.NewGuid().ToString(), 100, "MusicBrainz"));
        var result = await DiscordCoverArtLookupService.FindArchiveCoverAsync("Artist", "Song", recordings, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<CoverArtProviders.ArtResult?>(new("", "http://example.org", "", ""));
        }, TestContext.Current.CancellationToken);
        Assert.Null(result);
        Assert.Equal(2, calls);
        Assert.False(DiscordCoverArtLookupService.CanSearchMusicBrainz("—", "Song"));
        Assert.False(DiscordCoverArtLookupService.CanSearchMusicBrainz("Artist", "Неизвестная композиция"));
    }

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
