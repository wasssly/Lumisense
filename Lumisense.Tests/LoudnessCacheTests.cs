using System.IO;
using Xunit;

namespace Lumisense.Tests;

public sealed class LoudnessCacheTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("lumisense-lufs-");

    public void Dispose() => _folder.Delete(true);

    [Fact]
    public async Task ConcurrentStores_PersistAllResultsAndRejectReplacedFiles()
    {
        string json = Path.Combine(_folder.FullName, "cache.json");
        var cache = new LoudnessCache(json);
        var token = TestContext.Current.CancellationToken;
        var tracks = Enumerable.Range(1, 12).Select(i => Path.Combine(_folder.FullName, $"{i}.wav")).ToArray();
        await Task.WhenAll(tracks.Select((path, i) => Task.Run(() =>
        {
            File.WriteAllText(path, "audio");
            var stamp = LoudnessCache.FileStamp.Read(path)!.Value;
            Assert.True(cache.Store(path, stamp, -10 - i, token));
        }, token)));

        var reopened = new LoudnessCache(json);
        for (int i = 0; i < tracks.Length; i++)
        {
            Assert.True(reopened.TryGetLufs(tracks[i], out double lufs));
            Assert.Equal(-10 - i, lufs);
        }

        string first = tracks[0];
        var old = LoudnessCache.FileStamp.Read(first)!.Value;
        File.AppendAllText(first, "changed");
        Assert.False(reopened.TryGetLufs(first, out _));
        Assert.False(reopened.Store(first, old, -20, token));
        Assert.False(File.Exists(json + ".tmp"));
    }

    [Fact]
    public void CancelledOrInvalidScan_DoesNotPublishResult()
    {
        var cache = new LoudnessCache(Path.Combine(_folder.FullName, "cache.json"));
        string path = Path.Combine(_folder.FullName, "track.wav");
        File.WriteAllText(path, "audio");
        var stamp = LoudnessCache.FileStamp.Read(path)!.Value;
        Assert.Throws<OperationCanceledException>(() => cache.Store(path, stamp, -14, new CancellationToken(true)));
        Assert.False(cache.Store(path, stamp, double.NaN, TestContext.Current.CancellationToken));
        Assert.False(cache.TryGetLufs(path, out _));
    }
}
