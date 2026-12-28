using System;
using System.IO;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

[Collection(StaticManagersCollection.Name)]
public sealed class TrackMetadataCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumisense-metadata-tests-" + Guid.NewGuid().ToString("N"));

    public TrackMetadataCacheTests()
    {
        Directory.CreateDirectory(_directory);
        TrackMetadataCache.ClearForTests();
    }

    public void Dispose()
    {
        TrackMetadataCache.ClearForTests();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* временная папка теста, остатки не критичны */ }
    }

    [Fact]
    public void Cache_EvictsLargePicturesBeforeReachingEntryLimit()
    {
        TrackTagCache.Clear();
        try
        {
            string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio.mp3");
            var cover = new byte[6 * 1024 * 1024 + 1];
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=").CopyTo(cover, 0);
            string first = Path.Combine(_directory, "0.mp3");
            for (int i = 0; i < 4; i++)
            {
                string path = Path.Combine(_directory, $"{i}.mp3");
                File.Copy(fixture, path);
                var track = AtlTrackAccess.Open(path, readPictures: true);
                track.EmbeddedPictures.Clear();
                track.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(cover, ATL.PictureInfo.PIC_TYPE.Front));
                Assert.True(AtlTrackAccess.Save(track));
                var loaded = TrackTagCache.GetOrLoad(path);
                Assert.Same(loaded.Track, TrackTagCache.TryGetCachedTrack(path));
            }

            Assert.Null(TrackTagCache.TryGetCachedTrack(first));
            Assert.InRange(TrackTagCache.CachedArtworkBytes, 1L, 24L * 1024 * 1024);
        }
        finally { TrackTagCache.Clear(); }
    }

    [Fact]
    public async Task ParallelTagReads_FirstAccessToDifferentMp3FilesDoesNotCorruptFormatCache()
    {
        const int workers = 16;
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio.mp3");
        var paths = Enumerable.Range(0, workers).Select(i => Path.Combine(_directory, $"{i}.mp3")).ToArray();
        foreach (string path in paths) File.Copy(fixture, path);

        // Общий словарь ATL уже может быть заполнен другими тестами. Загружаем чистый экземпляр вместе с кэшем.
        var context = new System.Runtime.Loader.AssemblyLoadContext("ColdTags", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(typeof(ATL.Track).Assembly.Location);
            var app = context.LoadFromAssemblyPath(typeof(TrackTagCache).Assembly.Location);
            var cache = app.GetType(typeof(TrackTagCache).FullName!, throwOnError: true)!;
            var load = cache.GetMethod(nameof(TrackTagCache.GetOrLoad))!;
            using var start = new Barrier(workers);
            var readers = paths.Select(path => Task.Factory.StartNew(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                var tags = load.Invoke(null, [path]);
                Assert.NotNull(tags);
                Assert.True((int)tags.GetType().GetProperty(nameof(TrackTags.BitrateKbps))!.GetValue(tags)! > 0);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(readers);
        }
        finally
        {
            context.Unload();
        }
    }

    private string CreateFile(string name, string content = "audio")
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void RememberedTags_AreReturnedWhileTheFileIsUnchanged()
    {
        string path = CreateFile("a.mp3");

        TrackMetadataCache.Remember(path, "Title", "Artist", "Album Artist");

        Assert.True(TrackMetadataCache.TryGet(path, out TrackMetadataCache.Entry? entry));
        Assert.Equal("Title", entry!.Title);
        Assert.Equal("Artist", entry.Artist);
        Assert.Equal("Album Artist", entry.AlbumArtist);
    }

    [Fact]
    public void PathLookup_IgnoresCase()
    {
        string path = CreateFile("a.mp3");
        TrackMetadataCache.Remember(path, "Title", "Artist", null);

        Assert.True(TrackMetadataCache.TryGet(path.ToUpperInvariant(), out _));
    }

    [Fact]
    public void ChangedFile_InvalidatesTheEntry()
    {
        string path = CreateFile("a.mp3", "short");
        TrackMetadataCache.Remember(path, "Title", "Artist", null);

        File.WriteAllText(path, "a different and longer content");

        Assert.False(TrackMetadataCache.TryGet(path, out _));
    }

    [Fact]
    public void ChangedModificationTime_InvalidatesTheEntry()
    {
        string path = CreateFile("a.mp3");
        TrackMetadataCache.Remember(path, "Title", "Artist", null);

        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));

        Assert.False(TrackMetadataCache.TryGet(path, out _));
    }

    [Fact]
    public void MissingFile_IsNeverCachedOrReturned()
    {
        string path = Path.Combine(_directory, "missing.mp3");

        TrackMetadataCache.Remember(path, "Title", "Artist", null);

        Assert.False(TrackMetadataCache.TryGet(path, out _));
        Assert.Null(TrackMetadataCache.GetOrRead(path));
    }

    [Fact]
    public void GetOrRead_ReturnsTheCachedEntryWithoutReadingTheFileAgain()
    {
        // Файл не аудио: чтение тегов ничего бы не дало, поэтому результат может прийти только из кэша.
        string path = CreateFile("a.mp3");
        TrackMetadataCache.Remember(path, "Cached title", "Cached artist", null);

        TrackMetadataCache.Entry? entry = TrackMetadataCache.GetOrRead(path);

        Assert.Equal("Cached title", entry?.Title);
        Assert.Equal("Cached artist", entry?.Artist);
    }
}
