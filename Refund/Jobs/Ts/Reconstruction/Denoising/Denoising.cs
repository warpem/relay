using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Services.WarpTomo;
using Refund.UIFields;
using Refund.Utils;
using Serilog;
using Warp;
using Warp.Tools;
using WarpHelper = Warp.Tools.Helper;

namespace Refund.Jobs.Ts.Reconstruction.Denoising;

/// <summary>
/// Trains a Noise2Map tomogram denoiser (mini architecture) on odd/even half-tomograms and denoises the full
/// tomograms with it, or denoises with a given model only. Runs in the job directory, where Noise2Map writes
/// denoised/&lt;name&gt;_&lt;px&gt;Apx.mrc and the trained model.pt.
/// </summary>
[GenerateReadOnly]
public class Denoising : WarpToolsJob, IClusterJob
{
    public override string TypeGuid => "ef2ac481-e330-4f3c-9238-8f5e270e2d58";

    public override string TypeCategory => "Tilt-series.Reconstruction.Denoising";

    public override string TypeName => "Denoise tomograms";

    public override string TypeNameShort => "Denoise";

    public override string TypeDescription => "Train a denoiser on half-tomograms and denoise the tomograms, or denoise with an existing model";

    public override Type ExpandedViewType => typeof(DenoisingExpandedView);

    public override int2 CardSquareCount { set; get; } = new int2(2, 1);

    // Noise2Map runs as a single GPU job without worker pool support.
    public override JobQueueType QueueType => JobQueueType.GPU;

    public override string[] RequiredModules => base.RequiredModules.Concat(["gpu"]).ToArray();

    public override int CoreCount => 8;

    public override int MemoryGb => 48;

    public override int GpuCount => 1;

    /// <summary>Noise2Map writes denoised/ and the model relative to its working directory.</summary>
    public override string RunDirectory => DirectoryPath;

    public const string PortInTomogramSet = "Tomograms";
    public const string PortInModel = "Model";
    public const string PortOutTomogramSet = "Tomograms";
    public const string PortOutModel = "Model";

    #region Parameters

    [RelayProperty]
    [UiFieldGroup("Training", 1)]
    [UiBool("", "Train on these tomograms",
            "Train on the input's odd/even half-tomograms, then denoise. Starts from the connected model or the pretrained one if given, otherwise from scratch. " +
            "Off: denoise with the connected or pretrained model as it is.")]
    public bool PerformTraining { get; set; } = true;

    [RelayProperty]
    [UiBool("", "Start from the pretrained model",
            "Use the pretrained denoiser for 10 Å/px tomograms, noise2map_tomo_pretrained.pt in Warp's models folder (WARP_MODELS). " +
            "The compute nodes must see that folder at the same path as Relay. " +
            "With training on, it is fine-tuned on these tomograms; with training off, it denoises them directly. Off: train from scratch.",
            ConditionalOnField = nameof(HasNoModelInput), ConditionalOnValue = true)]
    public bool StartFromPretrained { get; set; } = false;

    [RelayProperty]
    [UiInt("iterations", "Training iterations", min: 100, max: int.MaxValue, stepSize: 100,
           helpText: "10 000 or more from scratch; about 1500 suffice to fine-tune a pretrained or connected model. " +
                     "Time grows linearly with the number.",
           ConditionalOnField = nameof(PerformTraining), ConditionalOnValue = true)]
    public int TrainingIterations { get; set; } = 10000;

    /// <summary>Unused: Noise2Map runs as one process with <see cref="MemoryGb"/>. Overriding without the field attribute hides it.</summary>
    public override int MemoryPerWorker { get; set; } = 12;

    #endregion

    #region Progress

    /// <summary>Training iterations Noise2Map has reported (null until training reports progress).</summary>
    [RelayProperty]
    [Clearable]
    public int? TrainingIterationsDone { get; set; }

    /// <summary>The run's total training iterations as Noise2Map reports them, independent of later parameter edits.</summary>
    [RelayProperty]
    [Clearable]
    public int? TrainingIterationsTotal { get; set; }

    #endregion

    private const string MODEL_NAME = "model";
    public string ResModelPath => Path.Combine(DirectoryPath, MODEL_NAME + ".pt");

    /// <summary>Whether no model is connected, so the pretrained model can be the starting point.</summary>
    public bool HasNoModelInput => !PortsIn[PortInModel].IsConnected;

    private bool UsesPretrained => StartFromPretrained && HasNoModelInput;

    public Denoising()
    {
        var portInTomogramSet = new PortIn(this, typeof(TomogramSet), PortInTomogramSet, "Tomograms", 1, 1);
        var portInModel = new PortIn(this, typeof(NoiseNet3D), PortInModel, "Starting model", 0, 1);

        PortsIn = new(new Dictionary<string, PortIn>
        {
            [PortInTomogramSet] = portInTomogramSet,
            [PortInModel] = portInModel
        });

        var portOutTomogramSet = new PortOut(this, typeof(TomogramSet), PortOutTomogramSet, "Denoised tomograms", GetTomogramResource);
        var portOutModel = new PortOut(this, typeof(NoiseNet3D), PortOutModel, "Trained model", GetModelResource);

        PortsOut = new(new Dictionary<string, PortOut>
        {
            [PortOutTomogramSet] = portOutTomogramSet,
            [PortOutModel] = portOutModel
        });
    }

    #region Paths

    public string DenoisedDirectory => WarpHelper.PathCombine(DirectoryPath, TiltSeries.ReconstructionDenoisedDirName);

    public string DenoisedPath(string name, decimal pixelSize) =>
        WarpHelper.PathCombine(DirectoryPath, TiltSeries.ToReconstructionDenoisedTomogramPath(name, pixelSize));

    public string DenoisedThumbnailPath(string name, decimal pixelSize) =>
        WarpHelper.PathCombine(DirectoryPath, TiltSeries.ToReconstructionDenoisedSlabThumbnailPath(name, pixelSize));

    /// <summary>Whether Noise2Map denoises the deconvolved tomograms (the half-tomograms are deconvolved too) rather than the raw ones.</summary>
    internal static bool DenoisesDeconvolved(TomogramSet tomograms) => tomograms.HasDeconvolution && tomograms.HasDeconvTomograms;

    /// <summary>The tomograms Noise2Map denoises (<see cref="DenoisesDeconvolved"/>), or null.</summary>
    internal static string CombinedDirectory(TomogramSet tomograms) =>
        DenoisesDeconvolved(tomograms) ? tomograms.TomogramDeconvDirectory :
        tomograms.HasTomograms ? tomograms.TomogramDirectory : null;

    /// <summary>The input tomogram a denoised one was made from (<see cref="CombinedDirectory"/>), or null.</summary>
    internal static string SourceTomogramPath(TomogramSet tomograms, string name) =>
        DenoisesDeconvolved(tomograms) ? tomograms.ToTomogramDeconvPath?.Invoke(name) :
        tomograms.HasTomograms ? tomograms.ToTomogramPath?.Invoke(name) : null;

    private string RunRelative(string path) =>
        Path.GetRelativePath(Path.GetFullPath(RunDirectory), Path.GetFullPath(path));

    #endregion

    private TomogramSet InputTomograms() =>
        PortsIn[PortInTomogramSet].IsConnected ? PortsIn[PortInTomogramSet].GetSingleResource<TomogramSet>() : null;

    private NoiseNet3D InputModel() =>
        PortsIn[PortInModel].IsConnected ? PortsIn[PortInModel].GetSingleResource<NoiseNet3D>() : null;

    private TomogramSet GetTomogramResource(int iter)
    {
        if (!PortsIn[PortInTomogramSet].IsConnected)
            return null;

        var tomogramSet = InputTomograms() ?? throw new InvalidOperationException("Tomogram input not found.");
        decimal pixelSize = tomogramSet.PixelSize;
        var rawThumbnail = tomogramSet.ToTomogramThumbnailPath;

        tomogramSet.ItemCount = null;
        tomogramSet.ProcessedItemsJson = ResProcessedItemsJson;
        tomogramSet.TomogramDenoisedDirectory = DenoisedDirectory;
        tomogramSet.ToTomogramDenoisedPath = name => DenoisedPath(name, pixelSize);
        tomogramSet.ToTomogramThumbnailPath = name => DenoisedThumbnailPath(name, pixelSize) is var slab && File.Exists(slab)
            ? slab
            : rawThumbnail?.Invoke(name);

        return tomogramSet;
    }

    private NoiseNet3D GetModelResource(int iter)
    {
        if (PerformTraining)
            return new NoiseNet3D(ResModelPath);

        // Inference only writes no model: pass a connected one through. The pretrained weights are never offered.
        return InputModel();
    }

    /// <summary>The model training starts from or inference uses, as Noise2Map's argument; null for training from scratch.</summary>
    private string StartingModelArgument()
    {
        if (UsesPretrained)
            return TomoDenoising.ResolvePath(TomoDenoising.PretrainedModel);

        if (!PortsIn[PortInModel].IsConnected)
            return null;

        var model = InputModel();
        if (model == null || string.IsNullOrWhiteSpace(model.ModelPath))
            throw new InvalidOperationException("The connected starting model has no model file.");
        if (!File.Exists(model.ModelPath))
            throw new InvalidOperationException($"The connected starting model {model.ModelPath} doesn't exist.");

        return RunRelative(model.ModelPath);
    }

    public override Dictionary<string, string> ComposeCommandArguments()
    {
        var result = base.ComposeCommandArguments();
        result.Remove("strict");    // Noise2Map has no --strict

        var tomogramSet = InputTomograms() ?? throw new InvalidOperationException("Tomogram input not found.");
        if (!tomogramSet.HasHalfMap1Tomograms || !tomogramSet.HasHalfMap2Tomograms)
            throw new InvalidOperationException("The input tomograms have no half-tomograms.");

        result["observation1"] = RunRelative(tomogramSet.TomogramHalfMap1Directory);
        result["observation2"] = RunRelative(tomogramSet.TomogramHalfMap2Directory);
        if (CombinedDirectory(tomogramSet) is { } combined)
            result["observation_combined"] = RunRelative(combined);

        string startingModel = StartingModelArgument();
        if (PerformTraining)
        {
            if (startingModel != null)
                result["start_model"] = startingModel;
            // The live Warp Tomo session's schedule, from scratch and for fine-tuning alike.
            result["learningrate_start"] = TomoDenoising.LearningRateStart.ToString(CultureInfo.InvariantCulture);
            result["learningrate_finish"] = TomoDenoising.LearningRateFinish.ToString(CultureInfo.InvariantCulture);
            result["save_model_name"] = MODEL_NAME;
        }
        else
        {
            result["old_model"] = startingModel ?? throw new InvalidOperationException(
                "Denoising without training needs a connected starting model or the pretrained model.");
        }

        // The architecture of the pretrained model and of the live session's denoiser.
        result["mini_model"] = "";
        result["dont_flatten_spectrum"] = "";
        result["dont_augment"] = "";

        return result;
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();

        if (!PerformTraining && HasNoModelInput && !StartFromPretrained)
            errors[nameof(PerformTraining)] = "Without training, connect a starting model or start from the pretrained model.";

        if (UsesPretrained)
        {
            try { TomoDenoising.ResolvePath(TomoDenoising.PretrainedModel); }
            catch (FileNotFoundException)
            {
                errors[nameof(StartFromPretrained)] =
                    $"{TomoDenoising.PretrainedFileName} is not in {InstalledModels.Folder} on the Relay host. " +
                    $"Put it there, or set {InstalledModels.Variable} to the folder holding it; the compute nodes must read it at the same path.";
            }
        }

        return errors;
    }

    public override Dictionary<string, List<string>> ValidatePortInputs()
    {
        var errors = base.ValidatePortInputs();

        TomogramSet tomograms = null;
        try { tomograms = InputTomograms(); }
        catch (Exception exception) when (exception is InvalidOperationException or IOException) { }

        if (tomograms != null && (!tomograms.HasHalfMap1Tomograms || !tomograms.HasHalfMap2Tomograms))
            AddPortValidationError(errors, PortInTomogramSet,
                "These tomograms have no half-tomograms: reconstruct with half-maps from frames or tilts.");

        return errors;
    }

    /// <summary>The command name for Noise2Map (no WarpTools prefix).</summary>
    public override string CommandName => "Noise2Map";

    public override void Stage()
    {
        base.Stage();

        if (!PortsIn[PortInTomogramSet].IsConnected)
            throw new InvalidOperationException("Tomogram input not found.");
    }

    #region Progress tracking

    internal readonly record struct Noise2MapProgress(int? Iteration, int? IterationTotal, int? MapCount, int Denoised, bool Denoising, TimeSpan? Remaining);

    private static readonly Regex FoundPairs = new(@"^Found (\d+) map pairs", RegexOptions.Compiled);
    private static readonly Regex DenoisingStart = new(@"^Denoising (\d+) maps", RegexOptions.Compiled);
    /// <summary>
    /// Noise2Map prints training progress as "iter/N, … remaining, log(loss) = …", then "Denoising M maps:" and
    /// "k/M, … remaining" per denoised map.
    /// </summary>
    internal static Noise2MapProgress ParseProgress(string[] lines)
    {
        int? iteration = null, iterationTotal = null, maps = null;
        int denoised = 0;
        bool denoising = false;
        TimeSpan? remaining = null;

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (FoundPairs.Match(line) is { Success: true } found)
                maps = int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture);
            else if (DenoisingStart.Match(line) is { Success: true } start)
            {
                maps = int.Parse(start.Groups[1].Value, CultureInfo.InvariantCulture);
                denoising = true;
                remaining = null;
            }
            else if (WarpTools.TryParseProgress(line, out int done, out int total, out _, out string remainingText))
            {
                if (denoising)
                {
                    denoised = done;
                    maps = total;
                    remaining = WarpTools.ParseRemainingTimeToCompletion(remainingText);
                }
                else if (line.Contains("log(loss)"))
                {
                    iteration = done;
                    iterationTotal = total;
                    remaining = WarpTools.ParseRemainingTimeToCompletion(remainingText);
                }
            }
        }

        return new Noise2MapProgress(iteration, iterationTotal, maps, denoised, denoising, remaining);
    }

    /// <summary>Items are denoised tomograms; training iterations are tracked apart in <see cref="TrainingIterationsDone"/>.</summary>
    public override Action TrackProgressLogs()
    {
        var errorsUpdate = CollectStandardErrorLog();

        if (!File.Exists(PathStdOut))
            return errorsUpdate;

        string[] lines = JobTools.CleanProgressBarLines(File.ReadAllText(PathStdOut).Split('\n'));
        JobTools.WriteLogFile(string.Join('\n', lines), LogFilePath(0));

        var progress = ParseProgress(lines);
        int? processed = progress.MapCount != null ? progress.Denoised : null;
        TimeSpan? remaining = progress.Remaining;

        if (LogsAvailableIteration >= 0 &&
            NItemsProcessed == processed &&
            NItemsTotal == progress.MapCount &&
            TrainingIterationsDone == progress.Iteration &&
            TrainingIterationsTotal == progress.IterationTotal &&
            TimeRemaining == remaining)
            return errorsUpdate;

        return () =>
        {
            errorsUpdate?.Invoke();
            NItemsProcessed = processed;
            NItemsTotal = progress.MapCount;
            NItemsFailed = null;
            TrainingIterationsDone = progress.Iteration;
            TrainingIterationsTotal = progress.IterationTotal;
            TimeRemaining = remaining;
            LogsAvailableIteration = 0;
        };
    }

    public override Action TrackProgressResults() => TrackProgressResults(BakeryWrapper.TsReconstructJobCard, RenderSlabThumbnail);

    /// <summary>
    /// Once Noise2Map has exited successfully, lists the input tomograms that have a denoised version in this job's
    /// processed_items.json, renders their slab thumbnails and the card. A run that denoised nothing fails here.
    /// </summary>
    internal Action TrackProgressResults(Action<string, string, string> renderCard, Action<string, string, int> renderThumbnail)
    {
        var baseUpdate = base.TrackProgressResults();

        // Denoised files are complete only after the command has finished; the success marker follows it.
        if (VisAvailableIteration >= 0 || !File.Exists(PathSuccess))
            return baseUpdate;

        var input = InputTomograms() ?? throw new InvalidOperationException("Tomogram input not found.");
        if (string.IsNullOrEmpty(input.ProcessedItemsJson) || !File.Exists(input.ProcessedItemsJson))
            throw new InvalidOperationException("The input tomograms have no list of processed items.");

        decimal pixelSize = input.PixelSize;
        string NameOf(JsonNode item) => item?["Path"]?.GetValue<string>();

        var items = JsonNode.Parse(File.ReadAllText(input.ProcessedItemsJson)) as JsonArray ?? [];
        var denoised = items.Where(item => NameOf(item) is { } name && File.Exists(DenoisedPath(name, pixelSize)))
                            .Select(item => item!.DeepClone())
                            .ToArray();
        if (denoised.Length == 0)
            throw new InvalidOperationException($"Noise2Map finished without writing denoised tomograms to {DenoisedDirectory}.");

        File.WriteAllText(ResProcessedItemsJson, new JsonArray(denoised).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        int slabVoxels = Math.Max(1, (int)Math.Round(WarpTomoSession.SlabAngstrom / pixelSize));
        var thumbnails = new List<string>();
        foreach (string name in denoised.Select(NameOf))
        {
            string thumbnail = DenoisedThumbnailPath(name, pixelSize);
            if (!File.Exists(thumbnail))
            {
                try { renderThumbnail(DenoisedPath(name, pixelSize), thumbnail, slabVoxels); }
                catch (Exception exception)
                {
                    Log.ForContext<Denoising>().Warning(exception, "Could not render the denoised thumbnail {Thumbnail} for job {JobId}", thumbnail, Id);
                }
            }

            string shown = File.Exists(thumbnail) ? thumbnail : input.ToTomogramThumbnailPath?.Invoke(name);
            if (shown != null && File.Exists(shown))
                thumbnails.Add(shown);
        }

        if (thumbnails.Count > 0)
        {
            try
            {
                Directory.CreateDirectory(RelayResultsDirectoryPath);
                renderCard(thumbnails[0], thumbnails[Math.Min(1, thumbnails.Count - 1)], VisCard(0));
            }
            catch (Exception exception)
            {
                Log.ForContext<Denoising>().Warning(exception, "Could not render the card for job {JobId}", Id);
            }
        }

        return () =>
        {
            baseUpdate?.Invoke();
            VisAvailableIteration = 0;
        };
    }

    /// <summary>The live session's slab thumbnail: the average of the central <paramref name="slabVoxels"/> layers.</summary>
    private static void RenderSlabThumbnail(string tomogram, string png, int slabVoxels)
    {
        var (gray, width, height) = TomogramSlab.RenderFile(tomogram, slabVoxels, WarpTomoSession.SlabThumbnailPx);
        using var image = new Image(gray, new int3(width, height, 1));
        image.WritePNG(png);
    }

    #endregion
}
