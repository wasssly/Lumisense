using System;
using System.Collections.Generic;
using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class ShuffleSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecentTracks_ExcludePausedSelectionAcrossRestarts(bool shuffle)
    {
        var session = new ShuffleSession(new Random(1));
        session.SetEnabled(shuffle);
        session.MarkPlayed("first");
        session.MarkPlayed("second");
        session.MarkPlayed("FIRST");
        session.StartStandardSession("paused");
        session.CommitShown("paused");
        var settings = new AppSettings { IsShuffleEnabled = shuffle };
        session.PersistTo(settings);

        var restored = new ShuffleSession(new Random(1));
        restored.RestoreFrom(settings, ["first", "second", "paused"], "paused");
        Assert.Equal(["second", "FIRST"], restored.RecentPlayed);
        restored.MarkPlayed("paused");
        Assert.Equal(["second", "FIRST", "paused"], restored.RecentPlayed);
    }

    [Fact]
    public void RecentTracks_SanitizeSavedPathsAndKeepNewestEntries()
    {
        var settings = new AppSettings { RecentPlayedTracks = [.. Enumerable.Range(0, 2100).Select(n => n.ToString()), " ", "A", "a"] };
        var session = CreateEnabled();
        session.RestoreFrom(settings, [], null);
        Assert.Equal(2000, session.RecentPlayed.Count);
        Assert.Equal("101", session.RecentPlayed[0]);
        Assert.Equal("a", session.RecentPlayed[^1]);
    }

    [Fact]
    public void ClearRecentPlayed_KeepsRoundAndDoesNotRestoreTrackAtEndOfPlayback()
    {
        var session = CreateEnabled();
        session.MarkPlayed("first");
        session.MarkPlayed("second");
        session.ClearRecentPlayed();
        session.MarkPlayedInRound("second");

        Assert.Empty(session.RecentPlayed);
        Assert.True(session.HasPlayedAll(["first", "second"]));
        session.MarkPlayed("third");
        Assert.Equal(["third"], session.RecentPlayed);
    }

    private static ShuffleSession CreateEnabled(int seed = 42)
    {
        var session = new ShuffleSession(new Random(seed));
        session.SetEnabled(true);
        return session;
    }

    // Состояние истории и мешка наружу не видно, поэтому читаем его через PersistTo.
    private static AppSettings Persist(ShuffleSession session)
    {
        var settings = new AppSettings();
        session.PersistTo(settings);
        return settings;
    }

    private static ShuffleSession RestoreWithHistory(string[] history, int index, params string[] active)
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = true,
            ShuffleHistory = history.ToList(),
            ShuffleHistoryIndex = index
        };
        session.RestoreFrom(settings, active.ToHashSet(), lastTrackPath: null);
        return session;
    }

    [Fact]
    public void PlanNext_RepeatedPreparationThenManualNextDoesNotSkipATrack()
    {
        var session = RestoreWithHistory(["a", "b", "c"], 0, "a", "b", "c");
        List<string> active = ["a", "b", "c"];

        Assert.Equal("b", session.PlanNext(active, "a"));
        Assert.Equal("b", session.PlanNext(active, "a"));
        Assert.Equal(0, Persist(session).ShuffleHistoryIndex);
        Assert.Equal("b", session.GetHistoryTrack(1, active, "a"));
        session.CommitPlannedNext("b");
        Assert.Equal(1, Persist(session).ShuffleHistoryIndex);
    }

    [Fact]
    public void PlanNext_NewTrackAdvancesOnlyOnActualSwitch()
    {
        var session = CreateEnabled();
        List<string> active = ["a", "b", "c"];
        var next = session.PlanNext(active, "a");
        Assert.NotNull(next);
        Assert.Equal(next, session.PlanNext(active, "a"));
        Assert.Equal(0, Persist(session).ShuffleHistoryIndex);

        session.CommitPlannedNext(next);
        session.CommitShown(next);

        Assert.Equal(1, Persist(session).ShuffleHistoryIndex);
        Assert.Equal("a", session.GetHistoryTrack(-1, active, next));
    }

    [Fact]
    public void PlanNext_RejectsStalePreparationAfterTrackDisappears()
    {
        var session = RestoreWithHistory(["a", "b"], 0, "a", "b", "c");
        Assert.Equal("b", session.PlanNext(["a", "b", "c"], "a"));
        Assert.Equal("c", session.PlanNext(["a", "c"], "a"));
        session.CommitPlannedNext("b");

        Assert.False(session.IsPlannedNext("b"));
        Assert.True(session.IsPlannedNext("c"));
        Assert.Equal(0, Persist(session).ShuffleHistoryIndex);
        Assert.Null(session.PlanNext([], "a"));
    }

    [Fact]
    public void HasPlayedAll_CountsCurrentForGaplessWithoutMarkingItPlayed()
    {
        var session = CreateEnabled();
        session.MarkPlayed("a");
        Assert.False(session.HasPlayedAll(["a", "b", "c"], "B"));
        Assert.True(session.HasPlayedAll(["a", "b"], "B"));
        Assert.False(session.HasPlayedAll(["a", "b"]));
    }

    [Fact]
    public void RemapPaths_KeepsHistoryAndRenamesEntries()
    {
        var session = RestoreWithHistory(new[] { "a", "b", "c" }, 1, "a", "b", "c", "d");

        session.RemapPaths(path => path == "b" ? "b2" : path);

        var settings = Persist(session);
        Assert.Equal(new[] { "a", "b2", "c" }, settings.ShuffleHistory);
        Assert.Equal(1, settings.ShuffleHistoryIndex);
        Assert.DoesNotContain("b", settings.ShuffleBag);
    }

    [Fact]
    public void SetEnabled_TogglesIsEnabled()
    {
        var session = new ShuffleSession(new Random(1));
        Assert.False(session.IsEnabled);

        session.SetEnabled(true);
        Assert.True(session.IsEnabled);

        session.SetEnabled(false);
        Assert.False(session.IsEnabled);
    }

    [Fact]
    public void GetRandom_ThrowsWhenThereAreNoActiveTracks()
    {
        var session = CreateEnabled();

        Assert.Throws<InvalidOperationException>(() => session.GetRandom(new List<string>(), null));
    }

    [Fact]
    public void GetRandom_ReturnsTheOnlyActiveTrack()
    {
        var session = CreateEnabled();

        Assert.Equal("a.mp3", session.GetRandom(new List<string> { "a.mp3" }, "a.mp3"));
    }

    [Fact]
    public void StartStandardSession_SeedsHistoryWithCurrentTrackAndKeepsTheRestOfTheDeck()
    {
        var session = RestoreWithHistory(new[] { "a.mp3" }, 0, "a.mp3", "b.mp3", "c.mp3");
        var withBag = new AppSettings { IsShuffleEnabled = true, ShuffleBag = new List<string> { "b.mp3", "c.mp3" } };
        session.RestoreFrom(withBag, new HashSet<string> { "a.mp3", "b.mp3", "c.mp3" }, null);

        session.StartStandardSession("c.mp3");
        AppSettings settings = Persist(session);

        Assert.Equal(new[] { "c.mp3" }, settings.ShuffleHistory);
        Assert.Equal(0, settings.ShuffleHistoryIndex);
        Assert.Equal(new[] { "b.mp3" }, settings.ShuffleBag);
    }

    private static List<string> Tracks(string prefix, int count) =>
        Enumerable.Range(0, count).Select(i => $"{prefix}{i}.mp3").ToList();

    // Как навигация в плеере: сначала уже спланированная история, затем новый трек из колоды.
    private static string Advance(ShuffleSession session, List<string> active, string current)
    {
        string next = session.GetHistoryTrack(1, active, current) ?? session.AppendNew(active, current);
        session.MarkPlayed(next);
        session.CommitShown(next);
        return next;
    }

    [Fact]
    public void StartStandardSession_ReturnsTracksDealtAheadForPreviewToTheDeck()
    {
        var session = CreateEnabled();
        var active = Tracks("t", 30);
        session.PlanNeighbors(active, active[0], 2);
        string[] dealt = { session.PeekNeighbor(active[0], 1)!, session.PeekNeighbor(active[0], 2)! };

        string manual = active.First(path => path != active[0] && !dealt.Contains(path));
        session.StartStandardSession(manual);

        // Выданные наперёд, но не сыгранные треки не теряются: иначе круг кончился бы раньше и сыгранные треки вернулись.
        List<string> bag = Persist(session).ShuffleBag;
        Assert.All(dealt, path => Assert.Contains(path, bag));
        Assert.DoesNotContain(manual, bag);
    }

    [Fact]
    public void ManualSelection_InTheMiddleOfARound_DoesNotBringBackPlayedTracks()
    {
        var session = CreateEnabled();
        var active = Tracks("t", 40);
        var played = new List<string> { active[0] };
        session.StartStandardSession(active[0]);
        session.MarkPlayed(active[0]);
        string current = active[0];
        for (int i = 0; i < 14; i++)
        {
            current = Advance(session, active, current);
            played.Add(current);
        }

        current = active.Except(played).First();
        session.StartStandardSession(current);
        session.MarkPlayed(current);
        played.Add(current);

        while (played.Count < active.Count)
        {
            current = Advance(session, active, current);
            played.Add(current);
        }

        Assert.Equal(active.Count, played.Distinct().Count());
    }

    [Fact]
    public void FirstManualTrack_DoesNotPlayAgainInTheSameRound()
    {
        var session = CreateEnabled();
        var active = Tracks("t", 25);
        session.StartStandardSession(active[7]);
        session.MarkPlayed(active[7]);

        string current = active[7];
        var played = new List<string> { current };
        while (played.Count < active.Count)
        {
            current = Advance(session, active, current);
            played.Add(current);
        }

        Assert.Equal(active.Count, played.Distinct().Count());
    }

    [Fact]
    public void NewFolder_JoinsTheRemainderOfTheCurrentRound()
    {
        var session = CreateEnabled();
        var first = Tracks("a", 20);
        var all = first.Concat(Tracks("b", 8)).ToList();
        session.StartStandardSession(first[0]);
        session.MarkPlayed(first[0]);
        string current = Advance(session, first, first[0]);
        var played = new List<string> { first[0], current };

        // Добавили папку на середине круга: её треки играют в нём же, ни один трек не повторяется до конца круга.
        while (played.Count < all.Count)
        {
            current = Advance(session, all, current);
            played.Add(current);
        }

        Assert.Equal(all.Count, played.Distinct().Count());
    }

    [Fact]
    public void DisabledFolder_ReturnsOnlyItsUnplayedTracksWhenEnabledAgain()
    {
        var session = CreateEnabled();
        var all = Tracks("a", 12).Concat(Tracks("b", 12)).ToList();
        var onlyA = all.Where(path => path.StartsWith("a", StringComparison.Ordinal)).ToList();
        session.StartStandardSession(all[0]);
        session.MarkPlayed(all[0]);
        string current = Advance(session, all, all[0]);
        var played = new List<string> { all[0], current };

        // Папка b выключена на несколько треков и включена снова: круг не начинается заново.
        for (int i = 0; i < 4; i++)
        {
            current = Advance(session, onlyA, current);
            played.Add(current);
        }

        while (played.Count < all.Count)
        {
            current = Advance(session, all, current);
            played.Add(current);
        }

        Assert.Equal(all.Count, played.Distinct().Count());
    }

    [Fact]
    public void PlanningStepsBack_DoesNotTakeTracksFromTheForwardDeck()
    {
        var session = CreateEnabled();
        var active = Tracks("t", 20);
        session.StartStandardSession(active[0]);
        session.MarkPlayed(active[0]);
        string current = active[0];
        var forward = new List<string> { current };
        for (int i = 0; i < 12; i++)
        {
            session.PlanNeighbors(active, current, 2);
            current = Advance(session, active, current);
            forward.Add(current);
        }

        Assert.Equal(forward.Count, forward.Distinct().Count());
    }

    [Fact]
    public void StartStandardSession_DoesNothingWhenShuffleIsDisabled()
    {
        var disabled = new ShuffleSession(new Random(1));
        disabled.StartStandardSession("a.mp3");
        // Выключенный shuffle PersistTo всё равно очищает, поэтому включаем и смотрим, что истории нет.
        disabled.SetEnabled(true);
        Assert.Empty(Persist(disabled).ShuffleHistory);
    }

    [Fact]
    public void GetHistoryTrack_SeedsEmptyHistoryWithCurrentTrackAndHasNowhereToGo()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a.mp3", "b.mp3" };

        Assert.Null(session.GetHistoryTrack(-1, active, "a.mp3"));
        Assert.Null(session.GetHistoryTrack(1, active, "a.mp3"));

        AppSettings settings = Persist(session);
        Assert.Equal(new[] { "a.mp3" }, settings.ShuffleHistory);
        Assert.Equal(0, settings.ShuffleHistoryIndex);
    }

    [Fact]
    public void GetHistoryTrack_WithoutCurrentTrackAndHistoryReturnsNull()
    {
        var session = CreateEnabled();

        Assert.Null(session.GetHistoryTrack(-1, new List<string> { "a.mp3" }, null));
        Assert.Empty(Persist(session).ShuffleHistory);
    }

    [Fact]
    public void AppendNew_DoesNotRepeatCurrentTrackAndRecordsTheStep()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var session = CreateEnabled(seed);
            var active = new List<string> { "a.mp3", "b.mp3", "c.mp3" };

            string next = session.AppendNew(active, "a.mp3");

            Assert.NotEqual("a.mp3", next, StringComparer.OrdinalIgnoreCase);
            AppSettings settings = Persist(session);
            Assert.Equal(new[] { "a.mp3", next }, settings.ShuffleHistory);
            Assert.Equal(1, settings.ShuffleHistoryIndex);
        }
    }

    [Fact]
    public void PrependNew_InsertsBeforeCurrentTrackAndPointsAtIt()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var session = CreateEnabled(seed);
            var active = new List<string> { "a.mp3", "b.mp3", "c.mp3" };

            string previous = session.PrependNew(active, "a.mp3");

            Assert.NotEqual("a.mp3", previous, StringComparer.OrdinalIgnoreCase);
            AppSettings settings = Persist(session);
            Assert.Equal(new[] { previous, "a.mp3" }, settings.ShuffleHistory);
            Assert.Equal(0, settings.ShuffleHistoryIndex);
        }
    }

    [Fact]
    public void GetHistoryTrack_WalksBackAndForwardThroughAppendedTracks()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a.mp3", "b.mp3", "c.mp3" };
        string first = session.AppendNew(active, "a.mp3");
        string second = session.AppendNew(active, first);

        Assert.Equal(first, session.GetHistoryTrack(-1, active, second));
        Assert.Equal("a.mp3", session.GetHistoryTrack(-1, active, first));
        Assert.Null(session.GetHistoryTrack(-1, active, "a.mp3"));
        Assert.Equal(first, session.GetHistoryTrack(1, active, "a.mp3"));
        Assert.Equal(second, session.GetHistoryTrack(1, active, first));
        Assert.Null(session.GetHistoryTrack(1, active, second));
    }

    [Fact]
    public void GetHistoryTrack_BackwardStepOntoRemovedTrackDropsItAndEverythingBeforeIt()
    {
        var session = RestoreWithHistory(new[] { "a.mp3", "b.mp3", "c.mp3" }, 2, "a.mp3", "b.mp3", "c.mp3");
        var activeWithoutB = new List<string> { "a.mp3", "c.mp3" };

        Assert.Null(session.GetHistoryTrack(-1, activeWithoutB, "c.mp3"));

        AppSettings settings = Persist(session);
        Assert.Equal(new[] { "c.mp3" }, settings.ShuffleHistory);
        Assert.Equal(0, settings.ShuffleHistoryIndex);
    }

    [Fact]
    public void GetHistoryTrack_ForwardStepOntoRemovedTrackDropsItAndEverythingAfterIt()
    {
        var session = RestoreWithHistory(new[] { "a.mp3", "b.mp3", "c.mp3" }, 0, "a.mp3", "b.mp3", "c.mp3");
        var activeWithoutB = new List<string> { "a.mp3", "c.mp3" };

        Assert.Null(session.GetHistoryTrack(1, activeWithoutB, "a.mp3"));

        AppSettings settings = Persist(session);
        Assert.Equal(new[] { "a.mp3" }, settings.ShuffleHistory);
        Assert.Equal(0, settings.ShuffleHistoryIndex);
    }

    [Fact]
    public void Reset_ClearsHistoryAndBagButKeepsShuffleEnabled()
    {
        var session = RestoreWithHistory(new[] { "a.mp3", "b.mp3" }, 1, "a.mp3", "b.mp3");

        session.Reset();

        Assert.True(session.IsEnabled);
        AppSettings settings = Persist(session);
        Assert.Empty(settings.ShuffleHistory);
        Assert.Equal(-1, settings.ShuffleHistoryIndex);
        Assert.Empty(settings.ShuffleBag);
    }

    [Fact]
    public void PersistTo_WritesEmptyStateWhenShuffleIsDisabled()
    {
        var session = RestoreWithHistory(new[] { "a.mp3", "b.mp3" }, 1, "a.mp3", "b.mp3");
        session.SetEnabled(false);
        var settings = new AppSettings
        {
            ShuffleHistory = new List<string> { "stale.mp3" },
            ShuffleHistoryIndex = 5,
            ShuffleBag = new List<string> { "stale.mp3" }
        };

        session.PersistTo(settings);

        Assert.Empty(settings.ShuffleHistory);
        Assert.Equal(-1, settings.ShuffleHistoryIndex);
        Assert.Empty(settings.ShuffleBag);
    }

    [Fact]
    public void PersistTo_KeepsOnlyTheLast512HistoryEntriesAndShiftsTheIndex()
    {
        var session = CreateEnabled();
        var active = Enumerable.Range(0, 600).Select(i => $"t{i}.mp3").ToList();
        string current = active[0];
        string last = current;
        for (int i = 0; i < 600; i++)
            last = session.AppendNew(active, last);

        AppSettings settings = Persist(session);

        Assert.Equal(512, settings.ShuffleHistory.Count);
        Assert.Equal(last, settings.ShuffleHistory[^1]);
        Assert.Equal(511, settings.ShuffleHistoryIndex);
        Assert.True(settings.ShuffleBag.Count <= 512);
    }

    [Fact]
    public void PersistTo_KeepsTheWholeBagOfALargePlaylist()
    {
        var session = CreateEnabled();
        var active = Enumerable.Range(0, 1500).Select(i => $"t{i}.mp3").ToList();
        string last = session.AppendNew(active, active[0]);
        for (int i = 0; i < 9; i++)
            last = session.AppendNew(active, last);

        // Колода круга не обрезается до 512: иначе после перезапуска круг кончался бы раньше, а сыгранные треки возвращались.
        Assert.Equal(1500 - 10, Persist(session).ShuffleBag.Count);
    }

    [Fact]
    public void RecentlyPlayedTracks_GoToTheEndOfTheNextDeckAfterManualSelection()
    {
        var session = CreateEnabled();
        var active = Enumerable.Range(0, 40).Select(i => $"t{i}.mp3").ToList();
        foreach (string path in active.Take(20))
            session.MarkPlayed(path);

        // Ручной выбор строки начинает новую колоду, но только что игравшие треки в ней не стоят первыми.
        session.StartStandardSession(active[19]);
        for (int i = 0; i < 15; i++)
        {
            string next = session.GetNext(active, active[39]);
            Assert.DoesNotContain(next, active.Take(20));
        }
    }

    [Fact]
    public void RestoreFrom_RestoresNothingWhenShuffleWasDisabledInSettings()
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = false,
            ShuffleHistory = new List<string> { "a.mp3" },
            ShuffleHistoryIndex = 0,
            ShuffleBag = new List<string> { "a.mp3" }
        };

        session.RestoreFrom(settings, new HashSet<string> { "a.mp3" }, null);

        Assert.Empty(Persist(session).ShuffleHistory);
    }

    [Fact]
    public void RestoreFrom_RestoresNothingWhenThereAreNoActiveTracks()
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = true,
            ShuffleHistory = new List<string> { "a.mp3" },
            ShuffleHistoryIndex = 0
        };

        session.RestoreFrom(settings, new HashSet<string>(), null);

        Assert.Empty(Persist(session).ShuffleHistory);
    }

    [Fact]
    public void RestoreFrom_DropsBlankAndInactivePathsFromHistoryAndBag()
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = true,
            ShuffleHistory = new List<string> { "a.mp3", "", "gone.mp3", "  ", "b.mp3" },
            ShuffleHistoryIndex = 4,
            ShuffleBag = new List<string> { "gone.mp3", "c.mp3", "", "b.mp3" }
        };

        session.RestoreFrom(settings, new HashSet<string> { "a.mp3", "b.mp3", "c.mp3" }, null);

        AppSettings restored = Persist(session);
        Assert.Equal(new[] { "a.mp3", "b.mp3" }, restored.ShuffleHistory);
        Assert.Equal(new[] { "c.mp3", "b.mp3" }, restored.ShuffleBag);
    }

    [Theory]
    [InlineData(99, 2)]
    [InlineData(-1, 0)]
    [InlineData(1, 1)]
    public void RestoreFrom_ClampsSavedHistoryIndex(int savedIndex, int expectedIndex)
    {
        var session = RestoreWithHistory(new[] { "a.mp3", "b.mp3", "c.mp3" }, savedIndex, "a.mp3", "b.mp3", "c.mp3");

        Assert.Equal(expectedIndex, Persist(session).ShuffleHistoryIndex);
    }

    [Fact]
    public void RestoreFrom_PointsAtTheLastOccurrenceOfTheLastPlayedTrackIgnoringCase()
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = true,
            ShuffleHistory = new List<string> { "a.mp3", "b.mp3", "a.mp3", "c.mp3" },
            ShuffleHistoryIndex = 3
        };

        session.RestoreFrom(settings, new HashSet<string> { "a.mp3", "b.mp3", "c.mp3" }, "A.MP3");

        Assert.Equal(2, Persist(session).ShuffleHistoryIndex);
    }

    [Fact]
    public void RestoreFrom_RemovesCaseInsensitiveDuplicatesFromBag()
    {
        var session = CreateEnabled();
        var settings = new AppSettings
        {
            IsShuffleEnabled = true,
            ShuffleHistory = new List<string> { "a.mp3" },
            ShuffleBag = new List<string> { "b.mp3", "B.mp3", "c.mp3" }
        };

        session.RestoreFrom(settings, new HashSet<string> { "a.mp3", "b.mp3", "B.mp3", "c.mp3" }, null);

        Assert.Equal(new[] { "b.mp3", "c.mp3" }, Persist(session).ShuffleBag);
    }

    [Fact]
    public void RestoreFrom_DiscardsPreviousSessionState()
    {
        var session = RestoreWithHistory(new[] { "old1.mp3", "old2.mp3" }, 1, "old1.mp3", "old2.mp3");
        var settings = new AppSettings { IsShuffleEnabled = true, ShuffleHistory = new List<string> { "new.mp3" }, ShuffleHistoryIndex = 0 };

        session.RestoreFrom(settings, new HashSet<string> { "new.mp3" }, null);

        Assert.Equal(new[] { "new.mp3" }, Persist(session).ShuffleHistory);
    }

    [Fact]
    public void PlanNeighbors_AddsKnownNeighborsOnBothSidesAndKeepsPosition()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a", "b", "c", "d" };

        session.PlanNeighbors(active, "b", 1);

        string? next = session.PeekNeighbor("b", 1);
        string? previous = session.PeekNeighbor("b", -1);
        Assert.NotNull(next);
        Assert.NotNull(previous);
        Assert.NotEqual("b", next);
        Assert.NotEqual("b", previous);
        Assert.Equal(next, session.GetHistoryTrack(+1, active, "b"));
    }

    [Fact]
    public void PlanNeighbors_PlansRequestedReachOnBothSides()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a", "b", "c", "d", "e" };

        session.PlanNeighbors(active, "c", 2);

        Assert.NotNull(session.PeekNeighbor("c", 2));
        Assert.NotNull(session.PeekNeighbor("c", -2));
    }

    [Fact]
    public void PlanNeighbors_DoesNothingForSingleTrack()
    {
        var session = CreateEnabled();

        session.PlanNeighbors(new List<string> { "a" }, "a", 1);

        Assert.Null(session.PeekNeighbor("a", 1));
        Assert.Null(session.PeekNeighbor("a", -1));
    }

    [Fact]
    public void HasPlayedAll_IsTrueOnlyAfterEveryActiveTrackWasMarked()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a", "b", "c" };

        session.MarkPlayed("a");
        session.MarkPlayed("B");
        Assert.False(session.HasPlayedAll(active));

        session.MarkPlayed("c");
        Assert.True(session.HasPlayedAll(active));
    }

    [Fact]
    public void HasPlayedAll_IsFalseWhenShuffleIsOffOrPlaylistIsEmpty()
    {
        var session = new ShuffleSession(new Random(1));
        session.MarkPlayed("a");
        Assert.False(session.HasPlayedAll(new List<string> { "a" }));

        session.SetEnabled(true);
        Assert.False(session.HasPlayedAll(new List<string>()));
    }

    [Fact]
    public void ResetRound_AndReset_ClearPlayedTracks()
    {
        var session = CreateEnabled();
        var active = new List<string> { "a" };

        session.MarkPlayed("a");
        session.ResetRound();
        Assert.False(session.HasPlayedAll(active));

        session.MarkPlayed("a");
        session.Reset();
        Assert.False(session.HasPlayedAll(active));
    }

    [Fact]
    public void Back_AfterSkippingSeveralTracksQuickly_ReturnsToTheLastShownTrack()
    {
        var tracks = new List<string> { "a", "b", "c", "d", "e", "f" };
        var session = CreateEnabled();
        session.StartStandardSession("a");

        // Три быстрых шага вперёд, загрузился только последний: первые два трека пользователь не видел.
        string current = "a";
        for (int step = 0; step < 3; step++)
            current = session.GetHistoryTrack(+1, tracks, current) ?? session.AppendNew(tracks, current);
        session.CommitShown(current);

        Assert.Equal("a", session.GetHistoryTrack(-1, tracks, current));
    }

    [Fact]
    public void Back_ThroughTracksThatWereShown_KeepsTheirOrder()
    {
        var tracks = new List<string> { "a", "b", "c", "d", "e", "f" };
        var session = CreateEnabled();
        session.StartStandardSession("a");

        var shown = new List<string> { "a" };
        string current = "a";
        for (int step = 0; step < 4; step++)
        {
            current = session.GetHistoryTrack(+1, tracks, current) ?? session.AppendNew(tracks, current);
            session.CommitShown(current);
            shown.Add(current);
        }

        for (int index = shown.Count - 2; index >= 0; index--)
        {
            current = session.GetHistoryTrack(-1, tracks, current)!;
            session.CommitShown(current);
            Assert.Equal(shown[index], current);
        }
    }
}
