using System.Collections.Generic;
using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class LyricsMatcherTests
{
    private static OnlineLyricsResult Result(string title, string artist, double duration = 200, bool synced = true, string source = "LRCLIB", long id = 1) =>
        new(id, title, artist, string.Empty, duration, synced ? null : "plain", synced ? "[00:01.00]line" : null, source);

    [Theory]
    [InlineData("Song (feat. Someone)", "Song")]
    [InlineData("Song - Remastered 2011", "Song")]
    [InlineData("Song [Live]", "Song")]
    [InlineData("Song - Radio Edit", "Song")]
    [InlineData("Song feat. Someone", "Song")]
    [InlineData("(I Can't Get No) Satisfaction", "(I Can't Get No) Satisfaction")]
    [InlineData("Remastered", "Remastered")]
    public void CleanTitle_RemovesVersionNoiseOnly(string title, string expected) =>
        Assert.Equal(expected, LyricsMatcher.CleanTitle(title));

    [Fact]
    public void SplitArtists_KeepsAmpersandInsideOneArtist()
    {
        Assert.Equal(new[] { "A", "B" }, LyricsMatcher.SplitArtists("A; B"));
        Assert.Equal(new[] { "Simon & Garfunkel" }, LyricsMatcher.SplitArtists("Simon & Garfunkel"));
        Assert.Equal(new[] { "A", "B" }, LyricsMatcher.SplitArtists("A feat. B"));
        Assert.Empty(LyricsMatcher.SplitArtists("—"));
    }

    [Fact]
    public void BuildQueryVariants_DoesNotRepeatIdenticalVariants()
    {
        var variants = LyricsMatcher.BuildQueryVariants("Song", "Artist");
        Assert.Equal(variants.Count, variants.Distinct().Count());
        Assert.Equal(("Song", "Artist"), variants[0]);
        Assert.Contains(("Song", string.Empty), variants);
    }

    [Fact]
    public void BuildQueryVariants_AddsHyphenAndArtistPrefixVariantsForLongDash()
    {
        var variants = LyricsMatcher.BuildQueryVariants("Artist — Song", "Artist");
        Assert.Contains(("Artist - Song", "Artist"), variants);
        Assert.Contains(("Song", "Artist"), variants);
        Assert.Equal("A - B", LyricsMatcher.NormalizeDashes("A—B"));
    }

    [Fact]
    public void NormalizeKey_IgnoresDashKinds()
    {
        Assert.Equal(LyricsMatcher.NormalizeKey("A — B"), LyricsMatcher.NormalizeKey("A - B"));
    }

    [Fact]
    public void FindBest_MatchesDespiteFeaturingAndRemasterSuffix()
    {
        var results = new List<OnlineLyricsResult> { Result("Song", "Artist") };
        OnlineLyricsResult? best = LyricsMatcher.FindBest(results, "Song (feat. Guest) - Remastered 2011", "Artist; Guest", 200);
        Assert.NotNull(best);
    }

    [Fact]
    public void FindBest_RejectsDifferentArtist()
    {
        var results = new List<OnlineLyricsResult> { Result("Song", "Someone Else") };
        Assert.Null(LyricsMatcher.FindBest(results, "Song", "Artist", 200));
    }

    [Fact]
    public void FindBest_RejectsVeryDifferentDuration()
    {
        var results = new List<OnlineLyricsResult> { Result("Song", "Artist", duration: 260) };
        Assert.Null(LyricsMatcher.FindBest(results, "Song", "Artist", 200));
    }

    [Fact]
    public void FindBest_AcceptsUnknownDuration()
    {
        var results = new List<OnlineLyricsResult> { Result("Song", "Artist", duration: 0) };
        Assert.NotNull(LyricsMatcher.FindBest(results, "Song", "Artist", 200));
    }

    [Fact]
    public void FindBest_PrefersSyncedAndCloserDuration()
    {
        var plain = Result("Song", "Artist", duration: 200, synced: false, id: 1);
        var synced = Result("Song", "Artist", duration: 201, synced: true, source: "NetEase", id: 2);
        OnlineLyricsResult? best = LyricsMatcher.FindBest(new[] { plain, synced }, "Song", "Artist", 200);
        Assert.Equal(2, best?.Id);
    }

    [Fact]
    public void FindBest_MatchesCyrillicAndAmpersandArtists()
    {
        var results = new List<OnlineLyricsResult> { Result("Звезда по имени Солнце", "Кино") };
        Assert.NotNull(LyricsMatcher.FindBest(results, "Звезда по имени Солнце", "Кино", 0));

        var duo = new List<OnlineLyricsResult> { Result("Song", "A & B") };
        Assert.NotNull(LyricsMatcher.FindBest(duo, "Song", "A", 0));
    }

    [Fact]
    public void FindBest_RejectsShortContainedArtistKey()
    {
        var results = new List<OnlineLyricsResult> { Result("Song", "Edguy") };
        Assert.Null(LyricsMatcher.FindBest(results, "Song", "Ed", 0));
    }

    [Fact]
    public void RankMatches_ReturnsAllConfidentMatchesBestFirst()
    {
        var plain = Result("Song", "Artist", duration: 200, synced: false, id: 1);
        var synced = Result("Song", "Artist", duration: 200, synced: true, source: "NetEase", id: 2);
        var other = Result("Another", "Artist", id: 3);
        var wrongArtist = Result("Song", "Someone Else", id: 4);

        IReadOnlyList<OnlineLyricsResult> ranked = LyricsMatcher.RankMatches(
            new[] { plain, synced, other, wrongArtist }, "Song", "Artist", 200);

        Assert.Equal(new long[] { 2, 1 }, ranked.Select(result => result.Id).ToArray());
        Assert.Equal(ranked[0], LyricsMatcher.FindBest(new[] { plain, synced, other, wrongArtist }, "Song", "Artist", 200));
    }

    [Fact]
    public void RankMatches_KeepsOriginalOrderForEqualScores()
    {
        var first = Result("Song", "Artist", id: 1);
        var second = Result("Song", "Artist", id: 2);
        Assert.Equal(new long[] { 1, 2 },
            LyricsMatcher.RankMatches(new[] { first, second }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_RejectsResultsWithoutLyrics()
    {
        var empty = new OnlineLyricsResult(1, "Song", "Artist", string.Empty, 200, null, null, "LRCLIB");
        var blank = new OnlineLyricsResult(2, "Song", "Artist", string.Empty, 200, "   ", "  ", "NetEase");
        Assert.Empty(LyricsMatcher.RankMatches(new[] { empty, blank }, "Song", "Artist", 200));
    }

    [Fact]
    public void RankMatches_SyncedFromAnotherSourceBeatsPlainFromLrcLib()
    {
        var plain = Result("Song", "Artist", synced: false, source: "LRCLIB", id: 1);
        var synced = Result("Song", "Artist", synced: true, source: "NetEase", id: 2);
        Assert.Equal(new long[] { 2, 1 }, LyricsMatcher.RankMatches(new[] { plain, synced }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_SyncedFormatDoesNotRescueWrongTrack()
    {
        var wrongArtist = Result("Song", "Someone Else", synced: true, source: "NetEase", id: 1);
        var wrongTitle = Result("Another Song", "Artist", synced: true, source: "NetEase", id: 2);
        var plain = Result("Song", "Artist", synced: false, id: 3);
        Assert.Equal(new long[] { 3 }, LyricsMatcher.RankMatches(new[] { wrongArtist, wrongTitle, plain }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_ReturnsPlainTextWhenNoSyncedExists()
    {
        var plain = Result("Song", "Artist", synced: false, id: 1);
        Assert.Equal(new long[] { 1 }, LyricsMatcher.RankMatches(new[] { plain }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_RejectsVersionOfVeryDifferentLength()
    {
        var radioEdit = Result("Song", "Artist", duration: 200, id: 1);
        var extended = Result("Song", "Artist", duration: 330, id: 2);
        Assert.Equal(new long[] { 1 }, LyricsMatcher.RankMatches(new[] { extended, radioEdit }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_PenalizesSyncedTextThatRunsPastTheTrack()
    {
        var fits = new OnlineLyricsResult(1, "Song", "Artist", string.Empty, 200, null, "[01:00.00]line", "NetEase");
        var runsLong = new OnlineLyricsResult(2, "Song", "Artist", string.Empty, 200, null, "[10:00.00]line", "NetEase");
        Assert.Equal(new long[] { 1, 2 }, LyricsMatcher.RankMatches(new[] { runsLong, fits }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    [Fact]
    public void RankMatches_PrefersTheVersionWithTheClosestLength()
    {
        var off = Result("Song", "Artist", duration: 202, source: "NetEase", id: 1);
        var exact = Result("Song", "Artist", duration: 200, source: "NetEase", id: 2);
        Assert.Equal(new long[] { 2, 1 }, LyricsMatcher.RankMatches(new[] { off, exact }, "Song", "Artist", 200).Select(result => result.Id).ToArray());
    }

    private static OnlineLyricsResult SyncedAt(string firstStamp, long id, string source = "NetEase") =>
        new(id, "Song", "Artist", string.Empty, 200, null, $"[{firstStamp}]line\n[01:10.00]more", source);

    [Fact]
    public void RankMatches_PrefersTheTimingMostVariantsAgreeOn()
    {
        var outlier = SyncedAt("00:14.10", 1, "LRCLIB");
        var agree = new List<OnlineLyricsResult> { SyncedAt("00:12.00", 2), SyncedAt("00:12.30", 3), SyncedAt("00:12.10", 4) };

        var ranked = LyricsMatcher.RankMatches([outlier, .. agree], "Song", "Artist", 200);

        Assert.NotEqual(1, ranked[0].Id);
        Assert.Equal(1, ranked[^1].Id);
    }

    [Fact]
    public void RankMatches_KeepsOrderWhenThereAreTooFewVariantsToCompare()
    {
        var first = SyncedAt("00:14.10", 1, "LRCLIB");
        var second = SyncedAt("00:12.00", 2);

        var ranked = LyricsMatcher.RankMatches([first, second], "Song", "Artist", 200);

        Assert.Equal(1, ranked[0].Id);
    }

    [Fact]
    public void RankMatches_PenalizesSyncedLyricsOfAVersionWithAnotherLength()
    {
        var close = SyncedAt("00:12.00", 1);
        var far = new OnlineLyricsResult(2, "Song", "Artist", string.Empty, 207, null, "[00:12.00]line\n[01:10.00]more", "LRCLIB");

        var ranked = LyricsMatcher.RankMatches([far, close], "Song", "Artist", 200);

        Assert.Equal(1, ranked[0].Id);
    }

    [Fact]
    public void RankMatches_TwoVariantsThatAgreeBeatALoneOutlierEvenFromLrclib()
    {
        var outlier = SyncedAt("00:13.50", 1, "LRCLIB");
        var ranked = LyricsMatcher.RankMatches([outlier, SyncedAt("00:12.00", 2), SyncedAt("00:12.20", 3)], "Song", "Artist", 200);

        Assert.Equal(1, ranked[^1].Id);
    }

    [Fact]
    public void RankMatches_DoesNotPunishAnyoneWhenTwoCampsAreTheSameSize()
    {
        var ranked = LyricsMatcher.RankMatches(
            [SyncedAt("00:12.00", 1, "LRCLIB"), SyncedAt("00:12.20", 2), SyncedAt("00:14.00", 3), SyncedAt("00:14.20", 4)], "Song", "Artist", 200);

        Assert.Equal(1, ranked[0].Id);
    }
}
