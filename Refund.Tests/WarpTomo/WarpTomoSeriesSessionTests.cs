using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

// The session's series from mdoc to import, with tilts already processed in its saved state and a clock the tests move:
// reading mdocs as they change, completion, import, the commands, reopening and reloading.
public sealed class WarpTomoSeriesSessionTests
{
    static readonly DateTime T0 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ACompleteSeriesIsImportedAndKeptOverAReload()
    {
        await using var f = new Fixture();
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(1, 0, 0), Tilt(2, 3, 30), Tilt(3, -3, 60), Tilt(4, 6, 90), Tilt(5, -6, 120));
        await f.StartAsync();
        var series = await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 5 } s ? s : null);
        Assert.Equal("L03_Pos12", series.Name);
        Assert.Equal(WarpTomoSeriesState.Collecting, series.State);
        // Three median gaps of 30 s are under the floor: 2 min quiet.
        var wait = Assert.Single(series.Completion.Waits);
        Assert.Equal((WarpTomoWaitKind.Signal, WarpTomoCompletionSignal.AdaptiveQuiet, series.FingerprintChangedAt.AddMinutes(2)), (wait.Kind, wait.Signal, wait.Until));

        f.Advance(TimeSpan.FromMinutes(2));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal(WarpTomoCompletionSignal.AdaptiveQuiet, series.CompletedBy);
        Assert.Equal(Path.Combine(f.Identity.SessionDirectory, "tomostar", "L03_Pos12.tomostar"), series.TomostarPath);
        Assert.Equal(Path.Combine(f.Identity.SessionDirectory, "tiltseries", "L03_Pos12.xml"), series.MetadataPath);
        var metadata = new TiltSeries(Path.ChangeExtension(series.MetadataPath, ".tomostar"));
        Assert.Equal([6f, 3, 0, -3, -6], metadata.Angles);
        Assert.Equal([4 * 2.5f, 2 * 2.5f, 0, 2.5f, 3 * 2.5f], metadata.Dose);
        Assert.Equal(series.ImportedTilts.Select(t => f.Tilt(t.Identity.Stem).ProcessingPath),
            metadata.TiltMoviePaths.Select(p => Path.GetFullPath(Path.Combine(f.Root, metadata.DataDirectoryName, p))));
        Assert.Equal(series.ImportedTilts.Select(t => f.Tilt(t.Identity.Stem).Id), series.ImportedTilts.Select(t => t.TiltId));
        Assert.Equal((1, 1), (f.Session.Summary.Series, f.Session.Summary.Imported));

        // Unloaded and loaded again, the series is still imported: nothing is written again.
        await f.StopAsync();
        var written = File.GetLastWriteTimeUtc(series.TomostarPath);
        f.Reload();
        var restored = Assert.Single(f.Session.Series);
        Assert.Equal((WarpTomoSeriesState.Imported, series.TomostarPath, series.MetadataPath), (restored.State, restored.TomostarPath, restored.MetadataPath));
        Assert.Equal(series.ImportedTilts, restored.ImportedTilts);
        Assert.Equal(series.Tilts, restored.Tilts);
        Assert.Contains("\"tomostar/L03_Pos12.tomostar\"", File.ReadAllText(Path.Combine(f.Identity.SessionDirectory, "warp-tomo.json")));
        await f.StartAsync();
        await Task.Delay(3000);
        Assert.Equal(written, File.GetLastWriteTimeUtc(series.TomostarPath));
        Assert.Equal(WarpTomoSeriesState.Imported, f.Session.Series.Single().State);
    }

    // Appended tilts reopen an imported series, which keeps its deselections; replaced tilts outdate it; other files under
    // its name make a new series.
    [Fact]
    public async Task ChangedMdocsReopenOutdateOrReplaceTheSeries()
    {
        await using var f = new Fixture();
        var first = new[] { Tilt(1, 0, 0), Tilt(2, 3, 30), Tilt(3, -3, 60), Tilt(4, 6, 90), Tilt(5, -6, 120) };
        f.WriteMdoc("L03_Pos12.mdoc", first);
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 5 } s ? s : null);
        f.Session.Deselect("L03_Pos12", [Identity(4, 6)]);
        f.Advance(TimeSpan.FromMinutes(2));
        var series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal(WarpTomoTiltExclusion.Deselected, series.ImportedTilts.Single(t => t.Identity == Identity(4, 6)).Excluded);

        // Appended: collecting again, until the quiet time after the new tilt.
        f.WriteMdoc("L03_Pos12.mdoc", [.. first, Tilt(6, 9, 150)]);
        f.Advance(TimeSpan.FromSeconds(31));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { Tilts.Count: 6 } s ? s : null);
        Assert.Equal((WarpTomoSeriesState.Reopened, WarpTomoCompletionSignal.None), (series.State, series.CompletedBy));
        Assert.Equal([Identity(4, 6)], series.Deselected);
        f.Advance(TimeSpan.FromMinutes(2));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported, ImportedTilts.Count: 6 } s ? s : null);
        Assert.Equal(WarpTomoTiltExclusion.Deselected, series.ImportedTilts.Single(t => t.Identity == Identity(4, 6)).Excluded);
        Assert.Equal(5, new TiltSeries(Path.ChangeExtension(series.MetadataPath, ".tomostar")).NTilts);

        // Replaced: the 9° tilt was taken again; still complete, imported again with the new one at once.
        f.WriteMdoc("L03_Pos12.mdoc", [.. first, Tilt(7, 9, 180)]);
        f.Advance(TimeSpan.FromSeconds(31));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s && s.ImportedTilts.Any(t => t.Identity == Identity(7, 9)) ? s : null);
        Assert.Equal(WarpTomoCompletionSignal.AdaptiveQuiet, series.CompletedBy);
        Assert.DoesNotContain(series.ImportedTilts, t => t.Identity == Identity(6, 9));

        // A new series under the same name: the deselection is gone, and it collects anew.
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(11, 0, 1000), Tilt(12, 3, 1030), Tilt(13, -3, 1060));
        f.Advance(TimeSpan.FromSeconds(31));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { Tilts.Count: 3 } s ? s : null);
        Assert.Equal((WarpTomoSeriesState.Collecting, 0, 0), (series.State, series.Deselected.Count, series.ImportedTilts.Count));
        Assert.Null(series.ImportedFingerprint);
        f.Advance(TimeSpan.FromMinutes(2));
        series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal([Identity(13, -3), Identity(11, 0), Identity(12, 3)], series.ImportedTilts.Select(t => t.Identity));
    }

    [Fact]
    public async Task MissingMoviesTimeOutAndTheCommandsOverrideCompletion()
    {
        await using var f = new Fixture();
        // Tilt 99, acquired second, has no movie in the session.
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(1, 0, 0), Tilt(99, 6, 30), Tilt(2, 3, 60), Tilt(3, -3, 90));
        // Two tilts are fewer than the minimum of three.
        f.WriteMdoc("L04_Pos01.mdoc", Tilt(21, 0, 0), Tilt(22, 3, 30));
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 ? f.Session.Series : null);
        f.Advance(TimeSpan.FromMinutes(5));
        var waiting = await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L03_Pos12") is { State: WarpTomoSeriesState.Waiting } s ? s : null);
        var missing = Assert.Single(waiting.Completion.Waits);
        Assert.Equal((WarpTomoWaitKind.MissingMovies, 1), (missing.Kind, missing.Count));
        Assert.Equal(waiting.Tilts.Single(t => t.Identity == Identity(99, 6)).FirstSeenAt.AddMinutes(15), missing.Until);
        Assert.Contains(f.Session.Series.Single(s => s.Name == "L04_Pos01").Completion.Waits, w => w is { Kind: WarpTomoWaitKind.MinimumTilts, Count: 1 });

        // Past the timeout the tilt is dropped, and the series flagged with it.
        f.Advance(TimeSpan.FromMinutes(11));
        var imported = await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L03_Pos12") is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal([(Identity(99, 6), WarpTomoTiltExclusion.MovieMissing)], imported.Completion.Dropped);
        Assert.Equal(WarpTomoTiltExclusion.MovieMissing, imported.ImportedTilts.Single(t => t.Identity == Identity(99, 6)).Excluded);
        // It still counts for the dose of the tilts acquired after it.
        var metadata = new TiltSeries(Path.ChangeExtension(imported.MetadataPath, ".tomostar"));
        Assert.Equal([3f, 0, -3], metadata.Angles);
        Assert.Equal([3 * 2.5f, 0, 2 * 2.5f], metadata.Dose);

        // Import now takes the short series as it is.
        Assert.Throws<InvalidOperationException>(() => f.Session.SetCompletionOverride("L03_Pos12", WarpTomoCompletionOverride.ImportNow));
        f.Session.SetCompletionOverride("L04_Pos01", WarpTomoCompletionOverride.ImportNow);
        var now = await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L04_Pos01") is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal((WarpTomoCompletionSignal.ImportNow, WarpTomoCompletionOverride.ImportNow), (now.CompletedBy, now.Override));

        // Keep waiting holds a series that would be complete; trimming it outdates the import, which is redone.
        f.WriteMdoc("L05_Pos02.mdoc", Tilt(31, 0, 0), Tilt(32, 3, 30), Tilt(33, -3, 60), Tilt(34, 6, 90));
        await f.UntilAsync(() => f.Session.Series.Count == 3 ? f.Session.Series : null);
        f.Session.SetCompletionOverride("L05_Pos02", WarpTomoCompletionOverride.KeepWaiting);
        f.Advance(TimeSpan.FromHours(2));
        await Task.Delay(2500);
        var held = f.Session.Series.Single(s => s.Name == "L05_Pos02");
        Assert.Equal((WarpTomoSeriesState.Collecting, WarpTomoWaitKind.KeepWaiting), (held.State, Assert.Single(held.Completion.Waits).Kind));
        f.Session.SetCompletionOverride("L05_Pos02", WarpTomoCompletionOverride.None);
        await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L05_Pos02") is { State: WarpTomoSeriesState.Imported } s ? s : null);
        f.Session.Trim("L05_Pos02", 4);
        var trimmed = await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L05_Pos02") is { State: WarpTomoSeriesState.Imported } s
            && s.ImportedTilts.Single(t => t.Identity == Identity(34, 6)).Excluded == WarpTomoTiltExclusion.Trimmed ? s : null);
        Assert.Equal(3, new TiltSeries(Path.ChangeExtension(trimmed.MetadataPath, ".tomostar")).NTilts);
        Assert.Throws<ArgumentException>(() => f.Session.Trim("L05_Pos02", 0));
        Assert.Throws<ArgumentException>(() => f.Session.Deselect("L05_Pos02", [Identity(1, 0)]));

        // A trim and a deselection together are one edit, recorded once; an edit from an older count is refused.
        var edited = f.Session.Series.Single(s => s.Name == "L05_Pos02");
        int records = f.Session.Setup.History.Count;
        var impact = f.Session.SetTiltEdit("L05_Pos02", edited.TiltEdits, [Identity(32, 3)], 5);
        Assert.Equal("import", impact.Redo.First().Stage);
        var change = Assert.Single(f.Session.Setup.History.Skip(records));
        Assert.Equal("Edited the tilts of L05_Pos02: trimmed to ±5°, 1 tilt deselected", change.SeriesAction);
        Assert.Equal(edited.TiltEdits + 1, f.Session.Series.Single(s => s.Name == "L05_Pos02").TiltEdits);
        Assert.Throws<InvalidOperationException>(() => f.Session.SetTiltEdit("L05_Pos02", edited.TiltEdits, [], 4));
        f.Session.SetTiltEdit("L05_Pos02", edited.TiltEdits + 1, [], 4);
        await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L05_Pos02") is { State: WarpTomoSeriesState.Imported } s
            && s.ImportedTilts.Single(t => t.Identity == Identity(32, 3)).Excluded == null ? s : null);

        // The commands and imports are saved: running again, nothing is imported anew.
        await f.StopAsync();
        f.Reload();
        Assert.Equal(4m, f.Session.Series.Single(s => s.Name == "L05_Pos02").TrimDegrees);
        var importedAt = f.Session.Series.Select(s => s.ImportedAt).ToArray();
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.All(s => s.State == WarpTomoSeriesState.Imported) ? f.Session.Series : null);
        await Task.Delay(2000);
        Assert.Equal(importedAt, f.Session.Series.Select(s => s.ImportedAt));
    }

    // Import now drops a missing movie at once and holds for the tilts it was given: an import whose files could not be
    // written is tried again, and the imported series stays imported.
    [Fact]
    public async Task ImportNowHoldsUntilTheSeriesIsImported()
    {
        await using var f = new Fixture();
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(1, 0, 0), Tilt(99, 6, 30), Tilt(2, 3, 60), Tilt(3, -3, 90));
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 4 } s ? s : null);
        // A file where the .tomostar folder goes.
        string tomostars = Path.Combine(f.Identity.SessionDirectory, "tomostar");
        if (Directory.Exists(tomostars)) Directory.Delete(tomostars, true);
        File.WriteAllText(tomostars, "");

        f.Session.SetCompletionOverride("L03_Pos12", WarpTomoCompletionOverride.ImportNow);
        var unwritten = await f.UntilAsync(() => f.Session.Series.Single() is { Error.Length: > 0 } s ? s : null);
        Assert.StartsWith("The series' files could not be written", unwritten.Error);
        Assert.Equal((WarpTomoSeriesState.Waiting, WarpTomoCompletionSignal.ImportNow, WarpTomoCompletionOverride.ImportNow),
            (unwritten.State, unwritten.CompletedBy, unwritten.Override));
        Assert.Equal([(Identity(99, 6), WarpTomoTiltExclusion.MovieMissing)], unwritten.Completion.Dropped);

        // Each try that fails again adds no run.
        for (int i = 0; i < 3; i++) { f.Advance(TimeSpan.FromSeconds(61)); await Task.Delay(2500); }
        Assert.Empty(f.Session.Series.Single().Runs);
        Assert.StartsWith("The series' files could not be written", f.Session.Series.Single().Error);

        File.Delete(tomostars);
        await Task.Delay(2500);
        Assert.Null(f.Session.Series.Single().ImportedAt);
        f.Advance(TimeSpan.FromSeconds(61));
        var imported = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        // The tries are one run from the first, done, counting those that failed.
        var run = Assert.Single(imported.Runs, r => r.Lane.Length == 0);
        Assert.Equal(["import"], run.Stages);
        Assert.Equal((WarpTomoRunOutcome.Done, 4), (run.Outcome, run.Retries));
        Assert.True(run.FinishedAt - run.IssuedAt > TimeSpan.FromMinutes(4));
        Assert.Equal(("", WarpTomoTiltExclusion.MovieMissing), (imported.Error, imported.ImportedTilts.Single(t => t.Identity == Identity(99, 6)).Excluded));
        Assert.Equal(3, new TiltSeries(Path.ChangeExtension(imported.MetadataPath, ".tomostar")).NTilts);
        f.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(2500);
        var later = f.Session.Series.Single();
        Assert.Equal((WarpTomoSeriesState.Imported, WarpTomoCompletionOverride.ImportNow, imported.ImportedAt), (later.State, later.Override, later.ImportedAt));
    }

    // A state written while a task was in flight, as a crash leaves it: loaded again, the run is interrupted and the
    // processing stopped at the state's time, and the repaired state is saved.
    [Fact]
    public async Task ARunInFlightWhenRelayEndedIsInterruptedOnLoad()
    {
        await using var f = new Fixture();
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(1, 0, 0), Tilt(2, 3, 60), Tilt(3, -3, 90));
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 3 } s ? s : null);
        f.Session.SetCompletionOverride("L03_Pos12", WarpTomoCompletionOverride.ImportNow);
        await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        await f.StopAsync();

        string path = Path.Combine(f.Identity.SessionDirectory, "warp-tomo.json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        DateTime issued = new(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc), savedAt = issued.AddMinutes(3);
        state["Series"]![0]!["Runs"]!.AsArray().Add(JsonSerializer.SerializeToNode(new WarpTomoTaskRun(["stack", "align"], WarpTomoSession.Live, issued, issued.AddSeconds(5), null, WarpTomoRunOutcome.Open)));
        state["Events"]!.AsArray().Add(JsonSerializer.SerializeToNode(new WarpTomoSessionEvent(issued.AddSeconds(-1), WarpTomoEventKind.Started)));
        File.WriteAllText(path, state.ToJsonString());
        File.SetLastWriteTimeUtc(path, savedAt);

        f.Reload();
        var run = f.Session.Series.Single().Runs[^1];
        Assert.Equal((WarpTomoRunOutcome.Interrupted, savedAt), (run.Outcome, run.FinishedAt));
        Assert.Equal((WarpTomoMarkKind.Stopped, savedAt), (f.Session.Overview.Marks[^1].Kind, f.Session.Overview.Marks[^1].At));
        await f.Session.FlushAsync();
        var saved = JsonSerializer.Deserialize<WarpTomoTaskRun>(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["Series"]![0]!["Runs"]!.AsArray()[^1]!.ToJsonString())!;
        Assert.Equal(WarpTomoRunOutcome.Interrupted, saved.Outcome);
    }

    // A session saved with one series count for both checkpoint estimates estimates each from that many series.
    [Fact]
    public async Task ASavedSingleEstimateCountSetsBothCounts()
    {
        await using var f = new Fixture();
        await f.Session.FlushAsync();
        f.Manager.Remove(f.Identity);
        string path = Path.Combine(f.Identity.SessionDirectory, "warp-tomo.json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var checkpoint = state["Settings"]!["Checkpoint"]!.AsObject();
        Assert.True(checkpoint.Remove("SeriesForTiltAxis") && checkpoint.Remove("SeriesForHandedness"));
        checkpoint["SeriesForEstimate"] = 3;
        File.WriteAllText(path, state.ToJsonString());

        f.Reload();
        Assert.Equal((3, 3), (f.Session.Settings.Checkpoint.SeriesForTiltAxis, f.Session.Settings.Checkpoint.SeriesForHandedness));
        Assert.Equal(WarpTomoCheckpointPhase.Collecting, f.Session.Checkpoint.Phase);
        Assert.Equal(3, f.Session.Checkpoint.Needed);
    }

    // A series keeps its newest runs.
    [Fact]
    public void ASeriesKeepsItsNewestRuns()
    {
        IReadOnlyList<WarpTomoTaskRun> runs = [];
        for (int i = 0; i < WarpTomoSession.RunsKept + 5; i++)
            runs = WarpTomoSession.WithRun(runs, new(["ctf"], WarpTomoSession.Live, T0.AddMinutes(i), null, T0.AddMinutes(i + 1), WarpTomoRunOutcome.Done));
        Assert.Equal(WarpTomoSession.RunsKept, runs.Count);
        Assert.Equal((T0.AddMinutes(5), T0.AddMinutes(WarpTomoSession.RunsKept + 4)), (runs[0].IssuedAt, runs[^1].IssuedAt));
    }

    // A -unsorted mdoc ends its series as it goes: once it has been gone for a minute.
    [Fact]
    public async Task AGoneUnsortedMdocEndsItsSeries()
    {
        await using var f = new Fixture();
        var tilts = new[] { Tilt(1, 0, 0), Tilt(2, 3, 600), Tilt(3, -3, 1200) };
        f.WriteMdoc("L03_Pos12.mdoc", tilts);
        f.WriteMdoc("L03_Pos12-unsorted.mdoc", tilts);
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 3 } && f.Session.Mdocs.Count == 2 ? f.Session.Series : null);
        await Task.Delay(2500);
        Assert.Null(f.Session.Mdocs.Single(m => m.Name == "L03_Pos12-unsorted.mdoc").GoneAt);
        Assert.Equal(WarpTomoCompletionSignal.AdaptiveQuiet, Assert.Single(f.Session.Series.Single().Completion.Waits).Signal);

        File.Delete(Path.Combine(f.MdocFolder, "L03_Pos12-unsorted.mdoc"));
        var gone = (await f.UntilAsync(() => f.Session.Mdocs.Single(m => m.Name == "L03_Pos12-unsorted.mdoc") is { GoneAt: not null } m ? m : null)).GoneAt;
        var wait = await f.UntilAsync(() => f.Session.Series.Single().Completion.Waits.SingleOrDefault() is { Signal: WarpTomoCompletionSignal.EndMarker } w ? w : null);
        Assert.Equal(gone.Value.AddSeconds(60), wait.Until);
        Assert.Equal(WarpTomoSeriesState.Collecting, f.Session.Series.Single().State);
        f.Advance(TimeSpan.FromSeconds(61));
        var series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal(WarpTomoCompletionSignal.EndMarker, series.CompletedBy);
        Assert.Equal(3, series.ImportedTilts.Count);
    }

    // Tilts acquired while the session was stopped are read before the series can complete, and the time it was stopped
    // is not quiet time.
    [Fact]
    public async Task ARestartedSessionReadsGrownMdocsBeforeCompleting()
    {
        await using var f = new Fixture();
        var first = new[] { Tilt(1, 0, 0), Tilt(2, 3, 30), Tilt(3, -3, 60) };
        f.WriteMdoc("L03_Pos12.mdoc", first);
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault() is { Tilts.Count: 3, State: WarpTomoSeriesState.Collecting } s ? s : null);
        await f.StopAsync();

        f.WriteMdoc("L03_Pos12.mdoc", [.. first, Tilt(4, 6, 90), Tilt(5, -6, 120)]);
        f.Advance(TimeSpan.FromHours(1));
        f.Reload();
        Assert.Equal((WarpTomoSeriesState.Collecting, 3), (f.Session.Series.Single().State, f.Session.Series.Single().Tilts.Count));
        string tomostar = Path.Combine(f.Identity.SessionDirectory, "tomostar", "L03_Pos12.tomostar");
        await f.StartAsync();
        var grown = await f.UntilAsync(() =>
        {
            var s = f.Session.Series.Single();
            Assert.Null(s.ImportedAt); Assert.False(File.Exists(tomostar));
            return s.Tilts.Count == 5 ? s : null;
        });
        Assert.Equal((WarpTomoSeriesState.Collecting, WarpTomoCompletionSignal.None), (grown.State, grown.CompletedBy));
        Assert.Equal(grown.FingerprintChangedAt.AddMinutes(2), Assert.Single(grown.Completion.Waits).Until);
        f.Advance(TimeSpan.FromMinutes(2));
        var series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal(5, series.ImportedTilts.Count);
        Assert.Equal(5, new TiltSeries(Path.ChangeExtension(series.MetadataPath, ".tomostar")).NTilts);
    }

    // A missing movie is waited for in the running session only: its timeout starts again at the run's first look at the
    // mdoc, and a movie found meanwhile is waited for until processed.
    [Fact]
    public async Task TheMissingMovieTimeoutCountsOnlyRunningTime()
    {
        await using var f = new Fixture("*.mrc");
        // Tilts 99 and 98 have no movies; 98's is found after the restart.
        f.WriteMdoc("L03_Pos12.mdoc", Tilt(1, 0, 0), Tilt(99, 6, 30), Tilt(2, 3, 60), Tilt(3, -3, 90));
        f.WriteMdoc("L05_Pos02.mdoc", Tilt(31, 0, 0), Tilt(98, 6, 30), Tilt(32, 3, 60), Tilt(33, -3, 90));
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => s.Tilts.Count == 4) ? f.Session.Series : null);
        f.Advance(TimeSpan.FromMinutes(5));
        await f.UntilAsync(() => f.Session.Series.All(s => s.State == WarpTomoSeriesState.Waiting) ? f.Session.Series : null);
        await f.StopAsync();

        f.Advance(TimeSpan.FromMinutes(20));
        f.Reload();
        Assert.All(f.Session.Series, s => Assert.Equal((WarpTomoSeriesState.Waiting, 0), (s.State, s.Completion.Dropped.Count)));
        using (var movie = new Image(new[] { new float[16 * 16] }, new int3(16, 16, 1))) movie.WriteMRC(Path.Combine(f.Root, "movies", Stem(98) + ".mrc"), 1, true);
        DateTime restarted = f.Session.Clock();
        await f.StartAsync();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            Assert.All(f.Session.Series, s => Assert.Equal((0, null), (s.Completion.Dropped.Count, s.ImportedAt)));
            await Task.Delay(100);
        }
        var waiting = f.Session.Series.Single(s => s.Name == "L03_Pos12");
        var until = Assert.Single(waiting.Completion.Waits, w => w.Kind == WarpTomoWaitKind.MissingMovies).Until!.Value;
        Assert.InRange(until, restarted.AddMinutes(15), restarted.AddMinutes(15).AddSeconds(5));
        await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L05_Pos02").Completion.Waits.SingleOrDefault() is { Kind: WarpTomoWaitKind.Movies, Count: 1 } w ? w : null);

        f.Advance(TimeSpan.FromMinutes(16));
        var imported = await f.UntilAsync(() => f.Session.Series.Single(s => s.Name == "L03_Pos12") is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal([(Identity(99, 6), WarpTomoTiltExclusion.MovieMissing)], imported.Completion.Dropped);
        await Task.Delay(2500);
        var found = f.Session.Series.Single(s => s.Name == "L05_Pos02");
        Assert.Equal((WarpTomoSeriesState.Waiting, 0, WarpTomoWaitKind.Movies), (found.State, found.Completion.Dropped.Count, Assert.Single(found.Completion.Waits).Kind));
    }

    // Editors' backups and hidden mdocs are not listed; skipped names are listed but make no series, and a _unsorted
    // sibling ends its series; an mdoc without tilt entries makes none either.
    [Fact]
    public async Task MdocsAreTakenByNameAndContent()
    {
        await using var f = new Fixture();
        var tilts = new[] { Tilt(1, 0, 0), Tilt(2, 3, 600), Tilt(3, -3, 1200) };
        f.WriteMdoc("L03_Pos12.mdoc", tilts);
        f.WriteMdoc("~L03_Pos12.mdoc", tilts); f.WriteMdoc(".L03_Pos12.mdoc", tilts); f.WriteMdoc("L03_Pos12-half1.mdoc", tilts);
        File.WriteAllText(Path.Combine(f.MdocFolder, "Montage.mdoc"), "PixelSpacing = 1.0\nImageFile = Montage.mrc\n");
        await f.StartAsync();
        await f.UntilAsync(() => f.Session.Series.Count == 1 && f.Session.Mdocs.Count == 3 ? f.Session.Series : null);
        Assert.Equal(["L03_Pos12-half1.mdoc", "L03_Pos12.mdoc", "Montage.mdoc"], f.Session.Mdocs.Select(m => m.Name).Order());
        Assert.True(f.Session.Mdocs.Single(m => m.Name == "L03_Pos12-half1.mdoc").Skipped);
        Assert.All(f.Session.Mdocs, m => Assert.Equal("", m.Problem));
        // Ten-minute gaps: the quiet time is 30 min, until the end marker.
        Assert.Equal(WarpTomoCompletionSignal.AdaptiveQuiet, Assert.Single(f.Session.Series.Single().Completion.Waits).Signal);
        f.WriteMdoc("L03_Pos12_unsorted.mdoc", tilts);
        await f.UntilAsync(() => f.Session.Mdocs.Count == 4 ? f.Session.Mdocs : null);
        var wait = await f.UntilAsync(() => f.Session.Series.Single().Completion.Waits.SingleOrDefault() is { Signal: WarpTomoCompletionSignal.EndMarker } w ? w : null);
        Assert.Equal(f.Session.Mdocs.Single(m => m.Name == "L03_Pos12_unsorted.mdoc").DiscoveredAt.AddSeconds(60), wait.Until);
        f.Advance(TimeSpan.FromSeconds(61));
        var series = await f.UntilAsync(() => f.Session.Series.Single() is { State: WarpTomoSeriesState.Imported } s ? s : null);
        Assert.Equal(WarpTomoCompletionSignal.EndMarker, series.CompletedBy);
    }

    static (int Tilt, float Angle, int Second) Tilt(int tilt, float angle, int second) => (tilt, angle, second);
    static string Stem(int tilt) => $"L03_frame{tilt:D3}";
    static WarpTomoTiltIdentity Identity(int tilt, float angle) => new(Stem(tilt), (int)Math.Round(angle * 100));

    sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "relay_warptomo_series_" + Guid.NewGuid().ToString("N"));
        public string MdocFolder => Path.Combine(Root, "mdocs");
        public LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> Manager { get; } = new();
        public LiveSessionIdentity Identity { get; }
        public WarpTomoSession Session { get; private set; }
        TimeSpan _offset;
        Task? _run; CancellationTokenSource? _cancel;

        /// <summary>A session whose saved state holds a processed tilt for every frame these tests name, with a uniform average.</summary>
        public Fixture(string moviePattern = "*.eer")
        {
            string session = Path.Combine(Root, "session"), frames = Path.Combine(session, "frameseries");
            Directory.CreateDirectory(Path.Combine(Root, "movies")); Directory.CreateDirectory(MdocFolder); Directory.CreateDirectory(Path.Combine(frames, "average"));
            Identity = new(1, 1, 1, session, Path.Combine(session, "tasks"), Root);
            var settings = new WarpTomoSettings
            {
                Input = new() { MovieFolder = Path.Combine(Root, "movies"), MoviePattern = moviePattern, MdocFolder = MdocFolder },
                Microscope = new() { PixelSizeAngstrom = 1, DosePerTiltElectronsPerA2 = 2.5m },
                Completion = new() { MinimumTilts = 3 },
                Import = new() { TomogramXPx = 4000, TomogramYPx = 4000, TomogramZPx = 1000, MinUsableTilts = 1 }
            };
            var keys = WarpTomoSession.StageKeys(settings, null, null, 4096, 4096)!;
            var tilts = new[] { 1, 2, 3, 4, 5, 6, 7, 11, 12, 13, 21, 22, 31, 32, 33, 34 }.Select((n, i) =>
            {
                string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Stem(n)))).ToLowerInvariant(), name = Stem(n) + ".eer";
                string average = Path.Combine(frames, "average", $"{id}_{Stem(n)}.mrc");
                using (var image = new Image(new[] { Enumerable.Repeat(100f, 16 * 16).ToArray() }, new int3(16, 16, 1))) image.WriteMRC(average, 1, true);
                return new WarpTomoTilt
                {
                    Index = i, Id = id, Name = name, InputPath = Path.Combine(Root, "acquired", name), ProcessingPath = Path.Combine(frames, $"{id}_{name}"),
                    MetadataPath = Path.Combine(frames, $"{id}_{Stem(n)}.xml"), AveragePath = average, SourceLength = 1, WidthPx = 4096, HeightPx = 4096,
                    Completed = new(keys), MotionAngstrom = 1, CtfAngstrom = 6, DiscoveredAt = T0
                };
            }).ToArray();
            var state = new WarpTomoState(1, settings, tilts, [], null, null, null, null, "", 0, 0, null, 0, 0, 0, [], new(), null, null, [], [], []);
            File.WriteAllText(Path.Combine(session, "warp-tomo.json"), JsonSerializer.Serialize(state, new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals }));
            Reload();
        }
        public WarpTomoTilt Tilt(string stem) => Session.Tilts.Single(t => Path.GetFileNameWithoutExtension(t.Name) == stem);
        /// <summary>Moves the session's clock ahead of the real one.</summary>
        public void Advance(TimeSpan by) => _offset += by;
        public void Reload() { Session = Manager.GetOrCreate(Identity); Session.Clock = () => DateTime.UtcNow + _offset; }

        /// <summary>Writes an mdoc as acquisition software does, its frames named as .tif, acquired from T0 on.</summary>
        public void WriteMdoc(string name, params (int Tilt, float Angle, int Second)[] tilts)
        {
            var text = new StringBuilder("PixelSpacing = 1.0\nImageFile = L03.mrc\n\n[T = Tilt axis angle = 85.0, binning = 1  spot = 8]\n\n");
            foreach (var ((tilt, angle, second), z) in tilts.Select((t, z) => (t, z)))
                text.Append(CultureInfo.InvariantCulture, $"[ZValue = {z}]\nTiltAngle = {angle:0.00}\nExposureDose = 2.5\nSubFramePath = X:\\frames\\{Stem(tilt)}.tif\n" +
                    $"DateTime = {T0.AddSeconds(second).ToString("dd-MMM-yy  HH:mm:ss", CultureInfo.InvariantCulture)}\n\n");
            string path = Path.Combine(MdocFolder, name), writing = path + ".writing";
            File.WriteAllText(writing, text.ToString()); File.Move(writing, path, true);
        }
        public Task StartAsync()
        {
            if (Directory.Exists(Identity.QueueDirectory)) Directory.Delete(Identity.QueueDirectory, true);
            _cancel = new(); _run = Manager.RunAsync(Identity, Session.Settings, _cancel.Token);
            return Task.CompletedTask;
        }
        public async Task<T> UntilAsync<T>(Func<T?> found) where T : class
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (_run!.IsFaulted) await _run;
                if (found() is { } result) return result;
                await Task.Delay(100);
            }
            Assert.Fail($"Timed out: {Session.Problem}; " + string.Join(" | ", Session.Series.Select(s =>
                $"{s.Name}:{s.State}/{s.Tilts.Count}/{s.CompletedBy}/{string.Join(",", s.Completion.Waits.Select(w => $"{w.Kind} {w.Signal} {w.Until:O}"))}/{s.Error}")) +
                "; mdocs " + string.Join(",", Session.Mdocs.Select(m => $"{m.Name} {m.Problem}")));
            return null!;
        }
        public async Task StopAsync()
        {
            _cancel?.Cancel();
            try { if (_run != null) await _run.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
            finally { _cancel?.Dispose(); _cancel = null; _run = null; Manager.Remove(Identity); }
        }
        public async ValueTask DisposeAsync() { try { await StopAsync(); } finally { Manager.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); } }
    }
}
