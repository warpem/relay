using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;

namespace Refund.Tests.WarpTomo;

// The Overview's projection: map counts, trend medians and marks, lane loads and timeline rows.
public sealed class WarpTomoOverviewTests
{
    private static readonly DateTime T0 = new(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);

    private static WarpTomoSeries Series(int number, Dictionary<string, WarpTomoStageStatus> steps, bool excluded = false) => new()
    {
        Name = $"TS_{number:000}", Number = number, Steps = steps, Excluded = excluded
    };

    private static Dictionary<string, WarpTomoStageStatus> Steps(WarpTomoStageStatus align, WarpTomoStageStatus match = WarpTomoStageStatus.Done) => new()
    {
        ["tilts"] = WarpTomoStageStatus.Done, ["import"] = WarpTomoStageStatus.Done, ["align"] = align, ["ctf"] = WarpTomoStageStatus.Done,
        ["reconstruct"] = WarpTomoStageStatus.Done, ["match"] = match, ["export"] = WarpTomoStageStatus.Done
    };

    [Fact]
    public void AMapCountListsExactlyTheSeriesItsFilterShows()
    {
        var series = new[]
        {
            Series(1, Steps(WarpTomoStageStatus.Done)), Series(2, Steps(WarpTomoStageStatus.Failed)), Series(3, Steps(WarpTomoStageStatus.Held)),
            Series(4, Steps(WarpTomoStageStatus.Done), excluded: true), Series(5, Steps(WarpTomoStageStatus.Outdated))
        };
        var settings = new WarpTomoSettings();
        settings = settings with { TemplateMatching = settings.TemplateMatching with { Enabled = true }, ParticleExport = settings.ParticleExport with { Enabled = true } };
        var nodes = WarpTomoOverview.MapNodes(series, settings, boundsApplied: false);
        foreach (var node in nodes.Where(n => !n.Off))
            foreach (var count in node.Counts)
                Assert.Equal(count.Count, series.Count(s => WarpTomoText.Matches(s, count.Filter)));

        var align = nodes.Single(n => n.Step == "align");
        Assert.Equal([(WarpTomoStageStatus.Done, 2), (WarpTomoStageStatus.Held, 1), (WarpTomoStageStatus.Outdated, 1), (WarpTomoStageStatus.Failed, 1)],
            align.Counts.Select(c => (c.Status, c.Count)));
        Assert.Equal(1, nodes.Single(n => n.Step == "export").Excluded);
        Assert.Equal(series.Count(s => WarpTomoText.Matches(s, "excluded")), nodes.Single(n => n.Step == "export").Excluded);
    }

    [Fact]
    public void OnlyCurrentResultsMoveAMedian()
    {
        (string, double?, WarpTomoStageStatus, bool, int) P(double? v, WarpTomoStageStatus status, int n, bool excluded = false) => ($"#{n}", v, status, excluded, n);
        var current = WarpTomoOverview.Track("residual", [P(1.0, WarpTomoStageStatus.Done, 1), P(2.0, WarpTomoStageStatus.DoneWithWarning, 2), P(3.0, WarpTomoStageStatus.Done, 3)]);
        var mixed = WarpTomoOverview.Track("residual",
        [
            P(1.0, WarpTomoStageStatus.Done, 1), P(2.0, WarpTomoStageStatus.DoneWithWarning, 2), P(3.0, WarpTomoStageStatus.Done, 3),
            P(50, WarpTomoStageStatus.Outdated, 4), P(60, WarpTomoStageStatus.Held, 5), P(70, WarpTomoStageStatus.Running, 6), P(80, WarpTomoStageStatus.Failed, 7)
        ]);
        Assert.Equal(2.0, current.Median);
        Assert.Equal(current.Median, mixed.Median);
        Assert.Equal((3, 3, 1), (mixed.Counted, mixed.Stale, mixed.Failed));
        // The newest current result is #3; the later outdated ones are drawn but are not the reading's newest.
        Assert.Equal(2, mixed.Latest);
        Assert.Equal([WarpTomoPointMark.Stale, WarpTomoPointMark.Stale, WarpTomoPointMark.Stale], mixed.Points.Skip(3).Take(3).Select(p => p.Mark));
        Assert.Equal("median 2.0 nm · #3 3.0 nm", WarpTomoOverviewText.Reading(mixed, WarpTomoOverviewText.SeriesMetrics[0], series: true));
        Assert.Contains("3 outdated or kept", WarpTomoOverviewText.ReadingTitle(mixed));
        Assert.Equal("60.0 nm (held at the checkpoint, not counted)", WarpTomoOverviewText.Point(mixed.Points[4], WarpTomoOverviewText.SeriesMetrics[0]));

        // Only outdated results: no median, and the reading says so.
        var stale = WarpTomoOverview.Track("residual", [P(50, WarpTomoStageStatus.Outdated, 1)]);
        Assert.Null(stale.Median);
        Assert.Equal("no current results", WarpTomoOverviewText.Reading(stale, WarpTomoOverviewText.SeriesMetrics[0], series: true));
    }

    [Fact]
    public void AFailedStageIsAMarkNeverAZero()
    {
        // A failed fit can leave 0 (or a stale value) behind; neither is drawn or counted.
        var track = WarpTomoOverview.Track("ctf",
        [
            ("#1", 6.0, WarpTomoStageStatus.Done, false, 1), ("#2", 0.0, WarpTomoStageStatus.Failed, false, 2), ("#3", null, WarpTomoStageStatus.Failed, false, 3),
            ("#4", 8.0, WarpTomoStageStatus.Done, false, 4), ("#5", null, WarpTomoStageStatus.Waiting, false, 5)
        ]);
        Assert.Equal([WarpTomoPointMark.Failed, WarpTomoPointMark.Failed], track.Points.Skip(1).Take(2).Select(p => p.Mark));
        Assert.All(track.Points.Where(p => p.Mark == WarpTomoPointMark.Failed), p => Assert.Null(p.Value));
        Assert.Equal(WarpTomoPointMark.None, track.Points[4].Mark);
        Assert.Equal(7.0, track.Median);
        Assert.Equal(2, track.Failed);

        var plot = new WarpTomoTrendPlot(track, WarpTomoOverviewText.SeriesMetrics[2], series: true, "No results yet");
        Assert.Equal([1, 2], plot.Failed);
        // Dots only at the done series' slots (x = i + 0.5): none at the failed ones, none at the floor.
        var dots = string.Join("", plot.Paths.Select(p => p.Path));
        Assert.Equal(["0.5", "3.5"], System.Text.RegularExpressions.Regex.Matches(dots, @"M([\d.]+) ").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain($" {WarpTomoTrendPlot.F(plot.Y(0))}h0", dots);
    }

    [Fact]
    public void ExcludedSeriesParticlesAreDrawnApartAndNotCounted()
    {
        var series = new[]
        {
            Series(1, Steps(WarpTomoStageStatus.Done)), Series(2, Steps(WarpTomoStageStatus.Done), excluded: true), Series(3, Steps(WarpTomoStageStatus.Done))
        };
        series[0].PicksWithinBounds = 100; series[1].PicksWithinBounds = 5000; series[2].PicksWithinBounds = 300;
        var settings = new WarpTomoSettings();
        settings = settings with { TemplateMatching = settings.TemplateMatching with { Enabled = true } };
        var particles = WarpTomoOverview.TracksOf(series, settings).Single(t => t.Metric == "particles");
        Assert.Equal(200, particles.Median);
        Assert.Equal((2, 1), (particles.Counted, particles.Excluded));
        Assert.Equal(WarpTomoPointMark.Excluded, particles.Points[1].Mark);
        Assert.Equal(5000, particles.Points[1].Value);
        // The residual of an excluded series still counts: only its particles are left out.
        series[1].AlignedResidualNanometer = 9; series[0].AlignedResidualNanometer = 1; series[2].AlignedResidualNanometer = 2;
        Assert.Equal(3, WarpTomoOverview.TracksOf(series, settings).Single(t => t.Metric == "residual").Counted);
    }

    [Fact]
    public void TracksOfStepsThatAreOffAreLeftOut()
    {
        var settings = new WarpTomoSettings();
        settings = settings with { MissAlignment = settings.MissAlignment with { Enabled = false } };
        var metrics = WarpTomoOverview.TracksOf([Series(1, Steps(WarpTomoStageStatus.Done))], settings).Select(t => t.Metric).ToArray();
        Assert.DoesNotContain("miss", metrics);
        Assert.Equal(!settings.TemplateMatching.Enabled, !metrics.Contains("particles"));
        Assert.Contains("residual", metrics);
    }

    [Fact]
    public void ALaneIsBehindByTheSeriesWaitingThatNoWorkerMakesAnythingOf()
    {
        TimeSpan old = WarpTomoOverview.BehindGrace * 2, fresh = WarpTomoOverview.BehindGrace / 3;
        var tasks = new (string Step, string Series, string Label, bool Claimed, TimeSpan Waited)[]
        {
            ("tilts", "TS_001", "TS_001 · 0°", true, old), ("tilts", "TS_001", "TS_001 · 3°", false, old),
            ("tilts", "TS_002", "TS_002 · 0°", false, old), ("tilts", "TS_002", "TS_002 · 3°", false, fresh),
            ("align", "TS_003", "TS_003 · Alignment", false, fresh), ("tilts", "TS_005", "TS_005 · 0°", false, fresh), ("tilts", null, "orphan.tif", false, old)
        };
        var load = WarpTomoOverview.LaneLoad(WarpTomoSession.Live, tasks, ["TS_004", "TS_003", "TS_001"]);
        // TS_001 has a worker on it; TS_002 has waited, and TS_003 and TS_004 have due work not issued. TS_005's task was
        // just issued: a worker claims it within the grace.
        Assert.Equal(3, load.Behind);
        Assert.Equal([("tilts", 5), ("align", 1)], load.Queued.Select(q => (q.Step, q.Tasks)));
        Assert.Equal(0, WarpTomoOverview.LaneLoad(WarpTomoSession.Live, [("tilts", "TS_005", "TS_005 · 0°", false, fresh)], []).Behind);
        Assert.Equal(1, WarpTomoOverview.LaneLoad(WarpTomoSession.Live, [("tilts", "TS_005", "TS_005 · 0°", false, old)], []).Behind);
        Assert.Equal(["TS_001 · 0°"], load.Running);
        Assert.Equal("behind by 3 series", WarpTomoOverviewText.Pace(load));
        Assert.Equal("keeping up", WarpTomoOverviewText.Pace(WarpTomoOverview.LaneLoad(WarpTomoSession.Heavy, [], [])));
    }

    [Fact]
    public void ATimelineRowHoldsItsTiltsRunsAndWhichRunIsCurrent()
    {
        var s = Series(7, Steps(WarpTomoStageStatus.Done));
        s.Tilts = [new() { FirstSeenAt = T0.AddMinutes(2) }, new() { FirstSeenAt = T0 }, new() { FirstSeenAt = T0.AddMinutes(9) }];
        s.CompletedAt = T0.AddMinutes(12);
        s.Runs =
        [
            new(["import"], "", T0.AddMinutes(12), T0.AddMinutes(12), T0.AddMinutes(13), WarpTomoRunOutcome.Done),
            new(["stack", "align"], WarpTomoSession.Live, T0.AddMinutes(13), T0.AddMinutes(14), T0.AddMinutes(16), WarpTomoRunOutcome.Done),
            new(["ctf"], WarpTomoSession.Live, T0.AddMinutes(16), null, T0.AddMinutes(17), WarpTomoRunOutcome.Failed),
            new(["ctf"], WarpTomoSession.Live, T0.AddMinutes(18), T0.AddMinutes(18), T0.AddMinutes(19), WarpTomoRunOutcome.Done),
            new(["stack", "align"], WarpTomoSession.Live, T0.AddMinutes(20), T0.AddMinutes(20), T0.AddMinutes(22), WarpTomoRunOutcome.Done),
            new(["reconstruct", "thumbnail"], WarpTomoSession.Heavy, T0.AddMinutes(22), T0.AddMinutes(23), null, WarpTomoRunOutcome.Open),
        ];
        var now = T0.AddMinutes(30);
        var row = WarpTomoOverview.TimelineRow(s, now, t => t.FirstSeenAt);
        Assert.Equal((T0, T0.AddMinutes(9), T0.AddMinutes(12)), (row.FirstTiltAt, row.LastTiltAt, row.CompletedAt));
        // The later alignment replaced the first; the failed CTF fit is history, its redo current.
        Assert.Equal([true, false, false, true, true, false], row.Segments.Select(g => g.Current));
        Assert.Equal([0, 0, 0, 0, 0, 1], row.Segments.Select(g => g.Band));
        Assert.Equal(now, row.Segments[^1].End);
        Assert.Null(row.HeldSince);
        Assert.Null(row.FailedStep);

        var bars = WarpTomoTimeline.BuildRow(row, now).Bars;
        Assert.Equal(["acq", "wait", "session", "live old", "failed unseen", "live", "live", "heavy running"], bars.Select(b => b.Cls));
        // A run collected before a worker was seen holding it spans its issue to its collection, drawn apart.
        Assert.Equal(T0.AddMinutes(16), bars[4].From);
        Assert.Contains("start not seen", bars[4].Title);

        // A series held at the checkpoint is held since it became held, before it aligned or after.
        s.HeldSince = T0.AddMinutes(25);
        s.Steps = new Dictionary<string, WarpTomoStageStatus>(s.Steps) { ["ctf"] = WarpTomoStageStatus.Held };
        var held = WarpTomoOverview.TimelineRow(s, now, t => t.FirstSeenAt);
        Assert.Equal(T0.AddMinutes(25), held.HeldSince);
        Assert.Contains(WarpTomoTimeline.BuildRow(held, now).Bars, b => b.Cls == "held" && b.From == T0.AddMinutes(25) && b.To == now);
        s.Steps = new Dictionary<string, WarpTomoStageStatus>(s.Steps) { ["ctf"] = WarpTomoStageStatus.Failed };
        Assert.Null(WarpTomoOverview.TimelineRow(s, now, t => t.FirstSeenAt).HeldSince);
        Assert.Equal("ctf", WarpTomoOverview.TimelineRow(s, now, t => t.FirstSeenAt).FailedStep);
        // The tilts' span is when their movies were written, given per tilt.
        Assert.Equal(T0.AddMinutes(-5), WarpTomoOverview.TimelineRow(s, now, t => t.FirstSeenAt.AddMinutes(-5)).FirstTiltAt);
    }

    // A run is failed exactly when a stage the step status calls failed failed in it: MissAlignment's errors are done with
    // a warning, and a denoising whose model file is gone waits for the next version.
    [Fact]
    public void ARunFailsOnlyWithAStageThatFailed()
    {
        WarpTomoSession.StageOutcome Outcome(string stage, string error = null, WarpTomoMissOutcome miss = null, bool gone = false) =>
            new(new WarpTomoSession.TaskStage(stage, 1, 1), error, Miss: miss, ModelGone: gone);
        WarpTomoRunOutcome Run(params WarpTomoSession.StageOutcome[] stages) => WarpTomoSession.CollectedOutcome(true, stages.Select(o => o.Failed));
        Assert.Equal(WarpTomoRunOutcome.Done, Run(Outcome("align"), Outcome("miss", miss: new(8, 0, [], null, "MissAlignment exited with code 1"))));
        Assert.Equal(WarpTomoRunOutcome.Done, Run(Outcome("miss", miss: new(8, 2, [3, 6], 1.5, ""))));
        Assert.Equal(WarpTomoRunOutcome.Done, Run(Outcome("reconstruct"), Outcome("denoise", WarpTomoSession.WorkerInitFailure + " model", gone: true)));
        Assert.Equal(WarpTomoRunOutcome.Failed, Run(Outcome("denoise", WarpTomoSession.WorkerInitFailure + " model")));
        Assert.Equal(WarpTomoRunOutcome.Failed, Run(Outcome("stack"), Outcome("align", "mock failure")));
        Assert.Equal(WarpTomoRunOutcome.Discarded, WarpTomoSession.CollectedOutcome(false, [true]));
    }

    // Relay's times are UTC; the timeline shows them on the local clock, ticks at local round times.
    [Fact]
    public void TheTimelineShowsRelaysTimesOnTheLocalClock()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus-five-thirty", new TimeSpan(5, 30, 0), "plus-five-thirty", "plus-five-thirty");
        var row = new WarpTomoTimelineRow(1, "TS_001", T0, T0.AddMinutes(5), T0.AddMinutes(6),
            [new(["stack", "align"], WarpTomoSession.Live, T0.AddMinutes(6), T0.AddMinutes(7), T0.AddMinutes(9), WarpTomoRunOutcome.Done, true, 0)], null);
        var built = WarpTomoTimeline.BuildRow(row, T0.AddMinutes(10), zone);
        Assert.Contains("14:30–14:35", built.Bars[0].Title);
        Assert.Contains("issued 14:36, ran 14:37–14:39", built.Bars.Single(b => b.Cls == "live").Title);
        Assert.Contains("Mon 14:30", built.Title);

        var ticks = WarpTomoTimeline.Ticks(T0, T0.AddHours(2), zone);
        Assert.Equal(["15:00", "15:30", "16:00"], ticks.Select(t => t.Label));
        Assert.Equal([false, false, true], ticks.Select(t => t.Late));
        // No tick repeats the end's minute, which the end label names.
        Assert.Equal(["14:31"], WarpTomoTimeline.Ticks(T0, T0.AddSeconds(150), zone).Select(t => t.Label));
        // A tick names its day where the day is not the end's, and where it changes.
        Assert.Equal(["Mon 23:00", "23:30", "Tue 00:00", "00:30", "01:00", "01:30"], WarpTomoTimeline.Ticks(T0.AddHours(8), T0.AddHours(12), zone).Select(t => t.Label));

        var marks = WarpTomoTimeline.Marks([new(T0.AddMinutes(30), WarpTomoMarkKind.Started, "")], T0, T0.AddHours(2), zone);
        Assert.Equal("started 15:00", marks.Single().Label);
        Assert.Equal("Processing started Mon 15:00", marks.Single().Title);
    }

    // Trends run in the order acquired by the mdocs' time stamps across series; an untimed item stays after the item found before it.
    [Fact]
    public void AcquisitionOrderFollowsTheTimeStampsAndKeepsUntimedItemsInPlace()
    {
        DateTime? At(int minutes) => T0.AddMinutes(minutes);
        Assert.Equal(["c", "d", "a", "b", "e"], WarpTomoOverview.InAcquisitionOrder(new[] { ("a", At(20)), ("b", null), ("c", At(10)), ("d", null), ("e", At(30)) }, x => x.Item2).Select(x => x.Item1));
        Assert.Equal(["a", "b", "c"], WarpTomoOverview.InAcquisitionOrder(new[] { ("a", (DateTime?)null), ("b", null), ("c", null) }, x => x.Item2).Select(x => x.Item1));
    }

    // A tilt movie's failure is the failure of the stage its task stopped at: earlier stages keep their results, later ones wait on it.
    [Fact]
    public void EachTiltTrackReadsItsOwnStage()
    {
        string[] order = ["motion", "average", "halves", "ctf"];
        WarpTomoStageStatus Status(string stage, string[] current, bool failed, bool recorded = false) =>
            WarpTomoOverview.TiltStatus(stage, order, current.Contains, failed, recorded);
        Assert.Equal(WarpTomoStageStatus.Done, Status("motion", ["motion"], failed: true));
        Assert.Equal(WarpTomoStageStatus.Failed, Status("average", ["motion"], failed: true));
        Assert.Equal(WarpTomoStageStatus.Blocked, Status("ctf", ["motion"], failed: true, recorded: true));
        Assert.Equal(WarpTomoStageStatus.Failed, Status("ctf", ["motion", "average", "halves"], failed: true));
        Assert.Equal(WarpTomoStageStatus.Failed, Status("motion", [], failed: true));
        Assert.Equal(WarpTomoStageStatus.Outdated, Status("ctf", ["motion"], failed: false, recorded: true));
        Assert.Equal(WarpTomoStageStatus.Waiting, Status("ctf", ["motion"], failed: false));
        var mark = WarpTomoOverview.Track("motion", [("t", 4.0, Status("motion", ["motion"], failed: true), false, 1)]);
        Assert.Equal(1, mark.Counted);
    }

    // Series numbers under the columns are thinned by the width they need, and keep away from a problem column's.
    [Fact]
    public void ColumnLabelsNeedWidthForTheirSpacing()
    {
        var problems = Enumerable.Range(0, 100).Select(i => i == 50).ToArray();
        var labels = WarpTomoTimeline.ColumnLabels(problems).ToDictionary(l => l.Index, l => l.Cls);
        Assert.Null(labels[50]);
        Assert.Null(labels[0]);
        Assert.Equal("w720", labels[4]);
        Assert.Null(labels[9]);
        Assert.False(labels.ContainsKey(49));
        Assert.False(labels.ContainsKey(7));
        Assert.Equal([(0, (string)null), (4, null), (9, null)], WarpTomoTimeline.ColumnLabels(Enumerable.Repeat(false, 10).ToArray()));
    }

    [Fact]
    public void TheTimelineOpensAsColumnsAboveSixtySeries()
    {
        WarpTomoOverview With(int n) => WarpTomoOverview.Empty with { Timeline = Enumerable.Range(1, n).Select(i => new WarpTomoTimelineRow(i, $"TS_{i}", null, null, null, [], null)).ToArray() };
        Assert.False(With(WarpTomoOverview.TimelineRowLimit).ColumnsByDefault);
        Assert.True(With(WarpTomoOverview.TimelineRowLimit + 1).ColumnsByDefault);
    }

    [Theory]
    [InlineData(0.3, 0.5)]
    [InlineData(1, 1)]
    [InlineData(1.01, 2)]
    [InlineData(4, 5)]
    [InlineData(7, 10)]
    [InlineData(2300, 5000)]
    public void TrendAxesEndOnARoundNumber(double value, double expected) => Assert.Equal(expected, WarpTomoTrendPlot.NiceCeiling(value), 9);

    [Fact]
    public void MarksFollowTheEventsAndAppliedChangesInTimeOrder()
    {
        var marks = WarpTomoOverview.MarksOf(
            [new(T0, WarpTomoEventKind.Started), new(T0.AddMinutes(30), WarpTomoEventKind.Checkpoint, "84.0° · not flipped"), new(T0.AddMinutes(90), WarpTomoEventKind.Stopped)],
            []);
        Assert.Equal([WarpTomoMarkKind.Started, WarpTomoMarkKind.Checkpoint, WarpTomoMarkKind.Stopped], marks.Select(m => m.Kind));
        Assert.Equal("84.0° · not flipped", marks[1].Text);
    }
}
