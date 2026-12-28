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

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ItunesRejection_PausesBothLookupsWithoutBlamingPaxsenix(HttpStatusCode status)
    {
        int calls = 0;
        using var http = new HttpClient(new StubHandler(_ => { calls++; return new HttpResponseMessage(status); }));
        var token = TestContext.Current.CancellationToken;
        try
        {
            Assert.Empty(await PaxsenixLyricsSource.SearchAsync("test", "", token, http));
            Assert.True(LyricsSourceHealth.IsPaused(LyricsSourceHealth.Itunes));
            Assert.False(LyricsSourceHealth.IsPaused(PaxsenixLyricsSource.SourceName));
            Assert.Empty(await CoverArtProviders.SearchItunesAsync("test", token));
            await Assert.ThrowsAsync<HttpRequestException>(() => AutoMetadataService.SearchItunesAsync("artist", "test", "", token));
            Assert.Empty(await PaxsenixLyricsSource.SearchAsync("test", "", token, http));
            Assert.Equal(1, calls);
        }
        finally { LyricsSourceHealth.Success(LyricsSourceHealth.Itunes); }
    }

    [Fact]
    public async Task PaxsenixRejection_PreservesOtherResultsAndLeavesCatalogAvailable()
    {
        using var http = new HttpClient(new StubHandler(request => request.RequestUri!.Host == "itunes.apple.com"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"results":[{"trackId":1,"trackName":"A"},{"trackId":2,"trackName":"B"}]}""") }
            : request.RequestUri.Query == "?id=1" ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"plain":"test"}""") }));
        var token = TestContext.Current.CancellationToken;
        try
        {
            Assert.Single(await PaxsenixLyricsSource.SearchAsync("test", "", token, http));
            Assert.True(LyricsSourceHealth.IsPaused(PaxsenixLyricsSource.SourceName));
            Assert.False(LyricsSourceHealth.IsPaused(LyricsSourceHealth.Itunes));
            Assert.Empty(await PaxsenixLyricsSource.SearchAsync("test", "", token, http));
        }
        finally { LyricsSourceHealth.Success(PaxsenixLyricsSource.SourceName); }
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
