using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class PlaybackQueueTests
{
    [Fact]
    public void ResumeCurrentAlbum_PreservesManualQueueAndDuplicates()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["x", "y", "x"]);
        int changes = 0;
        queue.Changed += () => changes++;

        Assert.True(queue.PrepareAlbum(["A", "B"], "a"));
        Assert.Equal(["x", "y", "x"], queue.Items);
        Assert.Equal(0, changes);
        Assert.False(queue.PrepareAlbum(["A", "B", "C"], "other"));
        Assert.Equal(["B", "C"], queue.Items);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void NewQueue_IsEmpty()
    {
        var queue = new PlaybackQueue();

        Assert.Equal(0, queue.Count);
        Assert.Null(queue.PeekNext());
    }

    [Fact]
    public void PlayNext_InsertsAtFront_PreservingGivenOrder()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "existing.mp3" });

        queue.PlayNext(new[] { "a.mp3", "b.mp3" });

        Assert.Equal(new[] { "a.mp3", "b.mp3", "existing.mp3" }, queue.Items);
    }

    [Fact]
    public void AddToEnd_AppendsInGivenOrder()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3" });

        queue.AddToEnd(new[] { "b.mp3", "c.mp3" });

        Assert.Equal(new[] { "a.mp3", "b.mp3", "c.mp3" }, queue.Items);
    }

    [Fact]
    public void PlayNext_WithEmptyList_DoesNotRaiseChanged()
    {
        var queue = new PlaybackQueue();
        int changedCount = 0;
        queue.Changed += () => changedCount++;

        queue.PlayNext(Array.Empty<string>());

        Assert.Equal(0, changedCount);
    }

    [Fact]
    public void PeekNext_DoesNotRemoveItem()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3" });

        string? peeked = queue.PeekNext();

        Assert.Equal("a.mp3", peeked);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void PopNext_RemovesAndReturnsFirstItem()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3", "b.mp3" });

        string? popped = queue.PopNext();

        Assert.Equal("a.mp3", popped);
        Assert.Equal(new[] { "b.mp3" }, queue.Items);
    }

    [Fact]
    public void PopNext_OnEmptyQueue_ReturnsNull()
    {
        var queue = new PlaybackQueue();

        Assert.Null(queue.PopNext());
    }

    [Fact]
    public void Remove_ByPath_RemovesMatchingItemCaseInsensitively()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3", "b.mp3" });

        bool removed = queue.Remove("B.MP3");

        Assert.True(removed);
        Assert.Equal(new[] { "a.mp3" }, queue.Items);
    }

    [Fact]
    public void Remove_UnknownPath_ReturnsFalseAndDoesNotChangeQueue()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3" });

        bool removed = queue.Remove("missing.mp3");

        Assert.False(removed);
        Assert.Equal(new[] { "a.mp3" }, queue.Items);
    }

    [Fact]
    public void RemoveAt_ValidIndex_RemovesItem()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3", "b.mp3" });

        queue.RemoveAt(0);

        Assert.Equal(new[] { "b.mp3" }, queue.Items);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void RemoveAt_OutOfRangeIndex_IsNoOp(int index)
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3" });

        queue.RemoveAt(index);

        Assert.Equal(new[] { "a.mp3" }, queue.Items);
    }

    [Fact]
    public void Clear_EmptiesQueue()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3", "b.mp3" });

        queue.Clear();

        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Clear_OnEmptyQueue_DoesNotRaiseChanged()
    {
        var queue = new PlaybackQueue();
        int changedCount = 0;
        queue.Changed += () => changedCount++;

        queue.Clear();

        Assert.Equal(0, changedCount);
    }

    [Fact]
    public void PruneMissing_RemovesFilesThatDoNotExistOnDisk()
    {
        string existingFile = Path.GetTempFileName();
        try
        {
            var queue = new PlaybackQueue();
            queue.AddToEnd(new[] { existingFile, "C:\\definitely\\missing\\track.mp3" });

            int removed = queue.PruneMissing();

            Assert.Equal(1, removed);
            Assert.Equal(new[] { existingFile }, queue.Items);
        }
        finally
        {
            File.Delete(existingFile);
        }
    }

    [Fact]
    public void SortByDisplayName_ReordersFuturePlaybackAlphabetically()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "C.mp3", "a.mp3", "B.mp3" });

        queue.SortByDisplayName(descending: false);

        Assert.Equal(new[] { "a.mp3", "B.mp3", "C.mp3" }, queue.Items);
    }

    [Fact]
    public void RestoreInsertionOrder_ReturnsOrderBeforeSorting()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "C.mp3", "a.mp3", "B.mp3" });
        queue.SortByDisplayName(descending: false);

        queue.RestoreInsertionOrder();

        Assert.Equal(new[] { "C.mp3", "a.mp3", "B.mp3" }, queue.Items);
    }

    [Fact]
    public void QueueRows_ReopeningAfterChangesUsesLatestOrderAndSearch()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["one.mp3", "two.mp3"]);
        Assert.Single(MainWindow.GetQueueRows(queue.Items, "one"));
        queue.PopNext();
        queue.PlayNext(["new-one.mp3"]);
        queue.AddToEnd(["another-one.flac"]);

        var rows = MainWindow.GetQueueRows(queue.Items, "ONE").ToList();

        Assert.Equal(["new-one", "another-one"], rows.Select(row => row.DisplayName));
        Assert.Equal([1, 3], rows.Select(row => row.Position));
    }

    [Fact]
    public void RemoveAt_FilteredDuplicateUsesOriginalQueuePosition()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["A", "B", "A", "C"]);
        var matches = MainWindow.GetQueueRows(queue.Items, "a").ToList();
        var selected = matches[1];

        queue.RemoveAt(selected.Position - 1, selected.FilePath);

        Assert.Equal(["A", "B", "C"], queue.Items);
    }

    [Fact]
    public void RemoveAt_StalePositionDoesNotRemoveAnotherTrack()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["A", "B", "C"]);
        queue.PopNext();

        queue.RemoveAt(1, "B");

        Assert.Equal(["B", "C"], queue.Items);
    }

    [Fact]
    public void RestoreInsertionOrder_KeepsPlayNextAheadAndAppendedTracksLast()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["B", "A"]);
        queue.SortByDisplayName(descending: false);
        queue.PlayNext(["X", "Y"]);
        queue.AddToEnd(["Z"]);
        queue.SortByDisplayName(descending: true);

        queue.RestoreInsertionOrder();

        Assert.Equal(["X", "Y", "B", "A", "Z"], queue.Items);
    }

    [Theory]
    [InlineData(0, "B,A,C")]
    [InlineData(1, "A,B,C")]
    public void RestoreInsertionOrder_RemembersWhichDuplicateWasRemoved(int index, string expected)
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["A", "B", "A", "C"]);
        queue.SortByDisplayName(descending: false);
        queue.RemoveAt(index);

        queue.RestoreInsertionOrder();

        Assert.Equal(expected.Split(','), queue.Items);
    }

    [Fact]
    public void RestoreInsertionOrder_DoesNotReusePositionsAfterQueueDrains()
    {
        var queue = new PlaybackQueue();
        queue.LoadFrom(["B", "A"]);
        queue.SortByDisplayName(descending: false);
        Assert.Equal("A", queue.PopNext());
        Assert.Equal("B", queue.PopNext());
        queue.AddToEnd(["X", "B"]);

        queue.RestoreInsertionOrder();

        Assert.Equal(["X", "B"], queue.Items);
    }

    [Fact]
    public void RestoreInsertionOrder_DoesNotResurrectRemovedOrMissingTracks()
    {
        string file = Path.GetTempFileName();
        try
        {
            var queue = new PlaybackQueue();
            queue.LoadFrom(["removed", "missing", file]);
            queue.SortByDisplayName(descending: false);
            Assert.True(queue.Remove("removed"));
            Assert.Equal(1, queue.PruneMissing());
            queue.AddToEnd(["removed", "missing"]);

            queue.RestoreInsertionOrder();

            Assert.Equal([file, "removed", "missing"], queue.Items);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void LoadFrom_ReplacesQueueContents()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "old.mp3" });

        queue.LoadFrom(new[] { "a.mp3", "b.mp3" });

        Assert.Equal(new[] { "a.mp3", "b.mp3" }, queue.Items);
    }

    [Fact]
    public void RemapPaths_RenamesQueuedTracks_KeepingOrder_AndRaisesChanged()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { @"C:\Music\old a.mp3", @"C:\Music\keep.mp3", @"C:\Music\old b.mp3" });
        int changed = 0;
        queue.Changed += () => changed++;
        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Music\old a.mp3"] = @"C:\Music\Artist - A.mp3",
            [@"C:\Music\old b.mp3"] = @"C:\Music\Artist - B.mp3",
        };

        queue.RemapPaths(path => renames.TryGetValue(path, out string? renamed) ? renamed : path);

        Assert.Equal(new[] { @"C:\Music\Artist - A.mp3", @"C:\Music\keep.mp3", @"C:\Music\Artist - B.mp3" }, queue.Items);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void RemapPaths_WithNothingToRename_DoesNotRaiseChanged()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "a.mp3", "b.mp3" });
        int changed = 0;
        queue.Changed += () => changed++;

        queue.RemapPaths(path => path);

        Assert.Equal(new[] { "a.mp3", "b.mp3" }, queue.Items);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void RemapPaths_AlsoFixesOrderRememberedBeforeSort()
    {
        var queue = new PlaybackQueue();
        queue.AddToEnd(new[] { "b.mp3", "a.mp3" });
        queue.SortByDisplayName(descending: false);

        queue.RemapPaths(path => path == "a.mp3" ? "renamed a.mp3" : path);
        queue.RestoreInsertionOrder();

        // Порядок добавления сохраняется, а переименованный трек не потерян.
        Assert.Equal(new[] { "b.mp3", "renamed a.mp3" }, queue.Items);
    }
}
