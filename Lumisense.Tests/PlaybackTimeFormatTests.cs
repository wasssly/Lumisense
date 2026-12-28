using System;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class PlaybackTimeFormatTests
{
    [Fact]
    public void AacDuration_CountsAdtsFramesWhenBitrateChangesAfterIntro()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.aac");
        try
        {
            // AAC-LC, 44.1 kHz. Короткие кадры в начале заставляли ATL 8.01 завышать длительность.
            using (var stream = System.IO.File.Create(path))
            {
                for (int i = 0; i < 432; i++)
                {
                    int length = i < 100 ? 13 : 300;
                    byte[] frame = new byte[length];
                    byte[] header = [0xff, 0xf1, 0x50, 0x80, (byte)(length >> 3), (byte)((length << 5) | 31), 0xfc];
                    header.CopyTo(frame, 0);
                    stream.Write(frame);
                }
            }

            Assert.InRange(new ATL.Track(path).DurationMs, 10030, 10032);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void CachedDuration_FullCacheStillCountsUncachedFiles()
    {
        var current = Enumerable.Range(0, PlaybackTimeFormat.MaxCachedDurations).ToDictionary(i => i.ToString(), _ => 1d);
        string file = System.IO.Path.GetTempFileName();
        try
        {
            Assert.Equal(42, PlaybackTimeFormat.CachedDuration(file, new Dictionary<string, double>(), current, _ => 42));
            Assert.Equal(PlaybackTimeFormat.MaxCachedDurations, current.Count);
        }
        finally
        {
            System.IO.File.Delete(file);
        }
    }

    [Fact]
    public void CachedDuration_ReusesOnlyUnchangedReadableFiles()
    {
        string file = System.IO.Path.GetTempFileName();
        try
        {
            var previous = new Dictionary<string, double>();
            var current = new Dictionary<string, double>();
            int reads = 0;
            double Read(string _) => ++reads;

            Assert.Equal(1, PlaybackTimeFormat.CachedDuration(file, previous, current, Read));
            Assert.Equal(1, PlaybackTimeFormat.CachedDuration(file, current, previous, Read));
            System.IO.File.WriteAllText(file, "changed");
            Assert.Equal(2, PlaybackTimeFormat.CachedDuration(file, previous, current, Read));
            System.IO.File.Delete(file);
            Assert.Equal(0, PlaybackTimeFormat.CachedDuration(file, current, previous, Read));
            Assert.Equal(2, reads);
        }
        finally
        {
            System.IO.File.Delete(file);
        }
    }

    [Fact]
    public void QueueDuration_CountsDuplicatesButReadsEachPathOnce()
    {
        int reads = 0;
        var (total, unknown) = PlaybackTimeFormat.QueueDuration(["a", "missing", "A", "bad", "missing"], path =>
        {
            reads++;
            return path switch { "a" => 75.5, "bad" => double.NaN, _ => 0 };
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, reads);
        Assert.Equal(TimeSpan.FromSeconds(151), total);
        Assert.Equal(3, unknown);
    }

    [Fact]
    public void QueueDuration_StopsWhenPopupCloses()
    {
        using var cts = new CancellationTokenSource();
        int reads = 0;
        Assert.Throws<OperationCanceledException>(() => PlaybackTimeFormat.QueueDuration(["a", "b"], _ =>
        {
            reads++;
            cts.Cancel();
            return 5;
        }, cts.Token));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65, "01:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(4500, "1:15:00")]
    [InlineData(90061, "25:01:01")]
    public void Format_KeepsHoursForLongTracks(int seconds, string expected)
    {
        Assert.Equal(expected, PlaybackTimeFormat.Format(TimeSpan.FromSeconds(seconds)));
    }
}
