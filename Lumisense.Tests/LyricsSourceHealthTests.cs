using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class LyricsSourceHealthTests
{
    [Fact]
    public void Failure_ThreeInARow_PausesSourceUntilSuccess()
    {
        const string source = "TestSourceA";
        LyricsSourceHealth.Failure(source);
        LyricsSourceHealth.Failure(source);
        Assert.False(LyricsSourceHealth.IsPaused(source));

        LyricsSourceHealth.Failure(source);
        Assert.True(LyricsSourceHealth.IsPaused(source));

        LyricsSourceHealth.Success(source);
        Assert.False(LyricsSourceHealth.IsPaused(source));
    }

    [Fact]
    public void Success_ResetsFailureStreak()
    {
        const string source = "TestSourceB";
        LyricsSourceHealth.Failure(source);
        LyricsSourceHealth.Failure(source);
        LyricsSourceHealth.Success(source);
        LyricsSourceHealth.Failure(source);

        Assert.False(LyricsSourceHealth.IsPaused(source));
    }

    [Fact]
    public void PauseFor_GrowsWithEachPauseAndStopsAtCeiling()
    {
        int[] expected = [2, 5, 10, 15, 15, 15];
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(TimeSpan.FromMinutes(expected[i]), LyricsSourceHealth.PauseFor(i));
    }
}
