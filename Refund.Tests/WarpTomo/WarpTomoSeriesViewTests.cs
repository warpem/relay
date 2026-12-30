using System.Text.Json;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;
using Refund.Services.LiveSession;

namespace Refund.Tests.WarpTomo;

// What the session publishes about its series for the header, the Series tab and the card: the steps and their
// statuses, the CTF readings and the saved summary.
public sealed class WarpTomoSeriesViewTests
{
    [Fact]
    public void EachSeriesStageBelongsToOneStepAndRunsOnALane()
    {
        Assert.Equal(["tilts", "import", "align", "miss", "ctf", "reconstruct", "denoise", "match", "export"], WarpTomoSession.Steps.Select(s => s.Key));
        Assert.Equal(WarpTomoSession.Steps.Count, WarpTomoSession.Steps.Select(s => s.Name).Distinct().Count());
        var stages = WarpTomoSession.Steps.SelectMany(s => s.Stages).ToList();
        Assert.Equal(stages.Count, stages.Distinct().Count());
        Assert.All(stages, stage => Assert.Contains(WarpTomoSession.RunsOn(stage), WarpTomoSession.Lanes.Select(l => l.Name)));

        // A member stage is named by its step: the stack is part of the alignment, the slab thumbnail of the reconstruction.
        Assert.Equal(("Alignment", "Reconstruction", "Import"), (WarpTomoSession.StageName("stack"), WarpTomoSession.StageName("thumbnail"), WarpTomoSession.StageName("import")));
        Assert.Equal((WarpTomoSession.Live, ""), (WarpTomoSession.RunsOn("", tilts: true), WarpTomoSession.RunsOn("import")));
        Assert.Equal((WarpTomoSession.Heavy, WarpTomoSession.Heavy, WarpTomoSession.Live), (WarpTomoSession.RunsOn("miss"), WarpTomoSession.RunsOn("match"), WarpTomoSession.RunsOn("export")));
    }

    [Fact]
    public void TheLanesSayWhichStepsTheyRunUnderTheSettings()
    {
        var settings = new WarpTomoSettings();
        Assert.StartsWith("Motion & CTF, Alignment", WarpTomoSession.LaneRuns(settings, WarpTomoSession.Live));
        Assert.DoesNotContain("MissAlignment", WarpTomoSession.LaneRuns(settings with { MissAlignment = settings.MissAlignment with { Enabled = false } }, WarpTomoSession.Heavy));
        Assert.Contains("MissAlignment", WarpTomoSession.LaneRuns(settings with { MissAlignment = settings.MissAlignment with { Enabled = true } }, WarpTomoSession.Heavy));
    }

    [Fact]
    public void MotionAndCtfRunsWhileClaimedQueuesWhileIssuedAndWarnsAfterAFailedMovie()
    {
        var waiting = new WarpTomoCompletionState(WarpTomoCompletionSignal.None, false, [new(WarpTomoWaitKind.Movies, 2)], []);
        var done = new WarpTomoCompletionState(WarpTomoCompletionSignal.AdaptiveQuiet, true, [], []);
        StageStatus Tilts(WarpTomoSeries s) => WarpTomoSession.StepStatuses(s)["tilts"];

        Assert.Equal(StageStatus.Running, Tilts(Series(waiting, (3, 1, 0))));
        Assert.Equal(StageStatus.Queued, Tilts(Series(waiting, (3, 0, 0))));
        Assert.Equal(StageStatus.Waiting, Tilts(Series(waiting, (0, 0, 0))));
        Assert.Equal(StageStatus.DoneWithWarning, Tilts(Series(done, (0, 0, 1))));
        Assert.Equal(StageStatus.Done, Tilts(Series(done, (0, 0, 0))));
        // Without any tilt there is nothing done.
        Assert.Equal(StageStatus.Waiting, Tilts(Series(done, (0, 0, 0)) with { Tilts = [] }));
    }

    [Fact]
    public void AStepOfSeveralStagesShowsItsFirstWithoutAResult()
    {
        var s = Series(WarpTomoCompletionState.Unknown, (0, 0, 0));
        s.State = WarpTomoSeriesState.Imported;
        s.Stages = new Dictionary<string, StageStatus>
        {
            ["stack"] = StageStatus.Done, ["align"] = StageStatus.Running, ["miss"] = StageStatus.Off,
            ["ctf"] = StageStatus.Waiting, ["reconstruct"] = StageStatus.DoneWithWarning, ["thumbnail"] = StageStatus.Done
        };
        var steps = WarpTomoSession.StepStatuses(s);
        Assert.Equal((StageStatus.Done, StageStatus.Running, StageStatus.Off, StageStatus.DoneWithWarning),
            (steps["import"], steps["align"], steps["miss"], steps["reconstruct"]));
        Assert.Equal(StageStatus.Off, steps["match"]);

        s.Steps = steps;
        Assert.Null(s.FailedStep);
        s.Steps = new Dictionary<string, StageStatus>(steps) { ["ctf"] = StageStatus.Failed, ["export"] = StageStatus.Failed };
        Assert.Equal("ctf", s.FailedStep);
        Assert.False(s.HeldAtCheckpoint);
        s.Steps = new Dictionary<string, StageStatus>(steps) { ["reconstruct"] = StageStatus.Held };
        Assert.True(s.HeldAtCheckpoint);
    }

    [Fact]
    public void GrowingCoversAcquiringReopenedAndMissingMovies()
    {
        var missing = new WarpTomoCompletionState(WarpTomoCompletionSignal.AdaptiveQuiet, false, [new(WarpTomoWaitKind.MissingMovies, 1)], []);
        var s = Series(WarpTomoCompletionState.Unknown, (0, 0, 0));
        s.State = WarpTomoSeriesState.Collecting;
        Assert.True(s.Growing);
        s.State = WarpTomoSeriesState.Imported;
        Assert.False(s.Growing);
        s.State = WarpTomoSeriesState.Reopened;
        Assert.True(s.Growing);
        s.State = WarpTomoSeriesState.Waiting;
        s.Completion = missing;
        Assert.Equal((true, true), (s.Growing, s.AwaitsMovies));
    }

    [Fact]
    public void AnUnknownDefocusOrResolutionIsNullNotZero()
    {
        using var synthetic = new SyntheticTiltSeries();
        var series = synthetic.Series([-3, 0, 3]);
        Assert.Equal((null, null), WarpTomoSession.CtfReadings(series));

        // The defocus at the tilt nearest 0°, in µm.
        series.GridCTFDefocus = new CubicGrid(new int3(1, 1, 3), [2.1f, 2.5f, 2.9f]);
        series.CTFResolutionEstimate = 6.5m;
        Assert.Equal((6.5, 2.5), (WarpTomoSession.CtfReadings(series).ResolutionAngstrom, Math.Round(WarpTomoSession.CtfReadings(series).DefocusMicrometer!.Value, 3)));

        series.GridCTFDefocus = new CubicGrid(new int3(1, 1, 3), [2.1f, float.NaN, 2.9f]);
        Assert.Null(WarpTomoSession.CtfReadings(series).DefocusMicrometer);
    }

    [Fact]
    public void MotionAndCtfCountsMoviesBesideItsSeries()
    {
        var summary = new WarpTomoSessionSummary(3300, 1523, 1777, 0, 0, 0, 0, null, true, 0, null, 0, 0, 0, [], null, null, new(0, 0, 0, 0, 0, 0),
            new(WarpTomoCheckpointPhase.Collecting, 0, 10, null, null, false, true, "", new()), WarpTomoDenoiserStatus.Unknown);

        Assert.Equal("1,523 of 3,300 movies", WarpTomoText.Movies(summary));
        Assert.Equal("1,520 of 3,300 movies · 3 failed", WarpTomoText.Movies(summary with { Processed = 1520, Failed = 3 }));
    }

    [Fact]
    public void ASavedSummaryReadsAsStopped()
    {
        var summary = new WarpTomoSessionSummary(12, 12, 0, 0, 0, 2, 2, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), true, 2, null, 0, 0, 0,
            [new(2, "TS_02", "align")], null, 30, new(0, 0, 0, 1, 0, 1),
            new(WarpTomoCheckpointPhase.Settled, 3, 3, 84.3, false, false, false, "", new()), WarpTomoDenoiserStatus.Unknown with { Enabled = true, Version = 2, HasModel = true });
        var round = WarpTomoSession.Stopped(JsonSerializer.Deserialize<WarpTomoSessionSummary>(JsonSerializer.Serialize(summary))!);
        Assert.Equal((new WarpTomoSeriesFailure(2, "TS_02", "align"), false, (double?)null), (Assert.Single(round.FailedSeries), round.Running, round.TiltRate));
        // The card's pie and figures come from the saved summary alone.
        Assert.Equal(summary.ByState, round.ByState);
        Assert.Equal(("84.3° · not flipped", "Model v2"), (WarpTomoExpandedView.CheckpointText(round.Checkpoint), WarpTomoText.Denoiser(round.Denoiser)));
        // A summary saved without them does not read: the card shows the job's status until the session saves a new one.
        var older = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(summary))!.AsObject();
        older.Remove(nameof(WarpTomoSessionSummary.ByState));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<WarpTomoSessionSummary>(older.ToJsonString()));
    }

    private static WarpTomoSeries Series(WarpTomoCompletionState completion, (int Issued, int Running, int Failed) movies) => new()
    {
        Name = "TS_01", State = WarpTomoSeriesState.Collecting, Completion = completion, TiltMovies = movies,
        Tilts = [new() { ZValue = 0, MovieName = "TS_01_000.mrc" }, new() { ZValue = 1, MovieName = "TS_01_001.mrc", AngleDegrees = 3 }]
    };
}
