using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class UpdateCheckerDownloadTests
{
    private const string TrustedUrl = "https://github.com/wasssly/Lumisense/releases/download/v1.2.3/Lumisense-1.2.3-Setup.exe";
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private static string HashOf(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    [Theory]
    [InlineData("{", false)]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("{\"tag_name\":42}", false)]
    [InlineData("{\"tag_name\":\"broken\"}", false)]
    [InlineData("{\"tag_name\":\"v2.0.0\",\"assets\":{}}", false)]
    [InlineData("[{\"tag_name\":\"bad\"}]", true)]
    [InlineData("{}", true)]
    public async Task CheckLegacy_InvalidReleaseIsNotANetworkFailure(string json, bool beta)
    {
        using var client = new HttpClient(new StubHandler(() => Ok(System.Text.Encoding.UTF8.GetBytes(json))));
        var result = await UpdateChecker.CheckLegacyAsync(client, "1.0.0", beta, TestContext.Current.CancellationToken);
        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateFailureKind.InvalidResponse, result.FailureKind);
    }

    [Theory]
    [InlineData("1.0.0", UpdateCheckStatus.Error, UpdateFailureKind.MissingInstaller)]
    [InlineData("1.2.3", UpdateCheckStatus.UpToDate, UpdateFailureKind.None)]
    public async Task CheckLegacy_MissingInstallerMattersOnlyForNewerRelease(
        string current, UpdateCheckStatus status, UpdateFailureKind failure)
    {
        using var client = new HttpClient(new StubHandler(() => Ok("""{"tag_name":"v1.2.3","assets":[]}"""u8.ToArray())));
        var result = await UpdateChecker.CheckLegacyAsync(client, current, false, TestContext.Current.CancellationToken);
        Assert.Equal(status, result.Status);
        Assert.Equal(failure, result.FailureKind);
        Assert.False(StartupUpdateCheck.IsRetryable(result));
    }

    [Fact]
    public async Task CheckLegacy_DistinguishesTransportFromChecksumFailure()
    {
        using var offline = new HttpClient(new StubHandler(() => throw new HttpRequestException("offline")));
        var token = TestContext.Current.CancellationToken;
        var error = await UpdateChecker.CheckLegacyAsync(offline, "1.0.0", false, token);
        Assert.Equal(UpdateFailureKind.Network, error.FailureKind);

        var json = $$"""
            {"tag_name":"v1.2.3","assets":[{"name":"Lumisense-1.2.3-Setup.exe","browser_download_url":"{{TrustedUrl}}"}]}
            """;
        using var client = new HttpClient(new StubHandler(() => Ok(System.Text.Encoding.UTF8.GetBytes(json))));
        var result = await UpdateChecker.CheckLegacyAsync(client, "1.0.0", false, token);
        Assert.Equal(UpdateFailureKind.MissingInstallerChecksum, result.FailureKind);
    }

    [Fact]
    public async Task Download_WithMatchingHash_ReturnsVerifiedFile()
    {
        using var client = new HttpClient(new StubHandler(() => Ok(Payload)));

        string path = await UpdateChecker.DownloadReleaseAssetAsync(
            TrustedUrl, "sha256:" + HashOf(Payload), ".exe", null, null, TestContext.Current.CancellationToken, client);
        try
        {
            Assert.EndsWith(".exe", path);
            Assert.Equal(Payload, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Download_WithWrongHash_ThrowsAndLeavesNoFile()
    {
        var handler = new StubHandler(() => Ok(Payload));
        using var client = new HttpClient(handler);
        string wrongHash = HashOf([9, 9, 9]);

        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateChecker.DownloadReleaseAssetAsync(
            TrustedUrl, wrongHash, ".exe", null, null, TestContext.Current.CancellationToken, client));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Download_RejectsOversizedContentLengthBeforeReadingBody()
    {
        using var client = new HttpClient(new StubHandler(() =>
        {
            HttpResponseMessage response = Ok(Payload);
            response.Content.Headers.ContentLength = 300L * 1024 * 1024;
            return response;
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateChecker.DownloadReleaseAssetAsync(
            TrustedUrl, HashOf(Payload), ".exe", null, null, TestContext.Current.CancellationToken, client));
    }

    [Fact]
    public async Task Download_DoesNotRetryClientErrors()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => UpdateChecker.DownloadReleaseAssetAsync(
            TrustedUrl, HashOf(Payload), ".exe", null, null, TestContext.Current.CancellationToken, client));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Download_RejectsUntrustedUrlWithoutNetworkAccess()
    {
        var handler = new StubHandler(() => Ok(Payload));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateChecker.DownloadReleaseAssetAsync(
            "https://evil.example/Lumisense-1.2.3-Setup.exe", HashOf(Payload), ".exe", null, null,
            TestContext.Current.CancellationToken, client));

        Assert.Equal(0, handler.Calls);
    }
}
