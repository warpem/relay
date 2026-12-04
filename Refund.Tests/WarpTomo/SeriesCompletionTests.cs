using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

/// <summary>When a tilt series is complete and ready to import, on an injected clock.</summary>
public sealed class SeriesCompletionTests
{
    static readonly DateTime T0 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
    static readonly WarpTomoCompletion Defaults = new();

    /// <summary>A series of <paramref name="count"/> tilts acquired <paramref name="gapSeconds"/> apart from T0, each first seen as acquired.</summary>
    static ObservedTilt[] Tilts(int count, double gapSeconds, TiltMovieState movie = TiltMovieState.Processed, string stem = "L03_Pos12") =>
        Enumerable.Range(0, count).Select(i => new ObservedTilt(new($"{stem}_{i:D3}", i * 300), T0.AddSeconds(i * gapSeconds), T0.AddSeconds(i * gapSeconds), movie)).ToArray();
    static SeriesObservation Series(ObservedTilt[] tilts, DateTime changedAt, string name = "L03_Pos12", DateTime? marker = null,
        WarpTomoCompletionOverride over = WarpTomoCompletionOverride.None, WarpTomoCompletionSignal completedBy = WarpTomoCompletionSignal.None) =>
        new(name, tilts, changedAt, marker, over, completedBy);
    static WarpTomoCompletionState At(SeriesObservation s, DateTime now, WarpTomoCompletion settings = null, params SeriesSpan[] others) =>
        SeriesCompletion.Evaluate(s, others, settings ?? Defaults, now);
    /// <summary>The first time, in whole seconds from <paramref name="from"/>, at which the series is complete.</summary>
    static double CompleteAfterSeconds(SeriesObservation s, DateTime from, WarpTomoCompletion settings = null, params SeriesSpan[] others)
    {
        for (int t = 0; t <= 4 * 3600; t++) if (At(s, from.AddSeconds(t), settings, others).Complete) return t;
        return double.PositiveInfinity;
    }

    // An mdoc written only at the end lists every tilt at once; tilts ~29 s apart give 3 × 29 s, under the 2 min floor.
    [Fact]
    public void AnMdocWrittenAtTheEndWaitsTheFloor()
    {
        var tilts = Tilts(41, 29).Select(t => t with { WatchedSince = T0.AddSeconds(40 * 29) }).ToArray();
        var seen = T0.AddSeconds(40 * 29);
        var s = Series(tilts, seen);
        var waiting = At(s, seen.AddSeconds(119));
        Assert.False(waiting.Complete);
        var wait = Assert.Single(waiting.Waits);
        Assert.Equal((WarpTomoWaitKind.Signal, WarpTomoCompletionSignal.AdaptiveQuiet, seen.AddMinutes(2)), (wait.Kind, wait.Signal, wait.Until));
        var done = At(s, seen.AddMinutes(2));
        Assert.Equal((WarpTomoCompletionSignal.AdaptiveQuiet, true), (done.Signal, done.Ready));
        Assert.Equal(120, CompleteAfterSeconds(s, seen));
    }

    // A writer appending a tilt about every minute waits three median gaps after the last one.
    [Fact]
    public void AnMdocAppendedEveryMinuteWaitsThreeGaps()
    {
        var tilts = Tilts(30, 61);
        var last = tilts[^1].WatchedSince;
        Assert.Equal(183, CompleteAfterSeconds(Series(tilts, last), last));
        Assert.False(At(Series(tilts, last), last.AddSeconds(150)).Complete);
    }

    // A multi-target writer visits each target about every 5 min: it waits about 15 min, not the floor.
    [Fact]
    public void AMultiTargetWriterWaitsThreeOfItsGaps()
    {
        var gaps = new[] { 290.0, 305, 300, 310, 295, 300, 298, 302 };
        var times = gaps.Aggregate(new List<DateTime> { T0 }, (list, gap) => { list.Add(list[^1].AddSeconds(gap)); return list; });
        var tilts = times.Select((t, i) => new ObservedTilt(new($"L03_Pos12_{i:D3}", i * 300), t, t, TiltMovieState.Processed)).ToArray();
        var last = times[^1];
        Assert.Equal(900, CompleteAfterSeconds(Series(tilts, last), last));
        Assert.Equal(TimeSpan.FromSeconds(900), SeriesCompletion.AdaptiveQuiet(times, Defaults));
    }

    [Fact]
    public void TheAdaptiveQuietTimeIsBetweenTheFloorAndTheCap()
    {
        // Gaps of 30 min would wait 90 min: the cap holds it to 60.
        var slow = Tilts(6, 1800);
        Assert.Equal(TimeSpan.FromMinutes(60), SeriesCompletion.AdaptiveQuiet(slow.Select(t => t.AcquiredAt), Defaults));
        Assert.Equal(3600, CompleteAfterSeconds(Series(slow, slow[^1].WatchedSince), slow[^1].WatchedSince));
        // One tilt has no gap; the floor applies. The median of an even count of gaps is the mean of the middle two.
        Assert.Equal(TimeSpan.FromMinutes(2), SeriesCompletion.AdaptiveQuiet([T0], Defaults));
        Assert.Equal(TimeSpan.FromSeconds(3 * 250), SeriesCompletion.AdaptiveQuiet([T0, T0.AddSeconds(100), T0.AddSeconds(300), T0.AddSeconds(600), T0.AddSeconds(1000)], Defaults));
        // Tilts listed out of order give the same gaps.
        Assert.Equal(TimeSpan.FromSeconds(3 * 250), SeriesCompletion.AdaptiveQuiet([T0.AddSeconds(600), T0, T0.AddSeconds(1000), T0.AddSeconds(300), T0.AddSeconds(100)], Defaults));
        // Settings apply as they are passed: a lower cap, a higher floor.
        Assert.Equal(TimeSpan.FromMinutes(10), SeriesCompletion.AdaptiveQuiet(slow.Select(t => t.AcquiredAt), Defaults with { QuietCapMinutes = 10 }));
        Assert.Equal(TimeSpan.FromMinutes(5), SeriesCompletion.AdaptiveQuiet(Tilts(6, 10).Select(t => t.AcquiredAt), Defaults with { QuietFloorMinutes = 5 }));
    }

    // An end marker completes the series 60 s after the marker or the last change, whichever is later.
    [Fact]
    public void AnEndMarkerCompletesSixtySecondsAfterItAndTheLastChange()
    {
        var tilts = Tilts(30, 600);
        var last = tilts[^1].WatchedSince;
        var s = Series(tilts, last, marker: last.AddSeconds(10));
        Assert.Equal(70, CompleteAfterSeconds(s, last));
        Assert.Equal(WarpTomoCompletionSignal.EndMarker, At(s, last.AddSeconds(70)).Signal);
        var waiting = Assert.Single(At(s, last.AddSeconds(30)).Waits);
        Assert.Equal((WarpTomoCompletionSignal.EndMarker, last.AddSeconds(70)), (waiting.Signal, waiting.Until));
        // A marker seen before the mdoc's last change waits for that change to settle.
        Assert.Equal(60, CompleteAfterSeconds(Series(tilts, last, marker: last.AddMinutes(-5)), last));
    }

    // The expected tilt count completes the series after 60 s quiet; fewer tilts leave it to the other signals.
    [Fact]
    public void TheExpectedCountCompletesAfterSixtySecondsQuiet()
    {
        var tilts = Tilts(41, 600);
        var last = tilts[^1].WatchedSince;
        var expect41 = Defaults with { ExpectedTilts = 41 };
        Assert.Equal(60, CompleteAfterSeconds(Series(tilts, last), last, expect41));
        Assert.Equal(WarpTomoCompletionSignal.ExpectedCount, At(Series(tilts, last), last.AddSeconds(60), expect41).Signal);
        Assert.Equal(1800, CompleteAfterSeconds(Series(tilts, last), last, Defaults with { ExpectedTilts = 42 }));
    }

    // A newer series outside this one's parallel group, started after its last tilt, completes it after 2 min quiet.
    [Fact]
    public void ANewerSeriesCompletesThePreviousOne()
    {
        var tilts = Tilts(30, 600);
        var last = tilts[^1].WatchedSince; var lastAcquired = tilts[^1].AcquiredAt;
        var s = Series(tilts, last, name: "L03_ts_001");
        var newer = new SeriesSpan("L04_ts_001", lastAcquired.AddMinutes(1), lastAcquired.AddMinutes(1));
        Assert.Equal(120, CompleteAfterSeconds(s, last, null, newer));
        Assert.Equal(WarpTomoCompletionSignal.Succession, At(s, last.AddSeconds(120), null, newer).Signal);
        // A series of the same parallel group is acquired alongside: it says nothing about this one's end.
        var sibling = new SeriesSpan("L03_ts_002", lastAcquired.AddMinutes(1), lastAcquired.AddMinutes(1));
        Assert.Equal(1800, CompleteAfterSeconds(s, last, null, sibling));
        // One that started before this one's last tilt does not either, and the series itself is passed over.
        var older = new SeriesSpan("L04_ts_001", lastAcquired.AddMinutes(-1), lastAcquired.AddMinutes(1));
        Assert.Equal(1800, CompleteAfterSeconds(s, last, null, older, new SeriesSpan("L03_ts_001", lastAcquired.AddDays(1), lastAcquired.AddDays(1))));
        // A name with no group marker has no siblings: any newer series counts.
        Assert.Equal(120, CompleteAfterSeconds(Series(tilts, last, name: "lamella3"), last, null, new SeriesSpan("lamella4", lastAcquired.AddMinutes(1), lastAcquired.AddMinutes(1))));
    }

    [Fact]
    public void ParallelGroupsAreTheNameBeforeTheTargetMarker()
    {
        Assert.Equal("L03", SeriesCompletion.ParallelGroup("L03_ts_001"));
        Assert.Equal("L03", SeriesCompletion.ParallelGroup("L03_Pos12"));
        Assert.Equal("grid2_L03", SeriesCompletion.ParallelGroup("grid2_L03_pos3_ts_001"));
        Assert.Null(SeriesCompletion.ParallelGroup("lamella3"));
    }

    // The fastest signal wins, and the wait names the one that can fire first.
    [Fact]
    public void TheEarliestSignalFires()
    {
        var tilts = Tilts(41, 600);
        var last = tilts[^1].WatchedSince;
        var s = Series(tilts, last, marker: last.AddSeconds(30));
        var expect = Defaults with { ExpectedTilts = 41 };
        Assert.Equal(WarpTomoCompletionSignal.ExpectedCount, Assert.Single(At(s, last, expect).Waits).Signal);
        Assert.Equal(WarpTomoCompletionSignal.ExpectedCount, At(s, last.AddSeconds(60), expect).Signal);
        Assert.Equal(WarpTomoCompletionSignal.EndMarker, At(s, last.AddSeconds(90)).Signal);
    }

    [Fact]
    public void FewerThanTheMinimumTiltsStayCollecting()
    {
        var tilts = Tilts(4, 30);
        var state = At(Series(tilts, tilts[^1].WatchedSince, marker: T0), T0.AddHours(5));
        Assert.False(state.Complete);
        Assert.Contains(state.Waits, w => w is { Kind: WarpTomoWaitKind.MinimumTilts, Count: 1 });
        Assert.True(At(Series(tilts, tilts[^1].WatchedSince), T0.AddHours(5), Defaults with { MinimumTilts = 4 }).Complete);
    }

    // A complete series is ready once every movie is processed, failed (dropped) or missing past the timeout (dropped).
    [Fact]
    public void MoviesHoldTheImportBack()
    {
        var tilts = Tilts(10, 30);
        var last = tilts[^1].WatchedSince; var done = last.AddMinutes(30);
        var pending = tilts.Select((t, i) => i == 3 ? t with { Movie = TiltMovieState.Pending } : t).ToArray();
        var state = At(Series(pending, last), done);
        Assert.Equal((true, false), (state.Complete, state.Ready));
        Assert.Contains(state.Waits, w => w is { Kind: WarpTomoWaitKind.Movies, Count: 1 });

        var failed = tilts.Select((t, i) => i == 3 ? t with { Movie = TiltMovieState.Failed } : t).ToArray();
        state = At(Series(failed, last), done);
        Assert.True(state.Ready);
        Assert.Equal([(tilts[3].Identity, WarpTomoTiltExclusion.MovieFailed)], state.Dropped);
    }

    [Fact]
    public void AMissingMovieIsWaitedForUntilTheTimeout()
    {
        var tilts = Tilts(10, 30);
        var last = tilts[^1].WatchedSince;
        // The movie of a tilt first seen at its acquisition is due 15 min later.
        var missing = tilts.Select((t, i) => i == 9 ? t with { Movie = TiltMovieState.Missing } : t).ToArray();
        var s = Series(missing, last);
        var state = At(s, last.AddMinutes(10));
        Assert.Equal((true, false), (state.Complete, state.Ready));
        var wait = Assert.Single(state.Waits);
        Assert.Equal((WarpTomoWaitKind.MissingMovies, 1, last.AddMinutes(15)), (wait.Kind, wait.Count, wait.Until));
        state = At(s, last.AddMinutes(15));
        Assert.True(state.Ready);
        Assert.Equal([(tilts[9].Identity, WarpTomoTiltExclusion.MovieMissing)], state.Dropped);

        // Waiting on after the timeout, the series waits indefinitely.
        var keep = Defaults with { AfterTimeout = WarpTomoAfterTimeout.KeepWaiting };
        state = At(s, last.AddHours(3), keep);
        Assert.False(state.Ready);
        Assert.Equal((WarpTomoWaitKind.MissingMovies, (DateTime?)null), (Assert.Single(state.Waits).Kind, Assert.Single(state.Waits).Until));
        Assert.Empty(state.Dropped);
        // A shorter timeout applies at once.
        Assert.True(At(s, last.AddMinutes(10), Defaults with { MissingMovieTimeoutMinutes = 5 }).Ready);
    }

    [Fact]
    public void ImportNowCompletesAtOnceAndDropsMissingMovies()
    {
        var tilts = Tilts(3, 30).Select((t, i) => i == 2 ? t with { Movie = TiltMovieState.Missing } : t).ToArray();
        var state = At(Series(tilts, tilts[^1].WatchedSince, over: WarpTomoCompletionOverride.ImportNow), tilts[^1].WatchedSince);
        Assert.Equal((WarpTomoCompletionSignal.ImportNow, true), (state.Signal, state.Ready));
        Assert.Equal([(tilts[2].Identity, WarpTomoTiltExclusion.MovieMissing)], state.Dropped);
        // Pending movies are still waited for.
        var pending = tilts.Select(t => t with { Movie = TiltMovieState.Pending }).ToArray();
        Assert.False(At(Series(pending, T0, over: WarpTomoCompletionOverride.ImportNow), T0).Ready);
    }

    [Fact]
    public void KeepWaitingHoldsTheSeries()
    {
        var tilts = Tilts(10, 30);
        var state = At(Series(tilts, tilts[^1].WatchedSince, marker: T0, over: WarpTomoCompletionOverride.KeepWaiting), T0.AddDays(1), Defaults with { ExpectedTilts = 10 });
        Assert.False(state.Complete);
        Assert.Equal(WarpTomoWaitKind.KeepWaiting, Assert.Single(state.Waits).Kind);
    }

    // A series found complete stays so while its fingerprint does, whatever the signals say now.
    [Fact]
    public void ACompletedSeriesStaysComplete()
    {
        var tilts = Tilts(10, 30);
        var state = At(Series(tilts, tilts[^1].WatchedSince, completedBy: WarpTomoCompletionSignal.EndMarker), tilts[^1].WatchedSince);
        Assert.Equal((WarpTomoCompletionSignal.EndMarker, true), (state.Signal, state.Ready));
        Assert.Empty(state.Waits);
    }

    static MdocEntry Entry(int z, string name, float angle, DateTime time) => new() { ZValue = z, Name = name, TiltAngle = angle, AxisAngle = 85, Time = time };

    // The fingerprint is the set of tilt identities: an mdoc rewritten in another order, or with angles that round the
    // same, keeps it, and each tilt keeps when it was first seen.
    [Fact]
    public void ReorderingOrRewritingKeepsTheFingerprint()
    {
        var first = new[] { Entry(0, "L03_000_0.0.tif", 0, T0), Entry(1, "L03_001_3.0.tif", 3, T0.AddSeconds(30)), Entry(2, "L03_002_-3.0.tif", -3, T0.AddSeconds(60)) };
        var (tilts, changed) = SeriesCompletion.Observe([], first, T0.AddMinutes(1));
        Assert.True(changed); Assert.Equal(3, tilts.Count);

        var rewritten = new[] { Entry(0, "L03_002_-3.0.tif", -3.004f, T0.AddSeconds(60)), Entry(1, "L03_000_0.0.tif", 0, T0), Entry(2, "L03_001_3.0.tif", 2.999f, T0.AddSeconds(30)) };
        var (again, changedAgain) = SeriesCompletion.Observe(tilts, rewritten, T0.AddMinutes(5));
        Assert.False(changedAgain);
        Assert.All(again, t => Assert.Equal(T0.AddMinutes(1), t.FirstSeenAt));
        // Another extension names the same frames.
        Assert.False(SeriesCompletion.Observe(tilts, first.Select(e => Entry(e.ZValue, Path.ChangeExtension(e.Name, ".eer"), e.TiltAngle, e.Time)).ToArray(), T0.AddMinutes(5)).Changed);

        // An appended tilt changes it; the earlier tilts keep their first sight, the new one is seen now.
        var (appended, changedAppended) = SeriesCompletion.Observe(tilts, [.. first, Entry(3, "L03_003_6.0.tif", 6, T0.AddSeconds(90))], T0.AddMinutes(6));
        Assert.True(changedAppended);
        Assert.Equal([T0.AddMinutes(1), T0.AddMinutes(1), T0.AddMinutes(1), T0.AddMinutes(6)], appended.Select(t => t.FirstSeenAt));
        // An angle that rounds otherwise is another tilt.
        Assert.True(SeriesCompletion.Observe(tilts, [first[0], first[1], Entry(2, "L03_002_-3.0.tif", -3.01f, T0.AddSeconds(60))], T0.AddMinutes(6)).Changed);
    }

    // Only the last entry can still be being written: without its time stamp it waits for a later read. An earlier one
    // without a time stamp is a tilt, of unknown time. Entries without a frame file name no movie; a frame listed twice
    // is one tilt.
    [Fact]
    public void OnlyATrailingEntryWithoutATimeIsInProgress()
    {
        var entries = new[] { Entry(0, "L03_000_0.0.tif", 0, T0), Entry(1, "L03_000_0.0.tif", 0, T0), Entry(2, "", 3, T0), Entry(3, "L03_003_6.0.tif", 6, default),
            Entry(4, "L03_004_-6.0.tif", -6, T0.AddSeconds(30)), Entry(5, "L03_005_9.0.tif", 9, default) };
        var tilts = SeriesCompletion.Observe([], entries, T0).Tilts;
        Assert.Equal(["L03_000_0.0.tif", "L03_003_6.0.tif", "L03_004_-6.0.tif"], tilts.Select(t => t.MovieName));
        Assert.Equal(default, tilts[1].AcquiredAt);
        // Written in full, the last entry is a tilt.
        Assert.Equal(4, SeriesCompletion.Observe(tilts, [.. entries[..5], Entry(5, "L03_005_9.0.tif", 9, T0.AddSeconds(60))], T0).Tilts.Count);
        // A tilt of unknown time has no place among the gaps, nor in a span.
        Assert.Equal(TimeSpan.FromMinutes(2), SeriesCompletion.AdaptiveQuiet(tilts.Select(t => t.AcquiredAt), Defaults));
    }

    // ParseMdoc reads the time stamp of each entry from its own lines: an entry without one gets none, even after entries
    // that had one, and a time stamp in no entry fails the read.
    [Fact]
    public void ParseMdocGivesAnEntryOnlyItsOwnTimeStamp()
    {
        string path = Path.Combine(Path.GetTempPath(), "relay_warptomo_mdoc_" + Guid.NewGuid().ToString("N") + ".mdoc");
        try
        {
            File.WriteAllText(path, "[ZValue = 0]\nTiltAngle = 0.00\nSubFramePath = X:\\L03_000.tif\nDateTime = 03-Dec-26  10:00:00\n\n" +
                                    "[ZValue = 1]\nTiltAngle = 3.00\nSubFramePath = X:\\L03_001.tif\n\n" +
                                    "[ZValue = 2]\nTiltAngle = -3.00\nSubFramePath = X:\\L03_002.tif\n");
            var entries = TiltSeriesImport.ParseMdoc(path, null);
            Assert.Equal([new DateTime(2026, 12, 3, 10, 0, 0), default, default], entries.Select(e => e.Time));
            var tilts = SeriesCompletion.Observe([], entries, T0).Tilts;
            Assert.Equal(["L03_000.tif", "L03_001.tif"], tilts.Select(t => t.MovieName));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ImportedFingerprintsCompareBySet()
    {
        WarpTomoTiltIdentity a = new("a", 0), b = new("b", 300), c = new("c", -300), d = new("d", 600);
        Assert.Equal(WarpTomoSeriesChange.Same, SeriesCompletion.Compare([a, b, c], [c, a, b]));
        Assert.Equal(WarpTomoSeriesChange.Appended, SeriesCompletion.Compare([a, b], [a, b, c]));
        Assert.Equal(WarpTomoSeriesChange.Replaced, SeriesCompletion.Compare([a, b, c], [a, b, d]));
        Assert.Equal(WarpTomoSeriesChange.Replaced, SeriesCompletion.Compare([a, b, c], [a, b]));
        Assert.Equal(WarpTomoSeriesChange.NewSeries, SeriesCompletion.Compare([a, b], [c, d]));
    }

    [Fact]
    public void MdocNamesGiveTheSeriesAndItsEndMarkers()
    {
        Assert.Equal("L03_Pos12", SeriesCompletion.SeriesName("L03_Pos12.mdoc"));
        Assert.Equal("L03_Pos12", SeriesCompletion.SeriesName("L03_Pos12.mrc.mdoc"));
        Assert.Equal(("L03_Pos12", EndMarkerKind.Appears), SeriesCompletion.EndMarker("L03_Pos12_unsorted.mdoc"));
        Assert.Equal(("L03_Pos12", EndMarkerKind.Appears), SeriesCompletion.EndMarker("L03_Pos12_Unsorted.mrc.mdoc"));
        Assert.Equal(("L03_Pos12", EndMarkerKind.Disappears), SeriesCompletion.EndMarker("L03_Pos12-unsorted.mdoc"));
        Assert.Null(SeriesCompletion.EndMarker("L03_Pos12.mdoc"));
        Assert.Null(SeriesCompletion.EndMarker("L03_Pos12-half1.mdoc"));
    }
}
