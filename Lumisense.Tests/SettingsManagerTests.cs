using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

// Эти тесты работают только во временной папке: SettingsManager переключается на неё через UseStorageDirectoryForTests,
// а после теста возвращается к %AppData%. Проверяются только успешные пути, чтобы Logger ничего не писал в настоящий лог.
[Collection(StaticManagersCollection.Name)]
public sealed class SettingsManagerTests : IDisposable
{
    [Fact]
    public void PlayerBackgrounds_DefaultOffAndPreserveExplicitOptIn()
    {
        var settings = SettingsManager.Load();
        Assert.False(settings.CenterControlsBackground);
        Assert.False(settings.GlassControlsBackground);
        Assert.False(settings.ControlButtonsBackground);
        Assert.True(settings.PlayButtonAccentBackground);

        settings.CenterControlsBackground = settings.GlassControlsBackground = settings.ControlButtonsBackground = true;
        Assert.True(SettingsManager.Save(settings));
        var loaded = SettingsManager.Load();
        Assert.True(loaded.CenterControlsBackground);
        Assert.True(loaded.GlassControlsBackground);
        Assert.True(loaded.ControlButtonsBackground);
    }

    [Theory]
    [InlineData(0, 144)]
    [InlineData(216, 216)]
    [InlineData(999, 264)]
    public void Library_RoundTripsHistoryAndBoundsTileSize(int size, int expected)
    {
        Assert.Equal(192, new AppSettings().LibraryTileSize);
        Assert.True(SettingsManager.Save(new AppSettings { LibraryTileSize = size, RecentPlayedTracks = ["a", "b"] }));
        var loaded = SettingsManager.Load();
        Assert.Equal(expected, loaded.LibraryTileSize);
        Assert.Equal(["a", "b"], loaded.RecentPlayedTracks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearRecentPlayed_SurvivesRestartWithoutClearingOtherData(bool shuffle)
    {
        var settings = new AppSettings
        {
            IsShuffleEnabled = shuffle,
            SaveQueueBetweenRestarts = true,
            SavedQueue = ["next", "last"],
            FavoriteTracks = ["song"],
            PlayCounts = new() { ["song"] = 3 }
        };
        var session = new ShuffleSession(new Random(1));
        session.SetEnabled(shuffle);
        session.StartStandardSession("song");
        session.MarkPlayed("song");
        session.PersistTo(settings);
        Assert.True(SettingsManager.Save(settings));
        Assert.Equal(["song"], SettingsManager.Load().RecentPlayedTracks);

        session.ClearRecentPlayed();
        session.PersistTo(settings);
        await SettingsManager.SaveAsync(settings);

        var loaded = SettingsManager.Load();
        var restored = new ShuffleSession(new Random(2));
        restored.RestoreFrom(loaded, ["song"], "song");
        Assert.Empty(loaded.RecentPlayedTracks);
        Assert.Empty(restored.RecentPlayed);
        if (shuffle) Assert.Equal(["song"], loaded.ShuffleHistory);
        Assert.Equal(["next", "last"], loaded.SavedQueue);
        Assert.Equal(["song"], loaded.FavoriteTracks);
        Assert.Equal(3, loaded.PlayCounts["song"]);
    }

    [Theory]
    [InlineData(9_999)]
    [InlineData(10_000)]
    [InlineData(10_001)]
    public void LargeCollections_RoundTripWithoutTruncation(int count)
    {
        var tracks = Enumerable.Range(0, count).Select(i => $"track-{i}.flac").ToList();
        var settings = new AppSettings
        {
            SavedPlaylistFolders = Enumerable.Range(0, 513).Select(i => new SavedPlaylistFolder
            {
                DisplayName = $"Group {i}",
                Tracks = i == 512 ? tracks : [$"song-{i}"]
            }).ToList(),
            SaveQueueBetweenRestarts = true,
            SavedQueue = [.. tracks, tracks[0]],
            FavoriteTracks = tracks,
            PlayCounts = tracks.ToDictionary(path => path, _ => 1)
        };
        Assert.True(SettingsManager.Save(settings));
        var loaded = SettingsManager.Load();
        Assert.Equal(513, loaded.SavedPlaylistFolders.Count);
        Assert.Equal(tracks, loaded.SavedPlaylistFolders[^1].Tracks);
        Assert.Equal(settings.SavedQueue, loaded.SavedQueue);
        Assert.Equal(tracks, loaded.FavoriteTracks);
        Assert.Equal(count, loaded.PlayCounts.Count);
    }

    [Fact]
    public async Task Checkpoint_AboveOldFileLimit_RemainsReadable()
    {
        var settings = new AppSettings
        {
            SaveQueueBetweenRestarts = true,
            SavedQueue = Enumerable.Repeat(new string('x', 1024), 8200).ToList()
        };
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.True(new FileInfo(Path.Combine(_directory, "settings.json")).Length > 8 * 1024 * 1024);
        Assert.Equal(settings.SavedQueue, SettingsManager.Load().SavedQueue);
    }

    [Fact]
    public void SettingsByteLimit_AcceptsBoundaryAndSignalsOverflow()
    {
        int warnings = 0;
        void Warn() => warnings++;
        SettingsIntegrityService.SizeLimitExceeded += Warn;
        try
        {
            SettingsIntegrityService.CheckSize(SettingsIntegrityService.MaxSettingsBytes);
            Assert.Equal(0, warnings);
            Assert.Throws<IOException>(() => SettingsIntegrityService.CheckSize(SettingsIntegrityService.MaxSettingsBytes + 1));
            Assert.Equal(1, warnings);
        }
        finally
        {
            SettingsIntegrityService.SizeLimitExceeded -= Warn;
        }
    }

    [Fact]
    public void SettingsByteLimit_RejectsOversizeBeforePublishingSnapshot()
    {
        var settings = new AppSettings
        {
            SavedQueue = Enumerable.Repeat(new string('x', 16_384), 4096).ToList(),
            SaveQueueBetweenRestarts = true
        };
        Assert.Throws<IOException>(() => SettingsIntegrityService.Serialize(settings, new System.Text.Json.JsonSerializerOptions()));
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumisense-settings-tests-" + Guid.NewGuid().ToString("N"));

    public SettingsManagerTests()
    {
        Directory.CreateDirectory(_directory);
        SettingsManager.UseStorageDirectoryForTests(_directory);
    }

    public void Dispose()
    {
        SettingsManager.UseStorageDirectoryForTests(null);
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* временная папка теста, остатки не критичны */ }
    }

    private string SettingsFile => Path.Combine(_directory, "settings.json");

    private static AppSettings WithUserData(string marker)
    {
        var settings = new AppSettings { AccentColorHex = "#FF8800" };
        settings.FavoriteTracks.Add(marker);
        return settings;
    }

    [Fact]
    public void Load_ReturnsDefaultsWhenThereIsNoFile()
    {
        Assert.False(SettingsManager.HasSavedSettingsFile);

        AppSettings loaded = SettingsManager.Load();

        Assert.Equal(new AppSettings().AccentColorHex, loaded.AccentColorHex);
        Assert.Empty(loaded.FavoriteTracks);
        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public void SavedQueue_RestoresRepeatedTracksInOriginalOrder()
    {
        string first = Path.Combine(_directory, "first.mp3");
        string second = Path.Combine(_directory, "second.mp3");
        File.WriteAllBytes(first, []);
        File.WriteAllBytes(second, []);
        var settings = new AppSettings
        {
            SaveQueueBetweenRestarts = true,
            SavedQueue = [first, first, " ", second, Path.Combine(_directory, "missing.mp3"), $" {first} "],
            FavoriteTracks = [first, first]
        };
        Assert.True(SettingsManager.Save(settings));

        var loaded = SettingsManager.Load();
        var queue = new PlaybackQueue();
        queue.LoadFrom(loaded.SavedQueue);
        Assert.Equal(1, queue.PruneMissing());
        Assert.Equal([first, first, second, first], queue.Items);
        Assert.Equal([first], loaded.FavoriteTracks);
    }

    [Fact]
    public void SavedQueue_IsDiscardedWhenPersistenceIsDisabled()
    {
        Assert.True(SettingsManager.Save(new AppSettings { SaveQueueBetweenRestarts = false, SavedQueue = ["a", "a"] }));
        Assert.Empty(SettingsManager.Load().SavedQueue);
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsSettings()
    {
        Assert.True(SettingsManager.Save(WithUserData("a.mp3")));

        Assert.True(SettingsManager.HasSavedSettingsFile);
        AppSettings loaded = SettingsManager.Load();
        Assert.Equal("#FF8800", loaded.AccentColorHex);
        Assert.Equal(new[] { "a.mp3" }, loaded.FavoriteTracks);
    }

    [Fact]
    public void Save_CreatesRecoveryBackupsNextToSettingsFile()
    {
        SettingsManager.Save(WithUserData("a.mp3"));

        Assert.True(File.Exists(Path.Combine(_directory, "settings.user-data-backup.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "settings.playlist-backup.json")));
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "settings-backups"), "settings_*.json"));
    }

    private string[] RecoveryGenerations() =>
        Directory.GetFiles(Path.Combine(_directory, "settings-backups"), "settings_*.json");

    [Fact]
    public void Save_DoesNotWriteAnotherRecoveryGenerationWithinTheBackupInterval()
    {
        SettingsManager.Save(WithUserData("a.mp3"));
        SettingsManager.Save(WithUserData("b.mp3"));

        Assert.Single(RecoveryGenerations());
        Assert.Equal(new[] { "b.mp3" }, SettingsManager.Load().FavoriteTracks);
    }

    [Fact]
    public void Save_WithForceBackupStoresTheLatestState()
    {
        SettingsManager.Save(WithUserData("a.mp3"));
        SettingsManager.Save(WithUserData("b.mp3"), forceBackup: true);

        Assert.Equal(2, RecoveryGenerations().Length);
        Assert.Contains("b.mp3", File.ReadAllText(Path.Combine(_directory, "settings.user-data-backup.json")));
    }

    [Fact]
    public void Save_DoesNotBackUpAnUnchangedSnapshotAgainEvenWhenForced()
    {
        SettingsManager.Save(WithUserData("a.mp3"));
        SettingsManager.Save(WithUserData("a.mp3"), forceBackup: true);

        Assert.Single(RecoveryGenerations());
    }

    [Fact]
    public void Save_WithoutUserDataDoesNotCreateRecoveryBackups()
    {
        SettingsManager.Save(new AppSettings());

        Assert.True(File.Exists(SettingsFile));
        Assert.False(Directory.Exists(Path.Combine(_directory, "settings-backups")));
    }

    [Fact]
    public void Save_LeavesNoTemporaryFilesBehind()
    {
        SettingsManager.Save(WithUserData("a.mp3"));
        SettingsManager.Save(WithUserData("b.mp3"));

        Assert.Empty(Directory.GetFiles(_directory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SaveAsync_WritesTheSameFileSaveWould()
    {
        await SettingsManager.SaveAsync(WithUserData("async.mp3"));

        AppSettings loaded = SettingsManager.Load();
        Assert.Equal(new[] { "async.mp3" }, loaded.FavoriteTracks);
    }

    [Fact]
    public async Task SaveIfChangedAsync_DoesNotWriteWhenNothingChangedSinceLoad()
    {
        AppSettings loaded = SettingsManager.Load();

        await SettingsManager.SaveIfChangedAsync(loaded);

        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public async Task SaveIfChangedAsync_WritesOnceAfterAChangeAndThenStaysQuiet()
    {
        AppSettings settings = SettingsManager.Load();
        settings.FavoriteTracks.Add("changed.mp3");

        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.True(File.Exists(SettingsFile));
        DateTime firstWrite = File.GetLastWriteTimeUtc(SettingsFile);
        string firstContent = File.ReadAllText(SettingsFile);

        File.SetLastWriteTimeUtc(SettingsFile, firstWrite.AddMinutes(-5));
        await SettingsManager.SaveIfChangedAsync(settings);

        Assert.Equal(firstContent, File.ReadAllText(SettingsFile));
        Assert.Equal(firstWrite.AddMinutes(-5), File.GetLastWriteTimeUtc(SettingsFile));
    }

    [Fact]
    public async Task SaveIfChangedAsync_DetectsEveryKindOfChangeAfterQuietChecks()
    {
        AppSettings settings = SettingsManager.Load();
        settings.FavoriteTracks.Add("a.mp3");
        await SettingsManager.SaveIfChangedAsync(settings);
        await SettingsManager.SaveIfChangedAsync(settings);

        // Крупные коллекции (отпечаток), счётчики (словарь) и обычные поля (лёгкий снимок) должны замечаться независимо.
        settings.FavoriteTracks[0] = "b.mp3";
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.Contains("b.mp3", File.ReadAllText(SettingsFile));

        settings.PlayCounts["b.mp3"] = 3;
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.Equal(3, SettingsManager.Load().PlayCounts["b.mp3"]);

        settings.PlayCounts["b.mp3"] = 4;
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.Equal(4, SettingsManager.Load().PlayCounts["b.mp3"]);

        settings.AccentColorHex = "#112233";
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.Equal("#112233", SettingsManager.Load().AccentColorHex);

        settings.SavedPlaylistFolders.Add(new SavedPlaylistFolder { DisplayName = "F", Tracks = { "t1.mp3" } });
        await SettingsManager.SaveIfChangedAsync(settings);
        settings.SavedPlaylistFolders[0].Tracks.Add("t2.mp3");
        await SettingsManager.SaveIfChangedAsync(settings);
        Assert.Equal(new[] { "t1.mp3", "t2.mp3" }, SettingsManager.Load().SavedPlaylistFolders[0].Tracks);
    }

    [Fact]
    public async Task SaveIfChangedAsync_RewritesAfterAnExplicitSaveWhenStateGoesBack()
    {
        AppSettings settings = SettingsManager.Load();
        settings.FavoriteTracks.Add("keep.mp3");
        await SettingsManager.SaveIfChangedAsync(settings);

        // Явное сохранение другого состояния, затем возврат в памяти к прежнему без Save: файл должен вернуться к текущему состоянию.
        settings.FavoriteTracks.Add("temporary.mp3");
        SettingsManager.Save(settings);
        settings.FavoriteTracks.RemoveAt(1);
        await SettingsManager.SaveIfChangedAsync(settings);

        Assert.Equal(new[] { "keep.mp3" }, SettingsManager.Load().FavoriteTracks);
    }

    [Fact]
    public void SaveLastObservedSnapshot_RewritesTheMostRecentlyObservedSettings()
    {
        SettingsManager.Save(WithUserData("last.mp3"));
        File.Delete(SettingsFile);

        SettingsManager.SaveLastObservedSnapshot();

        Assert.True(File.Exists(SettingsFile));
        Assert.Equal(new[] { "last.mp3" }, SettingsManager.Load().FavoriteTracks);
    }

    [Fact]
    public void SaveLastObservedSnapshot_DoesNothingBeforeAnythingWasObserved()
    {
        SettingsManager.SaveLastObservedSnapshot();

        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public void UseStorageDirectoryForTests_ResetsObservedStateBetweenTests()
    {
        SettingsManager.Save(WithUserData("first.mp3"));
        string other = Path.Combine(_directory, "other");
        Directory.CreateDirectory(other);

        SettingsManager.UseStorageDirectoryForTests(other);
        SettingsManager.SaveLastObservedSnapshot();

        Assert.False(File.Exists(Path.Combine(other, "settings.json")));
        Assert.False(SettingsManager.HasSavedSettingsFile);
    }

    // Следующие два теста идут по пути восстановления, который пишет предупреждение в обычный журнал приложения (Logger не подменяется).
    [Fact]
    public void Load_RestoresUserDataFromBackupWhenSettingsFileIsMissing()
    {
        SettingsManager.Save(WithUserData("kept.mp3"));
        File.Delete(SettingsFile);

        AppSettings loaded = SettingsManager.Load();

        Assert.Equal(new[] { "kept.mp3" }, loaded.FavoriteTracks);
        Assert.Equal("#FF8800", loaded.AccentColorHex);
    }

    [Fact]
    public void Load_RestoresUserDataFromBackupWhenSettingsFileIsCorrupt()
    {
        SettingsManager.Save(WithUserData("kept.mp3"));
        File.WriteAllText(SettingsFile, "{ \"AccentColorHex\": ");

        AppSettings loaded = SettingsManager.Load();

        Assert.Equal(new[] { "kept.mp3" }, loaded.FavoriteTracks);
    }

    [Fact]
    public void Save_AfterRestoreWritesAValidSettingsFileAgain()
    {
        SettingsManager.Save(WithUserData("kept.mp3"));
        File.WriteAllText(SettingsFile, "not json");
        AppSettings restored = SettingsManager.Load();

        Assert.True(SettingsManager.Save(restored));

        Assert.Equal(new[] { "kept.mp3" }, SettingsManager.Load().FavoriteTracks);
    }

    [Fact]
    public async Task SaveAsync_ConcurrentSavesLeaveTheLastStartedSnapshotOnDisk()
    {
        AppSettings settings = SettingsManager.Load();
        var saves = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            settings.PlayCounts["a.mp3"] = i;
            saves.Add(SettingsManager.SaveAsync(settings));
        }
        await Task.WhenAll(saves);

        Assert.Equal(19, SettingsManager.Load().PlayCounts["a.mp3"]);
    }

    [Fact]
    public async Task PlaybackPosition_RapidChangesKeepLastRequestWithoutShuffle()
    {
        string last = Path.Combine(_directory, "last.mp3");
        File.WriteAllText(last, "");
        var settings = WithUserData("first.mp3");
        settings.LastTrackPath = "first.mp3";
        settings.IsShuffleEnabled = false;
        SettingsManager.Save(settings);
        File.SetLastWriteTimeUtc(SettingsFile, DateTime.UtcNow.AddMinutes(-1));

        var pending = new List<Task>();
        for (int i = 0; i < 100; i++)
            pending.Add(SettingsManager.SavePlaybackPositionAsync(settings, "first.mp3", i));
        pending.Add(SettingsManager.SavePlaybackPositionAsync(settings, last, 7));
        pending.Add(SettingsManager.SavePlaybackPositionAsync(settings, last, double.NaN));
        Assert.Equal(last, settings.LastTrackPath);
        Assert.Equal(7, settings.LastPositionSeconds);
        await Task.WhenAll(pending);

        var restored = SettingsManager.Load();
        Assert.Equal(last, restored.LastTrackPath);
        Assert.Equal(7, restored.LastPositionSeconds);
        Assert.False(File.Exists(Path.Combine(_directory, "playback-position.json.tmp")));
    }

    [Fact]
    public void Load_AppliesNewerPlaybackPositionForTheSameTrack()
    {
        var saved = WithUserData("a.mp3");
        saved.LastTrackPath = "C:\\Music\\a.mp3";
        saved.LastPositionSeconds = 5;
        SettingsManager.Save(saved);

        // Позиция считается новее settings.json только по времени записи: на грубых часах файловой системы нужна пауза.
        System.Threading.Thread.Sleep(50);
        SettingsManager.SavePlaybackPosition("C:\\Music\\a.mp3", 42);

        Assert.Equal(42, SettingsManager.Load().LastPositionSeconds);
    }

    [Fact]
    public void Load_IgnoresPlaybackPositionOfAnotherTrack()
    {
        var saved = WithUserData("a.mp3");
        saved.LastTrackPath = "C:\\Music\\a.mp3";
        saved.LastPositionSeconds = 5;
        SettingsManager.Save(saved);

        SettingsManager.SavePlaybackPosition("C:\\Music\\b.mp3", 42);

        Assert.Equal(5, SettingsManager.Load().LastPositionSeconds);
    }

    [Fact]
    public void Load_UsesNewerTrackFromPlaybackPositionFile()
    {
        string newTrack = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lumisense-test-" + Guid.NewGuid().ToString("N") + ".mp3");
        System.IO.File.WriteAllBytes(newTrack, new byte[] { 0 });
        try
        {
            var saved = WithUserData("a.mp3");
            saved.LastTrackPath = "C:\\Music\\a.mp3";
            saved.LastPositionSeconds = 5;
            SettingsManager.Save(saved);

            System.Threading.Thread.Sleep(50);
            SettingsManager.SavePlaybackPosition(newTrack, 7);

            var loaded = SettingsManager.Load();
            Assert.Equal(newTrack, loaded.LastTrackPath);
            Assert.Equal(7, loaded.LastPositionSeconds);
        }
        finally
        {
            System.IO.File.Delete(newTrack);
        }
    }
}
