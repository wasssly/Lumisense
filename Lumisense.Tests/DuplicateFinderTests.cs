using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class DuplicateFinderTests
{
    private static DuplicateCandidate C(string path, string artist, string title, double seconds, long size = 1000, int kbps = 128) =>
        new(path, artist, title, seconds, size, kbps);

    [Fact]
    public void Find_GroupsSameNameAndSimilarDuration_IgnoringCaseAndPunctuation()
    {
        var groups = DuplicateFinder.Find(new[]
        {
            C(@"c:\a.mp3", "The Band", "Song!", 200),
            C(@"c:\b.mp3", "the band", "song", 201.5),
            C(@"c:\c.mp3", "The Band", "Other", 200)
        });

        var group = Assert.Single(groups);
        Assert.Equal(2, group.Count);
    }

    [Fact]
    public void Find_SplitsSameNameWithDifferentDuration()
    {
        var groups = DuplicateFinder.Find(new[]
        {
            C(@"c:\a.mp3", "X", "Song", 200),
            C(@"c:\b.mp3", "X", "Song", 260)
        });

        Assert.Empty(groups);
    }

    [Fact]
    public void Find_PutsLosslessThenHigherBitrateFirst()
    {
        var group = Assert.Single(DuplicateFinder.Find(new[]
        {
            C(@"c:\low.mp3", "X", "Song", 200, kbps: 128),
            C(@"c:\high.mp3", "X", "Song", 200, kbps: 320),
            C(@"c:\best.flac", "X", "Song", 200, kbps: 900)
        }));

        Assert.Equal(new[] { @"c:\best.flac", @"c:\high.mp3", @"c:\low.mp3" }, group.Select(c => c.Path));
    }

    [Fact]
    public void Find_IgnoresEmptyTitleAndRepeatedPath()
    {
        var groups = DuplicateFinder.Find(new[]
        {
            C(@"c:\a.mp3", "X", "", 200),
            C(@"c:\b.mp3", "X", "", 200),
            C(@"c:\s.mp3", "X", "Song", 200),
            C(@"C:\S.MP3", "X", "Song", 200)
        });

        Assert.Empty(groups);
    }
}
