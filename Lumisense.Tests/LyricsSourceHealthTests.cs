using System.Net;
using System.Net.Http;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class LyricsSourceHealthTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Genius_RejectionPausesSearchButDirectImageStillWorks(HttpStatusCode status)
    {
        const string key = CoverArtProviders.GeniusHealthKey;
        var token = TestContext.Current.CancellationToken;
        try
        {
            CoverArtProviders.ReportRejection(key, new HttpRequestException(null, null, HttpStatusCode.NotFound));
            Assert.False(LyricsSourceHealth.IsPaused(key));

            CoverArtProviders.ReportRejection(key, new HttpRequestException(null, null, status));
            Assert.True(LyricsSourceHealth.IsPaused(key));
            Assert.Empty(await CoverArtProviders.SearchGeniusAsync("test", token));
            Assert.Single(await CoverArtProviders.SearchGeniusAsync("https://images.genius.com/test.jpg", token));
            Assert.True(LyricsSourceHealth.IsPaused(key));
        }
        finally
        {
            LyricsSourceHealth.Success(key);
        }
    }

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
