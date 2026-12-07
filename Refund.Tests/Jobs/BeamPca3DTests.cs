using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobExecution;
using Refund.JobQueues;
using Refund.JobResources;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Utils;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public partial class BeamPca3DTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay pca3d " + Guid.NewGuid().ToString("N"));

    private const string Summary = """
        {"plan": {"modality": "single images", "particles": 40000, "working_box": 120, "pixel_size": 3.3333333,
                  "components": 2, "symmetry": "C2", "symmetry_copies": 2},
         "final_band": 40.0, "final_band_resolution": 10.0,
         "half_set_fsc": [{"channel": "mean", "control_shell": 49, "resolution": 8.16},
                          {"channel": "component001", "control_shell": 32, "resolution": 12.5},
                          {"channel": "component002", "control_shell": 3, "resolution": null}],
         "density": {"components": 4},
         "epochs": [{"phase": "band", "stage": 1, "epoch": 1}]}
        """;

    private BeamPca3D NewJob(bool tilt = false)
    {
        JobRegistry.EnsurePopulated();
        var job = new BeamPca3D { Id = 7, Space = new Space { RootDirectory = _root } };
        Connect(job.PortsIn["Particles"], new ParticleSet
        {
            HasData = true, HasAngles = true, HasShifts = true, HasCtf = true,
            DataDimensionality = tilt ? ParticleType.Tiltseries : ParticleType.Image,
            ParticlesSingleStarPath = Path.Combine(_root, "refine", "data.star"), ItemCount = 40000
        });
        Connect(job.PortsIn["Reference"], new MapList([new Map(
            half1VolumePath: Path.Combine(_root, "refine", "half1.mrc"), half2VolumePath: Path.Combine(_root, "refine", "half2.mrc"),
            averageVolumePath: Path.Combine(_root, "refine", "class001.mrc"))]));
        Connect(job.PortsIn["Mask"], new Mask(Path.Combine(_root, "refine", "mask.mrc")));
        if (tilt)
            Connect(job.PortsIn["TiltSeries"], new TiltSeriesSet { HasMetadata = true, HasCtf = true, LatestMetadataDirectory = "/refine/warp_metadata" });
        return job;
    }

    private static void Connect<T>(PortIn input, T resource) where T : Resource =>
        input.Edges.Add(new Edge { Target = input, Source = new PortOut(input.Job, typeof(T), "source", "Source", _ => resource) });

    private static void WriteOutputs(BeamPca3D job, bool summary = true, bool density = true)
    {
        for (int channel = 0; channel <= job.Components; channel++)
        {
            Write(job.MapPath(channel), "map");
            Write(job.HalfMapPath(1, channel), "map");
            Write(job.HalfMapPath(2, channel), "map");
        }
        foreach (string path in new[] { job.MaskPath, job.FscPath, job.ParticlesPath, job.EmbeddingPath })
            Write(path, "result");
        if (density) Write(job.DensityPath, "density");
        if (summary) Write(job.SummaryPath, Summary);
    }

    [Fact]
    public void DefaultsMirrorBeamAndPassTheRefinementsInputs()
    {
        var job = NewJob();
        Assert.Empty(job.ValidatePortInputs());
        Assert.Equal("beam pca3d", job.CommandName);
        Assert.False(job.IsIterative);
        Assert.Null(job.IntermediateRule);
        var args = job.ComposeCommandArguments();
        Assert.Equal("4", args["components"]);
        Assert.Equal("10", args["resolution"]);
        Assert.Equal("C1", args["symmetry"]);
        Assert.Equal("0", args["seed"]);
        Assert.Equal("256", args["batch-size"]);
        Assert.Equal("8", args["workers"]);
        Assert.Equal("12", args["stages"]);
        Assert.Equal("5", args["stage-epochs"]);
        Assert.Equal("5", args["combined-epochs"]);
        Assert.Equal("cuda:0", args["device"]);
        Assert.Equal(Path.Combine(_root, "refine", "data.star"), args["input"]);
        Assert.Equal(Path.Combine(_root, "refine", "class001.mrc"), args["reference"]);
        Assert.Equal(Path.Combine(_root, "refine", "mask.mrc"), args["mask"]);
        Assert.Equal(job.BeamDirectory, args["output"]);
        Assert.Equal(_root, args["project-root"]);
        Assert.Contains("show-progress", args.Keys);
        Assert.Equal(1, job.GpuCount);
        Assert.Contains("beam", job.RequiredModules);
        // Optional settings stay at Beam's defaults, and refinement options pca3d doesn't have are absent.
        foreach (string name in new[] { "particle-diameter", "max-tilts", "metadata-dir", "initial-resolution", "maximum-particles",
                     "density", "no-density", "cache-dir", "reference-half-1", "reference-half-2", "translation-range", "local-angular-range", "beams",
                     "dont-align-symmetry", "pose-marginalization-temperature", "regularization", "iterations", "resume" })
            Assert.DoesNotContain(name, args.Keys);
    }

    [Fact]
    public void EverySettingReachesTheCommandLine()
    {
        var job = NewJob();
        job.Components = 6;
        job.Resolution = 8.5m;
        job.Symmetry = "C2";
        job.Density = true;
        job.MaximumParticles = 50000;
        job.Seed = 11;
        job.StartResolution = 20;
        job.Stages = 8;
        job.StageEpochs = 3;
        job.CombinedEpochs = 2;
        job.BatchSize = 512;
        job.Workers = 12;
        job.Device = Refund.Jobs.Refinement.Refinement3D.BeamRefine3D.BeamDevice.CPU;
        job.CacheDirectory = "$TMPDIR";
        var args = job.ComposeCommandArguments();
        Assert.Equal("6", args["components"]);
        Assert.Equal("8.5", args["resolution"]);
        Assert.Equal("C2", args["symmetry"]);
        Assert.Equal("", args["density"]);
        Assert.DoesNotContain("no-density", args.Keys);
        Assert.Equal("50000", args["maximum-particles"]);
        Assert.Equal("11", args["seed"]);
        Assert.Equal("20", args["initial-resolution"]);
        Assert.Equal("8", args["stages"]);
        Assert.Equal("3", args["stage-epochs"]);
        Assert.Equal("2", args["combined-epochs"]);
        Assert.Equal("512", args["batch-size"]);
        Assert.Equal("12", args["workers"]);
        Assert.Equal("cpu", args["device"]);
        Assert.Equal("$TMPDIR", args["cache-dir"]);
        Assert.Equal(0, job.GpuCount);
    }

    [Fact]
    public void TiltSeriesPassMetadataTiltLimitAndParticleDiameter()
    {
        var job = NewJob(tilt: true);
        Assert.Empty(job.ValidatePortInputs());
        var args = job.ComposeCommandArguments();
        Assert.Equal("/refine/warp_metadata", args["metadata-dir"]);
        Assert.Equal("200", args["particle-diameter"]);
        Assert.DoesNotContain("max-tilts", args.Keys);
        job.MaxTilts = 30;
        job.ParticleDiameter = 150;
        args = job.ComposeCommandArguments();
        Assert.Equal("30", args["max-tilts"]);
        Assert.Equal("150", args["particle-diameter"]);
        var particleDiameter = typeof(BeamPca3D).GetProperty(nameof(BeamPca3D.ParticleDiameter))!;
        Assert.True(Job.IsPropertyVisible(typeof(BeamPca3D), particleDiameter, job.AsReadOnly()));
        Assert.False(Job.IsPropertyVisible(typeof(BeamPca3D), particleDiameter, NewJob().AsReadOnly()));
    }

    [Theory]
    [InlineData("--output /elsewhere")]
    [InlineData("--input other.star")]
    [InlineData("--reference other.mrc")]
    [InlineData("--mask other.mrc")]
    [InlineData("--metadata-dir /xml")]
    [InlineData("--device cuda:1")]
    [InlineData("--workers 4")]
    [InlineData("--resume")]
    [InlineData("--dont-show-progress")]
    [InlineData("--dry-run")]
    [InlineData("--quiet")]
    [InlineData("--components 3")]
    public void ManagedArgumentsAreRejected(string argument)
    {
        var job = NewJob();
        job.AdditionalArguments = argument;
        Assert.Contains(nameof(job.AdditionalArguments), job.ValidateInputs().Keys);
        Assert.Throws<ArgumentException>(() => job.ComposeCommandArguments());
    }

    [Fact]
    public void AdditionalArgumentsOverrideOtherOptions()
    {
        var job = NewJob();
        job.AdditionalArguments = "--stages 20";
        Assert.Equal("20", job.ComposeCommandArguments()["stages"]);
    }

    [Fact]
    public void InputsAndSettingsAreValidated()
    {
        var job = NewJob();
        job.StartResolution = 8; // Finer than the 10 Å target.
        job.MaximumParticles = 3;
        job.Components = 0;
        var errors = job.ValidateInputs();
        Assert.Contains(nameof(job.StartResolution), errors.Keys);
        Assert.Contains(nameof(job.MaximumParticles), errors.Keys);
        Assert.Contains(nameof(job.Components), errors.Keys);

        var unposed = NewJob();
        unposed.PortsIn["Particles"].Edges.Clear();
        Connect(unposed.PortsIn["Particles"], new ParticleSet { HasData = true, ParticlesSingleStarPath = "/picked.star" });
        Assert.Contains("Particles", unposed.ValidatePortInputs().Keys);

        var unmasked = NewJob();
        unmasked.PortsIn["Mask"].Edges.Clear();
        Assert.Contains("Mask", unmasked.ValidatePortInputs().Keys);
        Assert.Throws<InvalidOperationException>(() => unmasked.ComposeCommandArguments());

        // Poses from separate refinements don't share a frame.
        var merged = NewJob();
        Connect(merged.PortsIn["Particles"], new ParticleSet { HasData = true, HasAngles = true, HasShifts = true, ParticlesSingleStarPath = "/other.star" });
        Assert.Contains("Particles", merged.ValidatePortInputs().Keys);
    }

    [Fact]
    public void ResultsAreDetectedOnlyOnceSummaryIsPublishedAndCollectedOnce()
    {
        var job = NewJob();
        job.Components = 2;
        Assert.Empty(job.CommittedIterations());
        Assert.Null(job.TrackProgressResults());
        WriteOutputs(job, summary: false);
        Assert.Empty(job.CommittedIterations());
        Assert.Null(job.TrackProgressResults());

        WriteOutputs(job);
        Write(job.VisCard(0), "card");
        Assert.Equal(new[] { 0 }, job.CommittedIterations());
        job.TrackProgressResults()!();
        Assert.True(job.HasRunToCompletion);
        Assert.Equal(0, job.VisAvailableIteration);
        Assert.Equal(120, job.WorkingGridBox);
        Assert.Equal(3.3333333m, job.WorkingPixelSize);
        Assert.Equal(2, job.SymmetryOperators);
        Assert.Equal(40000, job.EmbeddedParticles);
        Assert.True(job.HasDensityResult);
        Assert.Equal(new double?[] { 8.16, 12.5, null }, job.HalfSetResolutions);
        Assert.Equal(new[] { 49, 32, 3 }, job.HalfSetControlShells);
        Assert.Equal(File.GetLastWriteTimeUtc(job.SummaryPath).Ticks, job.ResultStamp);
        Assert.Null(job.TrackProgressResults());
    }

    [Fact]
    public void AFailedCardLeavesTheResultsCollectedAndIsTriedOncePerResults()
    {
        var job = NewJob();
        job.Components = 2;
        WriteOutputs(job, density: false);
        string? manifest = null;
        // Capture the card commands instead of running Bakery; no card file appears, as when Bakery fails.
        using (BakeryWrapper.BeginBatch(path => manifest = File.ReadAllText(path)))
        {
            job.TrackProgressResults()!();
            Assert.True(job.HasRunToCompletion);
            Assert.False(job.HasDensityResult);
            Assert.Equal(-1, job.VisAvailableIteration);
            // Later ticks and the final collection loop neither bake again nor update the job.
            for (int tick = 0; tick < 5; tick++)
                Assert.Null(job.TrackProgressResults());
        }
        Assert.Equal(1, Occurrences(manifest!, "map-orthoslice-atlas"));
        Assert.Contains(job.MapPath(0).Replace("\\", "\\\\"), manifest);

        // A manual finalization tries again, once.
        manifest = null;
        using (BakeryWrapper.BeginBatch(path => manifest = File.ReadAllText(path)))
        {
            job.FinalizeRun((j, action) => action(j));
            Assert.Null(job.TrackProgressResults());
        }
        Assert.Equal(1, Occurrences(manifest!, "map-orthoslice-atlas"));
    }

    [Fact]
    public void AFailedCardOfResultsNotYetRecordedIsNotRetriedWithThem()
    {
        var job = NewJob();
        job.Components = 2;
        WriteOutputs(job);
        string? manifest = null;
        using (BakeryWrapper.BeginBatch(path => manifest = File.ReadAllText(path)))
        {
            // The job update carrying the results is lost; the next tick collects them again, without the card.
            Assert.NotNull(job.TrackProgressResults());
            var again = job.TrackProgressResults();
            Assert.NotNull(again);
            again();
            Assert.True(job.HasRunToCompletion);
            Assert.Null(job.TrackProgressResults());
        }
        Assert.Equal(1, Occurrences(manifest!, "map-orthoslice-atlas"));
    }

    [Fact]
    public async Task ASuccessfulRunWaitsForResultsThatAppearLate()
    {
        var job = NewJob();
        job.Components = 2;
        job.FinalOutputsWait = TimeSpan.FromSeconds(30);
        job.FinalOutputsPollInterval = TimeSpan.FromMilliseconds(20);
        Directory.CreateDirectory(job.BeamDirectory);
        Write(job.VisCard(0), "card");
        var operations = new RelayExecutionOperations(_ => job, (updated, action) => { action(updated); return Task.CompletedTask; });
        try
        {
            // The scheduler reports success before Relay can see the results, which appear a moment later.
            var appear = Task.Run(async () => { await Task.Delay(300); WriteOutputs(job); });
            await operations.FinalizeAsync(Attempt(), ExecutionOutcome.Succeeded, CancellationToken.None);
            await appear;
            Assert.True(job.HasRunToCompletion);
            Assert.Equal(0, job.VisAvailableIteration);
        }
        finally
        {
            await operations.ShutdownAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASuccessfulRunWhoseResultsRelayCannotSeeFailsSoItCanBeFinalizedLater()
    {
        var job = NewJob();
        job.Components = 2;
        job.FinalOutputsWait = TimeSpan.FromMilliseconds(200);
        job.FinalOutputsPollInterval = TimeSpan.FromMilliseconds(20);
        Directory.CreateDirectory(job.BeamDirectory);
        var operations = new RelayExecutionOperations(_ => job, (updated, action) => { action(updated); return Task.CompletedTask; });
        try
        {
            // The scheduler reports success, but summary.json is not visible (yet) to Relay.
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                operations.FinalizeAsync(Attempt(), ExecutionOutcome.Succeeded, CancellationToken.None));
            Assert.Contains("within 0 s", failure.Message);
            Assert.Contains("finalize the job", failure.Message);
            Assert.False(job.HasRunToCompletion);

            // Once the files are visible, finalizing the job collects them.
            WriteOutputs(job);
            Write(job.VisCard(0), "card");
            await operations.FinalizeAsync(Attempt(ExecutionPurpose.FinalizeOnly), ExecutionOutcome.Succeeded, CancellationToken.None);
            Assert.True(job.HasRunToCompletion);
            Assert.Equal(0, job.VisAvailableIteration);

            // A run whose results were collected finishes normally.
            await operations.FinalizeAsync(Attempt(), ExecutionOutcome.Succeeded, CancellationToken.None);
        }
        finally
        {
            await operations.ShutdownAsync(CancellationToken.None);
        }
    }

    private static ExecutionAttemptSnapshot Attempt(ExecutionPurpose purpose = ExecutionPurpose.Run)
    {
        var coordinator = new ExecutionCoordinator([new ExecutionQueuePolicy(1, ExecutionBackendKind.Local)]);
        return coordinator.RequestRun(new JobAddress(1, 1, 7), 1, ResourceVector.None, true)
            .CreateSnapshot() with { Purpose = purpose };
    }

    private static int Occurrences(string text, string value)
    {
        int count = 0;
        for (int at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheModelCarriesWhatAParticleSelectionNeeds(bool tilt)
    {
        var job = NewJob(tilt);
        job.Components = 2;
        job.Symmetry = "C2";
        var before = Assert.IsType<Pca3DModel>(job.PortsOut[BeamPca3D.PortOutModel].GetResource());
        Assert.Equal(0, before.SymmetryOperators);
        WriteOutputs(job);
        Write(job.VisCard(0), "card");
        job.TrackProgressResults()!();

        var model = Assert.IsType<Pca3DModel>(job.PortsOut[BeamPca3D.PortOutModel].GetResource());
        Assert.Equal(job.BeamDirectory, model.OutputDirectory);
        Assert.Equal(2, model.ComponentCount);
        Assert.Equal("C2", model.Symmetry);
        Assert.Equal(2, model.SymmetryOperators);
        Assert.Equal(120, model.Box);
        Assert.Equal(3.3333333m, model.PixelSize);
        Assert.True(model.HasDensity);
        Assert.Equal(job.MapPath(0), model.MeanPath);
        Assert.Equal(Path.Combine(job.BeamDirectory, "pca3d_component002.mrc"), model.ComponentPath(2));
        Assert.Equal(Path.Combine(job.BeamDirectory, "pca3d_half2_component001_unfiltered.mrc"), model.HalfMapPath(2, 1));
        Assert.Equal(Path.Combine(job.BeamDirectory, "pca3d_embedding.npz"), model.EmbeddingPath);
        Assert.Equal(Path.Combine(job.BeamDirectory, "pca3d_particles.star"), model.Particles.ParticlesSingleStarPath);
        Assert.Null(model.Particles.ItemCount);
        Assert.Equal(tilt ? ParticleType.Tiltseries : ParticleType.Image, model.Particles.DataDimensionality);
        Assert.True(model.Particles.HasAngles);
        Assert.Equal(Path.Combine(_root, "refine", "data.star"), model.SourceParticles.ParticlesSingleStarPath);
        if (tilt)
            Assert.Equal("/refine/warp_metadata", model.TiltSeries.LatestMetadataDirectory);
        else
            Assert.Null(model.TiltSeries);
        Assert.Contains(model.GetDownloadables(), d => d.ServerPath == model.EmbeddingPath);
        Assert.Contains(model.GetDownloadables(), d => d.ServerPath == model.DensityPath);
        Assert.NotEqual(PortColors.Get(typeof(Resource)), PortColors.Get(typeof(Pca3DModel)));
    }

    [Fact]
    public void OneLogHoldsTheWholeRun()
    {
        var job = NewJob();
        Write(job.PathStdOut, "Beam 1.0\n\n=== Fit ===\nStage 1 epoch 1, half 1: evidence 1.0\n\n=== Validation and embedding ===\nWrote pca3d outputs\n");
        job.TrackProgressLogs()!();
        Assert.Equal(0, job.LogsAvailableIteration);
        string log = File.ReadAllText(job.LogFilePath(0));
        Assert.Contains("Stage 1 epoch 1", log);
        Assert.Contains("Wrote pca3d outputs", log);
        Assert.Null(job.TrackProgressLogs());
    }

    [Fact]
    public void OnlyARunThatPublishedItsResultsCanBeFinalized()
    {
        var job = NewJob();
        job.Components = 2;
        Write(job.PathStdOut, "Stage 1 epoch 1, half 1: evidence 1.0\n");
        Assert.Throws<InvalidOperationException>(() => job.FinalizeRun((j, action) => action(j)));
        Assert.False(File.Exists(job.PathSuccess));

        WriteOutputs(job);
        Write(job.VisCard(0), "card");
        Write(job.PathStdErr, "warning\n");
        job.FinalizeRun((j, action) => action(j));
        Assert.True(File.Exists(job.PathSuccess));
        Assert.True(job.HasRunToCompletion);
        Assert.Equal(0, job.VisAvailableIteration);
        Assert.Contains("Stage 1 epoch 1", File.ReadAllText(job.LogFilePath(0)));
        Assert.Equal("warning\n", File.ReadAllText(job.ErrorFilePath));
    }

    [Fact]
    public void ParametersAndResultsSurviveSavingAndClearingResetsResults()
    {
        var job = NewJob();
        job.Components = 2;
        job.Resolution = 7.5m;
        job.Density = true;
        job.MaximumParticles = 1000;
        job.Seed = 3;
        job.StartResolution = 25;
        job.Stages = 9;
        job.StageEpochs = 4;
        job.CombinedEpochs = 6;
        job.Symmetry = "C2";
        WriteOutputs(job);
        Write(job.VisCard(0), "card");
        job.TrackProgressResults()!();

        var saved = Assert.IsType<BeamPca3D>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(job), job.Space, new List<User>().AsReadOnly()));
        Assert.Equal(2, saved.Components);
        Assert.Equal(7.5m, saved.Resolution);
        Assert.True(saved.Density);
        Assert.Equal(1000, saved.MaximumParticles);
        Assert.Equal(3, saved.Seed);
        Assert.Equal(25m, saved.StartResolution);
        Assert.Equal(9, saved.Stages);
        Assert.Equal(4, saved.StageEpochs);
        Assert.Equal(6, saved.CombinedEpochs);
        Assert.Equal("C2", saved.Symmetry);
        Assert.Equal(256, saved.BatchSize);
        Assert.True(saved.HasRunToCompletion);
        Assert.Equal(120, saved.WorkingGridBox);
        Assert.Equal(new double?[] { 8.16, 12.5, null }, saved.HalfSetResolutions);
        Assert.Equal(new[] { 49, 32, 3 }, saved.HalfSetControlShells);
        Assert.Equal(job.ResultStamp, saved.ResultStamp);

        var empty = Assert.IsType<BeamPca3D>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(new BeamPca3D { Id = 8, Space = job.Space }),
            job.Space, new List<User>().AsReadOnly()));
        Assert.Null(empty.StartResolution);
        Assert.Null(empty.MaximumParticles);
        Assert.False(empty.Density);

        job.ClearProperties();
        Assert.False(job.HasRunToCompletion);
        Assert.Equal(0, job.WorkingGridBox);
        Assert.Empty(job.HalfSetResolutions);
        Assert.Empty(job.HalfSetControlShells);
        Assert.Equal(0, job.ResultStamp);
        Assert.Equal(2, job.Components);
    }

    [Fact]
    public async Task EveryRunStartsFromAnEmptyOutputFolder()
    {
        var job = NewJob();
        Assert.False(job.IsResumable);
        // Beam refuses to start beside earlier outputs (even ones it would not write): a previous attempt's must be gone.
        WriteOutputs(job);
        Write(Path.Combine(job.BeamDirectory, "pca3d_component009.mrc"), "map");
        Assert.True(File.Exists(job.DensityPath));
        var queue = new ClusterQueue { SubmissionScriptTemplate = "{{beam}}ml beam\n{{/beam}}{{command}}" };
        string script = await File.ReadAllTextAsync(await queue.PrepareAndWriteScript(job, Guid.NewGuid()));
        Assert.False(Directory.Exists(job.BeamDirectory));
        Assert.Contains("ml beam", script);
        Assert.Contains("beam pca3d", script);
        Assert.Contains($"--output \"{job.BeamDirectory}\"", script);
        // A scheduler that requeues the script runs it again without Relay: the command line removes Beam's outputs first.
        string line = script.Split('\n').Single(l => l.Contains("beam pca3d", StringComparison.Ordinal));
        string quoted = "'" + job.BeamDirectory.Replace("'", "'\\''") + "'";
        Assert.StartsWith($"rm -f -- {quoted}/pca3d_* {quoted}/summary.json; beam pca3d ", line);
    }

    [Fact]
    public void ExplorerDataNeedsAFinishedRunAndCarriesItsFiles()
    {
        var job = NewJob();
        job.Components = 2;
        job.Symmetry = "C2";
        static string Url(string path) => "/api/file/" + Path.GetFileName(path);
        Assert.Null(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), Url));

        WriteOutputs(job, density: false);
        Write(job.VisCard(0), "card");
        job.TrackProgressResults()!();
        Assert.Null(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), Url)); // Not finished yet.
        job.Status = JobStatus.Finished;

        var data = Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), Url)!;
        string version = "?v=" + job.ResultStamp;
        Assert.Equal(7, data.JobId);
        Assert.Equal(2, data.ComponentCount);
        Assert.Equal("C2", data.Symmetry);
        Assert.Equal(2, data.SymmetryOperators);
        Assert.Equal(120, data.Box);
        Assert.Equal(3.3333333, data.PixelSize, 6);
        Assert.Equal(40000, data.Particles);
        Assert.Equal("/api/file/pca3d_mean.mrc" + version, data.MeanUrl);
        Assert.Equal(new[] { "/api/file/pca3d_component001.mrc" + version, "/api/file/pca3d_component002.mrc" + version }, data.ComponentUrls);
        Assert.Equal("/api/file/pca3d_mask.mrc" + version, data.MaskUrl);
        Assert.Equal("/api/file/summary.json" + version, data.SummaryUrl);
        Assert.Equal("/api/file/pca3d_embedding.npz" + version, data.EmbeddingUrl);
        Assert.Null(data.DensityUrl);
        Assert.Equal(new double?[] { 8.16, 12.5, null }, data.HalfSetResolutions);
        Assert.Equal(new[] { 49, 32, 3 }, data.HalfSetControlShells);
        Assert.True(data.IsResolved(0));
        Assert.True(data.IsResolved(1));
        Assert.False(data.IsResolved(2));
        Assert.False(data.IsResolved(3));

        // The names the explorer reads (pca3d-data.js, pca3d-explorer.js, pca3d-explorer-state.js). Blazor's interop
        // serializes camelCase, as JsonSerializerDefaults.Web does.
        var json = System.Text.Json.JsonSerializer.SerializeToElement(data, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(new[]
        {
            "jobId", "projectId", "spaceId", "resultStamp", "canExport", "componentCount", "symmetry", "symmetryOperators",
            "pixelSize", "box", "particles", "meanUrl", "componentUrls", "maskUrl", "summaryUrl", "embeddingUrl",
            "densityUrl", "halfSetResolutions", "halfSetControlShells", "format", "sites", "latentDimension", "operators",
            "halfSetResolved", "halfSetBandLimited", "closure", "starLatents", "validEmbeddings", "tiltSeries", "halfSetMasks",
            "halfSetMaskFractions", "nullArtefactShell",
            "limits"
        }, json.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(System.Text.Json.JsonValueKind.String, json.GetProperty("resultStamp").ValueKind);
        Assert.Equal(job.ResultStamp.ToString(System.Globalization.CultureInfo.InvariantCulture), json.GetProperty("resultStamp").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("densityUrl").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("halfSetResolutions")[2].ValueKind);
        Assert.Equal(new[] { "maxGates", "maxPolygonVertices", "maxTotalVertices", "maxNameLength", "maxAliasLength", "maxRequestBytes" },
            json.GetProperty("limits").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(49152, json.GetProperty("limits").GetProperty("maxRequestBytes").GetInt32());
    }

    [Fact]
    public void SummaryReadingToleratesMissingValues()
    {
        string path = Path.Combine(_root, "summary.json");
        Write(path, """{"plan": {"working_box": "120"}, "half_set_fsc": [{"channel": "component003", "resolution": 9.5}, {"channel": "odd"}]}""");
        var summary = Pca3DSummary.Read(path);
        Assert.Equal(0, summary.Box);
        Assert.Equal(1, summary.SymmetryOperators);
        Assert.Equal(new double?[] { null, null, null, 9.5 }, summary.HalfSetResolutions);
        Assert.Equal(new[] { -1, -1, -1, -1 }, summary.HalfSetControlShells);
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
