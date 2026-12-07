using Refund.DataModel;
using Refund.Jobs.Common.Import.ImportMap;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.Core.Repositories;
using Refund.Services.WarpTomo;
using Refund.Tests.JobExecution;

namespace Refund.Tests.WarpTomo;

/// <summary>The Warp Tomo job: its type, its three worker lanes and their folders, and its saved settings.</summary>
[Collection("JobRegistry")]
public sealed class WarpTomoJobTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "warp-tomo-job-" + Guid.NewGuid().ToString("N"));
    readonly WarpTomoJob _job;

    public WarpTomoJobTests() => _job = new WarpTomoJob { Id = 3, PoolQueueId = 7, Space = new Space { Id = 2, RootDirectory = _root, Project = new Project { Id = 1 } } };
    public void Dispose() { try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { } }

    [Fact]
    public void IsRegisteredAsATiltSeriesSession()
    {
        JobRegistry.EnsurePopulated();
        Assert.Equal(typeof(WarpTomoJob), Job.Types[WarpTomoJob.GuidString]);
        var created = (WarpTomoJob)Activator.CreateInstance(Job.Types[WarpTomoJob.GuidString])!;
        Assert.Equal("On-the-fly.Warp Tomo", created.TypeCategory);
        Assert.Empty(created.PortsIn); Assert.Empty(created.PortsOut);
    }

    // Live runs on the job's pool fields; Heavy and Denoiser on their own, one process per GPU, with no minimum.
    [Fact]
    public void DeclaresThreeLanesWithTheirOwnQueuesFoldersAndResources()
    {
        _job.Lanes = _job.Lanes with { Heavy = _job.Lanes.Heavy with { QueueId = 9 } };
        var groups = ((IPooledJob)_job).WorkerGroups;

        Assert.Equal(["Live", "Heavy", "Denoiser"], groups.Select(g => g.Name));
        Assert.Equal([2, 2, 1], groups.Select(g => g.Size));
        Assert.Equal([1, 0, 0], groups.Select(g => g.MinimumSize));
        // A lane without a queue of its own uses Live's.
        Assert.Equal([7, 9, 7], groups.Select(g => g.QueueId));

        string tasks = Path.Combine(_job.DirectoryPath, "tasks"), logs = Path.Combine(_job.DirectoryPath, "logs");
        foreach (var (group, folder, processes) in groups.Zip(["live", "heavy", "denoiser"], [2, 1, 1]))
        {
            string script = group.ComposeCommand();
            Assert.Contains($"--queue-dir '{Path.Combine(tasks, folder)}'", script);
            Assert.Contains($"--log-dir '{Path.Combine(logs, folder)}'", script);
            Assert.Equal(processes, script.Split('\n').Count(line => line.Contains("WarpWorker2 --queue-dir")));
            Assert.Contains("gpu", group.RequiredModules);
        }
        var resources = groups.Select(g => g.GetResourceValues(Path.Combine(_root, "worker-logs"))).ToArray();
        Assert.Equal(["24", "48", "48"], resources.Select(r => r["memory_gb"]));  // 2 × 12 GB; 1 × 48 GB; 1 × 48 GB
        Assert.Equal(["12", "24", "12"], resources.Select(r => r["gpu_memory_gb"]));
        Assert.All(resources, r => Assert.Equal("1", r["n_gpus"]));
    }

    // Each lane's worker script, from a queue template like a cluster's, loads Warp and the tools its stages run.
    [Fact]
    public void EveryLanesWorkersLoadWarpAndTheAlignmentTools()
    {
        var queue = new Refund.JobQueues.ClusterQueue
        {
            SubmissionScriptTemplate = "#!/bin/bash\n{{ imod }}\nml IMOD\n{{ /imod }}\n{{ aretomo2 }}\nml aretomo3\n{{ /aretomo2 }}\n" +
                "{{ missalignment }}\nml missalignment\n{{ /missalignment }}\n{{ warp }}\nml warptools\n{{ /warp }}\n{{ relion }}\nml relion\n{{ /relion }}\n{{ command }}\n"
        };
        foreach (var group in ((IPooledJob)_job).WorkerGroups)
        {
            string path = Path.Combine(_root, "scripts", group.Name + ".sh");
            string script = File.ReadAllText(queue.BuildWorkerScript("worker", group.GetResourceValues(Path.Combine(_root, "worker-logs")), group.RequiredModules.ToArray(), path));
            Assert.Equal(["ml IMOD", "ml aretomo3", "ml missalignment", "ml warptools"], script.Split('\n').Where(line => line.StartsWith("ml ")));
        }
    }

    // Every lane has a worker group, so a run can start its workers later; one whose stages are off asks for none.
    [Fact]
    public void ALaneWhoseStagesAreOffAsksForNoWorkers()
    {
        _job.Settings = _job.Settings with
        {
            MissAlignment = _job.Settings.MissAlignment with { Enabled = false },
            TemplateMatching = _job.Settings.TemplateMatching with { Enabled = false },
            Denoising = _job.Settings.Denoising with { Enabled = false }
        };
        Assert.Equal([("Live", 2), ("Heavy", 0), ("Denoiser", 0)], ((IPooledJob)_job).WorkerGroups.Select(g => (g.Name, g.Size)));

        _job.Settings = _job.Settings with { TemplateMatching = _job.Settings.TemplateMatching with { Enabled = true } };
        Assert.Equal([("Live", 2), ("Heavy", 2), ("Denoiser", 0)], ((IPooledJob)_job).WorkerGroups.Select(g => (g.Name, g.Size)));
    }

    [Fact]
    public void WorkerProcessesFollowEachLanesRunningTarget()
    {
        Assert.Equal(4, _job.WorkerProcesses("Live")); // 2 GPUs × 2 processes
        _job.PoolGroups = [new("Live", 3, 1, 3, 0, 0, 0, 3), new("Heavy", 5, 0, 5, 0, 0, 0, 5)];
        Assert.Equal(6, _job.WorkerProcesses("Live"));
        Assert.Equal(5, _job.WorkerProcesses("Heavy"));
        Assert.Equal(1, _job.WorkerProcesses("Denoiser"));
    }

    // Each lane's queue and log folder is staged; a previous run's queues go, every lane's at once.
    [Fact]
    public void StagingMakesEveryLanesQueueAndLogFolder()
    {
        string old = Path.Combine(_job.DirectoryPath, "tasks", "heavy", "pending", "old.json");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!); File.WriteAllText(old, "old work");

        _job.Stage();

        foreach (string folder in new[] { "live", "heavy", "denoiser" })
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_job.DirectoryPath, "tasks", folder)));
            Assert.True(Directory.Exists(Path.Combine(_job.DirectoryPath, "logs", folder)));
        }
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(_job.DirectoryPath, "tasks")).Length);
        Assert.Empty(Directory.GetDirectories(_job.DirectoryPath, "tasks.old-*"));
    }

    [Fact]
    public void StagingRefusesWhenAnotherManagerHoldsAnyLane()
    {
        _job.Stage();
        string pending = Path.Combine(_job.DirectoryPath, "tasks", "denoiser", "pending", "task.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pending)!); File.WriteAllText(pending, "work");
        using (File.Open(Path.Combine(_job.DirectoryPath, "tasks", "denoiser", "pool.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(_job.Stage);
            Assert.True(File.Exists(pending));
        }
    }

    [Fact]
    public void SettingsAndLanesRoundTripThroughTheSavedJob()
    {
        _job.Settings = new WarpTomoSettings
        {
            Input = new() { MovieFolder = "/data/frames", MoviePattern = "*.tif", SkipMdocsContaining = ["_skip"] },
            Microscope = new() { PixelSizeAngstrom = .834m, BinnedPixelSizeAngstrom = 1.668m, DosePerTiltElectronsPerA2 = 3.1m },
            MotionAndCtf = new() { ManualMotionGrid = true, MotionGridX = 4, MotionGridY = 3, CtfHighResolutionAngstrom = 6 },
            Import = new() { TiltOffsetDegrees = -1.5m, MinIntensityPercent = 25 },
            Alignment = new() { Aligner = WarpTomoAligner.AreTomo3, MinFieldOfViewPercent = 80 },
            Reconstruction = new() { HalvesFrom = WarpTomoHalves.Tilts },
            TemplateMatching = new() { Enabled = true, TemplateSource = WarpTomoTemplateSource.Emdb, EmdbEntry = 1234 }
        };
        _job.Lanes = _job.Lanes with { Denoiser = _job.Lanes.Denoiser with { QueueId = 11, Workers = 3, MemoryPerProcessGb = 64 } };

        var restored = new WarpTomoJob { Space = _job.Space };
        restored.ReadFromJson(_job.ToJson());

        Assert.Equal(_job.Settings, restored.Settings);
        Assert.Equal(_job.Lanes, restored.Lanes);
        Assert.Equal(["_skip"], restored.Settings.Input.SkipMdocsContaining);
        Assert.Equal(WarpTomoAligner.AreTomo3, restored.Settings.Alignment.Aligner);
        Assert.Equal(80, restored.Settings.Alignment.MinFieldOfViewPercent);
    }

    // A job saved with one series count for both checkpoint estimates estimates each from that many series.
    [Fact]
    public void ASavedSingleEstimateCountSetsBothCounts()
    {
        _job.Settings = new WarpTomoSettings { Checkpoint = new() { SeriesForTiltAxis = 4, SeriesForHandedness = 4 } };
        string saved = _job.ToJson().ToJsonString();
        Assert.Contains("\"SeriesForTiltAxis\":4,\"AxisSearchPasses\":3,\"SeriesForHandedness\":4", saved);
        Assert.DoesNotContain("SeriesForEstimate", saved);
        var old = System.Text.Json.Nodes.JsonNode.Parse(saved.Replace("\"SeriesForTiltAxis\":4,\"AxisSearchPasses\":3,\"SeriesForHandedness\":4", "\"SeriesForEstimate\":3"))!.AsObject();

        var restored = new WarpTomoJob { Space = _job.Space };
        restored.ReadFromJson(old);

        Assert.Equal((3, 3), (restored.Settings.Checkpoint.SeriesForTiltAxis, restored.Settings.Checkpoint.SeriesForHandedness));
        Assert.DoesNotContain("SeriesForEstimate", restored.ToJson().ToJsonString());
    }

    [Fact]
    public void ValidationNamesWhatKeepsProcessingFromStarting()
    {
        Assert.Equal("Select the folder the tilt movies are written to.", _job.ValidateInputs()[nameof(WarpTomoJob.Settings)]);
        _job.Settings = _job.Settings with { Input = _job.Settings.Input with { MovieFolder = "/frames" } };
        Assert.Equal("Set the movies' pixel size.", _job.ValidateInputs()[nameof(WarpTomoJob.Settings)]);
        _job.Settings = _job.Settings with { Microscope = _job.Settings.Microscope with { PixelSizeAngstrom = 4 } };
        // Nyquist at 4 Å is 8 Å; the default 7 Å limit is finer.
        Assert.StartsWith("The CTF high-resolution limit must be at least Nyquist", _job.ValidateInputs()[nameof(WarpTomoJob.Settings)]);
        _job.Settings = _job.Settings with { MotionAndCtf = _job.Settings.MotionAndCtf with { CtfHighResolutionAngstrom = 8 } };
        Assert.StartsWith("The tilt-series CTF high-resolution limit must be at least Nyquist", _job.ValidateInputs()[nameof(WarpTomoJob.Settings)]);
        _job.Settings = _job.Settings with { SeriesCtf = _job.Settings.SeriesCtf with { HighResolutionAngstrom = 8 } };
        Assert.False(_job.ValidateInputs().ContainsKey(nameof(WarpTomoJob.Settings)));
        // 150 px of 4 Å, 600 Å, is 60 voxels at the default 10 Å/px reconstruction.
        _job.Settings = _job.Settings with { Import = _job.Settings.Import with { TomogramXPx = 1000, TomogramYPx = 1000, TomogramZPx = 150 } };
        Assert.StartsWith("The denoiser trains on 64³-voxel windows", _job.ValidateInputs()[nameof(WarpTomoJob.Settings)]);
        _job.Settings = _job.Settings with { Import = _job.Settings.Import with { TomogramZPx = 160 } };
        Assert.False(_job.ValidateInputs().ContainsKey(nameof(WarpTomoJob.Settings)));
    }

    // Through Relay's commands while stopped: each lane's setup changes alone.
    [Fact]
    public async Task ConfigureAndResizeChangeOnlyTheNamedLane()
    {
        await using var f = await WarpFacade.Create();
        var job = (ReadOnlyWarpTomoJob)await f.Manager.CreateJob(f.User, f.View, WarpTomoJob.GuidString);
        var tomo = (WarpTomoJob)job.Mutable;

        await f.Manager.ConfigureLiveSessionWorkers(f.User, job, f.Queue.Id, 3, 2, 16);
        await f.Manager.ConfigureLiveSessionWorkers(f.User, job, null, 4, 1, 96, "Heavy");
        await f.Manager.ResizeLiveSession(f.User, job, 0, "Denoiser");
        await f.Manager.ResizeLiveSession(f.User, job, 5, "Live");

        Assert.Equal((f.Queue.Id, 5, 2, 16), (tomo.PoolQueueId, tomo.NGpus, tomo.PerDevice, tomo.MemoryPerWorker));
        Assert.Equal(new WarpTomoLane { QueueId = null, GpuMemoryGb = 24, MemoryPerProcessGb = 96, Workers = 4 }, tomo.Lanes.Heavy);
        Assert.Equal(0, tomo.Lanes.Denoiser.Workers);
        Assert.Equal([5, 4, 0], ((IPooledJob)tomo).WorkerGroups.Select(g => g.Size));

        // Heavy and Denoiser workers run one process per GPU; Live keeps its minimum of one worker.
        await Assert.ThrowsAsync<ArgumentException>(() => f.Manager.ConfigureLiveSessionWorkers(f.User, job, null, 2, 2, 48, "Denoiser"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Manager.ResizeLiveSession(f.User, job, 0, "Live"));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Manager.ResizeLiveSession(f.User, job, 1, "Picking"));
    }

    // Until a queued start runs, its lanes' targets are fixed: it refuses a stage on a lane without workers; others it takes.
    [Fact]
    public async Task AQueuedStartRefusesSettingsForALaneItHasNoWorkersFor()
    {
        await using var f = await WarpFacade.Create();
        var job = (ReadOnlyWarpTomoJob)await f.Manager.CreateJob(f.User, f.View, WarpTomoJob.GuidString);
        string frames = Path.Combine(f.Root, "frames"); Directory.CreateDirectory(frames);
        var settings = job.Settings with
        {
            Input = job.Settings.Input with { MovieFolder = frames },
            Microscope = job.Settings.Microscope with { PixelSizeAngstrom = 4 },
            MotionAndCtf = job.Settings.MotionAndCtf with { CtfHighResolutionAngstrom = 8 },
            SeriesCtf = job.Settings.SeriesCtf with { HighResolutionAngstrom = 8 },
            Denoising = job.Settings.Denoising with { Enabled = false }
        };
        await f.Manager.ApplyWarpTomoSettings(f.User, job, settings);
        await f.Manager.StartLiveSession(f.User, job, f.Queue.Id, 1);
        Assert.True(WarpFacade.Field<QueueRepository>(f.Manager, "_queueRepository").HasExecutionAttempt((WarpTomoJob)job.Mutable));

        var denoising = settings with { Denoising = settings.Denoising with { Enabled = true } };
        Assert.Equal("Processing is starting: turn on denoising once it runs.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ApplyWarpTomoSettings(f.User, job, denoising))).Message);
        Assert.False(job.Settings.Denoising.Enabled);
        var timeout = settings with { Completion = settings.Completion with { MissingMovieTimeoutMinutes = 20 } };
        await f.Manager.ApplyWarpTomoSettings(f.User, job, timeout);
        Assert.Equal(timeout, job.Settings);
    }

    // Running, a change that gives a lane work starts its configured workers, and one that takes its work away stops them.
    [Fact]
    public async Task ARunningSessionStartsAndStopsALanesWorkersWithItsStages()
    {
        await using var f = await WarpFacade.Create(execute: true);
        var job = (ReadOnlyWarpTomoJob)await f.Manager.CreateJob(f.User, f.View, WarpTomoJob.GuidString);
        string frames = Path.Combine(f.Root, "frames"); Directory.CreateDirectory(frames);
        var settings = job.Settings with
        {
            Input = job.Settings.Input with { MovieFolder = frames },
            Microscope = job.Settings.Microscope with { PixelSizeAngstrom = 4 },
            MotionAndCtf = job.Settings.MotionAndCtf with { CtfHighResolutionAngstrom = 8 },
            SeriesCtf = job.Settings.SeriesCtf with { HighResolutionAngstrom = 8 },
            Denoising = job.Settings.Denoising with { Enabled = false }
        };
        await f.Manager.ApplyWarpTomoSettings(f.User, job, settings);
        await f.Manager.ConfigureLiveSessionWorkers(f.User, job, null, 3, 1, 48, "Denoiser");
        await f.Manager.StartLiveSession(f.User, job, f.Queue.Id, 1);
        var queues = WarpFacade.Field<QueueRepository>(f.Manager, "_queueRepository");
        var tomo = (WarpTomoJob)job.Mutable;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); queues.WorkerGroupTargets(tomo) is not { Running: true }; await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), "The session never ran.");
        int Denoisers() => queues.WorkerGroupTargets(tomo)!.Value.Targets["Denoiser"];
        Assert.Equal(0, Denoisers());

        var denoising = settings with { Denoising = settings.Denoising with { Enabled = true } };
        await f.Manager.ApplyWarpTomoSettings(f.User, job, denoising);
        Assert.Equal(3, Denoisers());
        await f.Manager.ApplyWarpTomoSettings(f.User, job, settings);
        Assert.Equal(0, Denoisers());
        await f.Manager.StopLiveSession(f.User, job);
    }

    // A template from another job's output is the map file there, once that job in the same space has finished.
    [Fact]
    public async Task ATemplateFromAJobOutputIsItsMapOnceTheJobFinished()
    {
        await using var f = await WarpFacade.Create();
        var import = new ImportMap { Id = 5 };
        _job.Space.AddJob(import, null);
        (string, string) Map(int job, string port, int index) => _job.TemplateMap(f.Manager, job, port, index);
        Assert.Equal((null, "The template's job J9 is not in this space."), Map(9, ImportMap.PortOutMap, 0));
        Assert.Equal((null, "The template's job J5 has not finished."), Map(5, ImportMap.PortOutMap, 0));
        import.Status = JobStatus.Finished;
        Assert.Equal((import.ResMapPath, null), Map(5, ImportMap.PortOutMap, 0));
        Assert.Equal((null, "J5 has no map output Maps."), Map(5, "Maps", 0));
        Assert.Equal((null, "The template J5 · Map 2 is not there."), Map(5, ImportMap.PortOutMap, 1));
    }

    // Relay's export command refuses a rating outside 1 to 5 and a selection the session has nothing for; otherwise it
    // creates the selection's export job beside the session, rated and denoised as asked, and queues it.
    [Fact]
    public async Task TheExportCommandQueuesAnExportJobOfTheSelection()
    {
        await using var f = await WarpFacade.Create();
        var job = (ReadOnlyWarpTomoJob)await f.Manager.CreateJob(f.User, f.View, WarpTomoJob.GuidString);
        var tomo = (WarpTomoJob)job.Mutable;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => f.Manager.ExportWarpTomoJob(f.User, job, new(WarpTomoExportKind.TiltSeries, MinRating: 6)));
        var tiltSeries = new WarpTomoExportSelection(WarpTomoExportKind.TiltSeries);
        Assert.Equal(WarpTomoSession.NothingToExport(tiltSeries), (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportWarpTomoJob(f.User, job, tiltSeries))).Message);

        // A series with current CTF, tomogram and denoised tomogram, rated 3.
        var session = f.Manager.WarpTomoSessions.GetOrCreate(tomo.Identity, tomo.Settings);
        var current = new Dictionary<string, ulong> { ["ctf"] = 1, ["reconstruct"] = 2, ["denoise"] = 3 };
        WarpFacade.Field<List<WarpTomoSeries>>(session, "_series").Add(new WarpTomoSeries
        {
            Name = "A", State = WarpTomoSeriesState.Imported, Rating = 3, StageKeys = current, Completed = current, Halves = session.Settings.Reconstruction.HalvesFrom,
            TomogramPath = Path.Combine(_root, "A.mrc"), DenoisedTomogramPath = Path.Combine(_root, "A_denoised.mrc")
        });
        var rated = new WarpTomoExportSelection(WarpTomoExportKind.TiltSeries, MinRating: 4);
        Assert.Equal(WarpTomoSession.NothingToExport(rated), (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportWarpTomoJob(f.User, job, rated))).Message);

        var exported = await f.Manager.ExportWarpTomoJob(f.User, job, tiltSeries with { MinRating = 3 });
        var export = Assert.IsType<WarpTomoTiltSeriesExportJob>(exported.Mutable);
        Assert.Equal((3, job.Id), (export.MinRating, export.SourceWarpJobId));
        Assert.Contains(f.View.Jobs, j => j.Id == exported.Id);
        Assert.True(WarpFacade.Field<QueueRepository>(f.Manager, "_queueRepository").HasExecutionAttempt(export));
        var denoised = Assert.IsType<WarpTomoTomogramsExportJob>((await f.Manager.ExportWarpTomoJob(f.User, job, new(WarpTomoExportKind.Tomograms, Denoised: true))).Mutable);
        Assert.Equal((true, null), (denoised.Denoised, denoised.MinRating));
    }
}
