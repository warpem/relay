using System.Globalization;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;
using Refund.Services.LiveSession;

namespace Refund.Tests.WarpTomo;

// The series stages after the import, through the checkpoint, on the Live and Heavy lanes' mock workers.
public sealed partial class WarpTomoMockWorkerTests
{
    const float MdocAxis = 85;
    static readonly float[] SeriesAngles = [0, 20, -20, 40, -40];

    static WarpTomoSettings SeriesSettings(WarpTomoSettings s) => s with
    {
        Completion = new() { MinimumTilts = SeriesAngles.Length, QuietFloorMinutes = .05m },
        // 64 voxels along each axis: the denoiser's training window.
        Import = new() { TomogramXPx = 256, TomogramYPx = 256, TomogramZPx = 256, MinUsableTilts = 3 },
        Alignment = new() { AlignmentPixelSizeAngstrom = 4 },
        Checkpoint = new() { SeriesForTiltAxis = 2, SeriesForHandedness = 2 },
        Reconstruction = new() { PixelSizeAngstrom = 4 }
    };
    static WarpTomoSettings Known(WarpTomoSettings s, decimal axis, WarpTomoHandedness handedness) =>
        SeriesSettings(s) with { Checkpoint = new() { TiltAxis = WarpTomoAxisSource.Known, KnownAxisDegrees = axis, DefocusHandedness = handedness } };

    /// <summary>
    /// Every stage but the denoising is done; the denoising waits for the denoiser, which these tests leave untrained, and
    /// particle export may wait for score bounds.
    /// </summary>
    static bool Finished(WarpTomoSeries s) => s.State == WarpTomoSeriesState.Imported && s.Stages.Count > 0 && s.ActiveStage.Length == 0 &&
        s.Stages.Where(x => x.Key != "denoise" && !(x.Key == "export" && s.ExportReason == "waiting for score bounds"))
            .All(x => x.Value is StageStatus.Done or StageStatus.DoneWithWarning or StageStatus.Off);
    static TiltSeries Metadata(Fixture f, string name) => new(Path.Combine(f.Session.SeriesDirectory, name + ".tomostar"));
    static TiltSeries Snapshot(Fixture f, string name, string stage) => new(Path.Combine(f.Session.SeriesDirectory, "stages", $"{name}.{stage}.tomostar"));

    // Retry all runs MissAlignment again, with the stages after it, on the series it failed on, under one history entry;
    // the series it succeeded on keep their results.
    [Fact]
    public async Task RetryAllRunsMissAlignmentAgainWhereItFailed()
    {
        await using var f = new Fixture(s => Known(s, 84, WarpTomoHandedness.Flipped));
        f.WriteSeries("good"); f.WriteSeries("missfail");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        int MissRuns(string name) => Named(f, name).Runs.Count(r => r.Stages.Contains("miss"));
        var good = Named(f, "good").Completed; int runs = MissRuns("missfail"), history = f.Session.Setup.History.Count;
        Assert.Equal(["missfail"], f.Session.Series.Where(WarpTomoSession.MissAlignmentFailed).Select(s => s.Name));

        Assert.Equal(1, f.Session.RetryFailedMissAlignment("tester"));
        Assert.Equal((history + 1, "Ran MissAlignment of 1 series again"), (f.Session.Setup.History.Count, f.Session.Setup.History[^1].SeriesAction));
        Assert.Empty(f.Session.Series.Where(WarpTomoSession.MissAlignmentFailed));
        await f.UntilAsync(() => MissRuns("missfail") == runs + 1 && Finished(Named(f, "missfail")), 120);
        Assert.Contains("exited with code 1", Named(f, "missfail").Miss!.Error);
        Assert.Equal(good, Named(f, "good").Completed);
        // The mock fails it again: it is listed again.
        Assert.Equal(["missfail"], f.Session.Series.Where(WarpTomoSession.MissAlignmentFailed).Select(s => s.Name));
    }

    // A finished task whose output this host sees only later stays in flight and is read again: the stage takes the
    // output once it is there, within MissingOutputGrace, rather than failing at the first look.
    [Fact]
    public async Task AnOutputThatShowsUpLateIsTaken()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("late");
        await f.StartAsync(workerArgs: ["--mock-skip-command", WorkerCommandNames.TomoSlabThumbnail, "--mock-skip-path", "late"]);
        string Thumbnail(string name) => Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionSlabThumbnailPath(name, 4));
        var layout = new QueueLayout(f.Identity.LaneQueue("live"));
        bool Reported() => Directory.EnumerateFiles(layout.Done).Any(p => Path.GetFileName(p).Contains("-late-") && TaskItem.FromJson(File.ReadAllText(p)).Main.Any(c => c.Name == WorkerCommandNames.TomoSlabThumbnail));
        await f.UntilAsync(() => f.Session.Series.Count == 2 && Finished(Named(f, "A")) && Reported(), 120);
        await f.PassesAsync();
        var late = Named(f, "late");
        Assert.Equal((null, StageStatus.Queued), (late.StageFailure, late.Stages["thumbnail"]));
        Assert.True(Reported());

        File.Copy(Thumbnail("A"), Thumbnail("late"));
        await f.UntilAsync(() => Finished(Named(f, "late")), 60);
        late = Named(f, "late");
        Assert.Equal((null, Thumbnail("late")), (late.StageFailure, late.ThumbnailPath));
    }

    // A worker runs a task's commands in order, its log showing each one it finished: the stage it is in is running, those
    // before done and those after queued; the lane's load names the stage.
    [Fact]
    public async Task ATaskShowsTheStageItsWorkerIsIn()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        await f.StopAsync();
        await f.StartAsync(worker: false);
        f.Session.Apply(f.Session.Settings with { SeriesCtf = f.Session.Settings.SeriesCtf with { HighResolutionAngstrom = 8 } }, appliedBy: "tester");
        var layout = new QueueLayout(f.Identity.LaneQueue("live"));
        await f.UntilAsync(() => Directory.EnumerateFiles(layout.Pending).Count() == 2 && f.Session.Series.All(s => s.ActiveStage.Length > 0));
        string pending = Directory.EnumerateFiles(layout.Pending).Single(p => Path.GetFileName(p).Contains("-A-")), id = Path.GetFileNameWithoutExtension(pending);
        var task = TaskItem.FromJson(File.ReadAllText(pending));
        var commands = task.Main.Select(c => c.Name).ToArray();
        string claim = Path.Combine(layout.Running, "worker-0", Path.GetFileName(pending)), log = Path.Combine(f.Identity.LaneLogs("live"), id + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(claim)!); Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.Move(pending, claim);
        StageStatus[] Shown() { var a = Named(f, "A"); return [a.Stages["ctf"], a.Stages["reconstruct"], a.Stages["thumbnail"]]; }
        await f.PassesAsync();
        Assert.Equal([StageStatus.Running, StageStatus.Queued, StageStatus.Queued], Shown());

        // Past the CTF's commands (its fit, then the wait for its writes), with an init and an output line between.
        int ctfCommands = Array.IndexOf(commands, WorkerCommandNames.TomoProcessCTF) + 2;
        Assert.Equal(WorkerCommandNames.WaitAsyncTasks, commands[ctfCommands - 1]);
        File.WriteAllLines(log, [
            "2026-12-06 11:00:00.000 [time] init:LoadStack 12 ms", "2026-12-06 11:00:00.100 Fitting 41 tilts",
            .. commands.Take(ctfCommands).Select((c, i) => $"2026-12-06 11:00:{i + 1:00}.000 [time] {c} 1500 ms")]);
        await f.UntilAsync(() => Shown()[0] == StageStatus.Done);
        Assert.Equal([StageStatus.Done, StageStatus.Running, StageStatus.Queued], Shown());
        Assert.Equal($"A · {WarpTomoSession.StageName("reconstruct")}", Assert.Single(f.Session.Overview.Lanes.Single(l => l.Lane == WarpTomoSession.Live).Running));

        // A read while the worker writes the log anew finds it shorter: the stage shown stays.
        File.WriteAllText(log, "");
        await f.PassesAsync();
        Assert.Equal([StageStatus.Done, StageStatus.Running, StageStatus.Queued], Shown());
        await f.StopAsync();
    }

    // Two series estimate the tilt axis from their searched alignments and the defocus handedness from their alignments
    // with that axis fixed; then both go through MissAlignment, the CTF, reconstruction and the slab thumbnail. Loaded
    // again, nothing is made anew.
    [Fact]
    public async Task SeriesAreReconstructedAfterTheCheckpointSettles()
    {
        await using var f = new Fixture(SeriesSettings);
        f.WriteSeries("A"); f.WriteSeries("B");
        // Copied with their time stamps kept: the files say they were written six years ago.
        foreach (string movie in Directory.EnumerateFiles(Path.Combine(f.Root, "input"), "*.mrc", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(movie, DateTime.UtcNow.AddYears(-6));
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);

        var checkpoint = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, 2, 2, false, false, false), (checkpoint.Phase, checkpoint.Collected, checkpoint.Needed, checkpoint.Flipped, checkpoint.HandednessStale, checkpoint.Holds));
        Assert.Equal(["A", "B"], checkpoint.State.Members.Order());
        double axis = checkpoint.AxisDegrees!.Value;
        // The mock's searched axes land within 1.5° of where the search starts: the mdoc's axis.
        Assert.InRange(axis, MdocAxis - 1.5, MdocAxis + 1.5);
        Assert.All(checkpoint.State.AxisMembers, m => Assert.InRange(m.DeviationDegrees!.Value, -3, 3));
        Assert.Equal(2, checkpoint.State.Handedness!.UsableMembers);

        foreach (var s in f.Session.Series)
        {
            Assert.All(s.Stages.Where(x => x.Key is not ("denoise" or "match" or "export")), x => Assert.Equal(StageStatus.Done, x.Value));
            Assert.Equal((StageStatus.Off, StageStatus.Off), (s.Stages["match"], s.Stages["export"]));
            // Two tomograms are fewer than the denoiser's first training needs.
            Assert.Equal(StageStatus.Waiting, s.Stages["denoise"]);
            Assert.Null(s.StageFailure);
            // Aligned again with the consensus axis fixed, which the mock keeps exactly.
            var metadata = Metadata(f, s.Name);
            Assert.All(metadata.TiltAxisAngles, a => Assert.Equal((float)axis, a, 1e-3f));
            Assert.Equal(axis, s.AlignedAxisDegrees!.Value, 1e-3);
            Assert.False(metadata.AreAnglesInverted);
            Assert.NotNull(metadata.OptionsCTF);
            Assert.Equal(new float3(256, 256, 256), metadata.VolumeDimensionsPhysical);
            Assert.Equal((8, 0, ""), (s.Miss!.StepsTotal, s.Miss.StepsFailed, s.Miss.Error));
            // The CTF was fitted on MissAlignment's result.
            Assert.Equal(Snapshot(f, s.Name, "miss").TiltAxisOffsetX, metadata.TiltAxisOffsetX);
            Assert.NotEqual(Snapshot(f, s.Name, "align").TiltAxisOffsetX, metadata.TiltAxisOffsetX);
            // The Series detail's per-tilt results: tiltalign's residual of each kept tilt and the alignment's axis
            // offsets, MissAlignment's changes, and the CTF fit's defocus with the power spectra kept beside it.
            var evidence = f.Session.SeriesEvidence(s.Name);
            var aligned = Snapshot(f, s.Name, "align");
            Assert.Equal(aligned.TiltAxisOffsetX.Select(v => (double)v), evidence.Alignment.Select(t => t.ShiftXAngstrom));
            Assert.Equal(aligned.TiltAxisOffsetY.Select(v => (double)v), evidence.Alignment.Select(t => t.ShiftYAngstrom));
            Assert.All(evidence.Alignment, t => Assert.True(t.Used && t.ResidualNanometer > 0));
            Assert.Equal(s.AlignedResidualNanometer!.Value, evidence.Alignment.Average(t => t.ResidualNanometer!.Value), 2);
            Assert.Equal((8, metadata.NTilts), (evidence.Miss.StepsTotal, evidence.Miss.Tilts.Count));
            Assert.Equal(metadata.NTilts, evidence.Ctf.Count);
            Assert.All(evidence.Ctf, t => Assert.True(t.DefocusMicrometer > 0));
            Assert.NotNull(evidence.CtfSeriesPath);
            Assert.True(File.Exists(s.TomogramPath)); Assert.True(File.Exists(s.ThumbnailPath));
            Assert.Equal(Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionSlabThumbnailPath(s.Name, 4)), s.ThumbnailPath);
            var volume = f.Session.Volume(s.TomogramPath);
            Assert.All(new[] { volume.X, volume.Y, volume.Z }, n => Assert.InRange(n * volume.PixelSizeAngstrom, 256 - volume.PixelSizeAngstrom, 256 + volume.PixelSizeAngstrom));
            // Denoising trains on half-tomograms from frames.
            Assert.True(File.Exists(Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionOddPath(s.Name, 4))));
            Assert.True(File.Exists(Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionEvenPath(s.Name, 4))));
        }

        // Each series' runs: its import, then every stage in a run that finished; the session's start and the checkpoint settling.
        foreach (var s in f.Session.Series)
        {
            Assert.Equal(["import"], s.Runs[0].Stages);
            Assert.All(s.Runs, r => Assert.True(r.Outcome != WarpTomoRunOutcome.Open && r.FinishedAt >= r.IssuedAt && (r.StartedAt == null || r.StartedAt >= r.IssuedAt)));
            var done = s.Runs.Where(r => r.Outcome == WarpTomoRunOutcome.Done).SelectMany(r => r.Stages).ToHashSet();
            Assert.Superset(done, new HashSet<string> { "import", "stack", "align", "miss", "ctf", "reconstruct", "thumbnail" });
        }
        var overview = f.Session.Overview;
        Assert.Equal(2, overview.Timeline.Count);
        // A task's run is drawn on the lane it ran on: the CTF fit with the reconstruction after it, on Live.
        Assert.All(overview.Timeline, row => Assert.Contains(row.Segments, g => g.Current && g.Stages.SequenceEqual(["ctf", "reconstruct", "thumbnail"]) && g.Lane == WarpTomoSession.Live));
        Assert.Equal([WarpTomoMarkKind.Started, WarpTomoMarkKind.Checkpoint], overview.Marks.Select(m => m.Kind));
        Assert.Equal($"{axis:0.0}° · not flipped", overview.Marks[1].Text);
        // The tilts are placed when the session found them, on the clock its runs are on, not by their files' time stamps.
        Assert.All(overview.Timeline, row => Assert.True(row.FirstTiltAt >= overview.Marks[0].At.AddSeconds(-1) && row.LastTiltAt <= row.Segments.Max(g => g.End),
            $"{row.Name}: tilts {row.FirstTiltAt:O}–{row.LastTiltAt:O}, started {overview.Marks[0].At:O}"));

        var series = f.Session.Series.ToDictionary(s => s.Name);
        await f.StopAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();
        Assert.Equal(checkpoint.State.AxisDegrees, f.Session.Checkpoint.AxisDegrees);
        Assert.Equal(WarpTomoCheckpointPhase.Settled, f.Session.Checkpoint.Phase);
        Assert.All(f.Session.Series, s => Assert.Equal(series[s.Name].Completed, s.Completed));
        Assert.All(f.Session.Series, s => Assert.True(Finished(s)));
        // The runs and events are saved: loaded again, the timeline is the same and ends with the stop.
        Assert.All(f.Session.Series, s => Assert.Equal(Runs(series[s.Name]), Runs(s)));
        Assert.Equal([WarpTomoMarkKind.Started, WarpTomoMarkKind.Checkpoint, WarpTomoMarkKind.Stopped], f.Session.Overview.Marks.Select(m => m.Kind));
        Assert.True(f.Session.EverStarted);
        var written = series.Values.ToDictionary(s => s.Name, s => File.GetLastWriteTimeUtc(s.TomogramPath));
        await f.StartAsync(heavy: true);
        await Task.Delay(3000);
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal(series[s.Name].Completed, s.Completed);
            Assert.Equal(written[s.Name], File.GetLastWriteTimeUtc(s.TomogramPath));
        });
    }

    static IEnumerable<(string, string, DateTime, DateTime?, DateTime?, WarpTomoRunOutcome)> Runs(WarpTomoSeries s) =>
        s.Runs.Select(r => (string.Join(",", r.Stages), r.Lane, r.IssuedAt, r.StartedAt, r.FinishedAt, r.Outcome));

    // The checkpoint is saved as it collects: a series aligned before a reload stays its member, held after alignment, and
    // the estimate goes on once the next one aligns. Members named "flipped" make the mock's handedness flipped.
    [Fact]
    public async Task TheCheckpointCollectsOverAReload()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false } });
        f.WriteSeries("flipped1");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Collecting, Collected: 1 }
                                 && f.Session.Series.SingleOrDefault() is { ActiveStage: "" } s && s.Stages["align"] == StageStatus.Done);
        var first = f.Session.Series.Single();
        Assert.Equal(StageStatus.Off, first.Stages["miss"]);
        Assert.All(["ctf", "reconstruct", "thumbnail"], stage => Assert.Equal(StageStatus.Held, first.Stages[stage]));
        Assert.True(f.Session.Checkpoint.Holds);
        await f.StopAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();

        var restored = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Collecting, 1, 2), (restored.Phase, restored.Collected, restored.Needed));
        Assert.Equal(["flipped1"], restored.State.Members);
        Assert.Equal(first.AlignedAt, f.Session.Series.Single().AlignedAt);

        f.WriteSeries("flipped2");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        var settled = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, true, 0), (settled.Phase, settled.Flipped, settled.State.Generation));
        Assert.All(f.Session.Series, s =>
        {
            var metadata = Metadata(f, s.Name);
            Assert.True(metadata.AreAnglesInverted);
            Assert.All(metadata.TiltAxisAngles, a => Assert.Equal((float)settled.AxisDegrees!.Value, a, 1e-3f));
        });
        // The first member was aligned again with the axis fixed.
        Assert.True(f.Session.Series.Single(s => s.Name == "flipped1").AlignedAt > first.AlignedAt);

        // The defocus handedness was estimated with the axis, from each member's searched alignment, in a folder of its own.
        var handInputs = Directory.GetDirectories(Path.Combine(f.Identity.SessionDirectory, "checkpoint"), "defocus-handedness-0-*").Single();
        Assert.Equal(["flipped1.xml", "flipped2.xml"], Directory.GetFiles(handInputs).Select(Path.GetFileName).Order());
        Assert.All(["flipped1", "flipped2"], name =>
        {
            var input = new TiltSeries(Path.Combine(handInputs, name + ".tomostar"));
            Assert.Equal(name, input.RootName);
            double searched = settled.State.AxisMembers.Single(m => m.Series == name).AxisDegrees!.Value;
            Assert.All(input.TiltAxisAngles, a => Assert.Equal((float)searched, a, 1e-3f));
            Assert.Null(input.OptionsCTF);
        });

        // Re-estimate restarts the checkpoint from the series that were not its members: they align with a search, and the
        // earlier members wait for the new axis.
        f.WriteSeries("flipped3"); f.WriteSeries("flipped4");
        await f.UntilAsync(() => f.Session.Series.Count == 4 && f.Session.Series.All(Finished), 120);
        f.Session.ReEstimateCheckpoint();
        var restarted = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Collecting, 1, true, null), (restarted.Phase, restarted.State.Generation, restarted.Holds, restarted.AxisDegrees));
        Assert.Equal(["flipped3", "flipped4"], restarted.State.Members.Order());
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.All(Finished), 120);
        var again = f.Session.Checkpoint;
        Assert.Equal(["flipped3", "flipped4"], again.State.Members.Order());
        Assert.Equal(["flipped3", "flipped4"], again.State.AxisMembers.Select(m => m.Series).Order());
        Assert.Equal((1, true), (again.State.Generation, again.Flipped));
        Assert.All(f.Session.Series, s => Assert.All(Metadata(f, s.Name).TiltAxisAngles, a => Assert.Equal((float)again.AxisDegrees!.Value, a, 1e-3f)));
    }

    // The tilt axis is estimated from more series than the defocus handedness, which takes the first of them.
    [Fact]
    public async Task TheHandednessIsEstimatedFromTheFirstOfTheAxisMembers()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with
        {
            MissAlignment = new() { Enabled = false }, Checkpoint = new() { SeriesForTiltAxis = 3, SeriesForHandedness = 2 }
        });
        f.WriteSeries("flipped1");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Collecting, Collected: 1 });
        Assert.Equal(3, f.Session.Checkpoint.Needed);
        f.WriteSeries("flipped2"); f.WriteSeries("flipped3");
        await f.UntilAsync(() => f.Session.Series.Count == 3 && f.Session.Series.All(Finished), 120);

        var settled = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, true), (settled.Phase, settled.Flipped));
        Assert.Equal(3, settled.State.AxisMembers.Count);
        var handInputs = Directory.GetDirectories(Path.Combine(f.Identity.SessionDirectory, "checkpoint"), "defocus-handedness-0-*").Single();
        Assert.Equal(settled.State.Members.Take(2).Select(name => name + ".xml").Order(), Directory.GetFiles(handInputs).Select(Path.GetFileName).Order());
        Assert.Equal(settled.State.Members.Take(2), settled.State.Handedness!.Members.Select(m => m.Series));
    }

    // Without other series, Re-estimate takes the earlier members again: their alignments are searched anew and the
    // checkpoint settles.
    [Fact]
    public async Task ReEstimateWithoutOtherSeriesReusesTheEarlierMembers()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        var aligned = f.Session.Series.ToDictionary(s => s.Name, s => s.AlignedAt);

        f.Session.ReEstimateCheckpoint();
        Assert.Equal((WarpTomoCheckpointPhase.Collecting, 1), (f.Session.Checkpoint.Phase, f.Session.Checkpoint.State.Generation));
        Assert.Equal(["A", "B"], f.Session.Checkpoint.State.Members.Order());
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.All(Finished), 120);
        Assert.Equal(["A", "B"], f.Session.Checkpoint.State.AxisMembers.Select(m => m.Series).Order());
        Assert.All(f.Session.Series, s => Assert.True(s.AlignedAt > aligned[s.Name]));
    }

    // A starting-axis edit restarts the checkpoint with the same members, whose searched alignments converge to the same axis
    // and verdict: the stages after the alignment end with the same keys but are made anew, so the metadata again carries
    // the flip, the MissAlignment grids and the CTF.
    [Fact]
    public async Task AnEstimateThatConvergesAgainRedoesTheStagesAfterTheAlignment()
    {
        await using var f = new Fixture(SeriesSettings);
        f.WriteSeries("flipped1"); f.WriteSeries("flipped2");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        var before = f.Session.Series.ToDictionary(s => s.Name, s => (s.Completed, Tomogram: File.GetLastWriteTimeUtc(s.TomogramPath)));
        double axis = f.Session.Checkpoint.AxisDegrees!.Value;

        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { Checkpoint = f.Session.Settings.Checkpoint with { StartingAxisDegrees = (decimal)MdocAxis } });
        Assert.Equal((WarpTomoCheckpointPhase.Collecting, 0, 1), (f.Session.Checkpoint.Phase, f.Session.Checkpoint.Collected, f.Session.Checkpoint.State.Generation));
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.All(Finished), 120);

        Assert.Equal(axis, f.Session.Checkpoint.AxisDegrees!.Value, 1e-6);
        foreach (var s in f.Session.Series)
        {
            Assert.Equal(before[s.Name].Completed, s.Completed);
            Assert.True(File.GetLastWriteTimeUtc(s.TomogramPath) > before[s.Name].Tomogram);
            var metadata = Metadata(f, s.Name);
            Assert.True(metadata.AreAnglesInverted);
            Assert.NotNull(metadata.OptionsCTF);
            Assert.Equal(new int3(3, 3, SeriesAngles.Length), metadata.GridMovementX.Dimensions);
            Assert.True(Snapshot(f, s.Name, "miss").AreAnglesInverted);
        }
    }

    // A member that fails after the checkpoint settled is replaced by the next series, and the defocus handedness is
    // estimated again with it.
    [Fact]
    public async Task AMemberLostAfterTheCheckpointSettledIsReplaced()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false } });
        f.WriteSeries("flipped1"); f.WriteSeries("flipped2"); f.WriteSeries("flipped3");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 3 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        var settled = f.Session.Checkpoint.State;
        string lost = settled.Members[0], kept = settled.Members[1];
        string successor = f.Session.Series.Single(s => !settled.Members.Contains(s.Name)).Name;

        // Within ±1° only the untilted image is left, fewer than the import needs.
        f.Session.Trim(lost, 1);
        await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == lost).State == WarpTomoSeriesState.Failed
                                 && f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Settled, HandednessStale: false } c && c.State.Members.Contains(successor)
                                 && f.Session.Series.Where(s => s.Name != lost).All(Finished), 120);
        var replaced = f.Session.Checkpoint;
        Assert.Equal([kept, successor], replaced.State.Members.Order());
        Assert.NotEqual(settled.Handedness!.Inputs, replaced.State.Handedness!.Inputs);
        Assert.Equal((true, settled.AxisDegrees), (replaced.Flipped, replaced.AxisDegrees));
    }

    // Switching aligners deletes what the previous one left, so the import reads the new alignment's files; with
    // DeleteIntermediateFiles, only the stack, its tilt angles and its thumbnails stay.
    [Fact]
    public async Task AnotherAlignerReadsOnlyItsOwnFiles()
    {
        await using var f = new Fixture(s => Known(s, 84, WarpTomoHandedness.NotFlipped) with { MissAlignment = new() { Enabled = false } });
        f.WriteSeries("A");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { } s && Finished(s), 120);
        await f.StopAsync();
        // An Etomo run leaves its cut views in its own folder, which the import reads first.
        string stack = Path.Combine(f.Session.SeriesDirectory, TiltSeries.TiltStackDirName, "A");
        Directory.CreateDirectory(Path.Combine(stack, "A_Imod"));
        File.WriteAllText(Path.Combine(stack, "A_Imod", "A_cutviews0.rawtlt"), "40.00\n");
        var aligned = f.Session.Series.Single().AlignedAt;

        f.Session.Apply(f.Session.Settings with { Alignment = f.Session.Settings.Alignment with { Aligner = WarpTomoAligner.AreTomo3, DeleteIntermediateFiles = true } });
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Single() is { } s && Finished(s) && s.AlignedAt > aligned, 120);
        Assert.All(Metadata(f, "A").UseTilt, Assert.True);
        Assert.Equal(["A.rawtlt", "A.st", TiltSeries.TiltStackThumbnailDirName], Directory.EnumerateFileSystemEntries(stack).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // AreTomo searches the tilt axis in passes, each from the previous pass' consensus, and fixes the last pass' consensus;
    // nothing after the alignment runs until then.
    [Fact]
    public async Task AreTomoSearchesTheTiltAxisInPasses()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with
        {
            MissAlignment = new() { Enabled = false }, Alignment = SeriesSettings(s).Alignment with { Aligner = WarpTomoAligner.AreTomo3 },
            Checkpoint = new() { SeriesForTiltAxis = 2, SeriesForHandedness = 2, AxisSearchPasses = 3 }
        });
        f.WriteSeries("flipped1"); f.WriteSeries("flipped2");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Collecting, AxisPass: 2 });
        Assert.Equal((3, 0), (f.Session.Checkpoint.AxisPassCount, f.Session.Checkpoint.Collected));
        Assert.Single(f.Session.Checkpoint.State.AxisPasses);
        Assert.All(f.Session.Series, s => Assert.Equal(StageStatus.Held, s.Stages["ctf"]));
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 180);

        var settled = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, 2, 0), (settled.Phase, settled.State.AxisPasses.Count, settled.AxisPassCount));
        Assert.All(f.Session.Series, s => Assert.All(Metadata(f, s.Name).TiltAxisAngles, a => Assert.Equal((float)settled.AxisDegrees!.Value, a, 1e-3f)));
    }

    // A snapshot that cannot be read makes its stage and those after it anew; the session goes on.
    [Fact]
    public async Task AnUnreadableSnapshotIsMadeAnew()
    {
        await using var f = new Fixture(s => Known(s, 84, WarpTomoHandedness.NotFlipped) with { MissAlignment = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        await f.StopAsync();
        var aligned = f.Session.Series.ToDictionary(s => s.Name, s => s.AlignedAt);
        File.WriteAllText(Path.Combine(f.Session.SeriesDirectory, "stages", "A.align.xml"), "not metadata");

        // The CTF is made from the alignment's snapshot.
        f.Session.Apply(f.Session.Settings with { SeriesCtf = f.Session.Settings.SeriesCtf with { HighResolutionAngstrom = 9 } });
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.All(s => Finished(s) && s.Stages["ctf"] == StageStatus.Done) && f.Session.Series.Single(s => s.Name == "A").AlignedAt > aligned["A"], 120);
        Assert.Equal(aligned["B"], f.Session.Series.Single(s => s.Name == "B").AlignedAt);
        Assert.All(f.Session.Series, s => Assert.Null(s.StageFailure));
        new TiltSeries(Path.Combine(f.Session.SeriesDirectory, "stages", "A.align.tomostar")).ThrowIfMetaUnreadable();
    }

    // With both values known nothing is estimated. A failed alignment is kept with the key it failed under and holds the
    // series' later stages; a MissAlignment run that fails is a warning, and the series goes on from its alignment; steps
    // that fail keep MissAlignment's result, or revert to the alignment when the settings say so.
    [Fact]
    public async Task FailedStagesHoldTheirSeriesAndMissAlignmentFailuresAreWarnings()
    {
        await using var f = new Fixture(s => Known(s, 84, WarpTomoHandedness.Flipped));
        f.WriteSeries("good"); f.WriteSeries("broken"); f.WriteSeries("missfail"); f.WriteSeries("missnan");
        await f.StartAsync(failCommand: global::Warp.Workers.WorkerCommandNames.TomoEtomoPatchTrack, failPath: "broken", heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 4 && f.Session.Series.Where(s => s.Name != "broken").All(Finished)
                                 && f.Session.Series.Single(s => s.Name == "broken").Stages.GetValueOrDefault("align") == StageStatus.Failed, 120);
        Assert.Equal((WarpTomoCheckpointPhase.Manual, false, 84.0, true), (f.Session.Checkpoint.Phase, f.Session.Checkpoint.Holds, f.Session.Checkpoint.AxisDegrees, f.Session.Checkpoint.Flipped));
        var series = f.Session.Series.ToDictionary(s => s.Name);

        var broken = series["broken"];
        Assert.Equal("align", broken.StageFailure!.Stage);
        Assert.Contains("mock", broken.StageFailure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StageStatus.Done, broken.Stages["stack"]);
        Assert.All(["miss", "ctf", "reconstruct", "thumbnail"], stage => Assert.Equal(StageStatus.Blocked, broken.Stages[stage]));
        Assert.Equal(("", ""), (broken.TomogramPath, broken.ThumbnailPath));

        Assert.All(["good", "missfail", "missnan"], name =>
        {
            var metadata = Metadata(f, name);
            Assert.True(metadata.AreAnglesInverted);
            Assert.All(metadata.TiltAxisAngles, a => Assert.Equal(84f, a, 1e-3f));
        });
        Assert.Equal(StageStatus.Done, series["good"].Stages["miss"]);
        // MissAlignment ran with the defocus handedness in its metadata.
        Assert.True(Snapshot(f, "good", "miss").AreAnglesInverted);
        var missfail = series["missfail"];
        Assert.Equal(StageStatus.DoneWithWarning, missfail.Stages["miss"]);
        Assert.Contains("exited with code 1", missfail.Miss!.Error);
        Assert.Equal(Snapshot(f, "missfail", "align").TiltAxisOffsetX, Metadata(f, "missfail").TiltAxisOffsetX);
        var missnan = series["missnan"];
        Assert.Equal(StageStatus.DoneWithWarning, missnan.Stages["miss"]);
        Assert.Equal((8, 2, ""), (missnan.Miss!.StepsTotal, missnan.Miss.StepsFailed, missnan.Miss.Error));
        Assert.Equal([3, 6], missnan.Miss.FailedSteps);
        Assert.Equal(Snapshot(f, "missnan", "miss").TiltAxisOffsetX, Metadata(f, "missnan").TiltAxisOffsetX);
        // The runs end as their steps do: MissAlignment's warnings are done, the failed alignment's run failed.
        Assert.All(["good", "missfail", "missnan"], name => Assert.DoesNotContain(series[name].Runs, r => r.Outcome == WarpTomoRunOutcome.Failed));
        Assert.All(["missfail", "missnan"], name => Assert.Contains(series[name].Runs, r => r.Stages.Contains("miss") && r.Outcome == WarpTomoRunOutcome.Done));
        Assert.Equal(WarpTomoRunOutcome.Failed, broken.Runs.Last(r => r.Stages.Contains("align")).Outcome);
        Assert.Equal(StageStatus.Failed, broken.Steps["align"]);

        // Reverting on failed steps makes the CTF of the series whose steps failed anew from its alignment; the others keep theirs.
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { MissAlignment = f.Session.Settings.MissAlignment with { OnFailedStep = WarpTomoFailedStep.RevertToGlobalAlignment } });
        Assert.All(["ctf", "reconstruct", "thumbnail"], stage => Assert.Equal(StageStatus.Outdated, f.Session.Series.Single(s => s.Name == "missnan").Stages[stage]));
        Assert.All(f.Session.Series.Where(s => s.Name is "good" or "missfail"), s => Assert.True(Finished(s)));
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => Finished(f.Session.Series.Single(s => s.Name == "missnan")), 60);
        Assert.Equal(Snapshot(f, "missnan", "align").TiltAxisOffsetX, Metadata(f, "missnan").TiltAxisOffsetX);
        Assert.Equal(series["good"].Completed, f.Session.Series.Single(s => s.Name == "good").Completed);
        Assert.NotEqual(series["missnan"].Completed["ctf"], f.Session.Series.Single(s => s.Name == "missnan").Completed["ctf"]);
        Assert.Equal(series["missnan"].Completed["miss"], f.Session.Series.Single(s => s.Name == "missnan").Completed["miss"]);

        // The failed alignment holds until the failed series are retried; with the same inputs, it is made again and completes.
        Assert.Equal(StageStatus.Failed, f.Session.Series.Single(s => s.Name == "broken").Stages["align"]);
        ulong alignKey = broken.StageFailure.Key;
        Assert.Equal(1, f.Session.RetryFailedSeries());
        await f.UntilAsync(() => Finished(f.Session.Series.Single(s => s.Name == "broken")), 60);
        var retried = f.Session.Series.Single(s => s.Name == "broken");
        Assert.Equal(alignKey, retried.Completed["align"]);
        Assert.Null(retried.StageFailure);
        Assert.Equal(0, f.Session.RetryFailedSeries());
        Assert.Throws<InvalidOperationException>(() => f.Session.RetrySeriesStage("broken"));
    }

    sealed partial class Fixture
    {
        /// <summary>A series' tilt movies and its mdoc, which states the tilt axis in its header.</summary>
        public void WriteSeries(string name)
        {
            for (int t = 0; t < SeriesAngles.Length; t++) WriteMovie($"{name}/{name}_{t:D3}.mrc");
            var start = new DateTime(2026, 12, 3, 10, 0, 0);
            File.WriteAllText(Path.Combine(Root, "input", name, name + ".mdoc"),
                $"PixelSpacing = 1.0\n[T = Tilt axis angle = {MdocAxis.ToString("0.0", CultureInfo.InvariantCulture)}, binning = 1]\n\n" +
                string.Concat(SeriesAngles.Select((a, t) =>
                    $"[ZValue = {t}]\nTiltAngle = {a.ToString("0.00", CultureInfo.InvariantCulture)}\nSubFramePath = D:\\frames\\{name}_{t:D3}.tif\n" +
                    $"DateTime = {start.AddSeconds(t).ToString("dd-MMM-yy  HH:mm:ss", CultureInfo.InvariantCulture)}\n\n")));
        }
    }
}
