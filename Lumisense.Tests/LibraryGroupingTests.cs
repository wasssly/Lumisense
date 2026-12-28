using System.Collections.Concurrent;
using System.Linq;
using System.Windows.Threading;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class LibraryGroupingTests
{
    [Theory]
    [InlineData(440, 720, 800)]
    [InlineData(900, 900, 900)]
    public void LibraryBounds_KeepPlayerCenter(double width, double height, double expectedHeight)
    {
        var player = new System.Windows.Rect(960 - width / 2, 520 - height / 2, width, height);
        var bounds = MainWindow.LibraryBounds(player, new System.Windows.Rect(0, 0, 1920, 1040));
        Assert.Equal(new System.Windows.Rect(370, 520 - expectedHeight / 2, 1180, expectedHeight), bounds);
    }

    [Fact]
    public void LibraryBounds_FitSmallSecondaryMonitorAtScreenEdge()
    {
        var work = new System.Windows.Rect(-800, 40, 800, 540);
        var player = new System.Windows.Rect(-440, 110, 440, 720);
        Assert.Equal(work, MainWindow.LibraryBounds(player, work));
    }

    [Fact]
    public void FilterTiles_MatchesTrackAndAlbumNamesInBothArtistViews()
    {
        var artist = LibraryGrouping.Build([E("Performer", "Album", 2024, 1, "Song")]).Single();
        var tile = LibraryView.AlbumTile.ForArtist(artist);
        foreach (var mode in new[] { LibraryView.LibraryMode.Artists, LibraryView.LibraryMode.ArtistGrid })
        {
            foreach (string term in new[] { "SONG", "ALBUM", "performer" })
                Assert.Same(tile, Assert.Single(LibraryView.FilterTiles([tile], mode, null, LibrarySort.Artist,
                    term, null, null, CancellationToken.None)));
        }
    }

    [Fact]
    public void FilterTiles_UsesSnapshotsAndHonorsCancellation()
    {
        var artist = LibraryGrouping.Build([E("A", "A", 2024, 1, "One"), E("A", "B", 2024, 2, "Two")]).Single();
        var tiles = artist.Albums.Select(album => new LibraryView.AlbumTile(artist, album)).ToList();
        var plays = new Dictionary<LibraryView.AlbumTile, int> { [tiles[0]] = 0, [tiles[1]] = 3 };
        Assert.Same(tiles[1], Assert.Single(LibraryView.FilterTiles(tiles, LibraryView.LibraryMode.Frequent,
            null, LibrarySort.Plays, "", null, plays, CancellationToken.None)));
        Assert.Same(tiles[0], Assert.Single(LibraryView.FilterTiles(tiles, LibraryView.LibraryMode.Favorites,
            null, LibrarySort.Artist, "", [tiles[0].Album.Tracks[0].Path], null, CancellationToken.None)));
        Assert.Equal(tiles.AsEnumerable().Reverse(), LibraryView.FilterTiles(tiles.AsEnumerable().Reverse(),
            LibraryView.LibraryMode.Recent, null, LibrarySort.Artist, "", null, null, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() => LibraryView.FilterTiles(tiles, LibraryView.LibraryMode.Albums,
            null, LibrarySort.Artist, "absent", null, null, new CancellationToken(true)));
    }

    [Fact]
    public void Collaborations_AppearUnderEachPerformerButOnlyOnceInAlbum()
    {
        var duet = E("2chance, Джон Гарик", "ФСО", 2024, 1, "ФСО");
        var solo = E("2chance", "Другой", 2023, 1, "Соло");
        var artists = LibraryGrouping.Build([duet, solo]);
        Assert.Equal(2, artists.Count);
        Assert.Equal(2, artists.Single(a => a.Name == "2chance").TrackCount);
        var guest = artists.Single(a => a.Name == "Джон Гарик");
        Assert.Same(duet, Assert.Single(Assert.Single(guest.Albums).Tracks));
        Assert.Single(LibraryGrouping.BuildAlbums([duet]));
        Assert.Equal("2chance, Джон Гарик", duet.Artist);
    }

    [Fact]
    public void AlbumArtist_GroupsAlbumWithoutCreditingOtherTracksToGuest()
    {
        var first = E("A", "Album", 2024, 1, "A") with { Performer = "A; B, b" };
        var second = E("A", "Album", 2024, 2, "B");
        var albumArtist = Assert.Single(LibraryGrouping.BuildAlbums([first, second]));
        var album = Assert.Single(albumArtist.Albums);
        Assert.Equal(2, album.Tracks.Count);
        var tile = new LibraryView.AlbumTile(albumArtist, album);
        Assert.Single(LibraryView.FilterTiles([tile], LibraryView.LibraryMode.Albums, null, LibrarySort.Artist,
            "A; B", null, null, CancellationToken.None));
        var artists = LibraryGrouping.Build([first, second]);
        Assert.Equal(1, artists.Single(a => a.Name == "B").TrackCount);
        Assert.Equal(2, artists.Single(a => a.Name == "A").TrackCount);
    }

    [Theory]
    [InlineData("Cakeboy;Flipper Floyd", "Cakeboy, Flipper Floyd")]
    [InlineData("Tyler, The Creator; Guest;;", "Tyler, The Creator, Guest")]
    [InlineData("Tyler, The Creator", "Tyler, The Creator")]
    public void ArtistDisplay_FormatsOnlyTagSeparators(string artist, string expected) =>
        Assert.Equal(expected, ArtistCredits.ForDisplay(artist));

    [Fact]
    public void ArtistCredits_WavRoundTripPreservesNamesAndIgnoresStaleMarker()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{System.Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(44100, 16, 1)))
                writer.Write(new byte[4410], 0, 4410);

            var track = AtlTrackAccess.Open(path, readPictures: true);
            ArtistCredits.Write(track, "Тест, Друг;Guest", literalCommas: true);
            Assert.True(AtlTrackAccess.Save(track));
            var saved = AtlTrackAccess.Open(path);
            Assert.True(ArtistCredits.HasLiteralCommas(saved));
            Assert.Equal(["Тест, Друг", "Guest"], ArtistCredits.Split(saved.Artist, true).ToArray());
            Assert.True(TrackMetadataCache.GetOrRead(path)?.LiteralCommas);

            saved.Artist = "A, B";
            Assert.False(ArtistCredits.HasLiteralCommas(saved));
            ArtistCredits.Write(saved, "Тест, Друг;Guest", literalCommas: false);
            Assert.False(ArtistCredits.HasLiteralCommas(saved));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void LiteralComma_IsPreservedInBothArtistViewsAndStatistics()
    {
        var artist = ArtistCredits.Join([" Tyler, The Creator ", "Guest", "", "guest"]);
        Assert.Equal("Tyler, The Creator;Guest", artist);
        var track = E(artist, "Album", 2024, 1, "Song") with { LiteralCommas = true };
        var artists = LibraryGrouping.Build([track]);
        Assert.Equal(2, artists.Count);
        Assert.Contains(artists, entry => entry.Name == "Tyler, The Creator");
        var totals = StatisticsWindow.ArtistTotals([(artist, 3, true), ("Guest", 2, false)]);
        Assert.Equal(new[] { ("Guest", 5), ("Tyler, The Creator", 3) }, totals.ToArray());
    }

    [Fact]
    public void Statistics_CreditsEachDistinctPerformerOncePerPlay()
    {
        var totals = StatisticsWindow.ArtistTotals([("A, B; b", 4, false), ("A", 2, false), ("AC/DC", 1, false)]);
        Assert.Equal(new[] { ("A", 6), ("B", 4), ("AC/DC", 1) }, totals.ToArray());
    }

    private static LibraryEntry E(string artist, string album, int year, int number, string title) =>
        new($"c:\\{title}.mp3", artist, album, year, number, title);

    [Theory]
    [InlineData(0, 192, 1)]
    [InlineData(620, 192, 3)]
    [InlineData(940, 192, 5)]
    [InlineData(940, 144, 6)]
    [InlineData(940, 264, 3)]
    public void AlbumGrid_FitsWholeColumnsToViewport(double width, int slot, int expected)
    {
        Assert.Equal(expected, LibraryView.ColumnsFor(width, slot));
    }

    [Theory]
    [InlineData(144, -120, 144)]
    [InlineData(192, 120, 216)]
    [InlineData(264, 120, 264)]
    [InlineData(192, -240, 168)]
    public void AlbumGrid_ZoomIsBounded(int slot, int delta, int expected)
    {
        Assert.Equal(expected, LibraryView.ZoomSlot(slot, delta));
    }

    [Fact]
    public void ContinueListening_UsesMostRecentTrackPerAlbumAndSkipsMissingPaths()
    {
        var artist = Assert.Single(LibraryGrouping.Build([
            E("Band", "First", 2021, 1, "A"), E("Band", "First", 2021, 2, "B"),
            E("Band", "First", 2021, 3, "C"), E("Band", "Second", 2022, 1, "D")]));
        var first = new LibraryView.AlbumTile(artist, artist.Albums[0]);
        var second = new LibraryView.AlbumTile(artist, artist.Albums[1]);
        var lookup = new Dictionary<string, LibraryView.AlbumTile>(PlaylistPaths.Comparer)
        {
            [@"c:\A.mp3"] = first, [@"c:\B.mp3"] = first, [@"c:\D.mp3"] = second
        };
        var session = new ShuffleSession(new Random(1));
        foreach (var path in new[] { @"c:\A.mp3", @"c:\D.mp3", @"C:\b.mp3", "removed.mp3" })
            session.MarkPlayed(path);

        Assert.Equal([first, second], LibraryView.RecentAlbums(session.RecentPlayed, lookup));
        Assert.Equal([@"c:\B.mp3", @"c:\C.mp3"], first.ContinueFrom(@"C:\b.mp3"));
        Assert.Equal(3, first.ContinueFrom("removed.mp3").Count);
        Assert.Empty(LibraryView.RecentAlbums([], lookup));
    }

    [Fact]
    public void AlbumBadge_PauseStopsAnimationAndChangingAlbumClearsIndicator()
    {
        var artist = Assert.Single(LibraryGrouping.Build([E("Band", "Album", 2020, 1, "A")]));
        var tile = new LibraryView.AlbumTile(artist, artist.Albums[0]);
        tile.SetPlayback(true, true);
        Assert.True(tile.Animate);
        tile.SetPlayback(true, false);
        Assert.True(tile.IsCurrent);
        Assert.False(tile.Animate);
        tile.SetPlayback(false, false);
        Assert.False(tile.IsCurrent);
    }

    [Fact]
    public void PruneEntryCache_RemovesMissingAndRenamedFiles()
    {
        var kept = E("Band", "Album", 2020, 1, "Song");
        var old = E("Band", "Album", 2020, 2, "Old");
        var cache = new ConcurrentDictionary<string, (long, long, LibraryEntry)>(PlaylistPaths.Comparer);
        cache[old.Path] = (1, 1, old);
        cache[kept.Path] = (2, 2, kept);

        LibraryView.PruneEntryCache(cache, [kept with { Path = kept.Path.ToUpperInvariant() }]);

        Assert.Equal(kept, Assert.Single(cache).Value.Item3);
    }

    [Fact]
    public void SearchDelay_CoalescesTypingClearsImmediatelyAndCancelsOnClose() => StaThread.Run(() =>
    {
        var frame = new DispatcherFrame();
        int calls = 0;
        var search = new LibraryView.SearchDelay(() => calls++);
        search.Schedule("a");
        search.Schedule("ab");
        Assert.Equal(0, calls);
        search.Schedule("");
        Assert.Equal(1, calls);
        search.Schedule("closed");
        search.Cancel();

        var active = new LibraryView.SearchDelay(() =>
        {
            calls++;
            frame.Continue = false;
        });
        active.Schedule("x");
        active.Schedule("xy");
        Assert.Equal(1, calls);

        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timeout.Tick += (_, _) => frame.Continue = false;
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        Assert.Equal(2, calls);
    });

    [Fact]
    public void Build_GroupsByArtistAndAlbumIgnoringCase_AndOrdersTracksByNumber()
    {
        var artists = LibraryGrouping.Build(new[]
        {
            E("Band", "Album", 2001, 2, "B"),
            E("band", "album", 2001, 1, "A"),
            E("Band", "Album", 2001, 0, "Z")
        });

        var artist = Assert.Single(artists);
        var album = Assert.Single(artist.Albums);
        Assert.Equal(new[] { "A", "B", "Z" }, album.Tracks.Select(track => track.Title));
    }

    [Fact]
    public void Build_PutsUnknownArtistAndUntitledAlbumLast()
    {
        var artists = LibraryGrouping.Build(new[]
        {
            E("", "X", 0, 1, "t1"),
            E("Zed", "", 0, 1, "t2"),
            E("Zed", "Old", 1999, 1, "t3"),
            E("Abe", "A", 2010, 1, "t4")
        });

        Assert.Equal(new[] { "Abe", "Zed", "" }, artists.Select(artist => artist.Name));
        Assert.Equal(new[] { "Old", "" }, artists[1].Albums.Select(album => album.Name));
    }

    private static string[] Sorted(LibrarySort sort, params (string Artist, string Album, int Year, int Plays)[] albums) =>
        LibrarySorter.Sort(albums, sort, a => a.Artist, a => a.Album, a => a.Year, a => a.Plays)
            .Select(a => a.Album).ToArray();

    [Fact]
    public void Sort_ByYear_PutsNewestFirstAndUnknownYearLast()
    {
        Assert.Equal(new[] { "New", "Old", "NoYear" },
            Sorted(LibrarySort.YearNewest, ("A", "Old", 1999, 0), ("A", "NoYear", 0, 0), ("A", "New", 2020, 0)));
    }

    [Fact]
    public void Sort_ByPlays_PutsMostPlayedFirst()
    {
        Assert.Equal(new[] { "Hot", "Cold" },
            Sorted(LibrarySort.Plays, ("A", "Cold", 2000, 1), ("A", "Hot", 2000, 50)));
    }

    [Fact]
    public void Sort_ByArtist_PutsUnknownArtistLast()
    {
        Assert.Equal(new[] { "X", "Y" },
            Sorted(LibrarySort.Artist, ("", "Y", 0, 0), ("Abe", "X", 0, 0)));
    }
}
