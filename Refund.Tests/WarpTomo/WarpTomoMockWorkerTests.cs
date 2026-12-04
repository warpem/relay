using System.Diagnostics;
using System.Reflection;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Headers;
using Warp.Tools;
using Warp.Workers.Queue;

namespace Refund.Tests.WarpTomo;

// Exercises the real session, scheduler, worker executable, transport and result readers on the Live lane.
// Only the child worker's explicit --mock command handlers replace GPU computation.
public sealed class WarpTomoMockWorkerTests
{
    [Fact]
    public async Task EveryTiltGetsMotionAndCtfAndARestartRestoresWithoutReprocessing()
    {
        await using var fixture = new Fixture();
        for (int t = 0; t < 3; t++) fixture.WriteMovie($"series1/tilt{t}.mrc");
        fixture.WriteFile("series1.mdoc"); fixture.WriteFile("series1-unsorted.mdoc");
        await fixture.StartAsync();
        await fixture.UntilAsync(() => fixture.Session.Tilts.Count == 3 && fixture.Session.Counts.Processed == 3 && fixture.Session.Mdocs.Count == 2);

        var tilts = fixture.Session.Tilts.ToArray();
        // The -unsorted mdoc is listed for its coming and going, but makes no series.
        Assert.Equal(["series1-unsorted.mdoc"], fixture.Session.Mdocs.Where(m => m.Skipped).Select(m => m.Name));
        Assert.All(tilts, t =>
        {
            Assert.False(t.Failed, t.Error);
            Assert.Equal((128, 128), (t.WidthPx, t.HeightPx));
            Assert.Equal(["average", "ctf", "motion"], t.Completed.Keys.Order());
            Assert.Matches("^[0-9a-f]{64}_tilt[0-2].mrc$", Path.GetFileName(t.ProcessingPath));
            Assert.True(double.IsFinite(t.MotionAngstrom) && double.IsFinite(t.CtfAngstrom) && double.IsFinite(t.DefocusMicrometer));
            Assert.NotNull(t.DefocusGrid); Assert.All(t.DefocusGrid.Values, v => Assert.True(float.IsFinite(v)));
            Assert.True(t.AverageRevision > 0 && t.CtfRevision > 0);

            var average = MapHeader.ReadFromFile(t.AveragePath);
            Assert.Equal((64, 64), (average.Dimensions.X, average.Dimensions.Y)); // binned 1 → 2 Å
            Assert.True(File.Exists(t.ThumbnailPath)); Assert.True(File.Exists(WarpSession.PreviewPath(t.AveragePath)));
            // Denoising is on and its halves come from frames: the average's odd and even halves are made.
            var metadata = new Movie(t.ProcessingPath);
            Assert.True(t.HalvesReady); Assert.True(File.Exists(metadata.AverageOddPath)); Assert.True(File.Exists(metadata.AverageEvenPath));
            // The commands carried the tilt's grids: 128 px at 1 Å is under 500 nm, and 2.5 e⁻/Å² rounds up to 3.
            Assert.Equal(new int3(1, 1, 3), metadata.OptionsMovement.GridDims);
            Assert.Equal(new int2(2, 2), metadata.OptionsCTF.GridDims);
            // The metadata leads to the raw movie through its link, relative to the space.
            Assert.False(Path.IsPathRooted(metadata.DataDirectoryName)); Assert.True(File.Exists(Path.Combine(fixture.Root, metadata.DataPath)));
        });
        await fixture.StopAsync();
        Assert.True(File.Exists(Path.Combine(fixture.Identity.SessionDirectory, "warp-tomo.json")));
        Assert.Equal(3, fixture.Manager.GetSummary(fixture.Identity)!.Processed);

        // Unloaded and loaded again, the session keeps its tilts and results; running again issues nothing.
        fixture.Manager.Remove(fixture.Identity);
        fixture.Reload();
        Assert.Equal(tilts.Select(t => (t.Id, t.WidthPx, t.MotionAngstrom, t.CtfAngstrom)), fixture.Session.Tilts.Select(t => (t.Id, t.WidthPx, t.MotionAngstrom, t.CtfAngstrom)));
        Assert.All(fixture.Session.Tilts, t => Assert.Equal(tilts[t.Index].Completed, t.Completed));
        Assert.Equal(3, fixture.Session.Counts.Processed);
        await fixture.StartAsync(worker: false);
        await Task.Delay(3000);
        Assert.Equal(3, fixture.Session.Counts.Processed);
        Assert.Empty(Directory.EnumerateFiles(new QueueLayout(fixture.Identity.LaneQueue("live")).Pending));
        Assert.All(fixture.Session.Tilts, t => Assert.Equal((tilts[t.Index].AverageRevision, ""), (t.AverageRevision, t.ActiveStage)));
    }

    // A tilt whose CTF fails keeps its motion and average, and only CTF is redone once it is retried.
    [Fact]
    public async Task AFailedCtfKeepsTheFinishedStages()
    {
        await using var fixture = new Fixture();
        fixture.WriteMovie("good.mrc"); fixture.WriteMovie("broken.mrc");
        await fixture.StartAsync(failCommand: global::Warp.Workers.WorkerCommandNames.MovieProcessCTF, failPath: "broken");
        await fixture.UntilAsync(() => fixture.Session.Counts.Processed == 1 && fixture.Session.Counts.Failed == 1);
        var failed = Assert.Single(fixture.Session.Tilts, t => t.Failed);
        Assert.Contains("mock", failed.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["average", "motion"], failed.Completed.Keys.Order());
        Assert.True(double.IsFinite(failed.MotionAngstrom)); Assert.True(double.IsNaN(failed.CtfAngstrom)); Assert.Null(failed.DefocusGrid);
    }

    // A movie whose header cannot be opened for a while (a file-system error) waits and is processed once it can be.
    [Fact]
    public async Task AMovieThatCannotBeOpenedYetIsReadAgainLater()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var fixture = new Fixture();
        fixture.WriteMovie("locked.mrc");
        string path = Path.Combine(fixture.Root, "input", "locked.mrc");
        File.SetUnixFileMode(path, UnixFileMode.None);
        fixture.Session.HeaderRetryInterval = TimeSpan.FromMilliseconds(200);
        await fixture.StartAsync();
        await fixture.UntilAsync(() => fixture.Session.Tilts.Any(t => t.Error.Contains("cannot be opened yet")));
        Assert.All(fixture.Session.Tilts, t => Assert.False(t.Failed));

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await fixture.UntilAsync(() => fixture.Session.Counts.Processed == 1);
        var tilt = Assert.Single(fixture.Session.Tilts);
        Assert.Equal((128, 128, ""), (tilt.WidthPx, tilt.HeightPx, tilt.Error));
    }

    // Tilt movies and their mdoc become a series once the mdoc is quiet and every tilt is processed; its .tomostar and
    // metadata list the used tilts, by the session's movies, whose names have no whitespace even when the raw ones do.
    [Fact]
    public async Task ATiltSeriesIsImportedOnceItsTiltsAreProcessed()
    {
        await using var fixture = new Fixture(s => s with
        {
            Completion = new() { MinimumTilts = 5, QuietFloorMinutes = .05m },
            Import = new() { TomogramXAngstrom = 256, TomogramYAngstrom = 256, TomogramZAngstrom = 64, MinUsableTilts = 1 }
        });
        float[] acquired = [0, 3, -3, 6, -6];
        for (int t = 0; t < acquired.Length; t++) fixture.WriteMovie($"L03/L03_Pos12 tilt {t:D3}.mrc");
        var start = new DateTime(2026, 12, 3, 10, 0, 0);
        File.WriteAllText(Path.Combine(fixture.Root, "input", "L03", "L03_Pos12.mdoc"), "PixelSpacing = 1.0\n\n" + string.Concat(acquired.Select((a, t) =>
            $"[ZValue = {t}]\nTiltAngle = {a.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}\nSubFramePath = D:\\frames\\L03_Pos12 tilt {t:D3}.tif\n" +
            $"DateTime = {start.AddSeconds(t).ToString("dd-MMM-yy  HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}\n\n")));
        await fixture.StartAsync();
        await fixture.UntilAsync(() => fixture.Session.Series.SingleOrDefault()?.State == WarpTomoSeriesState.Imported);

        var series = fixture.Session.Series.Single();
        Assert.Equal("L03_Pos12", series.Name);
        Assert.True(File.Exists(series.TomostarPath)); Assert.True(File.Exists(series.MetadataPath));
        var used = series.ImportedTilts.Where(t => t.Excluded == null).ToArray();
        // The mock's averages vary in brightness: only the intensity walk may leave tilts out.
        Assert.All(series.ImportedTilts.Where(t => t.Excluded != null), t => Assert.Equal(WarpTomoTiltExclusion.Intensity, t.Excluded));
        Assert.NotEmpty(used);
        var tilts = fixture.Session.Tilts.ToDictionary(t => t.Id);
        Assert.All(tilts.Values, t => Assert.Matches("^[0-9a-f]{64}_L03_Pos12_tilt_00[0-4].mrc$", Path.GetFileName(t.ProcessingPath)));
        Assert.All(tilts.Values, t => Assert.Matches("^L03_Pos12 tilt 00[0-4].mrc$", t.Name));
        Assert.All(series.ImportedTilts, t => Assert.Equal(Path.GetFileNameWithoutExtension(tilts[t.TiltId].Name), t.Identity.Stem));
        Assert.All(used, t => Assert.Equal(Array.IndexOf(acquired, (float)t.Identity.AngleDegrees) * 2.5f, t.DoseElectronsPerA2));

        // The metadata names the .tomostar's folder relative to the space, as workers read it; a series of one tilt is read
        // from its .tomostar again, so it is opened here with that folder in full.
        string dataDirectory = System.Xml.Linq.XDocument.Load(series.MetadataPath).Root!.Attribute("DataDirectory")!.Value;
        Assert.Equal(Path.Combine("session", "tomostar"), dataDirectory);
        var metadata = new TiltSeries(Path.ChangeExtension(series.MetadataPath, ".tomostar"), Path.Combine(fixture.Root, dataDirectory));
        Assert.Equal(used.Select(t => t.AngleDegrees), metadata.Angles);
        Assert.Equal(used.Select(t => -(float)t.Identity.AngleDegrees), metadata.Angles);
        Assert.Equal(used.Select(t => t.DoseElectronsPerA2), metadata.Dose);
        Assert.Equal(used.Select(t => tilts[t.TiltId].ProcessingPath), metadata.TiltMoviePaths.Select(p => Path.GetFullPath(Path.Combine(fixture.Root, metadata.DataDirectoryName, p))));
        Assert.Equal(new float3(256, 256, 64), metadata.VolumeDimensionsPhysical);
    }

    sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Warp Tomo mock's " + Guid.NewGuid().ToString("N"));
        public LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> Manager { get; } = new();
        public LiveSessionIdentity Identity { get; }
        public WarpTomoSession Session { get; private set; }
        Process? _worker; Task? _run; CancellationTokenSource? _cancel; Task<string>? _stdout, _stderr;
        public Fixture(Func<WarpTomoSettings, WarpTomoSettings>? configure = null)
        {
            string input = Path.Combine(Root, "input"), job = Path.Combine(Root, "session"); Directory.CreateDirectory(input);
            Identity = new(1, 1, 1, job, Path.Combine(job, "tasks"), Root); Session = Manager.GetOrCreate(Identity);
            var settings = new WarpTomoSettings
            {
                Input = new() { MovieFolder = input, MoviePattern = "*.mrc", MovieSubfolders = true, MdocSubfolders = true },
                Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m },
                MotionAndCtf = new() { CtfHighResolutionAngstrom = 5, CtfWindowPx = 64 }
            };
            Session.Apply(configure?.Invoke(settings) ?? settings);
            Session.WorkerProcesses = _ => 1;
        }
        public void WriteMovie(string relative)
        {
            string path = Path.Combine(Root, "input", relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var slices = Enumerable.Range(0, 4).Select(z => Enumerable.Range(0, 128 * 128).Select(i => (float)(Math.Sin(i * .09 + z) + Math.Cos(i * .017))).ToArray()).ToArray();
            using var image = new Image(slices, new int3(128, 128, 4)); image.WriteMRC(path, 1, true);
        }
        public void WriteFile(string relative) => File.WriteAllText(Path.Combine(Root, "input", relative), "[ZValue = 0]\n");
        public Task StartAsync(string? failCommand = null, string? failPath = null, bool worker = true)
        {
            // Mirrors the job's Stage: only terminal attempts have their task directories cleared.
            if (Directory.Exists(Identity.QueueDirectory)) Directory.Delete(Identity.QueueDirectory, true);
            _cancel = new(); _run = Manager.RunAsync(Identity, Session.Settings, _cancel.Token);
            if (!worker) return Task.CompletedTask;
            string path = typeof(WarpTomoMockWorkerTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "WarpWorkerAssemblyPath").Value!;
            Assert.True(File.Exists(path), "The build-only WarpWorker2 project dependency must produce " + path);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { path, "--device", "0", "--queue-dir", Identity.LaneQueue("live"), "--persistent", "--mock", "--mock-delay-ms", "0" }) start.ArgumentList.Add(arg);
            if (failCommand != null) { start.ArgumentList.Add("--mock-fail-command"); start.ArgumentList.Add(failCommand); start.ArgumentList.Add("--mock-fail-path"); start.ArgumentList.Add(failPath!); }
            _worker = Process.Start(start)!; _stdout = _worker.StandardOutput.ReadToEndAsync(); _stderr = _worker.StandardError.ReadToEndAsync();
            return Task.CompletedTask;
        }
        public async Task UntilAsync(Func<bool> condition)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(55))
            {
                if (_run!.IsFaulted) await _run;
                if (_worker!.HasExited) throw new InvalidOperationException($"Mock worker exited {_worker.ExitCode}: {await _stdout!} {await _stderr!}");
                await Task.Delay(100);
            }
            Assert.True(condition(), $"Timed out: {Session.Problem}; {Session.Counts}; mdocs={Session.Mdocs.Count}; " +
                string.Join(" | ", Session.Series.Select(s => $"{s.Name}:{s.State}/{s.Tilts.Count}/{string.Join(",", s.Completion.Waits.Select(w => w.Kind))}/{s.Error}")) + "; " +
                string.Join(" | ", Session.Tilts.Select(t => $"{t.Name}:{string.Join(",", t.Completed.Keys)}/{t.ActiveStage}/{t.Error}")));
        }
        public void Reload() => Session = Manager.GetOrCreate(Identity);
        public async Task StopAsync()
        {
            _cancel?.Cancel();
            try { if (_run != null) await _run.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally
            {
                if (_worker != null) { if (!_worker.HasExited) _worker.Kill(true); await _worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); _worker.Dispose(); _worker = null; }
                _cancel?.Dispose(); _cancel = null; _run = null;
            }
        }
        public async ValueTask DisposeAsync() { try { await StopAsync(); } finally { Manager.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); } }
    }
}
