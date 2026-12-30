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
public sealed partial class WarpTomoMockWorkerTests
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
            // Denoising is on, so each tilt's halves are made for it.
            Assert.Equal(["average", "ctf", "halves", "motion"], t.Completed.Keys.Order());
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

    // A tilt whose CTF fails keeps its motion, average and halves, and only CTF is redone once it is retried.
    [Fact]
    public async Task AFailedCtfKeepsTheFinishedStages()
    {
        await using var fixture = new Fixture();
        fixture.WriteMovie("good.mrc"); fixture.WriteMovie("broken.mrc");
        await fixture.StartAsync(failCommand: global::Warp.Workers.WorkerCommandNames.MovieProcessCTF, failPath: "broken");
        await fixture.UntilAsync(() => fixture.Session.Counts.Processed == 1 && fixture.Session.Counts.Failed == 1);
        var failed = Assert.Single(fixture.Session.Tilts, t => t.Failed);
        Assert.Contains("mock", failed.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["average", "halves", "motion"], failed.Completed.Keys.Order());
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
            Import = new() { TomogramXPx = 256, TomogramYPx = 256, TomogramZPx = 64, MinUsableTilts = 1 },
            // Too thin at 10 Å/px for the denoiser's training window.
            Denoising = new() { Enabled = false }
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
        // The mock's averages are about as bright at every tilt: none is left out.
        Assert.All(series.ImportedTilts, t => Assert.Null(t.Excluded));
        var used = series.ImportedTilts.ToArray();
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

    sealed partial class Fixture : IAsyncDisposable
    {
        public string Root { get; }
        public LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> Manager { get; }
        public LiveSessionIdentity Identity { get; }
        public WarpTomoSession Session { get; private set; }
        readonly List<(Process Worker, Task<string> Stdout, Task<string> Stderr)> _workers = []; Task? _run; CancellationTokenSource? _cancel;
        public Fixture(Func<WarpTomoSettings, WarpTomoSettings>? configure = null)
            : this(Path.Combine(Path.GetTempPath(), "Warp Tomo mock's " + Guid.NewGuid().ToString("N")), new(), null, configure) { }
        /// <summary>The session of <paramref name="identity"/> in <paramref name="manager"/>, in the space <paramref name="root"/>; null: one of its own.</summary>
        public Fixture(string root, LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> manager, LiveSessionIdentity? identity,
            Func<WarpTomoSettings, WarpTomoSettings>? configure = null)
        {
            Root = root; Manager = manager;
            string input = Path.Combine(Root, "input"), job = Path.Combine(Root, "session"); Directory.CreateDirectory(input);
            Identity = identity ?? new(1, 1, 1, job, Path.Combine(job, "tasks"), Root); Reload();
            Session.Apply(configure?.Invoke(DefaultSettings(input)) ?? DefaultSettings(input));
            Session.WorkerProcesses = _ => 1;
        }
        public static WarpTomoSettings DefaultSettings(string input) => new()
        {
            Input = new() { MovieFolder = input, MoviePattern = "*.mrc", MovieSubfolders = true, MdocSubfolders = true },
            Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m },
            MotionAndCtf = new() { CtfHighResolutionAngstrom = 5, CtfWindowPx = 64 }
        };
        public void WriteMovie(string relative)
        {
            string path = Path.Combine(Root, "input", relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var slices = Enumerable.Range(0, 4).Select(z => Enumerable.Range(0, 128 * 128).Select(i => (float)(Math.Sin(i * .09 + z) + Math.Cos(i * .017))).ToArray()).ToArray();
            using var image = new Image(slices, new int3(128, 128, 4)); image.WriteMRC(path, 1, true);
        }
        public void WriteFile(string relative) => File.WriteAllText(Path.Combine(Root, "input", relative), "[ZValue = 0]\n");
        /// <param name="denoiserDelayMs">The Denoiser lane's worker pauses this long at each training progress report.</param>
        /// <param name="denoiserArgs">The Denoiser lane's worker's other mock options.</param>
        public Task StartAsync(string? failCommand = null, string? failPath = null, bool worker = true, bool heavy = false, bool denoiser = false, int denoiserDelayMs = 0,
            string[]? denoiserArgs = null, string[]? workerArgs = null)
        {
            // Mirrors the job's Stage: only terminal attempts have their task directories cleared.
            if (Directory.Exists(Identity.QueueDirectory)) Directory.Delete(Identity.QueueDirectory, true);
            _cancel = new(); _run = Manager.RunAsync(Identity, Session.Settings, _cancel.Token);
            if (worker) StartWorker("live", failCommand, failPath, 0, workerArgs ?? []);
            if (heavy) StartWorker("heavy", failCommand, failPath);
            if (denoiser) StartWorker("denoiser", failCommand, failPath, denoiserDelayMs, denoiserArgs ?? []);
            return Task.CompletedTask;
        }
        void StartWorker(string lane, string? failCommand, string? failPath, int delayMs = 0, string[]? extra = null)
        {
            string path = typeof(WarpTomoMockWorkerTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "WarpWorkerAssemblyPath").Value!;
            Assert.True(File.Exists(path), "The build-only WarpWorker2 project dependency must produce " + path);
            // Workers run in the space, which the series' metadata names its folders relative to.
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Root };
            foreach (string arg in new[] { path, "--device", "0", "--queue-dir", Identity.LaneQueue(lane), "--persistent", "--mock", "--mock-delay-ms", delayMs.ToString() }) start.ArgumentList.Add(arg);
            if (failCommand != null) { start.ArgumentList.Add("--mock-fail-command"); start.ArgumentList.Add(failCommand); start.ArgumentList.Add("--mock-fail-path"); start.ArgumentList.Add(failPath!); }
            foreach (string arg in extra ?? []) start.ArgumentList.Add(arg);
            var process = Process.Start(start)!;
            _workers.Add((process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync()));
        }
        public async Task UntilAsync(Func<bool> condition, int seconds = 55)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                if (_run is { IsFaulted: true } run) await run;
                foreach (var (worker, stdout, stderr) in _workers)
                    if (worker.HasExited) throw new InvalidOperationException($"Mock worker exited {worker.ExitCode}: {await stdout} {await stderr}");
                await Task.Delay(100);
            }
            Assert.True(condition(), $"Timed out: {Session.Problem}; {Session.Counts}; mdocs={Session.Mdocs.Count}; checkpoint={Session.Checkpoint.Phase}/{Session.Checkpoint.Problem}; " +
                string.Join(" | ", Session.Series.Select(s => $"{s.Name}:{s.State}/{s.Tilts.Count}/{string.Join(",", s.Completion.Waits.Select(w => w.Kind))}/{s.Error}/" +
                    $"{string.Join(",", s.Stages.Select(x => x.Key + "=" + x.Value))}/{s.ActiveStage}/{s.StageFailure?.Error}")) + "; " +
                string.Join(" | ", Session.Tilts.Select(t => $"{t.Name}:{string.Join(",", t.Completed.Keys)}/{t.ActiveStage}/{t.Error}")));
        }
        /// <summary>Waits for <paramref name="count"/> more processing passes: what one would issue or collect has been.</summary>
        public Task PassesAsync(int count = 3) { int target = Session.ProcessingPasses + count; return UntilAsync(() => Session.ProcessingPasses >= target); }
        public void Reload() { Session = Manager.GetOrCreate(Identity); Session.MeasureDefocusHand = MockDefocusHand.Measure; }
        /// <summary>Stops processing and leaves the workers running, as a Relay that stops while its workers' jobs go on.</summary>
        public async Task StopRunAsync()
        {
            _cancel?.Cancel();
            if (_run != null) await _run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        public async Task StopAsync()
        {
            _cancel?.Cancel();
            try { if (_run != null) await _run.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally
            {
                foreach (var (worker, _, _) in _workers) { if (!worker.HasExited) worker.Kill(true); await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); worker.Dispose(); }
                _workers.Clear();
                _cancel?.Dispose(); _cancel = null; _run = null;
            }
        }
        public async ValueTask DisposeAsync() { try { await StopAsync(); } finally { Manager.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); } }
    }
}
