using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class ResourceDiagnosticsTests
{
    [Theory]
    [InlineData(0, 14.99, false)]
    [InlineData(14.99, 15, true)]
    [InlineData(15, 15.9, false)]
    [InlineData(29.8, 30.1, true)]
    [InlineData(30.1, 76, true)]
    [InlineData(76, 77, false)]
    public void SummaryDue_LogsOncePerQuarterHourEvenAfterSleep(double previous, double current, bool expected) =>
        Assert.Equal(expected, ResourceWatchdog.SummaryDue(previous, current));

    [Fact]
    public void Summary_SeparatesHeapAndNativeEstimatesAndMarksExit()
    {
        var sample = Sample(15, 152, tracks: 7) with { NativeMiB = 92, Windows = 3 };
        string summary = ResourceWatchdog.FormatSummary(sample, exiting: false);
        Assert.Contains("периодическая", summary);
        Assert.Contains("смен трека 7", summary);
        Assert.Contains("частная память 152 МиБ", summary);
        Assert.Contains("куча .NET 76 МиБ", summary);
        Assert.Contains("вне GC (оценка) 92 МиБ", summary);
        Assert.Contains("окон 3", summary);
        Assert.Contains("выход", ResourceWatchdog.FormatSummary(sample, exiting: true));
    }

    [Fact]
    public void Watchdog_ExitWritesOnceAndDisabledWatchdogStaysSilent() => StaThread.Run(() =>
    {
        static int Summaries() => System.IO.File.ReadLines(Logger.GetRecentLogFiles(1).Single())
            .Count(line => line.Contains("Сводка ресурсов (выход)"));

        Logger.Info("Watchdog shutdown test");
        int before = Summaries();
        ResourceWatchdog.Start();
        ResourceWatchdog.Stop();
        ResourceWatchdog.Stop(exiting: true);
        Assert.Equal(before, Summaries());

        ResourceWatchdog.Start();
        ResourceWatchdog.Current!.RecordTrackChange();
        ResourceWatchdog.Stop(exiting: true);
        ResourceWatchdog.Stop(exiting: true);
        Assert.Null(ResourceWatchdog.Current);
        Assert.Equal(before + 1, Summaries());
    });

    private static ResourceSample Sample(double minute, double privateMiB, int handles = 1000, int gdi = 100, int user = 50, int tracks = 0) =>
        new(minute, 5, privateMiB, privateMiB + 10, privateMiB / 2, handles, 40, gdi, user, (int)(minute / 5), tracks);

    private static List<ResourceSample> Series(int minutes, Func<int, ResourceSample> factory) =>
        Enumerable.Range(0, minutes).Select(factory).ToList();

    [Fact]
    public void SlopePerHour_IsExactForLinearData()
    {
        List<ResourceSample> samples = Series(60, minute => Sample(minute, 100 + minute * 0.5));

        Assert.Equal(30.0, ResourceTrend.SlopePerHour(samples, sample => sample.PrivateMiB), 6);
    }

    [Fact]
    public void SlopePerHour_NeedsAtLeastThreeSamples()
    {
        var samples = new List<ResourceSample> { Sample(0, 1), Sample(1, 100) };

        Assert.Equal(0.0, ResourceTrend.SlopePerHour(samples, sample => sample.PrivateMiB));
    }

    [Fact]
    public void FlatUsage_IsAssessedAsNormal()
    {
        List<ResourceSample> samples = Series(120, minute => Sample(minute, 150 + minute % 3, tracks: minute));

        ResourceAssessment assessment = ResourceTrend.Assess(ResourceTrend.Summarize(samples, 10));

        Assert.Equal(ResourceVerdict.Normal, assessment.Verdict);
        Assert.Empty(assessment.Reasons);
    }

    [Fact]
    public void SteadyGrowthOfMemoryAndHandles_IsReportedAsSuspectedLeak()
    {
        List<ResourceSample> samples = Series(120, minute => Sample(minute, 150 + minute, handles: 1000 + minute * 2));

        ResourceSummary summary = ResourceTrend.Summarize(samples, 10);
        ResourceAssessment assessment = ResourceTrend.Assess(summary);

        Assert.Equal(60.0, summary.PrivateSlopePerHour, 1);
        Assert.Equal(120.0, summary.HandlesSlopePerHour, 1);
        Assert.Equal(ResourceVerdict.SuspectedLeak, assessment.Verdict);
        Assert.Equal(2, assessment.Reasons.Count);
    }

    [Fact]
    public void WarmUpGrowthFollowedByAPlateau_IsNotALeak()
    {
        List<ResourceSample> samples = Series(120, minute => Sample(minute, minute < 10 ? 100 + minute * 8 : 180 + minute % 2));

        Assert.Equal(ResourceVerdict.Normal, ResourceTrend.Assess(ResourceTrend.Summarize(samples, 10)).Verdict);
    }

    [Fact]
    public void ShortRunsAndEmptyRuns_AreNotEnoughData()
    {
        List<ResourceSample> shortRun = Series(10, minute => Sample(minute, 150 + minute * 10));

        Assert.Equal(ResourceVerdict.NotEnoughData, ResourceTrend.Assess(ResourceTrend.Summarize(shortRun, 10)).Verdict);
        Assert.Equal(ResourceVerdict.NotEnoughData, ResourceTrend.Assess(ResourceTrend.Summarize(new List<ResourceSample>(), 10)).Verdict);
    }

    [Fact]
    public void Report_ContainsTheVersionAndCsvHasOneRowPerSample()
    {
        List<ResourceSample> samples = Series(30, minute => Sample(minute, 150));

        string report = ResourceReport.Build("Title", samples, 5, loadMode: false);
        string csv = ResourceReport.BuildCsv(samples);

        Assert.Contains(UpdateChecker.GetCurrentVersion(), report);
        Assert.StartsWith("Minute,", csv);
        Assert.Equal(samples.Count + 1, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void Report_ContainsHitchesAndContextWhenGiven()
    {
        List<ResourceSample> samples = Series(5, minute => Sample(minute, 150));
        var hitches = new UiHitchSummary(2, 1, 130, new List<(double AtSeconds, double Ms)> { (12, 130), (42, 60) });

        string report = ResourceReport.Build("Title", samples, 0, loadMode: true, 0, hitches, "Windows=MainWindow");

        Assert.Contains("Windows=MainWindow", report);
        Assert.Contains("130", report);
        Assert.Contains("12", report);
    }

    [Fact]
    public void Report_WithoutHitchesAndContextStaysUnchanged()
    {
        List<ResourceSample> samples = Series(5, minute => Sample(minute, 150));

        string report = ResourceReport.Build("Title", samples, 0, loadMode: true);

        Assert.DoesNotContain("Windows=", report);
    }

    [Fact]
    public void Sampler_ReadsTheCurrentProcess()
    {
        using var sampler = new ResourceSampler();

        ResourceSample first = sampler.Read(0);
        Thread.Sleep(100);
        ResourceSample second = sampler.Read(3);

        Assert.True(first.PrivateMiB > 10);
        Assert.True(second.Handles > 0);
        Assert.True(second.Threads > 0);
        Assert.Equal(3, second.TrackChanges);
        Assert.True(second.Minute > first.Minute);
    }

    [Fact]
    public async Task Session_CollectsSamplesAndSwitchesTracksOnSchedule()
    {
        var session = new ResourceSession
        {
            Title = "test",
            Duration = TimeSpan.FromSeconds(1.5),
            SampleInterval = TimeSpan.FromMilliseconds(250),
            NextTrackInterval = TimeSpan.FromMilliseconds(500)
        };
        int switches = 0;

        IReadOnlyList<ResourceSample> samples = await session.RunAsync(() => switches++, null, CancellationToken.None);

        Assert.InRange(samples.Count, 3, 8);
        Assert.InRange(switches, 2, 4);
        Assert.True(samples[^1].TrackChanges >= 1);
    }

    [Fact]
    public async Task Session_ReturnsThePartialResultWhenCancelled()
    {
        var session = new ResourceSession
        {
            Title = "test",
            Duration = TimeSpan.FromSeconds(30),
            SampleInterval = TimeSpan.FromMilliseconds(100)
        };
        using var cts = new CancellationTokenSource();

        Task<IReadOnlyList<ResourceSample>> run = session.RunAsync(null, null, cts.Token);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        cts.Cancel();
        IReadOnlyList<ResourceSample> samples = await run;

        Assert.NotEmpty(samples);
        Assert.True(samples.Count < 20);
    }

    [Fact]
    public void ASingleSpike_IsNotReportedAsALeak()
    {
        // Одно окно открыли и закрыли в конце замера: линия тренда пошла вверх, но медианы последней и первой трети почти равны.
        List<ResourceSample> samples = Series(120, minute => Sample(minute, minute >= 112 ? 450 : 150));

        Assert.Equal(ResourceVerdict.Normal, ResourceTrend.Assess(ResourceTrend.Summarize(samples, 10)).Verdict);
    }

    [Fact]
    public void GrowthOfTheLiveManagedHeap_IsReportedSeparately()
    {
        List<ResourceSample> samples = Series(120, minute => Sample(minute, 300) with { ManagedLiveMiB = 100 + minute * 0.5 });

        ResourceAssessment assessment = ResourceTrend.Assess(ResourceTrend.Summarize(samples, 10));

        Assert.Equal(ResourceVerdict.SuspectedLeak, assessment.Verdict);
        Assert.Contains(assessment.Reasons, reason => reason.Contains("управляемая куча", StringComparison.OrdinalIgnoreCase)
                                                      || reason.Contains("managed heap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GrowthOfNativeMemoryOnly_IsReportedSeparately()
    {
        List<ResourceSample> samples = Series(120, minute => Sample(minute, 300) with { ManagedLiveMiB = 100, NativeMiB = 100 + minute });

        ResourceAssessment assessment = ResourceTrend.Assess(ResourceTrend.Summarize(samples, 10));

        Assert.Equal(ResourceVerdict.SuspectedLeak, assessment.Verdict);
        Assert.Single(assessment.Reasons);
    }

    [Fact]
    public void MedianGrowthAndLateSlope_AreExactForLinearData()
    {
        List<ResourceSample> samples = Series(60, minute => Sample(minute, 100 + minute));

        Assert.Equal(40.0, ResourceTrend.MedianGrowth(samples, sample => sample.PrivateMiB), 6);
        Assert.Equal(60.0, ResourceTrend.LateSlopePerHour(samples, sample => sample.PrivateMiB), 6);
    }

    [Fact]
    public void Csv_ContainsTheExtendedColumns()
    {
        List<ResourceSample> samples = Series(3, minute => Sample(minute, 150) with { ManagedLiveMiB = 80, NativeMiB = 70, Windows = 4 });

        string csv = ResourceReport.BuildCsv(samples);

        Assert.Contains("ManagedLiveMiB,NativeMiB,Windows", csv.Split('\n')[0]);
        Assert.Contains(",80,70,4", csv.Split('\n')[1]);
    }

    [Fact]
    public async Task Session_CountsOnlyRealTrackChangesWhenTheTrackIsObserved()
    {
        string track = "a.mp3";
        var session = new ResourceSession
        {
            Title = "test",
            Duration = TimeSpan.FromSeconds(1.5),
            SampleInterval = TimeSpan.FromMilliseconds(250),
            NextTrackInterval = TimeSpan.FromMilliseconds(500),
            CurrentTrack = () => track
        };

        // Первый запрос ничего не меняет (конец плейлиста), остальные меняют трек.
        int requests = 0;
        IReadOnlyList<ResourceSample> samples = await session.RunAsync(() => { if (requests++ > 0) track = "b" + requests + ".mp3"; }, null, CancellationToken.None);

        Assert.True(session.NextTrackRequests >= 2);
        Assert.True(samples[^1].TrackChanges < session.NextTrackRequests);
    }
}
