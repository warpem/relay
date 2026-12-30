using System.Globalization;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using VYaml.Serialization;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The series stages after the import, each keyed by its own settings, the keys of its inputs and the checkpoint values
/// it uses (<see cref="SeriesStageKeys"/>). Workers run them in batches on the Live lane (stack and alignment; CTF,
/// reconstruction and thumbnail), the Heavy lane (MissAlignment) and the Denoiser lane (denoising, with the newest
/// denoiser version, which is not part of its key). After each stage the series' metadata is kept as a snapshot, and a
/// batch starts from its input's snapshot, so a stage made anew never sees what a later stage wrote. Template matching
/// runs on the Heavy lane beside the stages after the CTF (see <see cref="IssueMatching"/>), and particle export on the
/// Live lane once score bounds are applied (see <see cref="IssueExports"/>).
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>The series stages in order; MissAlignment, denoising, template matching and particle export are left out while they are off.</summary>
    internal static readonly string[] SeriesStageNames = ["stack", "align", "miss", "ctf", "reconstruct", "thumbnail", "denoise", "match", "export"];
    /// <summary>The stages each series stage's results are made from; the CTF follows MissAlignment while it is on.</summary>
    internal static string[] SeriesStageInputs(string stage, bool miss) => stage switch
    {
        "import" => [],
        "stack" => ["import"],
        "align" => ["stack"],
        "miss" => ["align"],
        "ctf" => [miss ? "miss" : "align"],
        "reconstruct" => ["ctf"],
        "thumbnail" => ["reconstruct"],
        "denoise" => ["reconstruct"],
        // Matching reconstructs its own volume from the aligned, CTF-corrected tilts.
        "match" => ["ctf"],
        // Particle export cuts the picks within the applied score bounds (SeriesKeyInputs.Picks) from the CTF-corrected
        // tilts. Matching made anew leaves a finished export as it is until the bounds are applied to its new picks.
        "export" => ["ctf"],
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };
    /// <summary>Whether the settings leave the series stage out.</summary>
    internal static bool StageOff(WarpTomoSettings s, string stage) =>
        stage == "miss" && !s.MissAlignment.Enabled || stage == "denoise" && !s.Denoising.Enabled || stage == "match" && !s.TemplateMatching.Enabled
        || stage == "export" && (!s.ParticleExport.Enabled || !s.TemplateMatching.Enabled);
    private static StageChain SeriesChain(WarpTomoSettings s) =>
        new(["import", .. SeriesStageNames.Where(stage => !StageOff(s, stage))], stage => SeriesStageInputs(stage, s.MissAlignment.Enabled));

    /// <summary>
    /// A series' task, issued for the import made under <see cref="ImportKey"/> with the settings its stage keys were made
    /// under. A denoising task denoises with denoiser version <see cref="Model"/>, loaded from <see cref="ModelFile"/>;
    /// <see cref="Redenoise"/> marks one that replaces a denoised tomogram made with an older version.
    /// </summary>
    internal sealed record SeriesTask(WarpTomoSeries Series, TaskStage[] Stages, ulong ImportKey, SeriesOutputs Outputs, WarpTomoSettings Settings,
        int Model = 0, string ModelFile = "", bool Redenoise = false) : LaneTask;
    /// <summary>The files a series task's stages leave, which the session checks for; the denoised ones are its version's, "" without denoising.</summary>
    internal sealed record SeriesOutputs(string MissResult, string Tomogram, string[] Halves, string Thumbnail, string DenoisedTomogram, string DenoisedThumbnail);

    /// <summary>
    /// What a series' stage keys take besides the settings: its import's key, the tilt axis (fixed, or where its search
    /// starts), the defocus handedness (null while unknown, which holds every stage after the alignment), whether
    /// MissAlignment's result is applied, the template's fingerprint (null until the template the settings name is
    /// prepared, which holds template matching), and the picks within the applied score bounds (null while none are
    /// counted, which holds particle export).
    /// </summary>
    internal sealed record SeriesKeyInputs(ulong Import, double? FixedAxisDegrees, double SearchFromDegrees, bool? Flipped, bool MissApplied, ulong? Template,
        SeriesPicks Picks = null);
    /// <summary>
    /// The picks of the matching made under <paramref name="MatchKey"/> that are within the applied score bounds, by the
    /// fingerprint of their rows and values (<see cref="WithinPicks"/>).
    /// </summary>
    internal sealed record SeriesPicks(ulong MatchKey, ulong WithinKey);

    /// <summary>The slab thumbnail's largest side, px, and its slab's thickness, Å.</summary>
    internal const int SlabThumbnailPx = 512;
    internal const decimal SlabAngstrom = 200;
    /// <summary>MissAlignment's models work on stacks of about 10 Å/px: the stacks it prepares are at least that coarse.</summary>
    internal const decimal MissStackMinAngstrom = 10;
    internal const string AreTomo2Executable = "AreTomo2", AreTomo3Executable = "AreTomo3", MissAlignmentExecutable = "miss-alignment";
    private const int SeriesTaskSeconds = 4 * 3600;
    /// <summary>How long after a file-system error a series stage is made again.</summary>
    internal TimeSpan StageRetryInterval { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long the outputs of a task its worker finished are looked for before its stage fails without them: the shared
    /// filesystem can show this host a worker's new file late, the more so where an earlier result was just deleted.
    /// </summary>
    internal TimeSpan MissingOutputGrace { get; set; } = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MissingOutputLook = TimeSpan.FromSeconds(5);
    // Under the lock: finished tasks whose outputs were not there, since when, and when to look again.
    private readonly Dictionary<string, (DateTime Since, DateTime Next)> _missingOutputs = new();
    /// <summary>
    /// Under the lock: whether a finished task whose outputs are not all there (<paramref name="missing"/>) stays in flight
    /// to be read again in a while, rather than failing; it does until <see cref="MissingOutputGrace"/> has passed.
    /// </summary>
    private bool LookAgainLater(string id, bool missing)
    {
        DateTime now = Clock();
        if (missing && (_missingOutputs.TryGetValue(id, out var seen) ? seen.Since : now) is var since && now - since < MissingOutputGrace)
        {
            _missingOutputs[id] = (since, now + MissingOutputLook); return true;
        }
        _missingOutputs.Remove(id); return false;
    }
    /// <summary>Under the lock: a finished task is read now, unless its outputs were missing at a look too recent.</summary>
    private bool DueForCollection(string id) => !_missingOutputs.TryGetValue(id, out var seen) || seen.Next <= Clock();

    /// <summary>
    /// The series stages' keys: the import's, then each stage's own settings, the keys of its inputs and the checkpoint
    /// values it uses. Without a defocus handedness the stages after the alignment have none; template matching has none
    /// without a template, and particle export none without picks counted within the bounds from the current matching.
    /// </summary>
    internal static Dictionary<string, ulong> SeriesStageKeys(WarpTomoSettings s, SeriesKeyInputs x)
    {
        var keys = new Dictionary<string, ulong> { ["import"] = x.Import };
        foreach (string stage in SeriesStageNames)
        {
            if (StageOff(s, stage) || stage == "match" && x.Template is null) continue;
            if (stage == "export" && !(x.Picks is { } picks && keys.TryGetValue("match", out ulong match) && match == picks.MatchKey)) continue;
            if (x.Flipped is null && keys.ContainsKey("align")) break;
            keys[stage] = StageKeyOf(s, stage, x, keys);
        }
        return keys;
    }
    /// <summary>A series stage's key: of its own settings and the keys of its inputs, which <paramref name="keys"/> holds.</summary>
    internal static ulong StageKeyOf(WarpTomoSettings s, string stage, SeriesKeyInputs x, IReadOnlyDictionary<string, ulong> keys) =>
        StageKey.Fingerprint(new { Own = OwnInputs(s, stage, x), Inputs = SeriesStageInputs(stage, s.MissAlignment.Enabled).Select(input => keys[input]).ToArray() });
    private static object OwnInputs(WarpTomoSettings s, string stage, SeriesKeyInputs x)
    {
        var a = s.Alignment; var m = s.Microscope; var r = s.Reconstruction;
        return stage switch
        {
            "stack" => new { a.AlignmentPixelSizeAngstrom },
            "align" => new
            {
                a.Aligner, Tool = AlignerInputs(s), a.MinFieldOfViewPercent,
                Axis = x.FixedAxisDegrees is { } axis ? (object)new { Fixed = axis } : new { Search = x.SearchFromDegrees }
            },
            "miss" => new { StackPixelAngstrom = MissStackPixel(s), WarpGrid = new[] { s.MissAlignment.WarpGridX, s.MissAlignment.WarpGridY }, x.Flipped },
            "ctf" => new
            {
                s.SeriesCtf, m.VoltageKv, m.CsMillimeter, m.AmplitudeContrast, m.PhasePlate, x.Flipped,
                MissApplied = s.MissAlignment.Enabled ? x.MissApplied : (bool?)null
            },
            // The half-tomograms are an extra output, which StageCurrent asks for while denoising is on.
            "reconstruct" => new { r.PixelSizeAngstrom, r.NormalizeTilts, r.InvertContrast, r.OnlyFullySampledVoxels },
            "thumbnail" => new { SlabThumbnailPx, SlabAngstrom },
            "denoise" => new { TomoDenoising.WindowSize, Architecture = DenoiserArchitecture, SlabThumbnailPx, SlabAngstrom },
            // The template's fingerprint covers its source, pixel size and flip; every other matching setting that changes its
            // results is the stage's own. The orientation batch only sets how many go to the GPU at once.
            "match" => new
            {
                x.Template, r.PixelSizeAngstrom,
                Matching = s.TemplateMatching with
                {
                    Enabled = true, TemplateSource = null, EmdbEntry = null, TemplatePath = "", TemplateJobId = null, TemplatePort = "", TemplateMapIndex = 0,
                    TemplatePixelSizeAngstrom = null, FlipTemplate = false, BatchOrientations = 0
                }
            },
            // The picks within the bounds, not the matching's key: picks whose scores did not change stay exported.
            "export" => new { Spec = ParticleExportSpec(s), Picks = x.Picks!.WithinKey },
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
    }
    /// <summary>The aligner's own settings; AreTomo 2 needs a thickness, and takes the tomogram's without an expected one.</summary>
    private static object AlignerInputs(WarpTomoSettings s)
    {
        var a = s.Alignment;
        return a.Aligner switch
        {
            WarpTomoAligner.EtomoPatchTracking => new { a.PatchSizeAngstrom },
            WarpTomoAligner.EtomoFiducials => new { a.FiducialDiameterNanometer, a.Fiducials },
            WarpTomoAligner.AreTomo2 => new { ThicknessAngstrom = a.ExpectedThicknessAngstrom ?? TomogramAngstrom(s)?.Z, Patches = LocalPatches(a) },
            WarpTomoAligner.AreTomo3 => new { ThicknessAngstrom = a.ExpectedThicknessAngstrom, Patches = LocalPatches(a) },
            _ => throw new ArgumentOutOfRangeException(nameof(s))
        };
    }
    private static int[] LocalPatches(WarpTomoAlignment a) => a.LocalPatchesX is { } x && a.LocalPatchesY is { } y ? [x, y] : [0, 0];
    /// <summary>The tomogram's physical size: its unbinned pixels at the movies' pixel size; null while either is not set.</summary>
    internal static (decimal X, decimal Y, decimal Z)? TomogramAngstrom(WarpTomoSettings s) =>
        s.Microscope.PixelSizeAngstrom is { } pixel && s.Import is { TomogramXPx: { } x, TomogramYPx: { } y, TomogramZPx: { } z } ? (x * pixel, y * pixel, z * pixel) : null;
    private static float3 ImportDimensions(WarpTomoSettings s) =>
        TomogramAngstrom(s) is var (x, y, z) ? new((float)x, (float)y, (float)z) : throw new InvalidOperationException("The tomogram size is not set.");
    private static decimal MissStackPixel(WarpTomoSettings s) => Math.Max(MissStackMinAngstrom, s.Microscope.TargetPixelSizeAngstrom!.Value);
    /// <summary>
    /// MissAlignment's result is applied while it is on, unless the run failed, or a step did and failed steps revert to
    /// the alignment.
    /// </summary>
    private static bool MissApplied(WarpTomoSettings settings, WarpTomoSeries s) => settings.MissAlignment.Enabled &&
        (s.Miss is not { } m || m.Error.Length == 0 && !(settings.MissAlignment.OnFailedStep == WarpTomoFailedStep.RevertToGlobalAlignment && m.StepsFailed > 0));

    /// <summary>The worker options the series stages' commands take their processing options from.</summary>
    private static OptionsWarp SeriesOptions(WarpTomoSettings s)
    {
        var o = Processing(s, 1, 1).Options();
        var i = s.Import;
        o.Tomo.DimensionsX = i.TomogramXPx!.Value; o.Tomo.DimensionsY = i.TomogramYPx!.Value; o.Tomo.DimensionsZ = i.TomogramZPx!.Value;
        var c = s.SeriesCtf;
        o.CTF.Window = c.WindowPx; o.CTF.RangeMin = c.LowResolutionAngstrom; o.CTF.RangeMax = c.HighResolutionAngstrom;
        o.CTF.ZMin = c.DefocusMinMicrometer; o.CTF.ZMax = c.DefocusMaxMicrometer; o.CTF.FitThickness = false;
        var r = s.Reconstruction;
        o.Tasks.TomoFullReconstructPixel = r.PixelSizeAngstrom; o.Tasks.TomoFullReconstructDoDeconv = false;
        o.Tasks.InputInvert = r.InvertContrast; o.Tasks.InputNormalize = r.NormalizeTilts; o.Tasks.TomoFullReconstructOnlyFullVoxels = r.OnlyFullySampledVoxels;
        o.Tasks.TomoFullReconstructPrepareDenoising = s.Denoising.Enabled;
        o.Tasks.TomoFullReconstructDenoisingFrames = s.Denoising.Enabled && r.HalvesFrom == WarpTomoHalves.Frames;
        o.Tasks.TomoFullReconstructDenoisingTilts = s.Denoising.Enabled && r.HalvesFrom == WarpTomoHalves.Tilts;
        return o;
    }
    private static ProcessingOptionsTomoStack StackOptions(WarpTomoSettings s, OptionsWarp o)
    {
        var stack = (ProcessingOptionsTomoStack)o.FillTomoProcessingBase(new ProcessingOptionsTomoStack());
        stack.ApplyMask = false; stack.CreateThumbnails = true;
        stack.BinTimes = (decimal)Math.Log2((double)(s.Alignment.AlignmentPixelSizeAngstrom / s.Microscope.PixelSizeAngstrom!.Value));
        return stack;
    }
    private static ProcessingOptionsTomoFullReconstruction ReconstructionOptions(OptionsWarp o)
    {
        var r = o.GetProcessingTomoFullReconstruction(); r.OverwriteFiles = true; return r;
    }
    private static NamedSerializableObject AlignCommand(string path, WarpTomoSettings s, OptionsWarp o, SeriesKeyInputs x)
    {
        var a = s.Alignment; var stack = StackOptions(s, o);
        decimal axis = (decimal)(x.FixedAxisDegrees ?? x.SearchFromDegrees); bool search = x.FixedAxisDegrees is null;
        int AlignZ(decimal? thicknessAngstrom) => thicknessAngstrom is { } t ? (int)Math.Round(t / stack.BinnedPixelSizeMean) : 0;
        switch (a.Aligner)
        {
            case WarpTomoAligner.EtomoPatchTracking:
                var patch = (ProcessingOptionsTomoEtomoPatch)o.FillTomoProcessingBase(new ProcessingOptionsTomoEtomoPatch());
                patch.AxisAngle = axis; patch.DoPatchTracking = true; patch.DoTiltAlign = true; patch.DoAxisAngleSearch = search;
                patch.TiltStackAngPix = a.AlignmentPixelSizeAngstrom; patch.PatchSizeAngstroms = a.PatchSizeAngstrom;
                return WorkerCommands.TomoEtomoPatchTrack(path, patch);
            case WarpTomoAligner.EtomoFiducials:
                var fiducials = (ProcessingOptionsTomoEtomoFiducials)o.FillTomoProcessingBase(new ProcessingOptionsTomoEtomoFiducials());
                fiducials.AxisAngle = axis; fiducials.DoFiducialTracking = true; fiducials.FiducialSizeNanometers = a.FiducialDiameterNanometer;
                fiducials.DoTiltAlign = true; fiducials.DoAxisAngleSearch = search; fiducials.TiltStackAngPix = a.AlignmentPixelSizeAngstrom; fiducials.TargetNBeads = a.Fiducials;
                return WorkerCommands.TomoEtomoFiducials(path, fiducials);
            case WarpTomoAligner.AreTomo2:
                var aretomo = (ProcessingOptionsTomoAretomo)o.FillTomoProcessingBase(new ProcessingOptionsTomoAretomo());
                aretomo.Executable = AreTomo2Executable; aretomo.AlignZ = AlignZ(a.ExpectedThicknessAngstrom ?? TomogramAngstrom(s)?.Z);
                aretomo.NPatchesXY = LocalPatches(a); aretomo.AxisAngle = axis; aretomo.DoAxisSearch = search;
                return WorkerCommands.TomoAretomo(path, aretomo);
            case WarpTomoAligner.AreTomo3:
                var aretomo3 = (ProcessingOptionsTomoAretomo3)o.FillTomoProcessingBase(new ProcessingOptionsTomoAretomo3());
                // An AlignZ of 0 lets AreTomo 3 measure the thickness.
                aretomo3.Executable = AreTomo3Executable; aretomo3.AlignZ = AlignZ(a.ExpectedThicknessAngstrom);
                aretomo3.AtPatch = LocalPatches(a); aretomo3.AxisAngle = axis; aretomo3.DoAxisSearch = search;
                return WorkerCommands.TomoAretomo3(path, aretomo3);
            default: throw new ArgumentOutOfRangeException(nameof(s));
        }
    }

    /// <summary>Where a series' metadata is, as Warp opens it: the .tomostar's name in the series folder, its XML beside it.</summary>
    private string SeriesPath(string name) => Path.Combine(SeriesDirectory, name + ".tomostar");
    private string SeriesXml(string name) => Path.Combine(SeriesDirectory, name + ".xml");
    /// <summary>The series' metadata as the stage left it, opened as a series by its .tomostar name.</summary>
    private string SnapshotPath(string name, string stage) => Path.Combine(SeriesDirectory, "stages", $"{name}.{stage}.xml");
    /// <summary>IMOD tiltalign's log of the series' collected alignment; an AreTomo alignment leaves none.</summary>
    private string AlignLogPath(string name) => Path.Combine(SeriesDirectory, "stages", $"{name}.align.log");
    /// <summary>The MissAlignment result collected with the series' current MissAlignment outcome.</summary>
    private string MissKeptPath(string name) => Path.Combine(SeriesDirectory, "stages", $"{name}.miss.json");
    /// <summary>The power spectra of the series' collected CTF fit, where Warp looks for those of its snapshot.</summary>
    private string CtfSpectrumPath(string name) => Path.Combine(SeriesDirectory, "stages", Movie.PowerSpectrumDirName, $"{name}.ctf.mrc");
    /// <summary>Copies <paramref name="source"/> to <paramref name="target"/> whole, or deletes the target when there is no source.</summary>
    private static void KeepCopy(string source, string target)
    {
        if (!File.Exists(source)) { DeleteFile(target); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + ".writing";
        File.Copy(source, temporary, true); File.Move(temporary, target, true);
    }
    /// <summary>
    /// Outside the lock: the per-tilt results of the series' collected alignment, with the thumbnails its stack made,
    /// MissAlignment and tilt-series CTF fit, the latter with the power spectra kept beside its snapshot.
    /// </summary>
    public WarpTomoSeriesEvidence SeriesEvidence(string name)
    {
        string ctf = SnapshotPath(name, "ctf");
        var tilts = _evidence.Ctf(ctf, SeriesDirectory);
        var (aligned, residualError) = _evidence.Alignment(SnapshotPath(name, "stack"), SnapshotPath(name, "align"), AlignLogPath(name), SeriesDirectory);
        string aligner = AlignerDirectory(name);
        var images = aligned == null ? null
            : _evidence.TiltImages(aligned, Path.Combine(aligner, name + ".st"), movie => Path.Combine(aligner, TiltSeries.TiltStackThumbnailDirName, global::Warp.Tools.Helper.PathToName(movie) + ".png"));
        return new(aligned, _evidence.Miss(MissKeptPath(name)), tilts, tilts != null && File.Exists(CtfSpectrumPath(name)) ? ctf : null, residualError, AlignedImages: images);
    }

    /// <summary>A tomogram's size and pixel size from its header, outside the lock; null when the file is not there, and the read's exception when its header can't be read.</summary>
    public WarpTomoVolume Volume(string path) => string.IsNullOrEmpty(path) ? null : _evidence.Volume(path);

    private readonly WarpTomoEvidenceReader _evidence = new();

    private void SaveSnapshot(string name, string stage)
    {
        string snapshot = SnapshotPath(name, stage), temporary = snapshot + ".writing";
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        File.Copy(SeriesXml(name), temporary, true); File.Move(temporary, snapshot, true);
    }
    /// <summary>The snapshot a batch starting with <paramref name="stage"/> starts from; null for one that reads no metadata it changes.</summary>
    private static string StartsFrom(string stage, bool missApplied) => stage switch
    {
        "stack" => "import", "align" => "stack", "miss" => "align", "ctf" => missApplied ? "miss" : "align", "reconstruct" => "ctf", _ => null
    };
    /// <summary>
    /// The worker lane each series stage runs on, and the stages that share a task: a batch is the leading pending stages
    /// of one group. Template matching and particle export are tasks of their own.
    /// </summary>
    private static (string Lane, int Group) StageLane(string stage) => stage switch
    {
        "stack" or "align" => (Live, 0), "miss" => (Heavy, 1), "denoise" => (Denoiser, 3), "match" => (Heavy, 4), "export" => (Live, 5), _ => (Live, 2)
    };
    /// <summary>The lane a stage runs on: a tilt's (<see cref="TiltStages"/>) on Live; "" for the import, which the session makes itself.</summary>
    internal static string RunsOn(string stage, bool tilts = false) => tilts ? Live : stage == "import" ? "" : StageLane(stage).Lane;
    /// <summary>The lane of denoiser training.</summary>
    private const string TrainingLane = Denoiser;
    /// <summary>
    /// What <paramref name="lane"/> runs with <paramref name="settings"/>, as its workers' popover lists it: the steps of
    /// its stages that are on, in pipeline order, then the denoiser training it makes.
    /// </summary>
    public static string LaneRuns(WarpTomoSettings settings, string lane)
    {
        var on = SeriesChain(settings).Order;
        var steps = Steps.Where(step => step.Key == "tilts" ? RunsOn("", tilts: true) == lane : step.Stages.Any(stage => on.Contains(stage) && RunsOn(stage) == lane))
            .Select(step => step.Name).ToList();
        if (lane == TrainingLane && settings.Denoising.Enabled) steps.Add(TaskName("training"));
        return string.Join(", ", steps);
    }
    /// <summary>Under the lock: the tasks a lane holds at once, two per worker process and one more, at least 4.</summary>
    private int LaneCapacity(string lane) => Math.Max(4, 2 * (WorkerProcesses?.Invoke(lane) ?? 0) + 1);
    /// <summary>
    /// Under the lock: the series tasks a lane has room for. Template matching and particle export take only the room
    /// left over from them (<see cref="LowPriorityRoom"/>), so a series stage is issued whenever it is due.
    /// </summary>
    private int SeriesRoom(string lane) => LaneCapacity(lane) - _dispatchers[lane].InFlight.Values.Count(t => t is SeriesTask);
    /// <summary>
    /// Under the lock: the template matchings or particle exports a lane has room for: its series tasks' room once every
    /// series waiting for a stage on it has a place, less the matchings and exports it holds. They count against the
    /// lane's capacity, but series tasks are issued past them.
    /// </summary>
    private int LowPriorityRoom(string lane)
    {
        int waiting = _series.Count(s => s.State == WarpTomoSeriesState.Imported && s.ActiveStage.Length == 0 && s.PendingStages.Length > 0 && StageLane(s.PendingStages[0]).Lane == lane);
        return SeriesRoom(lane) - waiting - _dispatchers[lane].InFlight.Values.Count(t => t is MatchTask or ExportTask);
    }
    private string MissConfigDirectory => Path.Combine(Identity.SessionDirectory, "missalignment");
    /// <summary>One file per configuration, so a task waiting for a worker keeps the one it was issued with.</summary>
    private string MissConfigPath(string config) => Path.Combine(MissConfigDirectory, $"infer-{StageKey.Fingerprint(config):x16}.yaml");
    private string MissResultPath(string name) => Path.Combine(SeriesDirectory, "missalignment-results", name + ".json");
    private string HandName(int generation, ulong inputs) => Path.Combine(Identity.SessionDirectory, "checkpoint", $"defocus-handedness-{generation}-{inputs:x16}");
    private string HandOutputPath(int generation, ulong inputs) => HandName(generation, inputs) + ".json";
    /// <summary>
    /// The inference configuration for MissAlignment's general models, with the schedule they were trained for (8 steps:
    /// anchoring at 3× and 2× downsampling, 2 global, 4 local) whose local steps fit the user's warp grid. The working
    /// folder each run passes overrides the data directory.
    /// </summary>
    internal static string MissConfig(WarpTomoMissAlignment m, string dataDirectory)
    {
        static Dictionary<string, object> Step(int downsample, object alignment) => new() { ["downsample"] = downsample, ["alignment"] = alignment };
        object[] schedule = [Step(3, "anchoring"), Step(2, "anchoring"), Step(1, "global"), Step(1, "global"), .. Enumerable.Range(0, 4).Select(_ => Step(1, new[] { m.WarpGridX, m.WarpGridY }))];
        return YamlSerializer.SerializeToString(new Dictionary<string, object>
        {
            ["general"] = new Dictionary<string, object> { ["data_directory"] = dataDirectory, ["apply_ctf"] = false, ["seed"] = 123, ["iteration_settings"] = schedule },
            ["tilt_series_alignment"] = new Dictionary<string, object> { ["batch_size"] = m.PatchBatch }
        });
    }
    /// <summary>
    /// Deletes what the aligners left in a series' tilt-stack folder, everything but the stack, its tilt angles and its
    /// thumbnails, so that the alignment imported next is the one just made.
    /// </summary>
    /// <summary>The series' tilt-stack folder, where the aligner works.</summary>
    private string AlignerDirectory(string name) => Path.Combine(SeriesDirectory, TiltSeries.TiltStackDirName, name);
    private void DeleteAlignerFiles(string name)
    {
        string directory = AlignerDirectory(name);
        if (!Directory.Exists(directory)) return;
        var keep = new HashSet<string>(StringComparer.Ordinal) { name + ".st", name + ".rawtlt", TiltSeries.TiltStackThumbnailDirName };
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            if (!keep.Contains(entry.Name)) { if (entry is DirectoryInfo folder) folder.Delete(true); else entry.Delete(); }
    }
    private static void DeleteFile(string path) { if (File.Exists(path)) File.Delete(path); }

    /// <summary>
    /// A batch to issue; one that denoises takes denoiser version <see cref="Model"/> from <see cref="ModelFile"/>.
    /// <see cref="Discard"/> are the files no longer named by the series, deleted before it is issued.
    /// </summary>
    private sealed record SeriesPlan(WarpTomoSeries Series, string Lane, string[] Stages, ulong ImportKey, IReadOnlyDictionary<string, ulong> Keys, SeriesKeyInputs Inputs,
        int Model, string ModelFile, bool Redenoise, string[] Discard);

    /// <summary>
    /// Issues the next batch of each imported series with pending stages, oldest import first, while its lane has room;
    /// and makes the checkpoint's defocus handedness estimate once it is due. A batch's stages and those made from them are
    /// forgotten as it is planned, since outside the lock its metadata is put back to its input's snapshot and the
    /// files its stages make are deleted, so that only the batch's own results are taken. A snapshot that is gone or
    /// unreadable makes that stage and those after it anew; a file-system error is tried again later. Re-denoising with
    /// a newer denoiser version comes last on its lane: it is issued only while no series waits for its first denoising,
    /// one per Denoiser worker. A denoised tomogram is kept until one made with another version replaces it.
    /// </summary>
    private void IssueSeriesTasks(CancellationToken token)
    {
        var plans = new List<SeriesPlan>(); (ulong Inputs, string[] Members)? hand = null; (WarpTomoSeries Series, ulong ImportKey)[] handMembers = []; int generation = 0; WarpTomoSettings settings;
        lock (_sync)
        {
            settings = Settings; var chain = SeriesChain(settings);
            decimal? pixel = null;
            decimal Pixel() => pixel ??= ReconstructionOptions(SeriesOptions(settings)).BinnedPixelSizeMean;
            var room = Lanes.ToDictionary(l => l.Name, l => SeriesRoom(l.Name));
            var candidates = _series.Where(s => s.State == WarpTomoSeriesState.Imported && s.ActiveStage.Length == 0 && s.PendingStages.Length > 0)
                .Select(s => (Series: s, Redenoise: s.PendingStages[0] == "denoise" && Redenoising(s, settings))).OrderBy(c => c.Redenoise).ThenBy(c => c.Series.ImportedAt).ToArray();
            var denoising = _dispatchers[RunsOn("denoise")].InFlight.Values.OfType<SeriesTask>().Where(t => t.Model > 0).ToArray();
            int redenoiseRoom = denoising.Any(t => !t.Redenoise) || candidates.Any(c => c.Series.PendingStages[0] == "denoise" && !c.Redenoise) ? 0
                : Math.Max(1, WorkerProcesses?.Invoke(Denoiser) ?? 0) - denoising.Count(t => t.Redenoise);
            foreach (var (s, redenoise) in candidates)
            {
                var (lane, group) = StageLane(s.PendingStages[0]);
                if (room[lane] <= 0 || redenoise && redenoiseRoom <= 0) continue;
                room[lane]--; if (redenoise) redenoiseRoom--;
                string[] stages = s.PendingStages.TakeWhile(stage => StageLane(stage).Group == group).ToArray();
                bool denoise = stages.Contains("denoise");
                var discard = new List<string>();
                // A reconstruction made anew leaves the denoised tomogram of the old one behind; a denoising writes its
                // version's files anew, which a stopped attempt may have left.
                if (stages.Contains("reconstruct")) { discard.AddRange(new[] { s.DenoisedTomogramPath, s.DenoisedThumbnailPath }.Where(p => p.Length > 0)); ForgetDenoised(s); }
                if (denoise)
                {
                    var (tomogram, thumbnail) = DenoisedPaths(s.Name, Pixel(), _models.Version);
                    discard.AddRange([tomogram, thumbnail]);
                    if (s.DenoisedTomogramPath == tomogram) ForgetDenoised(s);
                }
                plans.Add(new(s, lane, stages, s.Completed["import"], new Dictionary<string, ulong>(s.StageKeys), _keyInputs[s],
                    denoise ? _models.Version : 0, denoise ? _models.CurrentFile : "", redenoise, [.. discard]));
                // A re-denoising's result is current under its key meanwhile; only its denoiser version is older.
                HashSet<string> redo = redenoise ? [] : chain.Redo(s.Completed, stages.ToHashSet());
                if (redo.Count > 0) { s.Completed = s.Completed.Where(c => !redo.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value); _seriesChanged = true; }
                if (stages.Contains("reconstruct")) { s.TomogramPath = ""; s.Halves = null; }
                if (stages.Contains("reconstruct") || stages.Contains("thumbnail")) s.ThumbnailPath = "";
            }
            if (_handDue is { } due)
            {
                hand = due; generation = _checkpoint.Generation;
                handMembers = due.Members.Select(name => _series.First(x => x.Name == name)).Select(x => (x, x.Completed["import"])).ToArray();
            }
            if (plans.Count > 0) _seriesViewDirty = true;
        }
        if (plans.Count == 0 && hand == null) return;
        var options = SeriesOptions(settings);
        var missing = new List<(WarpTomoSeries Series, ulong ImportKey, string Stage)>();
        var failed = new List<(SeriesPlan Plan, string Error, bool Transient)>();
        var ready = new List<(SeriesPlan Plan, TaskItem Item, SeriesTask Task)>();
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            var s = plan.Series; string path = SeriesPath(s.Name), stackDirectory = Path.Combine(SeriesDirectory, TiltSeries.TiltStackDirName, s.Name);
            try
            {
                if (StartsFrom(plan.Stages[0], plan.Inputs.MissApplied) is { } from)
                {
                    if (!File.Exists(SnapshotPath(s.Name, from))) { missing.Add((s, plan.ImportKey, from)); continue; }
                    File.Copy(SnapshotPath(s.Name, from), SeriesXml(s.Name), true);
                    TiltSeries series;
                    // Metadata that cannot be read makes Warp look for the series' tilts in the .tomostar, which it has none of.
                    try { series = new TiltSeries(path); series.ThrowIfMetaUnreadable(); }
                    catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException) { missing.Add((s, plan.ImportKey, from)); continue; }
                    if (plan.Stages.Contains("miss") || plan.Stages.Contains("ctf"))
                    {
                        // MissAlignment, the CTF fit and everything after them take the defocus handedness from the metadata.
                        series.AreAnglesInverted = plan.Inputs.Flipped!.Value;
                        series.SaveMeta();
                    }
                }
                var recon = ReconstructionOptions(options);
                decimal pixel = recon.BinnedPixelSizeMean;
                string[] halves = [Path.Combine(SeriesDirectory, TiltSeries.ToReconstructionOddPath(s.Name, pixel)), Path.Combine(SeriesDirectory, TiltSeries.ToReconstructionEvenPath(s.Name, pixel))];
                var (denoised, denoisedThumbnail) = plan.Model > 0 ? DenoisedPaths(s.Name, pixel, plan.Model) : ("", "");
                var outputs = new SeriesOutputs(MissResultPath(s.Name), Path.Combine(SeriesDirectory, TiltSeries.ToReconstructionTomogramPath(s.Name, pixel)),
                    recon.PrepareDenoising ? halves : [], Path.Combine(SeriesDirectory, TiltSeries.ToReconstructionSlabThumbnailPath(s.Name, pixel)), denoised, denoisedThumbnail);
                if (plan.Stages.Contains("stack")) { if (Directory.Exists(stackDirectory)) Directory.Delete(stackDirectory, true); }
                else if (plan.Stages[0] == "align") DeleteAlignerFiles(s.Name);
                if (plan.Stages.Contains("miss")) DeleteFile(outputs.MissResult);
                if (plan.Stages.Contains("reconstruct")) foreach (string file in halves.Append(outputs.Tomogram)) DeleteFile(file);
                if (plan.Stages.Contains("reconstruct") || plan.Stages.Contains("thumbnail")) DeleteFile(outputs.Thumbnail);
                foreach (string file in plan.Discard) DeleteFile(file);
                string missConfig = "";
                if (plan.Stages.Contains("miss"))
                {
                    string config = MissConfig(settings.MissAlignment, MissConfigDirectory); missConfig = MissConfigPath(config);
                    if (!File.Exists(missConfig))
                    {
                        Directory.CreateDirectory(MissConfigDirectory);
                        File.WriteAllText(missConfig + ".writing", config); File.Move(missConfig + ".writing", missConfig, true);
                    }
                }
                int slabVoxels = Math.Max(1, (int)Math.Round(SlabAngstrom / settings.Reconstruction.PixelSizeAngstrom));
                var commands = new List<NamedSerializableObject>(); var stages = new List<TaskStage>();
                foreach (string stage in plan.Stages)
                {
                    NamedSerializableObject[] made = stage switch
                    {
                        "stack" => [WorkerCommands.TomoStack(path, StackOptions(settings, options))],
                        "align" => [AlignCommand(path, settings, options, plan.Inputs)],
                        "miss" => [WorkerCommands.TomoMissAlignment(path, MissAlignmentExecutable, missConfig, MissStackPixel(settings), ImportDimensions(settings), outputs.MissResult)],
                        "ctf" => [WorkerCommands.TomoProcessCTF(path, options.GetProcessingMovieCTF())],
                        "reconstruct" => [WorkerCommands.TomoReconstruct(path, recon)],
                        "thumbnail" => [WorkerCommands.TomoSlabThumbnail(outputs.Tomogram, outputs.Thumbnail, SlabThumbnailPx, slabVoxels)],
                        "denoise" => [WorkerCommands.TomoDenoise(path, new ProcessingOptionsTomoDenoise { PixelSize = pixel }, outputs.DenoisedTomogram),
                                      WorkerCommands.TomoSlabThumbnail(outputs.DenoisedTomogram, outputs.DenoisedThumbnail, SlabThumbnailPx, slabVoxels)],
                        _ => throw new InvalidOperationException("Unknown series stage " + stage)
                    };
                    commands.AddRange(made);
                    commands.Add(WorkerCommands.WaitAsyncTasks());
                    stages.Add(new(stage, plan.Keys[stage], commands.Count));
                }
                var item = new TaskItem
                {
                    TaskId = $"{_runId}-{s.Name}-{plan.Stages[0]}-{Guid.NewGuid():N}", Stage = plan.Stages[0], RequiresGpu = true, Main = [.. commands], MaxRuntimeSeconds = SeriesTaskSeconds,
                    // MissAlignment holds the series' later stages back; template matching, beside them, is claimed after it.
                    Priority = plan.Stages.Contains("miss"),
                    // Workers keep a loaded denoiser for the tasks after it that load the same one.
                    Init = plan.Model > 0 ? [WorkerCommands.LoadTomoDenoiser(plan.ModelFile, new int3(TomoDenoising.WindowSize), TomoDenoising.BatchSize, DenoiserArchitecture)] : []
                };
                item.ComputeInitFingerprint();
                ready.Add((plan, item, new(s, [.. stages], plan.ImportKey, outputs, settings, plan.Model, plan.ModelFile, plan.Redenoise)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add((plan, "The series' files could not be prepared: " + ex.Message, true)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed.Add((plan, ex.Message, false)); }
        }
        DefocusHandEstimate handEstimate = null; string handError = null;
        if (hand is { } h)
        {
            string output = HandOutputPath(generation, h.Inputs), inputs = HandName(generation, h.Inputs);
            try
            {
                // Each member's alignment as it was made, whatever its later stages wrote since, under the member's own name,
                // which the estimate takes as the series'.
                if (Directory.Exists(inputs)) Directory.Delete(inputs, true);
                Directory.CreateDirectory(inputs); DeleteFile(output);
                var members = new List<string>();
                foreach (var (member, importKey) in handMembers)
                {
                    if (!File.Exists(SnapshotPath(member.Name, "align"))) { missing.Add((member, importKey, "align")); continue; }
                    File.Copy(SnapshotPath(member.Name, "align"), Path.Combine(inputs, member.Name + ".xml"));
                    members.Add(Path.Combine(inputs, member.Name + ".tomostar"));
                }
                if (members.Count == h.Members.Length)
                {
                    var volume = ImportDimensions(settings); var measure = MeasureDefocusHand;
                    handEstimate = DefocusHandEstimate.FromSeriesFiles(members, Identity.SpaceDirectory, (series, movies) => measure(series, movies, volume));
                    handEstimate.Save(output);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { handEstimate = null; _logger.Warning(ex, "Warp Tomo could not read the defocus handedness estimate's inputs"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { handEstimate = null; handError = "The defocus handedness estimate failed: " + ex.Message; }
        }
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            DateTime now = Clock();
            foreach (var (s, importKey, stage) in missing)
                if (ImportCurrent(s, importKey)) RedoFrom(s, stage);
            foreach (var (plan, error, transient) in failed)
            {
                var s = plan.Series; string stage = plan.Stages[0];
                if (!ImportCurrent(s, plan.ImportKey) || !s.StageKeys.TryGetValue(stage, out ulong key) || key != plan.Keys[stage]) continue;
                s.StageFailure = new(stage, key, error, transient ? now + StageRetryInterval : null, stage == "denoise" ? plan.Model : 0);
                _logger.Warning("Warp Tomo series {Series}: {Stage} could not be issued: {Error}", s.Name, stage, error);
                _seriesChanged = true;
            }
            foreach (var (plan, item, task) in ready)
            {
                var s = plan.Series;
                if (!ImportCurrent(s, plan.ImportKey) || s.ActiveStage.Length > 0 || !plan.Stages.All(stage => s.StageKeys.TryGetValue(stage, out ulong key) && key == plan.Keys[stage])
                    || plan.Model > 0 && (plan.Model != _models.Version || plan.ModelFile != _models.CurrentFile)) continue;
                _dispatchers[plan.Lane].Enqueue(item, task);
                s.ActiveStage = string.Join(" → ", plan.Stages.Select(StageName).Distinct());
            }
            if ((handEstimate != null || handError != null) && hand is { } made && _handDue is { } due && due.Inputs == made.Inputs && _checkpoint.Generation == generation)
                ApplyHandedness(made.Inputs, made.Members, handEstimate, handError);
            DecideSeries(now);
        }
    }

    /// <summary>
    /// What the session read of one finished stage of a series task; a stage with <see cref="Error"/> failed, and a
    /// <see cref="Transient"/> failure is made again after <see cref="StageRetryInterval"/>; one whose output was not there
    /// (<see cref="Missing"/>) is read again for a while first (<see cref="LookAgainLater"/>). A denoising whose denoiser
    /// version's file is gone (<see cref="ModelGone"/>) waits for the next version instead.
    /// </summary>
    internal sealed record StageOutcome(TaskStage Stage, string Error, bool Transient = false, double? AxisDegrees = null, string AxisProblem = "", WarpTomoMissOutcome Miss = null,
        bool ModelGone = false, double? CtfResolutionAngstrom = null, double? DefocusMicrometer = null, double? ResidualNanometer = null, bool Missing = false)
    {
        /// <summary>The stage failed: a MissAlignment error is a result done with a warning, and a gone model waits for the next version.</summary>
        public bool Failed => Error != null && !ModelGone;
    }

    /// <summary>
    /// Collects the series and checkpoint tasks workers finished: what each stage left is read and checked outside the
    /// lock (the alignment imported into the metadata, each stage's snapshot kept), then recorded under the key it was
    /// issued with, unless the series was imported anew meanwhile. A failed stage is kept with its key and holds the
    /// stages after it. MissAlignment's own failure (the tool exited with an error, or left no usable refinement) is
    /// its result: done with a warning, and the series goes on from its alignment.
    /// </summary>
    private void CollectSeriesTasks(CancellationToken token)
    {
        foreach (var dispatcher in _dispatchers.Values)
        {
            KeyValuePair<string, LaneTask>[] pending;
            lock (_sync) pending = dispatcher.InFlight.Where(p => p.Value is SeriesTask or TrainTask or MatchTask or ExportTask && DueForCollection(p.Key)).ToArray();
            foreach (var (id, task, success, record, unreadable, recordFile) in dispatcher.Collect(pending, 16, token))
            {
                bool current; int taken = 0;
                lock (_sync)
                {
                    if (!dispatcher.InFlight.ContainsKey(id)) continue;
                    if (task is SeriesTask st) taken = TakenStages(st);
                    current = !_redone.ContainsKey(task) && task switch
                    {
                        SeriesTask => taken > 0,
                        MatchTask mt => ImportCurrent(mt.Series, mt.ImportKey),
                        ExportTask et => ImportCurrent(et.Series, et.ImportKey),
                        _ => true
                    };
                }
                int finished = success ? int.MaxValue : record?.CompletedCommands ?? 0;
                string error = success ? null : unreadable != null ? "The worker's record of the failed task cannot be read: " + unreadable.Message : record?.Error ?? "Worker task exhausted retries.";
                List<StageOutcome> outcomes = null; MatchOutcome match = null; ExportOutcome export = null;
                if (task is SeriesTask series) outcomes = ReadSeriesStages(series, taken, finished, error);
                if (current && task is MatchTask matching) match = ReadMatch(matching, error);
                if (current && task is ExportTask exporting) export = ReadExport(exporting, error);
                lock (_sync) if (LookAgainLater(id, outcomes?.LastOrDefault()?.Missing == true || match?.Missing == true || export?.Missing == true)) continue;
                // A denoising left out names none of its version's files; one that failed may have left part of them, and
                // an older version's stay.
                if (task is SeriesTask { Model: > 0 } stale && Array.FindIndex(stale.Stages, x => x.Stage == "denoise") >= taken) DeleteDenoised(stale);
                if (task is SeriesTask failing && outcomes.LastOrDefault() is { Error: not null, Stage.Stage: "denoise" }) DeleteDenoised(failing);
                bool transient = false;
                if (task is TrainTask train)
                {
                    if (error == null && !File.Exists(train.Output)) error = "Training finished without its model file.";
                    transient = success ? error != null : TransientTrainingFailure(record?.Error, unreadable != null);
                }
                lock (_sync)
                {
                    try
                    {
                        bool redone = _redone.ContainsKey(task);
                        if (task is SeriesTask st) ApplySeriesStages(st, outcomes);
                        else if (task is TrainTask t) TakeTraining(t, error, transient);
                        else if (task is MatchTask m) ApplyMatch(m, redone ? null : match);
                        else if (task is ExportTask e) ApplyExport(e, redone ? null : export);
                    }
                    finally
                    {
                        CloseRun(id, CollectedOutcome(current && !_redone.ContainsKey(task), task switch
                        {
                            SeriesTask st => outcomes?.Take(TakenStages(st)).Select(o => o.Failed) ?? [],
                            MatchTask => [match?.Error != null],
                            ExportTask => [export?.Error != null],
                            _ => []
                        }), Clock());
                        dispatcher.Remove(id); _redone.Remove(task); _stateFile.DeleteAfterSave(recordFile);
                        if (success) _stateFile.DeleteAfterSave(dispatcher.LogFile(id));
                        _models.Release(); _seriesChanged = true; DecideSeries(Clock());
                    }
                }
            }
        }
    }

    /// <summary>
    /// Outside the lock: checks and takes in each of the task's first <paramref name="taken"/> stages it finished, in
    /// order, up to the first that failed. A file-system error is transient; a result the worker did not leave is missing.
    /// </summary>
    private List<StageOutcome> ReadSeriesStages(SeriesTask task, int taken, int finished, string error)
    {
        var outcomes = new List<StageOutcome>(); string name = task.Series.Name, path = SeriesPath(name);
        static OutputMissingException NotWritten(string what) => new("The worker did not write " + what + ".");
        foreach (var stage in task.Stages.Take(taken))
        {
            if (stage.End > finished) { outcomes.Add(new(stage, error, ModelGone: stage.Stage == "denoise" && ModelGone(task, error))); break; }
            try
            {
                switch (stage.Stage)
                {
                    case "stack":
                        if (!File.Exists(new TiltSeries(path).TiltStackPath)) throw NotWritten("the tilt stack");
                        SaveSnapshot(name, "stack"); outcomes.Add(new(stage, null)); break;
                    case "align":
                        var (axis, problem) = ImportAlignment(path, task.Settings);
                        // Kept before the aligner's files go.
                        KeepCopy(Path.Combine(AlignerDirectory(name), "align.log"), AlignLogPath(name));
                        double? residual = null;
                        // The alignment stands without its residuals; the Alignment tab says why the log can't be read.
                        try { residual = File.Exists(AlignLogPath(name)) ? TiltAlignLog.Parse(File.ReadLines(AlignLogPath(name))).MeanResidualNanometer : null; }
                        catch (InvalidDataException ex) { _logger.Warning(ex, "Warp Tomo could not read the residuals of {Series} from tiltalign's log", name); }
                        SaveSnapshot(name, "align");
                        if (task.Settings.Alignment.DeleteIntermediateFiles)
                            try { DeleteAlignerFiles(name); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not delete the aligner's files of {Series}", name); }
                        outcomes.Add(new(stage, null, AxisDegrees: axis, AxisProblem: problem ?? "", ResidualNanometer: residual)); break;
                    case "miss":
                        if (!File.Exists(task.Outputs.MissResult)) throw NotWritten("MissAlignment's result");
                        var result = MissAlignmentResult.Load(task.Outputs.MissResult) ?? throw new InvalidDataException("MissAlignment's result is empty.");
                        var miss = new WarpTomoMissOutcome(result.StepsTotal, result.StepsFailed, result.FailedSteps, result.MedianCorrectionAngstrom, result.Error ?? "", task.Settings.MissAlignment);
                        // A run with failed steps still refined the series and is kept; one the tool failed left it unchanged.
                        if (miss.Error.Length == 0) { KeepCopy(task.Outputs.MissResult, MissKeptPath(name)); SaveSnapshot(name, "miss"); }
                        else DeleteFile(MissKeptPath(name));
                        outcomes.Add(new(stage, null, Miss: miss)); break;
                    case "ctf":
                        var series = new TiltSeries(path); series.ThrowIfMetaUnreadable();
                        if (series.OptionsCTF == null) throw NotWritten("the tilt-series CTF");
                        KeepCopy(series.PowerSpectrumPath, CtfSpectrumPath(name));
                        SaveSnapshot(name, "ctf");
                        var (resolution, defocus) = CtfReadings(series);
                        outcomes.Add(new(stage, null, CtfResolutionAngstrom: resolution, DefocusMicrometer: defocus)); break;
                    case "reconstruct":
                        if (!File.Exists(task.Outputs.Tomogram)) throw NotWritten("the tomogram");
                        if (task.Outputs.Halves.FirstOrDefault(h => !File.Exists(h)) is { } half) throw NotWritten("the half-tomogram " + Path.GetFileName(half));
                        outcomes.Add(new(stage, null)); break;
                    case "thumbnail":
                        if (!File.Exists(task.Outputs.Thumbnail)) throw NotWritten("the slab thumbnail");
                        outcomes.Add(new(stage, null)); break;
                    case "denoise":
                        if (!File.Exists(task.Outputs.DenoisedTomogram)) throw NotWritten("the denoised tomogram");
                        if (!File.Exists(task.Outputs.DenoisedThumbnail)) throw NotWritten("the denoised slab thumbnail");
                        outcomes.Add(new(stage, null)); break;
                }
            }
            catch (OutputMissingException ex) { outcomes.Add(new(stage, ex.Message, Missing: true)); break; }
            catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException) { outcomes.Add(new(stage, ex.Message, Transient: true)); break; }
            catch (Exception ex) when (ex is not OperationCanceledException) { outcomes.Add(new(stage, ex.Message)); break; }
        }
        return outcomes;
    }
    /// <summary>A finished task's output that is not there.</summary>
    private sealed class OutputMissingException(string message) : Exception(message);
    /// <summary>Outside the lock: deletes the denoised files a series task made with its version.</summary>
    private void DeleteDenoised(SeriesTask task)
    {
        try { DeleteFile(task.Outputs.DenoisedTomogram); DeleteFile(task.Outputs.DenoisedThumbnail); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not delete the denoised files of {Series}", task.Series.Name); }
    }

    /// <summary>
    /// Imports what the aligner left in the tilt-stack folder into the series' metadata, as the alignment commands do
    /// after their tasks, and returns the axis it found. The import reads the detector size from the first tilt's
    /// average, through the data folder relative to the space, so that folder is given in full meanwhile.
    /// </summary>
    private (double? Axis, string Problem) ImportAlignment(string path, WarpTomoSettings settings)
    {
        var series = new TiltSeries(path); series.ThrowIfMetaUnreadable();
        var processing = SeriesOptions(settings); var stack = StackOptions(settings, processing);
        var options = (ProcessingOptionsTomoImportAlignments)processing.FillTomoProcessingBase(new ProcessingOptionsTomoImportAlignments());
        options.MinFOV = settings.Alignment.MinFieldOfViewPercent / 100; options.BinTimes = stack.BinTimes;
        string dataDirectory = series.DataDirectoryName;
        series.DataDirectoryName = Path.GetFullPath(Path.Combine(Identity.SpaceDirectory, series.DataOrProcessingDirectoryName));
        try { series.ImportAlignments(options); }
        finally { series.DataDirectoryName = dataDirectory; }
        series.SaveMeta();
        return TiltAxisConsensus.MemberAxis(series);
    }

    /// <summary>
    /// A tilt-series CTF fit's resolution (Å) and its defocus at the tilt nearest 0° (µm), as the series' metadata holds
    /// them; each null where it holds none.
    /// </summary>
    internal static (double? ResolutionAngstrom, double? DefocusMicrometer) CtfReadings(TiltSeries series)
    {
        double? resolution = series.CTFResolutionEstimate > 0 ? (double)series.CTFResolutionEstimate : null;
        if (series.NTilts == 0 || series.GridCTFDefocus is not { } grid) return (resolution, null);
        int untilted = Enumerable.Range(0, series.NTilts).MinBy(t => Math.Abs(series.Angles[t]));
        float defocus = grid.FlatValues.Length > untilted ? grid.FlatValues[untilted] : float.NaN;
        return (resolution, float.IsFinite(defocus) && defocus != 0 ? defocus : null);
    }
    /// <summary>Under the lock: the series is still the session's, imported under <paramref name="importKey"/>.</summary>
    private bool ImportCurrent(WarpTomoSeries s, ulong importKey) => _series.Contains(s) && s.Completed.TryGetValue("import", out ulong import) && import == importKey;
    /// <summary>
    /// Under the lock: how many of the task's stages, from the first, are still taken when it finishes: none once the
    /// series was imported anew, and up to the first stage made anew since it was issued or under another key now.
    /// </summary>
    private int TakenStages(SeriesTask task)
    {
        if (!ImportCurrent(task.Series, task.ImportKey)) return 0;
        _redone.TryGetValue(task, out var redone);
        int taken = 0;
        foreach (var stage in task.Stages)
        {
            if (redone?.Contains(stage.Stage) == true || !SeriesStageTaken(task, stage, task.Series.StageKeys, Settings)) break;
            taken++;
        }
        return taken;
    }
    /// <summary>A task's stage result is taken under these keys and settings: made under the stage's key, and a reconstruction with the half-tomograms denoising needs.</summary>
    private static bool SeriesStageTaken(SeriesTask task, TaskStage stage, IReadOnlyDictionary<string, ulong> keys, WarpTomoSettings settings) =>
        keys.TryGetValue(stage.Stage, out ulong key) && key == stage.Key
        && (stage.Stage != "reconstruct" || !settings.Denoising.Enabled || task.Settings.Denoising.Enabled && task.Settings.Reconstruction.HalvesFrom == settings.Reconstruction.HalvesFrom);

    /// <summary>Under the lock: records what a series task made of its stages still taken (<see cref="TakenStages"/>).</summary>
    private void ApplySeriesStages(SeriesTask task, List<StageOutcome> outcomes)
    {
        var s = task.Series; s.ActiveStage = ""; _seriesViewDirty = true;
        int taken = TakenStages(task);
        if (outcomes == null || taken == 0) return;
        var completed = new Dictionary<string, ulong>(s.Completed); DateTime now = Clock();
        foreach (var outcome in outcomes.Take(taken))
        {
            var stage = outcome.Stage;
            if (outcome.ModelGone) { DropMissingModel(task); break; }
            if (outcome.Failed)
            {
                s.StageFailure = new(stage.Stage, stage.Key, outcome.Error, outcome.Transient ? now + StageRetryInterval : null, stage.Stage == "denoise" ? task.Model : 0);
                _logger.Warning("Warp Tomo series {Series}: {Stage} failed: {Error}", s.Name, stage.Stage, outcome.Error);
                break;
            }
            completed[stage.Stage] = stage.Key;
            if (s.StageFailure?.Stage == stage.Stage) s.StageFailure = null;
            switch (stage.Stage)
            {
                case "align": s.AlignedAt = now; s.AlignedWith = task.Settings.Alignment; s.AlignedAxisDegrees = outcome.AxisDegrees; s.AlignedAxisProblem = outcome.AxisProblem; s.AlignedResidualNanometer = outcome.ResidualNanometer; break;
                case "miss": s.Miss = outcome.Miss; break;
                case "ctf": s.CtfFittedWith = task.Settings.SeriesCtf; s.CtfResolutionAngstrom = outcome.CtfResolutionAngstrom; s.DefocusMicrometer = outcome.DefocusMicrometer; break;
                case "reconstruct":
                    s.TomogramPath = task.Outputs.Tomogram; s.ReconstructedAt = now;
                    s.Halves = task.Settings.Denoising.Enabled ? task.Settings.Reconstruction.HalvesFrom : null; break;
                case "thumbnail": s.ThumbnailPath = task.Outputs.Thumbnail; break;
                case "denoise":
                    // The denoised tomogram it replaces, made with another version, goes once the state no longer names it.
                    foreach (string old in new[] { s.DenoisedTomogramPath, s.DenoisedThumbnailPath })
                        if (old.Length > 0 && old != task.Outputs.DenoisedTomogram && old != task.Outputs.DenoisedThumbnail) _stateFile.DeleteAfterSave(old);
                    s.DenoiseModel = task.Model; s.DenoisedTomogramPath = task.Outputs.DenoisedTomogram; s.DenoisedThumbnailPath = task.Outputs.DenoisedThumbnail; break;
            }
        }
        s.Completed = completed; LastResultAt = now;
    }

    /// <summary>Makes the series' failed stage again with its current inputs.</summary>
    public void RetrySeriesStage(string series, string by = "")
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.StageFailure is not { } failure) throw new InvalidOperationException($"No stage of {series} failed.");
            s.StageFailure = null; RecordSeriesAction(by, $"Retried {StageName(failure.Stage)} of {series}", WarpTomoImpact.None);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
    }

    /// <summary>Runs every failed series stage, template matching and particle export again; how many series it retries.</summary>
    public int RetryFailedSeries(string by = "")
    {
        int retried;
        lock (_sync)
        {
            var failed = _series.Where(s => s.StageFailure != null || s.MatchFailure != null || s.ExportFailure != null).ToArray();
            foreach (var s in failed) { s.StageFailure = null; s.MatchFailure = null; s.ExportFailure = null; }
            retried = failed.Length;
            if (retried == 0) return 0;
            RecordSeriesAction(by, $"Retried the failed stages of {retried:N0} series", WarpTomoImpact.None);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
        return retried;
    }

    /// <summary>Under the lock: takes back the series' waiting tasks; false while a worker holds one.</summary>
    private bool WithdrawSeriesTasks(WarpTomoSeries s)
    {
        foreach (var dispatcher in _dispatchers.Values) dispatcher.Withdraw(t => t is SeriesTask task && task.Series == s);
        if (_dispatchers.Values.Any(d => d.InFlight.Values.Any(t => t is SeriesTask task && task.Series == s))) return false;
        s.ActiveStage = ""; _seriesViewDirty = true;
        return true;
    }

    /// <summary>
    /// Under the lock: forgets what the stages after the import made of a series whose mdoc now lists other files; its
    /// denoised files are pruned at the next start.
    /// </summary>
    private void ClearSeriesResults(WarpTomoSeries s)
    {
        s.AlignedAt = null; s.AlignedWith = null; s.AlignedAxisDegrees = null; s.AlignedAxisProblem = ""; s.AlignedResidualNanometer = null; s.Miss = null; s.StageFailure = null; s.TomogramPath = s.ThumbnailPath = "";
        s.CtfFittedWith = null; s.CtfResolutionAngstrom = s.DefocusMicrometer = null; s.ReconstructedAt = null; s.Halves = null; ForgetDenoised(s); ForgetMatching(s);
    }
    /// <summary>Under the lock: makes the stage whose metadata snapshot is gone or unreadable anew, with the stages made from it.</summary>
    private void RedoFrom(WarpTomoSeries s, string stage)
    {
        var redo = StagesFrom(Settings, stage); redo.IntersectWith(s.Completed.Keys);
        s.Completed = s.Completed.Where(c => !redo.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
        _logger.Warning("Warp Tomo series {Series}: the {Stage} metadata is gone or unreadable; {Redo} are made anew", s.Name, stage, string.Join(", ", redo));
        _seriesChanged = true;
    }
    private static void ForgetDenoised(WarpTomoSeries s) { s.DenoisedTomogramPath = s.DenoisedThumbnailPath = ""; s.DenoiseModel = 0; }
}
