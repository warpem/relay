using System.Text.Json.Nodes;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Refund.Tests.JobExecution;
using Warp.Workers.Queue;

namespace Refund.Tests.WarpTomo;

// Settings applied while processing runs, what a change or a series action redoes, and the applied changes' history.
public sealed partial class WarpTomoMockWorkerTests
{
    static WarpTomoStageImpact[] Redone(WarpTomoImpact impact) => [.. impact.Redo.Where(r => r.Count > 0)];
    static string[] Stages(WarpTomoImpact impact) => [.. Redone(impact).Select(r => r.Stage)];
    static (string Setting, string After, DateTime? At)[] SinceEstimate(Fixture f) =>
        [.. f.Session.Checkpoint.SinceEstimate.Select(c => (c.Setting, c.After, c.LastAppliedAt))];
    /// <summary>What applying <paramref name="draft"/> would do, as Setup publishes it: the draft is its settings' changes.</summary>
    static WarpTomoSetupStatus Drafted(Fixture f, WarpTomoSettings draft)
    {
        f.Session.RevertDraft();
        var changes = WarpTomoSession.SettingChanges(f.Session.Settings, draft);
        if (changes.Count > 0) f.Session.EditDraft([.. changes.Select(c => new WarpTomoDraftPatch(c.Setting, WarpTomoSettingPaths.Get(draft, c.Setting)))]);
        return f.Session.Setup;
    }

    // On two matched and exported series: each draft says what it redoes; the score bounds are kept when the matching is
    // made anew; another place to find the tilts is listed anew while running.
    [Fact]
    public async Task EachDraftSaysWhatItRedoes()
    {
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        f.Session.SetScoreBounds(new() { MinScore = .5 }); f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => f.Session.Series.All(Exported) && f.Session.Series.All(Finished), 120);
        var settings = f.Session.Settings;
        Assert.Equal(new WarpTomoStartGate(false, "Start", "Processing is running."), f.Session.Setup.Start);

        // Another box redoes only the exports, without asking.
        var setup = Drafted(f, settings with { ParticleExport = settings.ParticleExport with { BoxPx = 48 } });
        Assert.Equal([new WarpTomoSettingChange("ParticleExport.BoxPx", "null", "48")], setup.Impact.Changes);
        Assert.Equal([new WarpTomoStageImpact("export", false, "Live", 2)], setup.Impact.Redo);
        Assert.Equal((0, 2, 0, false, false, WarpTomoCheckpointEffect.None),
            (setup.Impact.ReplacedSeries, setup.Impact.ReexportedSeries, setup.Impact.RedoneTilts, setup.Impact.AsksFirst, setup.Impact.KeepsScoreBounds, setup.Impact.Checkpoint));
        Assert.Equal(("", ""), (setup.DraftProblem, setup.RunningRefusal));

        // Another series CTF redoes every stage made from it, asks, and keeps the bounds without applying them.
        setup = Drafted(f, settings with { SeriesCtf = settings.SeriesCtf with { HighResolutionAngstrom = 9 } });
        Assert.Equal(["ctf", "reconstruct", "thumbnail", "match", "export"], Stages(setup.Impact));
        Assert.All(Redone(setup.Impact), r => Assert.Equal(2, r.Count));
        Assert.Equal(["Live", "Live", "Live", "Heavy", "Live"], Redone(setup.Impact).Select(r => r.Lane));
        Assert.True(setup.Impact.AsksFirst); Assert.True(setup.Impact.KeepsScoreBounds);
        Assert.Equal((2, 2), (setup.Impact.ReplacedSeries, setup.Impact.ReexportedSeries));

        // How many orientations a batch searches makes nothing anew.
        setup = Drafted(f, settings with { TemplateMatching = settings.TemplateMatching with { BatchOrientations = 8 } });
        Assert.Empty(setup.Impact.Redo); Assert.False(setup.Impact.AsksFirst);

        // Another movie pattern lists the tilt movies anew, and redoes nothing found already.
        setup = Drafted(f, settings with { Input = settings.Input with { MoviePattern = "*.tif" } });
        Assert.Equal("", setup.RunningRefusal);
        Assert.Equal(["tilt movies"], setup.Impact.Relisted);
        Assert.Empty(setup.Impact.Redo);

        // Applied, the export box redoes the exports from the same matching.
        var before = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed);
        var impact = f.Session.Apply(settings with { ParticleExport = settings.ParticleExport with { BoxPx = 48 } }, appliedBy: "tester");
        Assert.Equal([new WarpTomoStageImpact("export", false, "Live", 2)], impact.Redo);
        // The draft stays: it is not what was applied.
        Assert.NotNull(f.Session.Setup.Draft);
        await f.UntilAsync(() => f.Session.Series.All(s => Exported(s) && s.Completed["export"] != before[s.Name]["export"]), 120);
        Assert.All(f.Session.Series, s => Assert.Equal(before[s.Name].Where(c => c.Key != "export"), s.Completed.Where(c => c.Key != "export")));
        f.Session.RevertDraft();
        Assert.Null(f.Session.Setup.Draft);
        // The history holds the applied score bounds, then the settings change.
        Assert.Equal(2, f.Session.Setup.History.Count);
        Assert.Equal("Applied score bounds: score ≥ 0.5", f.Session.Setup.History[0].SeriesAction);
        var change = f.Session.Setup.History[1];
        Assert.Equal(("tester", false), (change.By, change.Reestimated));
        Assert.Equal(impact.Changes, change.Impact.Changes);
    }

    // Another movie folder applied while running is listed from the next pass: its movies are processed, a movie that comes
    // to the old folder afterwards is not, and the tilts found there stay.
    [Fact]
    public async Task AnotherMovieFolderAppliedWhileRunningIsListed()
    {
        await using var f = new Fixture();
        f.WriteMovie("t0.mrc"); f.WriteMovie("t1.mrc");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Counts.Processed == 2);

        string moved = Path.Combine(f.Root, "moved");
        f.WriteMovie("../moved/u0.mrc");
        var settings = f.Session.Settings with { Input = f.Session.Settings.Input with { MovieFolder = moved } };
        var setup = Drafted(f, settings);
        // The mdocs are found with the movies unless they have a folder of their own.
        Assert.Equal("", setup.RunningRefusal);
        Assert.Equal(["tilt movies", "mdocs"], setup.Impact.Relisted);
        Assert.Empty(setup.Impact.Redo);
        f.Session.Apply(settings, appliedBy: "tester");

        await f.UntilAsync(() => f.Session.Counts.Processed == 3);
        f.WriteMovie("t2.mrc"); f.WriteMovie("../moved/u1.mrc");
        await f.UntilAsync(() => f.Session.Counts.Processed == 4);
        await f.PassesAsync();
        Assert.Equal(["t0.mrc", "t1.mrc", "u0.mrc", "u1.mrc"], f.Session.Tilts.Select(t => t.Name).Order());
    }

    // Gain correction and the defect map are both camera references: each, turned on with its file, redoes the same
    // stages of the same tilts; turned on without one, it is a missing setting that blocks Apply.
    [Fact]
    public async Task GainAndDefectCorrectionRedoTheSameStages()
    {
        await using var f = new Fixture();
        f.WriteMovie("t0.mrc"); f.WriteMovie("t1.mrc");
        string gain = Path.Combine(f.Root, "gain.mrc"), defects = Path.Combine(f.Root, "defects.txt");
        File.WriteAllText(gain, "g"); File.WriteAllText(defects, "d");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Counts.Processed == 2);
        var s = f.Session.Settings; var m = s.Microscope;

        var withGain = Drafted(f, s with { Microscope = m with { CorrectGain = true, GainPath = gain } }).Impact;
        var withDefects = Drafted(f, s with { Microscope = m with { CorrectDefects = true, DefectsPath = defects } }).Impact;
        Assert.NotEmpty(Redone(withGain));
        Assert.Equal(Redone(withGain), Redone(withDefects));
        Assert.Equal((2, withGain.AsksFirst), (withDefects.RedoneTilts, withDefects.AsksFirst));
        // Applied and made, another file of the reference redoes the same.
        var motion = f.Session.Tilts.ToDictionary(t => t.Id, t => t.Completed["motion"]);
        f.Session.Apply(s with { Microscope = m with { CorrectDefects = true, DefectsPath = defects } }, appliedBy: "tester");
        await f.UntilAsync(() => f.Session.Counts.Processed == 2 && f.Session.Tilts.All(t => t.Completed.TryGetValue("motion", out ulong k) && k != motion[t.Id]));
        string otherDefects = Path.Combine(f.Root, "other-defects.txt"); File.WriteAllText(otherDefects, "e");
        var moved = Drafted(f, f.Session.Settings with { Microscope = f.Session.Settings.Microscope with { DefectsPath = otherDefects } }).Impact;
        Assert.Equal(Redone(withDefects), Redone(moved));

        var noGain = Drafted(f, s with { Microscope = m with { CorrectGain = true } });
        var noDefects = Drafted(f, s with { Microscope = m with { CorrectDefects = true } });
        Assert.Contains(new WarpTomoSettingIssue("Microscope.GainPath", WarpTomoIssueKind.NeedsInput, "Select the gain reference."), noGain.Issues);
        Assert.Contains(new WarpTomoSettingIssue("Microscope.DefectsPath", WarpTomoIssueKind.NeedsInput, "Select the defect map."), noDefects.Issues);
        Assert.Equal(("Select the gain reference.", "Select the defect map."), (noGain.DraftProblem, noDefects.DraftProblem));
    }

    // Settings applied elsewhere rebase the draft: an edit they make too leaves it, an edit they override becomes a conflict
    // that blocks Apply until it is kept or taken, and an edit of a setting they leave stays. Two viewers' edits of other
    // settings both stay, and an Apply of a version older than the draft is refused with what changed.
    [Fact]
    public async Task SettingsAppliedElsewhereRebaseTheDraft()
    {
        await using var f = new Fixture(SeriesSettings);
        var s = f.Session.Settings;
        const string Ctf = "SeriesCtf.HighResolutionAngstrom", Patch = "Alignment.PatchSizeAngstrom", Timeout = "Completion.MissingMovieTimeoutMinutes";

        // Two viewers edit at once: both edits stay.
        int seen = f.Session.Setup.DraftVersion;
        await Task.WhenAll(Task.Run(() => f.Session.EditDraft([new(Ctf, 9m)])), Task.Run(() => f.Session.EditDraft([new(Patch, 400m)])));
        var draft = f.Session.Setup.Draft!;
        Assert.Equal((9m, 400m), (draft.SeriesCtf.HighResolutionAngstrom, draft.Alignment.PatchSizeAngstrom));
        // An Apply of the version before them is refused, naming what was edited.
        var changed = Assert.Throws<WarpTomoDraftChangedException>(() => f.Session.ApplyDraft(seen));
        Assert.Equal([Patch, Ctf], changed.Settings.Order());
        Assert.Null(changed.AppliedBy);

        f.Session.EditDraft([new(Timeout, 20m)]);
        int version = f.Session.Setup.DraftVersion;
        // Applied elsewhere: the same TS CTF limit, another patch size, the timeout left as it was.
        f.Session.Apply(s with { SeriesCtf = s.SeriesCtf with { HighResolutionAngstrom = 9 }, Alignment = s.Alignment with { PatchSizeAngstrom = 300 } }, appliedBy: "other");
        var setup = f.Session.Setup;
        Assert.Equal([Patch, Timeout], SettingChanges(f, setup.Draft!).Order());
        var conflict = Assert.Single(setup.Conflicts);
        Assert.Equal((Patch, "400", "300", "other"), (conflict.Setting, conflict.Mine, conflict.Applied, conflict.By));
        Assert.Equal((400m, 20m), (setup.Draft!.Alignment.PatchSizeAngstrom, setup.Draft.Completion.MissingMovieTimeoutMinutes));
        Assert.Equal("other", Assert.Throws<WarpTomoDraftChangedException>(() => f.Session.ApplyDraft(version)).AppliedBy);
        Assert.Throws<InvalidOperationException>(() => f.Session.ApplyDraft(setup.DraftVersion));

        // Keep mine clears the conflict; the draft then applies.
        f.Session.EditDraft([new(Patch, 400m)]);
        Assert.Empty(f.Session.Setup.Conflicts);
        f.Session.ApplyDraft(f.Session.Setup.DraftVersion, appliedBy: "tester");
        Assert.Null(f.Session.Setup.Draft);
        Assert.Equal((400m, 20m, 9m), (f.Session.Settings.Alignment.PatchSizeAngstrom, f.Session.Settings.Completion.MissingMovieTimeoutMinutes, f.Session.Settings.SeriesCtf.HighResolutionAngstrom));

        // Take theirs reverts the setting to the applied value.
        f.Session.EditDraft([new(Patch, 450m)]);
        f.Session.Apply(f.Session.Settings with { Alignment = f.Session.Settings.Alignment with { PatchSizeAngstrom = 350 } }, appliedBy: "other");
        Assert.Single(f.Session.Setup.Conflicts);
        f.Session.EditDraft([WarpTomoDraftPatch.Revert(Patch)]);
        Assert.Equal((null, 0), (f.Session.Setup.Draft, f.Session.Setup.Conflicts.Count));

        // The conflict and its edit reload with the session.
        f.Session.EditDraft([new(Patch, 450m)]);
        f.Session.Apply(f.Session.Settings with { Alignment = f.Session.Settings.Alignment with { PatchSizeAngstrom = 320 } }, appliedBy: "other");
        await f.Session.FlushAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();
        Assert.Equal((Patch, "450", "320", "other"), Assert.Single(f.Session.Setup.Conflicts) is var c ? (c.Setting, c.Mine, c.Applied, c.By) : default);
    }
    static string[] SettingChanges(Fixture f, WarpTomoSettings draft) => [.. WarpTomoSession.SettingChanges(f.Session.Settings, draft).Select(c => c.Setting)];

    // With no worker to claim them, an alignment applied while running issues the series' tasks anew; applied again, the
    // waiting ones are taken back. A worker then makes the series with the last settings. The checkpoint counts the
    // change that redid its members' alignments, and the history survives a reload.
    [Fact]
    public async Task ApplyingWhileRunningTakesBackOutdatedTasks()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        await f.StopAsync();
        var aligned = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed["align"]);
        await f.StartAsync(worker: false);
        await f.PassesAsync();

        var settings = f.Session.Settings;
        var first = settings with { Alignment = settings.Alignment with { PatchSizeAngstrom = 400 } };
        var setup = Drafted(f, first);
        Assert.Equal(WarpTomoCheckpointEffect.OffersReestimate, setup.Impact.Checkpoint);
        Assert.Equal(["align", "ctf", "reconstruct", "thumbnail"], Stages(setup.Impact));
        Assert.True(setup.Impact.AsksFirst);
        Assert.Equal(new WarpTomoStartGate(false, "Start", "Processing is running."), setup.Start);

        f.Session.Apply(first, appliedBy: "tester");
        Assert.Null(f.Session.Setup.Draft);
        string pending = new QueueLayout(f.Identity.LaneQueue("live")).Pending;
        await f.UntilAsync(() => Directory.EnumerateFiles(pending).Count() == 2 && f.Session.Series.All(s => s.ActiveStage.Length > 0));
        var queued = Directory.EnumerateFiles(pending).ToHashSet();
        Assert.Equal([("Alignment.PatchSizeAngstrom", "400", f.Session.Setup.History[^1].At)], SinceEstimate(f));

        var second = first with { Alignment = first.Alignment with { PatchSizeAngstrom = 300 } };
        var impact = f.Session.Apply(second, appliedBy: "tester");
        // Neither alignment is current any more: the change only leaves out the waiting tasks, and counts no more.
        Assert.Equal(2, impact.DiscardedTasks);
        var discarded = Assert.Single(impact.Discards);
        Assert.Equal((false, "Live", 2), (discarded.Tilts, discarded.Lane, discarded.Count));
        Assert.Equal(WarpTomoCheckpointEffect.None, impact.Checkpoint);
        // The estimates predate both: the patch size is listed once, as it is now.
        var since = SinceEstimate(f);
        Assert.Equal([("Alignment.PatchSizeAngstrom", "300", f.Session.Setup.History[^1].At)], since);
        await f.UntilAsync(() => Directory.EnumerateFiles(pending).Count() == 2 && !Directory.EnumerateFiles(pending).Any(queued.Contains));

        f.AddWorker("live");
        await f.UntilAsync(() => f.Session.Series.All(s => Finished(s) && s.Completed["align"] != aligned[s.Name]), 120);
        var keys = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed);
        await f.StopAsync();
        var history = f.Session.Setup.History;
        Assert.Equal(2, history.Count);
        Assert.Equal([WarpTomoCheckpointEffect.OffersReestimate, WarpTomoCheckpointEffect.None], history.Select(h => h.Impact.Checkpoint));

        f.Manager.Remove(f.Identity);
        f.Reload();
        Assert.Equal(history.Select(h => (h.At, h.By, h.Impact.Checkpoint, h.Impact.DiscardedTasks, h.Impact.ReplacedSeries)),
            f.Session.Setup.History.Select(h => (h.At, h.By, h.Impact.Checkpoint, h.Impact.DiscardedTasks, h.Impact.ReplacedSeries)));
        Assert.Equal(history.Select(h => string.Join(";", h.Impact.Changes)), f.Session.Setup.History.Select(h => string.Join(";", h.Impact.Changes)));
        Assert.Equal(history.Select(h => string.Join(";", h.Impact.Redo)), f.Session.Setup.History.Select(h => string.Join(";", h.Impact.Redo)));
        Assert.All(f.Session.Series, s => Assert.Equal(keys[s.Name], s.Completed));
        Assert.Equal(since, SinceEstimate(f));
    }

    // A task a worker held when the settings changed runs as issued; when it comes back to the queue for another attempt
    // (here: moved back as the scheduler re-pends a failed task), it is taken back, and the series gets a task with the
    // settings now.
    [Fact]
    public async Task AnOutdatedTaskBackForAnotherAttemptIsTakenBack()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        await f.StopAsync();
        await f.StartAsync(worker: false);
        await f.PassesAsync();

        var settings = f.Session.Settings;
        f.Session.Apply(settings with { Alignment = settings.Alignment with { PatchSizeAngstrom = 400 } }, appliedBy: "tester");
        var layout = new QueueLayout(f.Identity.LaneQueue("live"));
        await f.UntilAsync(() => Directory.EnumerateFiles(layout.Pending).Count() == 2 && f.Session.Series.All(s => s.ActiveStage.Length > 0));
        string held = Directory.EnumerateFiles(layout.Pending).Order().First(), claim = Path.Combine(layout.Running, "worker-0", Path.GetFileName(held));
        Directory.CreateDirectory(Path.GetDirectoryName(claim)!);
        File.Move(held, claim);
        await f.PassesAsync();

        var impact = f.Session.Apply(f.Session.Settings with { Alignment = f.Session.Settings.Alignment with { PatchSizeAngstrom = 300 } }, appliedBy: "tester");
        Assert.Equal(2, impact.DiscardedTasks);
        // The waiting task is taken back and issued anew; the held one is not, so its series has no new task yet.
        await f.UntilAsync(() => Directory.EnumerateFiles(layout.Pending).Count() == 1 && !File.Exists(held));
        await f.PassesAsync();
        Assert.Single(Directory.EnumerateFiles(layout.Pending));

        File.Move(claim, held);
        await f.UntilAsync(() => Directory.EnumerateFiles(layout.Pending).Count() == 2 && !File.Exists(held));
        await f.StopAsync();
    }

    // Stopped, two patch sizes in a row: the second redoes nothing more, yet the estimates predate both, so the patch size
    // is listed once, from its value then to the last, at the last Apply. A TS CTF limit, made after the alignment, is not
    // listed; the patch size set back drops out.
    [Fact]
    public async Task TheEstimatesListEachSettingTheyPredateOnce()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        await f.StopAsync();
        var settings = f.Session.Settings; decimal patch = settings.Alignment.PatchSizeAngstrom;
        const string Setting = "Alignment.PatchSizeAngstrom";
        Assert.Empty(f.Session.Checkpoint.SinceEstimate);
        Assert.Null(WarpTomoSetupModel.EstimatedBefore(f.Session.Checkpoint));
        WarpTomoSettings Patch(decimal size) => f.Session.Settings with { Alignment = f.Session.Settings.Alignment with { PatchSizeAngstrom = size } };
        string Text(decimal size) => WarpTomoSettingPaths.Json(Setting, size);

        Assert.Equal(WarpTomoCheckpointEffect.OffersReestimate, f.Session.Apply(Patch(patch + 100), appliedBy: "tester").Checkpoint);
        Assert.Equal(new WarpTomoNetChange(Setting, Text(patch), Text(patch + 100), f.Session.Setup.History[^1].At), Assert.Single(f.Session.Checkpoint.SinceEstimate));
        Assert.Equal(WarpTomoCheckpointEffect.None, f.Session.Apply(Patch(patch + 200), appliedBy: "tester").Checkpoint);
        var last = f.Session.Setup.History[^1].At;
        Assert.Equal(new WarpTomoNetChange(Setting, Text(patch), Text(patch + 200), last), Assert.Single(f.Session.Checkpoint.SinceEstimate));
        Assert.StartsWith($"Estimated before 1 applied change: Patch size {Text(patch)} Å → {Text(patch + 200)} Å (", WarpTomoSetupModel.EstimatedBefore(f.Session.Checkpoint));

        var ctf = f.Session.Settings with { SeriesCtf = f.Session.Settings.SeriesCtf with { HighResolutionAngstrom = f.Session.Settings.SeriesCtf.HighResolutionAngstrom + .5m } };
        f.Session.Apply(ctf, appliedBy: "tester");
        Assert.Equal([Setting], f.Session.Checkpoint.SinceEstimate.Select(c => c.Setting));
        Assert.Equal(last, f.Session.Checkpoint.SinceEstimate[0].LastAppliedAt);
        f.Session.Apply(Patch(patch), appliedBy: "tester");
        Assert.Empty(f.Session.Checkpoint.SinceEstimate);
        Assert.Null(WarpTomoSetupModel.EstimatedBefore(f.Session.Checkpoint));
    }

    // A session job's series actions and settings through DataManager, while its session runs: each says what it redoes.
    [Fact]
    public async Task SeriesActionsAndSettingsGoThroughDataManager()
    {
        await using var facade = await WarpFacade.Create();
        var job = (ReadOnlyWarpTomoJob)await facade.Manager.CreateJob(facade.User, facade.View, WarpTomoJob.GuidString);
        await using var f = new Fixture(job.Space.RootDirectory, facade.Manager.WarpTomoSessions, job.Identity, s => Known(s, 84, WarpTomoHandedness.NotFlipped) with { Denoising = new() { Enabled = false } });
        Task<T> Command<T>(Func<WarpTomoSession, T> command) => facade.Manager.UpdateLiveSession(facade.User, job, command);
        Task Act(Action<WarpTomoSession> command) => facade.Manager.UpdateLiveSession(facade.User, job, command);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);

        // The job takes what the session applied, and the history names who applied it.
        var settings = f.Session.Settings with { Completion = f.Session.Settings.Completion with { MissingMovieTimeoutMinutes = 20 } };
        var applied = await facade.Manager.ApplyWarpTomoSettings(facade.User, job, settings);
        Assert.Empty(applied.Redo);
        Assert.Equal(settings, job.Settings);
        Assert.Equal("Owner", f.Session.Setup.History[^1].By);

        var dm = facade.Manager; var user = facade.User;
        await dm.ExcludeWarpTomoSeries(user, job, "B", true); await dm.RateWarpTomoSeries(user, job, "A", 4);
        Assert.Equal((true, 4), (Named(f, "B").Excluded, Named(f, "A").Rating));

        var a = Named(f, "A");
        var (tomogram, thumbnail, aligned, miss) = (File.GetLastWriteTimeUtc(a.TomogramPath), File.GetLastWriteTimeUtc(a.ThumbnailPath), a.AlignedAt,
            File.GetLastWriteTimeUtc(Path.Combine(f.Session.SeriesDirectory, "stages", "A.miss.tomostar")));
        var preview = await facade.Manager.UpdateLiveSession(user, job, (WarpTomoSession s) => s.RedoImpact("A", "ctf"));
        var redo = await dm.RedoWarpTomoSeriesFrom(user, job, "A", "ctf");
        Assert.Equal(preview, redo, new ImpactComparer());
        Assert.Equal(["ctf", "reconstruct", "thumbnail"], Stages(redo));
        Assert.Equal(1, redo.ReplacedSeries); Assert.True(redo.AsksFirst);
        // Align and MissAlignment keep their results; the stages after them are made anew.
        await f.UntilAsync(() => Finished(Named(f, "A")) && File.GetLastWriteTimeUtc(Named(f, "A").TomogramPath) != tomogram, 120);
        Assert.Equal((aligned, miss), (Named(f, "A").AlignedAt, File.GetLastWriteTimeUtc(Path.Combine(f.Session.SeriesDirectory, "stages", "A.miss.tomostar"))));
        Assert.NotEqual(thumbnail, File.GetLastWriteTimeUtc(Named(f, "A").ThumbnailPath));

        var missAgain = await dm.RetryWarpTomoMissAlignment(user, job, "A");
        Assert.Equal(["miss", "ctf", "reconstruct", "thumbnail"], Stages(missAgain));
        await f.UntilAsync(() => Finished(Named(f, "A")) && Named(f, "A").Completed.ContainsKey("miss"), 120);

        // A trim imports the series anew, and every stage of it is made again.
        var before = Named(f, "B").Completed;
        var trim = await dm.EditWarpTomoTilts(user, job, "B", Named(f, "B").TiltEdits, Named(f, "B").Deselected, 30);
        Assert.Equal(["import", "stack", "align", "miss", "ctf", "reconstruct", "thumbnail"], Stages(trim));
        Assert.Equal(1, trim.ReplacedSeries);
        await f.UntilAsync(() => Finished(Named(f, "B")) && Named(f, "B").ImportedTilts.Count(t => t.Excluded == null) == 3, 120);
        var after = Named(f, "B").Completed;
        Assert.All(Stages(trim), stage => Assert.NotEqual(before[stage], after[stage]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => dm.RedenoiseOlderWarpTomo(user, job));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dm.RetryWarpTomoSeriesStage(user, job, "A"));

        // Each series action is in the history by the user who took it.
        var actions = f.Session.Setup.History.Where(h => h.SeriesAction.Length > 0).ToArray();
        Assert.Equal(5, actions.Length);
        Assert.All(actions, a => Assert.Equal("Owner", a.By));
        Assert.Equal(Stages(trim), Stages(actions[^1].Impact));
    }

    sealed class ImpactComparer : IEqualityComparer<WarpTomoImpact>
    {
        public bool Equals(WarpTomoImpact? a, WarpTomoImpact? b) => a != null && b != null && a.Changes.SequenceEqual(b.Changes) && a.Redo.SequenceEqual(b.Redo)
            && a.Discards.SequenceEqual(b.Discards) && a.Relisted.SequenceEqual(b.Relisted)
            && a with { Changes = b.Changes, Redo = b.Redo, Discards = b.Discards, Relisted = b.Relisted } == b;
        public int GetHashCode(WarpTomoImpact impact) => impact.ReplacedSeries;
    }

    // On two estimated series: what each kind of change does to the checkpoint. Applied, the motion keeps the estimates
    // and offers a re-estimate; the tilts' CTF gives the members other data, so the handedness is estimated again, and
    // Re-estimate restarts the checkpoint. Each makes anew what its preview said. Reloaded, the settled checkpoint holds
    // without estimating again, and the draft and history come back.
    [Fact]
    public async Task EachChangeSaysWhatHappensToTheCheckpoint()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished) && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        var settings = f.Session.Settings; var mc = settings.MotionAndCtf; var cp = settings.Checkpoint;
        WarpTomoImpact Draft(WarpTomoSettings draft) => Drafted(f, draft).Impact;

        // A known handedness that agrees with the estimate changes nothing; one that does not redoes what follows the alignment.
        var agrees = Draft(settings with { Checkpoint = cp with { DefocusHandedness = WarpTomoHandedness.NotFlipped } });
        Assert.Equal((WarpTomoCheckpointEffect.None, 0, 0), (agrees.Checkpoint, agrees.ReplacedSeries, agrees.HeldSeries));
        var flips = Draft(settings with { Checkpoint = cp with { DefocusHandedness = WarpTomoHandedness.Flipped } });
        Assert.Equal((WarpTomoCheckpointEffect.KnownHandedness, 0), (flips.Checkpoint, flips.HeldSeries));
        Assert.Equal(["ctf", "reconstruct", "thumbnail"], Stages(flips));
        // Another starting axis restarts the checkpoint, holding every series.
        var restarts = Draft(settings with { Checkpoint = cp with { StartingAxisDegrees = (decimal)MdocAxis } });
        Assert.Equal((WarpTomoCheckpointEffect.Restarts, 2, true), (restarts.Checkpoint, restarts.HeldSeries, restarts.AsksFirst));
        // The tilts' CTF is part of the members' data: the handedness is estimated again while every series is held.
        var ctfDraft = settings with { MotionAndCtf = mc with { CtfHighResolutionAngstrom = 6 } };
        var ctf = Draft(ctfDraft);
        Assert.Equal((WarpTomoCheckpointEffect.HandednessReestimated, 2, 2, 10), (ctf.Checkpoint, ctf.HeldSeries, ctf.ReplacedSeries, ctf.RedoneTilts));
        // Motion is not: the estimates stay, and a re-estimate is offered.
        var motionDraft = settings with { MotionAndCtf = mc with { MotionBfactorA2 = -400 } };
        var motion = Draft(motionDraft);
        Assert.Equal((WarpTomoCheckpointEffect.OffersReestimate, 0, 2, 10), (motion.Checkpoint, motion.HeldSeries, motion.ReplacedSeries, motion.RedoneTilts));

        var state = f.Session.Checkpoint.State;
        var tilts = f.Session.Tilts.ToDictionary(t => t.Id, t => t.Completed);
        var series = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed);
        int RedoneTilts(string stage) => f.Session.Tilts.Count(t => t.Completed[stage] != tilts[t.Id][stage]);
        int RedoneSeries() => f.Session.Series.Count(s => s.Completed["import"] != series[s.Name]["import"]);
        var applied = f.Session.Apply(motionDraft, appliedBy: "tester");
        Assert.Equal(motion, applied, new ImpactComparer());
        await f.UntilAsync(() => f.Session.Series.All(Finished) && RedoneSeries() == 2, 120);
        Assert.Equal((applied.RedoneTilts, applied.ReplacedSeries), (RedoneTilts("motion"), RedoneSeries()));
        var kept = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, state.Generation, state.Handedness), (kept.Phase, kept.State.Generation, kept.State.Handedness));
        Assert.Equal(["MotionAndCtf.MotionBfactorA2"], kept.SinceEstimate.Select(c => c.Setting));

        tilts = f.Session.Tilts.ToDictionary(t => t.Id, t => t.Completed);
        series = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed);
        // With a setting that leaves the estimates alone: only the CTF change made them stale, and only it is reverted.
        applied = f.Session.Apply(ctfDraft with { MotionAndCtf = ctfDraft.MotionAndCtf with { MotionBfactorA2 = -400 }, Completion = settings.Completion with { MissingMovieTimeoutMinutes = 17 } },
            appliedBy: "tester");
        Assert.Equal((WarpTomoCheckpointEffect.HandednessReestimated, true), (applied.Checkpoint, f.Session.Checkpoint.Holds));
        var cause = f.Session.Setup.History[^1];
        Assert.Equal(2, cause.Impact.Changes.Count);
        Assert.Equal(["MotionAndCtf.CtfHighResolutionAngstrom"], cause.CheckpointSettings);
        Assert.Equal(cause.At, f.Session.Checkpoint.State.StaleBy);
        var staleBanner = WarpTomoBanners.Of(f.Session, 1, null, null, null).Single(b => b.Kind == "checkpoint");
        Assert.Equal(("Defocus handedness stale", WarpTomoBannerAction.RevertSetting, "Revert setting"), (staleBanner.Title, staleBanner.Action, staleBanner.ActionLabel));
        Assert.Equal(["MotionAndCtf.CtfHighResolutionAngstrom"], staleBanner.Revert.Select(c => c.Setting));
        Assert.StartsWith("Setup › Motion & CTF › ", staleBanner.Text);
        await f.UntilAsync(() => f.Session.Series.All(Finished) && RedoneSeries() == 2 && f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled, 120);
        Assert.Equal((applied.RedoneTilts, applied.ReplacedSeries, 0), (RedoneTilts("ctf"), RedoneSeries(), RedoneTilts("motion")));
        var again = f.Session.Checkpoint;
        Assert.Equal((state.Generation, false, 0), (again.State.Generation, again.Flipped, again.SinceEstimate.Count));
        Assert.NotEqual(state.Handedness!.Inputs, again.State.Handedness!.Inputs);
        // Settled again, the estimates are no longer stale.
        Assert.Null(again.State.StaleBy);
        Assert.Null(again.State.Restart);

        // Re-estimate: the restart keeps the values the settled checkpoint had and links its history entry; restarted
        // again before the estimates are in, it keeps this generation's values, and the plain Re-estimate has no entry.
        var reestimated = f.Session.Apply(f.Session.Settings, appliedBy: "tester", reestimate: true);
        Assert.Equal(WarpTomoCheckpointEffect.Restarts, reestimated.Checkpoint);
        Assert.True(f.Session.Setup.History[^1].Reestimated);
        var first = f.Session.Checkpoint.State;
        Assert.Equal((again.AxisDegrees, (bool?)false, f.Session.Setup.History[^1].At), (first.Restart?.AxisDegrees, first.Restart?.Flipped, first.StaleBy));
        Assert.Empty(f.Session.Setup.History[^1].CheckpointSettings);
        var before = f.Session.Checkpoint;
        f.Session.ReEstimateCheckpoint();
        var second = f.Session.Checkpoint.State;
        Assert.Equal((before.State.Generation + 1, before.AxisDegrees, before.Flipped, (DateTime?)null), (second.Generation, second.Restart?.AxisDegrees, second.Restart?.Flipped, second.StaleBy));
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.All(Finished), 120);
        var resolved = f.Session.Checkpoint.State;
        Assert.Equal(state.Generation + 2, resolved.Generation);
        Assert.Null(resolved.Restart);
        Assert.Null(resolved.StaleBy);
        Assert.DoesNotContain(WarpTomoBanners.Of(f.Session, 1, null, null, null), b => b.Kind == "checkpoint");
        await f.StopAsync();

        var draft = f.Session.Settings with { Completion = f.Session.Settings.Completion with { MissingMovieTimeoutMinutes = 20 } };
        Drafted(f, draft);
        var history = f.Session.Setup.History;
        var settled = f.Session.Checkpoint;
        series = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed);
        await f.Session.FlushAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();

        var reloaded = f.Session.Checkpoint;
        Assert.Equal((WarpTomoCheckpointPhase.Settled, false, false, false), (reloaded.Phase, reloaded.Flipped, reloaded.HandednessStale, reloaded.Holds));
        Assert.Equal((settled.State.Handedness, false), (reloaded.State.Handedness, reloaded.State.KeptFlipped));
        Assert.Equal((f.Session.Settings, 0), (reloaded.State.EstimatedUnder, reloaded.SinceEstimate.Count));
        Assert.All(f.Session.Series, s => { Assert.Equal(series[s.Name], s.Completed); Assert.True(Finished(s)); });
        Assert.Equal(draft, f.Session.Setup.Draft);
        Assert.Equal(history.Select(h => (h.At, h.By, h.Reestimated, h.SeriesAction, h.Impact.Checkpoint, h.Impact.ReplacedSeries, h.Impact.RedoneTilts)),
            f.Session.Setup.History.Select(h => (h.At, h.By, h.Reestimated, h.SeriesAction, h.Impact.Checkpoint, h.Impact.ReplacedSeries, h.Impact.RedoneTilts)));
    }

    // On series with both checkpoint values known: what a CTF change, denoising, a cleared import setting and an estimated
    // handedness would do. Turned to an estimate, the series are held, and an estimate that agrees keeps all they made.
    [Fact]
    public async Task AnEstimateThatAgreesWithTheKnownHandednessKeepsTheSeries()
    {
        await using var f = new Fixture(s => Known(s, 84, WarpTomoHandedness.NotFlipped) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        var settings = f.Session.Settings;
        WarpTomoImpact Draft(WarpTomoSettings draft) => Drafted(f, draft).Impact;

        // The known handedness stays for the series' other CTF, to be reviewed.
        var ctf = Draft(settings with { MotionAndCtf = settings.MotionAndCtf with { CtfHighResolutionAngstrom = 6 } });
        Assert.Equal((WarpTomoCheckpointEffect.KnownHandednessKept, 0, 2), (ctf.Checkpoint, ctf.HeldSeries, ctf.ReplacedSeries));
        // Denoising needs the tilts' halves and the tomograms made with them, and leaves the averages.
        var denoising = Draft(settings with { Denoising = settings.Denoising with { Enabled = true } });
        Assert.Equal(["halves", "reconstruct"], Stages(denoising));
        Assert.Equal((10, 2, 10), (Redone(denoising)[0].Count, denoising.ReplacedSeries, denoising.RedoneTilts));
        // Without the tomogram's depth the series wait for it rather than be made again.
        var cleared = Draft(settings with { Import = settings.Import with { TomogramZPx = null } });
        Assert.Equal((2, 0, 0, true), (cleared.WaitingSeries, cleared.HeldSeries, cleared.ReplacedSeries, cleared.AsksFirst));
        Assert.Empty(cleared.Redo);

        var estimate = settings with { Checkpoint = settings.Checkpoint with { DefocusHandedness = WarpTomoHandedness.Estimate, SeriesForTiltAxis = 2, SeriesForHandedness = 2 } };
        var starts = Draft(estimate);
        Assert.Equal((WarpTomoCheckpointEffect.StartsEstimating, 2, 0, true), (starts.Checkpoint, starts.HeldSeries, starts.ReplacedSeries, starts.AsksFirst));
        var before = f.Session.Series.ToDictionary(s => s.Name, s => (s.Completed, Tomogram: File.GetLastWriteTimeUtc(s.TomogramPath)));
        f.Session.Apply(estimate);
        Assert.True(f.Session.Checkpoint.Holds);
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Held, s.Stages["reconstruct"]));
        // A series that comes while the estimate is made is held too, and made once it agrees.
        f.WriteSeries("C");
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.Count == 3 && f.Session.Series.All(Finished), 120);
        Assert.Equal(false, f.Session.Checkpoint.Flipped);
        Assert.All(f.Session.Series.Where(s => s.Name != "C"), s =>
        {
            Assert.Equal(before[s.Name].Completed, s.Completed);
            Assert.Equal(before[s.Name].Tomogram, File.GetLastWriteTimeUtc(s.TomogramPath));
        });
    }

    // A matching and a particle export the workers hold when settings give them other keys are left out as they come back,
    // and made again under the settings.
    [Fact]
    public async Task ClaimedMatchingAndExportOfOutdatedSettingsAreLeftOut()
    {
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        string holdMatch = Path.Combine(f.Root, "hold-match"), holdExport = Path.Combine(f.Root, "hold-export");
        File.WriteAllText(holdMatch, "");
        f.WriteSeries("A");
        await f.StartAsync(worker: false);
        f.AddWorker("live", "--mock-hold-file", holdExport);
        f.AddWorker("heavy", "--mock-hold-file", holdMatch);
        await f.UntilAsync(() => Claimed(f, "heavy"), 120);
        // The claimed matching runs: its lane counts it as running, not waiting, and so does the series' step.
        await f.UntilAsync(() => f.Session.LaneTasks.GetValueOrDefault(WarpTomoSession.Heavy) == (0, 1) && Named(f, "A").Steps["match"] == WarpTomoStageStatus.Running, 30);
        var a = Named(f, "A");
        ulong matchKey = a.StageKeys["match"];
        var settings = f.Session.Settings;
        var impact = f.Session.Apply(settings with { TemplateMatching = settings.TemplateMatching with { LowpassSigmaNyquist = .2m } });
        Assert.Equal(new WarpTomoDiscard("Template matching", false, "Heavy", 1), Assert.Single(impact.Discards));
        File.Delete(holdMatch);
        await f.UntilAsync(() => AllMatched(f, 1) && Finished(Named(f, "A")), 120);
        a = Named(f, "A");
        Assert.NotEqual(matchKey, a.Completed["match"]);
        Assert.Equal(a.StageKeys["match"], a.Completed["match"]);

        File.WriteAllText(holdExport, "");
        f.Session.SetScoreBounds(new() { MinScore = .5 }); f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => Claimed(f, "live") && Named(f, "A").ActiveStage == "", 120);
        ulong exportKey = Named(f, "A").StageKeys["export"];
        settings = f.Session.Settings;
        impact = f.Session.Apply(settings with { ParticleExport = settings.ParticleExport with { BoxPx = 48 } });
        Assert.Equal(new WarpTomoDiscard("Particle export", false, "Live", 1), Assert.Single(impact.Discards));
        File.Delete(holdExport);
        await f.UntilAsync(() => Exported(Named(f, "A")) && Named(f, "A").Completed["export"] != exportKey, 120);
        Assert.Equal(Named(f, "A").StageKeys["export"], Named(f, "A").Completed["export"]);
    }

    // A defocus handedness estimate a worker is making when a CTF change gives the members other data is left out as it
    // comes back; the estimate is made again from the new data.
    [Fact]
    public async Task AClaimedHandednessEstimateOfOutdatedDataIsLeftOut()
    {
        await using var f = new Fixture(s => SeriesSettings(s) with { MissAlignment = new() { Enabled = false }, Denoising = new() { Enabled = false } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(worker: false);
        f.AddWorker("live", delayMs: 1500);
        await f.UntilAsync(() => Claimed(f, "live", "defocus-handedness"), 180);
        string claimed = Directory.GetDirectories(Path.Combine(f.Identity.SessionDirectory, "checkpoint"), "defocus-handedness-*").Single();
        var settings = f.Session.Settings;
        var impact = f.Session.Apply(settings with { MotionAndCtf = settings.MotionAndCtf with { CtfHighResolutionAngstrom = 6 } });
        Assert.Contains(new WarpTomoDiscard("Defocus handedness", false, "Live", 1), impact.Discards);
        // The handedness is being estimated already, so the change only holds the series a while longer.
        Assert.Equal((WarpTomoCheckpointEffect.None, 2), (impact.Checkpoint, impact.HeldSeries));
        await f.UntilAsync(() => f.Session.Checkpoint.Phase == WarpTomoCheckpointPhase.Settled && f.Session.Series.All(Finished), 240);
        var estimate = f.Session.Checkpoint.State.Handedness!;
        Assert.DoesNotContain($"{estimate.Inputs:x16}", Path.GetFileName(claimed));
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(f.Identity.SessionDirectory, "checkpoint"), "defocus-handedness-*").Length);
    }

    /// <summary>A worker on <paramref name="lane"/> holds a task whose description names <paramref name="text"/>.</summary>
    static bool Claimed(Fixture f, string lane, string text = "")
    {
        string running = new QueueLayout(f.Identity.LaneQueue(lane)).Running;
        if (!Directory.Exists(running)) return false;
        // Each worker claims into a folder of its own.
        foreach (string task in Directory.EnumerateFiles(running, "*.json", SearchOption.AllDirectories))
        {
            try { if (File.ReadAllText(task).Contains(text, StringComparison.Ordinal)) return true; }
            catch (IOException) { }
        }
        return false;
    }

    sealed partial class Fixture
    {
        /// <summary>Starts a worker on <paramref name="lane"/> while processing runs, with the mock's other options.</summary>
        public void AddWorker(string lane, params string[] options) => StartWorker(lane, null, null, 0, options);
        /// <summary>Starts a worker on <paramref name="lane"/> that takes <paramref name="delayMs"/> over each command.</summary>
        public void AddWorker(string lane, int delayMs) => StartWorker(lane, null, null, delayMs, []);
    }
}
