using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.JobExecution;
using Refund.JobResources;
using Refund.Jobs.Ts.Reconstruction.Denoising;
using Refund.Jobs.Ts.Reconstruction.ReconstructTomograms;
using Warp;
using Warp.Tools;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public sealed class DenoisingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-denoise-" + Guid.NewGuid().ToString("N"));
    private readonly Space _space;

    public DenoisingTests()
    {
        JobRegistry.EnsurePopulated();
        Directory.CreateDirectory(_root);
        _space = new Space { RootDirectory = _root };
    }

    public void Dispose() => Directory.Delete(_root, true);

    private string Upstream => Path.Combine(_root, "5");

    private TomogramSet Tomograms(bool halves = true, bool deconv = false)
    {
        string Rec(string sub, string name) => Path.Combine(Upstream, "reconstruction", sub, Path.GetFileNameWithoutExtension(name) + "_10.00Apx.mrc");
        var set = new TomogramSet
        {
            PixelSize = 10,
            ProcessedItemsJson = Path.Combine(Upstream, "processed_items.json"),
            TomogramDirectory = Path.Combine(Upstream, "reconstruction"),
            ToTomogramPath = name => Rec("", name),
            ToTomogramThumbnailPath = name => Path.Combine(Upstream, "reconstruction", Path.GetFileNameWithoutExtension(name) + "_10.00Apx.png"),
            HasDeconvolution = deconv,
            HasHalfMaps = halves
        };
        if (deconv)
        {
            set.TomogramDeconvDirectory = Path.Combine(Upstream, "reconstruction", "deconv");
            set.ToTomogramDeconvPath = name => Rec("deconv", name);
        }
        if (halves)
        {
            set.TomogramHalfMap1Directory = Path.Combine(Upstream, "reconstruction", "odd");
            set.TomogramHalfMap2Directory = Path.Combine(Upstream, "reconstruction", "even");
        }
        return set;
    }

    private Denoising CreateJob(TomogramSet tomograms = null, NoiseNet3D model = null)
    {
        var job = new Denoising { Id = 7, Space = _space };
        Connect(job, Denoising.PortInTomogramSet, tomograms ?? Tomograms());
        if (model != null)
            Connect(job, Denoising.PortInModel, model);
        return job;
    }

    private static void Connect(Job job, string portName, Resource resource)
    {
        var input = job.PortsIn[portName];
        input.Edges.Add(new Edge
        {
            Source = new PortOut(job, resource.GetType(), "source", "source", _ => resource),
            Target = input
        });
    }

    private string ModelFile(bool exists)
    {
        string path = Path.Combine(_root, "3", "model.pt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (exists) File.WriteAllText(path, "weights");
        return path;
    }

    [Fact]
    public void FromScratch_RunsInJobDirectoryAndDenoisesTheFullTomograms()
    {
        var job = CreateJob();
        var arguments = job.ComposeCommandArguments();

        Assert.Equal(job.DirectoryPath, job.RunDirectory);
        Assert.Equal(Path.Combine("..", "5", "reconstruction", "odd"), arguments["observation1"]);
        Assert.Equal(Path.Combine("..", "5", "reconstruction", "even"), arguments["observation2"]);
        Assert.Equal(Path.Combine("..", "5", "reconstruction"), arguments["observation_combined"]);
        Assert.Equal("10000", arguments["iterations"]);
        Assert.Equal("0.0001", arguments["learningrate_start"]);
        Assert.Equal("model", arguments["save_model_name"]);
        Assert.True(arguments.ContainsKey("mini_model"));
        Assert.True(arguments.ContainsKey("dont_flatten_spectrum"));
        Assert.True(arguments.ContainsKey("dont_augment"));
        foreach (string flag in new[] { "strict", "start_model", "old_model" })
            Assert.False(arguments.ContainsKey(flag), flag);

        // Noise2Map writes <cwd>/denoised/<half-map name>.mrc and <cwd>/model.pt.
        Assert.Equal(Path.Combine(job.DirectoryPath, "denoised"), job.DenoisedDirectory);
        var output = Assert.IsType<TomogramSet>(job.PortsOut[Denoising.PortOutTomogramSet].GetResource());
        Assert.Equal(Path.Combine(job.DirectoryPath, "denoised", "TS_01_10.00Apx.mrc"), output.ToTomogramDenoisedPath("TS_01.tomostar"));
        Assert.Equal(job.ResProcessedItemsJson, output.ProcessedItemsJson);
        Assert.Equal(Path.Combine(job.DirectoryPath, "model.pt"),
            Assert.IsType<NoiseNet3D>(job.PortsOut[Denoising.PortOutModel].GetResource()).ModelPath);
    }

    [Fact]
    public void DeconvolvedHalves_DenoiseTheDeconvolvedTomograms()
    {
        var arguments = CreateJob(Tomograms(deconv: true)).ComposeCommandArguments();
        Assert.Equal(Path.Combine("..", "5", "reconstruction", "deconv"), arguments["observation_combined"]);
    }

    [Fact]
    public void ConnectedModel_IsFineTunedWithTheLiveSessionsLearningRate()
    {
        var job = CreateJob(model: new NoiseNet3D(ModelFile(exists: true)));
        job.TrainingIterations = 1500;
        var arguments = job.ComposeCommandArguments();

        Assert.Equal(Path.Combine("..", "3", "model.pt"), arguments["start_model"]);
        Assert.Equal(TomoDenoising.LearningRateStart, double.Parse(arguments["learningrate_start"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("1500", arguments["iterations"]);
        Assert.False(arguments.ContainsKey("old_model"));
    }

    [Fact]
    public void ConnectedModelWithoutFile_FailsInsteadOfTrainingFromScratch()
    {
        var job = CreateJob(model: new NoiseNet3D(ModelFile(exists: false)));
        var error = Assert.Throws<InvalidOperationException>(() => job.ComposeCommandArguments());
        Assert.Contains("model.pt", error.Message);
    }

    [Fact]
    public void InferenceOnly_UsesTheConnectedModelAndPassesItOn()
    {
        string model = ModelFile(exists: true);
        var job = CreateJob(model: new NoiseNet3D(model));
        job.PerformTraining = false;
        var arguments = job.ComposeCommandArguments();

        Assert.Empty(job.ValidateInputs());
        Assert.Equal(Path.Combine("..", "3", "model.pt"), arguments["old_model"]);
        foreach (string flag in new[] { "iterations", "start_model", "save_model_name", "learningrate_start" })
            Assert.False(arguments.ContainsKey(flag), flag);
        Assert.Equal(model, Assert.IsType<NoiseNet3D>(job.PortsOut[Denoising.PortOutModel].GetResource()).ModelPath);
    }

    [Fact]
    public void InferenceOnlyWithoutModel_IsAValidationError()
    {
        var job = CreateJob();
        job.PerformTraining = false;

        Assert.Contains(nameof(Denoising.PerformTraining), job.ValidateInputs().Keys);
        Assert.Throws<InvalidOperationException>(() => job.ComposeCommandArguments());
        Assert.Null(job.PortsOut[Denoising.PortOutModel].GetResource());
    }

    [Fact]
    public void Pretrained_IsResolvedOnTheRelayHostAndOnlyOfferedWithoutAModelInput()
    {
        string previous = Environment.GetEnvironmentVariable(InstalledModels.Variable);
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);
        try
        {
            Environment.SetEnvironmentVariable(InstalledModels.Variable, models);
            var job = CreateJob();
            job.StartFromPretrained = true;
            var visible = typeof(Denoising).GetProperty(nameof(Denoising.StartFromPretrained))!;
            Assert.True(Job.IsPropertyVisible(typeof(Denoising), visible, job.AsReadOnly()));

            var error = Assert.Single(job.ValidateInputs());
            Assert.Equal(nameof(Denoising.StartFromPretrained), error.Key);
            Assert.Contains(TomoDenoising.PretrainedFileName, error.Value);
            Assert.Contains(models, error.Value);

            string weights = Path.Combine(models, TomoDenoising.PretrainedFileName);
            File.WriteAllText(weights, "weights");
            Assert.Empty(job.ValidateInputs());
            Assert.Equal(weights, job.ComposeCommandArguments()["start_model"]);

            // Inference with the pretrained model passes no model on: the weights are never offered for download.
            job.PerformTraining = false;
            Assert.Equal(weights, job.ComposeCommandArguments()["old_model"]);
            Assert.Null(job.PortsOut[Denoising.PortOutModel].GetResource());

            // A connected model hides and overrides the option.
            var connected = CreateJob(model: new NoiseNet3D(ModelFile(exists: true)));
            connected.StartFromPretrained = true;
            Assert.False(Job.IsPropertyVisible(typeof(Denoising), visible, connected.AsReadOnly()));
            Assert.Equal(Path.Combine("..", "3", "model.pt"), connected.ComposeCommandArguments()["start_model"]);
        }
        finally { Environment.SetEnvironmentVariable(InstalledModels.Variable, previous); }
    }

    [Fact]
    public void PretrainedIsOffByDefault_AndUnusedMemoryFieldIsHidden()
    {
        var job = new Denoising();
        Assert.False(job.StartFromPretrained);
        Assert.DoesNotContain(Job.TypeUiFields[typeof(Denoising)].Keys, p => p.Name == nameof(Denoising.MemoryPerWorker));
        Assert.All(Job.TypeUiFields[typeof(Denoising)].Values, field => Assert.False(string.IsNullOrWhiteSpace(field.HelpText), field.Label));
    }

    [Fact]
    public void TomogramsWithoutHalves_AreRejectedAtTheInput()
    {
        var job = CreateJob(Tomograms(halves: false));
        Assert.Contains(Denoising.PortInTomogramSet, job.ValidatePortInputs().Keys);
        Assert.Throws<InvalidOperationException>(() => job.ComposeCommandArguments());
        Assert.DoesNotContain(Denoising.PortInTomogramSet, CreateJob().ValidatePortInputs().Keys);
    }

    [Fact]
    public void ModelOutput_ConnectsToModelInputAndSurvivesReload()
    {
        var view = _space.CreateView(null);
        var reconstruct = (ReconstructTomograms)_space.CreateJob(new ReconstructTomograms().TypeGuid, null, view);
        var trainer = (Denoising)_space.CreateJob(new Denoising().TypeGuid, null, view);
        var consumer = (Denoising)_space.CreateJob(new Denoising().TypeGuid, null, view);
        _space.CreateEdge(reconstruct.PortsOut[ReconstructTomograms.PortOutTomogramSet], consumer.PortsIn[Denoising.PortInTomogramSet]);
        var edge = _space.CreateEdge(trainer.PortsOut[Denoising.PortOutModel], consumer.PortsIn[Denoising.PortInModel]);

        Assert.Equal(typeof(NoiseNet3D), edge.Target.ResourceType);
        Assert.Equal(trainer.ResModelPath, consumer.PortsIn[Denoising.PortInModel].GetSingleResource<NoiseNet3D>().ModelPath);

        var reloaded = new Space();
        reloaded.ReadFromJson(_space.ToJson(), new List<User>().AsReadOnly());
        reloaded.RootDirectory = _root;
        var reloadedConsumer = (Denoising)reloaded.FindJob(consumer.Id);
        var reloadedTrainer = (Denoising)reloaded.FindJob(trainer.Id);

        var modelInput = reloadedConsumer.PortsIn[Denoising.PortInModel];
        Assert.Same(reloadedTrainer.PortsOut[Denoising.PortOutModel], Assert.Single(modelInput.Edges).Source);
        Assert.Single(reloadedConsumer.PortsIn[Denoising.PortInTomogramSet].Edges);
        Assert.Equal(reloadedTrainer.ResModelPath, modelInput.GetSingleResource<NoiseNet3D>().ModelPath);
        Assert.False(reloadedConsumer.HasNoModelInput);
    }

    [Fact]
    public void EveryJobType_NamesItsPortsByTheirKeys()
    {
        // Edges are created and saved by port name, so a port whose name differs from its key can't be connected.
        foreach (var type in Job.Types.Values.Where(t => !t.IsAbstract))
        {
            var job = (Job)Activator.CreateInstance(type)!;
            foreach (var (key, port) in job.PortsIn)
                Assert.True(key == port.Name, $"{type.Name} input {key} is named {port.Name}");
            foreach (var (key, port) in job.PortsOut)
                Assert.True(key == port.Name, $"{type.Name} output {key} is named {port.Name}");
        }
    }

    private const string TrainingLog =
        "Enumerating map files:\nFound 3 map pairs.\n\nLoading model, 20000 MB free.\n" +
        "4400/10000, 0:12:00 remaining, log(loss) = -1.2000, lr = 0.000080, 15000 MB free\r" +
        "4500/10000, 0:11:00 remaining, log(loss) = -1.2100, lr = 0.000079, 15000 MB free";

    [Fact]
    public void Progress_CountsDenoisedTomogramsAndTracksIterationsApart()
    {
        var job = CreateJob();
        Directory.CreateDirectory(job.DirectoryPath);
        File.WriteAllText(job.PathStdOut, TrainingLog);

        job.TrackProgressLogs()!();
        Assert.Equal(4500, job.TrainingIterationsDone);
        Assert.Equal(10000, job.TrainingIterationsTotal);
        Assert.Equal(0, job.NItemsProcessed);
        Assert.Equal(3, job.NItemsTotal);
        Assert.Equal(TimeSpan.FromMinutes(11), job.TimeRemaining);
        Assert.Null(job.TrackProgressLogs());

        File.WriteAllText(job.PathStdOut, TrainingLog.Replace("4500/10000, 0:11:00", "10000/10000, 0:00:00") +
            "\n\nDone training!\n\nSaved model: model\nDenoising 3 maps:\n\n1/3, 0:00:20 remaining, TS_01_10.00Apx\n2/3, 0:00:10 remaining, TS_02_10.00Apx\n");
        job.TrackProgressLogs()!();
        Assert.Equal(10000, job.TrainingIterationsDone);
        Assert.Equal(2, job.NItemsProcessed);
        Assert.Equal(3, job.NItemsTotal);
        Assert.Equal(TimeSpan.FromSeconds(10), job.TimeRemaining);

        Assert.Equal(new TimeSpan(2, 3, 4, 5),
            Denoising.ParseProgress(["10/100000, 2 days 3:04:05 remaining, log(loss) = -1.0000, lr = 0.000001, 9000 MB free"]).Remaining);
    }

    private Denoising FinishedJob(int denoisedCount)
    {
        var job = CreateJob();
        Directory.CreateDirectory(Path.Combine(job.DirectoryPath, "denoised"));
        Directory.CreateDirectory(Upstream);
        File.WriteAllText(Path.Combine(Upstream, "processed_items.json"), JsonSerializer.Serialize(
            Enumerable.Range(1, 3).Select(i => new { Path = $"TS_{i:00}.tomostar", ProcessingStatus = 1 })));
        for (int i = 1; i <= denoisedCount; i++)
            File.WriteAllText(job.DenoisedPath($"TS_{i:00}.tomostar", 10), "denoised");
        File.WriteAllText(job.PathSuccess, "");
        return job;
    }

    [Fact]
    public void Results_ListTheDenoisedTomogramsAndRenderTheCardFromTheirThumbnails()
    {
        var job = FinishedJob(denoisedCount: 2);
        var cards = new List<(string, string)>();
        var update = job.TrackProgressResults((a, b, card) => { cards.Add((a, b)); File.WriteAllText(card, "card"); },
            (tomogram, png, slab) => { Assert.Equal(20, slab); File.WriteAllText(png, "png"); });

        Assert.NotNull(update);
        update();
        Assert.Equal(0, job.VisAvailableIteration);
        var listed = JsonSerializer.Deserialize<List<Refund.Utils.WarpTools.MiniJsonTsItem>>(File.ReadAllText(job.ResProcessedItemsJson))!;
        Assert.Equal(["TS_01.tomostar", "TS_02.tomostar"], listed.Select(item => item.Path));
        Assert.Equal(1, listed[0].Status);
        Assert.Equal((job.DenoisedThumbnailPath("TS_01.tomostar", 10), job.DenoisedThumbnailPath("TS_02.tomostar", 10)), Assert.Single(cards));

        var output = Assert.IsType<TomogramSet>(job.PortsOut[Denoising.PortOutTomogramSet].GetResource());
        Assert.Equal(job.DenoisedThumbnailPath("TS_01.tomostar", 10), output.ToTomogramThumbnailPath("TS_01.tomostar"));
        Assert.Equal(Path.Combine(Upstream, "reconstruction", "TS_03_10.00Apx.png"), output.ToTomogramThumbnailPath("TS_03.tomostar"));
        Assert.Null(job.TrackProgressResults());
    }

    [Fact]
    public void Results_WaitForTheSuccessMarkerAndFailWhenNothingWasDenoised()
    {
        var job = FinishedJob(denoisedCount: 0);
        File.Delete(job.PathSuccess);
        Assert.Null(job.TrackProgressResults((_, _, _) => { }, (_, _, _) => { }));

        File.WriteAllText(job.PathSuccess, "");
        Assert.Throws<InvalidOperationException>(() => job.TrackProgressResults((_, _, _) => { }, (_, _, _) => { }));
    }

    [Fact]
    public void Results_RenderSlabThumbnailsOfRealMapsOnTheRelayHost()
    {
        var job = FinishedJob(denoisedCount: 0);
        string map = job.DenoisedPath("TS_01.tomostar", 10);
        var data = Enumerable.Range(0, 64 * 48 * 30).Select(i => (float)(i % 64)).ToArray();
        using (var image = new Image(data, new int3(64, 48, 30)))
            image.WriteMRC16b(map, 10f, true);

        job.TrackProgressResults()!();

        string png = job.DenoisedThumbnailPath("TS_01.tomostar", 10);
        Assert.True(File.Exists(png));
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, File.ReadAllBytes(png)[..4]);
    }

    [Fact]
    public async Task Finalization_SucceedsWhenNoise2MapWroteOnlyDenoisedMaps()
    {
        var job = FinishedJob(denoisedCount: 1);
        var coordinator = new ExecutionCoordinator([new ExecutionQueuePolicy(1, ExecutionBackendKind.ExternalScheduler)]);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, job.Id), 1, ResourceVector.None, true).CreateSnapshot();
        var operations = new RelayExecutionOperations(_ => job, (updated, action) =>
        {
            action(updated);
            return Task.CompletedTask;
        });
        try
        {
            // The denoised file isn't a real map: thumbnail and card rendering fail and must not fail the run.
            await operations.FinalizeAsync(attempt, ExecutionOutcome.Succeeded, CancellationToken.None);

            Assert.Equal(1, job.OutputItemCounts[Denoising.PortOutTomogramSet]);
            Assert.Equal(0, job.VisAvailableIteration);
        }
        finally { await operations.ShutdownAsync(CancellationToken.None); }
    }
}
