using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Refund.Services.LiveSession;

namespace Refund.Services.WarpTomo;

/// <summary>
/// A Warp Tomo session's settings, one section per Setup page. Values are stored as Setup shows them, with their unit in
/// the name: percentages as percent, distances in Å unless named otherwise. Null means "not set": a required value still
/// missing, or an optional limit that is off.
/// </summary>
public sealed record WarpTomoSettings
{
    public WarpTomoInput Input { get; init; } = new();
    public WarpTomoMicroscope Microscope { get; init; } = new();
    public WarpTomoMotionAndCtf MotionAndCtf { get; init; } = new();
    public WarpTomoCompletion Completion { get; init; } = new();
    public WarpTomoImport Import { get; init; } = new();
    public WarpTomoAlignment Alignment { get; init; } = new();
    public WarpTomoCheckpoint Checkpoint { get; init; } = new();
    public WarpTomoMissAlignment MissAlignment { get; init; } = new();
    public WarpTomoSeriesCtf SeriesCtf { get; init; } = new();
    public WarpTomoReconstruction Reconstruction { get; init; } = new();
    public WarpTomoDenoising Denoising { get; init; } = new();
    public WarpTomoTemplateMatching TemplateMatching { get; init; } = new();
    public WarpTomoParticleExport ParticleExport { get; init; } = new();
}

public sealed record WarpTomoInput
{
    public string MovieFolder { get; init; } = "";
    public string MoviePattern { get; init; } = "*.eer";
    public bool MovieSubfolders { get; init; }
    public decimal MinimumFileSizeMb { get; init; }
    /// <summary>Where the mdocs are; "" is the movie folder.</summary>
    public string MdocFolder { get; init; } = "";
    public string MdocPattern { get; init; } = "*.mdoc";
    public bool MdocSubfolders { get; init; }
    /// <summary>mdocs whose names contain any of these make no series.</summary>
    public string[] SkipMdocsContaining { get; init; } = ["-unsorted", "_unsorted", "-half1"];

    /// <summary>The folder mdocs are listed in.</summary>
    [JsonIgnore] public string MdocDirectory => string.IsNullOrWhiteSpace(MdocFolder) ? MovieFolder : MdocFolder;

    public bool Equals(WarpTomoInput other) => other is not null && MovieFolder == other.MovieFolder && MoviePattern == other.MoviePattern &&
        MovieSubfolders == other.MovieSubfolders && MinimumFileSizeMb == other.MinimumFileSizeMb && MdocFolder == other.MdocFolder &&
        MdocPattern == other.MdocPattern && MdocSubfolders == other.MdocSubfolders &&
        (SkipMdocsContaining ?? []).SequenceEqual(other.SkipMdocsContaining ?? []);
    public override int GetHashCode() => HashCode.Combine(MovieFolder, MoviePattern, MovieSubfolders, MinimumFileSizeMb, MdocFolder, MdocPattern, MdocSubfolders,
        string.Join("\n", SkipMdocsContaining ?? []));
}

public sealed record WarpTomoMicroscope
{
    public bool CorrectGain { get; init; }
    public string GainPath { get; init; } = "";
    public bool CorrectDefects { get; init; }
    public string DefectsPath { get; init; } = "";
    public bool GainFlipX { get; init; }
    public bool GainFlipY { get; init; }
    public bool GainTranspose { get; init; }
    public int EerFrameGroups { get; init; } = 16;
    /// <summary>The movies' pixel size; required before processing starts.</summary>
    public decimal? PixelSizeAngstrom { get; init; }
    /// <summary>The pixel size tilt averages are binned to; null keeps the movies' own.</summary>
    public decimal? BinnedPixelSizeAngstrom { get; init; }
    /// <summary>Exposure of one tilt, e⁻/Å².</summary>
    public decimal DosePerTiltElectronsPerA2 { get; init; } = 2.5m;
    public int VoltageKv { get; init; } = 300;
    public decimal CsMillimeter { get; init; } = 2.7m;
    /// <summary>Amplitude contrast, a fraction.</summary>
    public decimal AmplitudeContrast { get; init; } = .07m;
    public bool PhasePlate { get; init; }

    /// <summary>The pixel size tilt averages are made at; null while the pixel size is not set.</summary>
    [JsonIgnore] public decimal? TargetPixelSizeAngstrom => PixelSizeAngstrom is { } pixel ? Math.Max(pixel, BinnedPixelSizeAngstrom ?? pixel) : null;
}

/// <summary>The tilt stage: motion correction and per-tilt CTF. The tilt CTF grid is always 2×2.</summary>
public sealed record WarpTomoMotionAndCtf
{
    /// <summary>Fixed motion grid node counts in place of the grid sized by each tilt's field of view and dose.</summary>
    public bool ManualMotionGrid { get; init; }
    public int MotionGridX { get; init; } = 1;
    public int MotionGridY { get; init; } = 1;
    public int MotionGridTime { get; init; } = 3;
    public decimal MotionLowResolutionAngstrom { get; init; } = 500;
    public decimal MotionHighResolutionAngstrom { get; init; } = 10;
    public decimal MotionBfactorA2 { get; init; } = -500;
    /// <summary>Frame groups left out of the average, from the start and the end of each tilt movie.</summary>
    public int SkipFirstGroups { get; init; }
    public int SkipLastGroups { get; init; }
    public decimal CtfLowResolutionAngstrom { get; init; } = 30;
    public decimal CtfHighResolutionAngstrom { get; init; } = 7;
    public decimal DefocusMinMicrometer { get; init; } = .5m;
    public decimal DefocusMaxMicrometer { get; init; } = 8;
    public int CtfWindowPx { get; init; } = 512;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoAfterTimeout>))]
public enum WarpTomoAfterTimeout { [Display(Name = "Drop the missing tilts")] DropMissingTilts, [Display(Name = "Keep waiting")] KeepWaiting }

/// <summary>When a series is complete; <see cref="SeriesCompletion.Evaluate"/> has the signals.</summary>
public sealed record WarpTomoCompletion
{
    public int MinimumTilts { get; init; } = 5;
    /// <summary>A series with this many tilts is complete after 60 s without a new one; null leaves it to the other signals.</summary>
    public int? ExpectedTilts { get; init; }
    public decimal QuietFloorMinutes { get; init; } = 2;
    /// <summary>The quiet time is this many median gaps between tilts' time stamps, between the floor and the cap.</summary>
    public decimal QuietFactorMedianGaps { get; init; } = 3;
    public decimal QuietCapMinutes { get; init; } = 60;
    /// <summary>How long a running session waits for a tilt's movie, from when it first reads the tilt in the mdoc.</summary>
    public decimal MissingMovieTimeoutMinutes { get; init; } = 15;
    public WarpTomoAfterTimeout AfterTimeout { get; init; } = WarpTomoAfterTimeout.DropMissingTilts;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoTiltZeroing>))]
public enum WarpTomoTiltZeroing { [Display(Name = "Fixed offset")] ManualOffset, Automatic }

public sealed record WarpTomoImport
{
    public bool InvertTiltAngles { get; init; } = true;
    public WarpTomoTiltZeroing TiltZeroing { get; init; } = WarpTomoTiltZeroing.ManualOffset;
    /// <summary>Subtracted from each mdoc tilt angle with <see cref="WarpTomoTiltZeroing.ManualOffset"/>; null keeps the mdoc's.</summary>
    public decimal? TiltOffsetDegrees { get; init; }
    public decimal MaxTiltDegrees { get; init; } = 90;
    /// <summary>
    /// Going outward from the zero tilt, the first tilt darker than this share of the zero tilt × cos(angle) is excluded,
    /// with every tilt beyond it.
    /// </summary>
    public decimal MinIntensityPercent { get; init; } = 30;
    /// <summary>Tilts with more mean frame movement are excluded, as are tilts without a measurement; null excludes none.</summary>
    public decimal? MaxTiltMotionAngstrom { get; init; }
    /// <summary>Tilts whose CTF fit is worse are excluded, as are tilts without a fit; null excludes none.</summary>
    public decimal? WorstTiltCtfAngstrom { get; init; }
    /// <summary>A series with fewer tilts left after every exclusion fails to import.</summary>
    public int MinUsableTilts { get; init; } = 5;
    /// <summary>The tomogram's size in unbinned pixels; required before series are imported.</summary>
    public int? TomogramXPx { get; init; }
    public int? TomogramYPx { get; init; }
    public int? TomogramZPx { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoAligner>))]
public enum WarpTomoAligner { [Display(Name = "Etomo patch tracking")] EtomoPatchTracking, [Display(Name = "Etomo fiducials")] EtomoFiducials, [Display(Name = "AreTomo 2")] AreTomo2, [Display(Name = "AreTomo 3")] AreTomo3 }

public sealed record WarpTomoAlignment
{
    public WarpTomoAligner Aligner { get; init; } = WarpTomoAligner.EtomoPatchTracking;
    public decimal AlignmentPixelSizeAngstrom { get; init; } = 10;
    public decimal PatchSizeAngstrom { get; init; } = 1000;
    public decimal FiducialDiameterNanometer { get; init; } = 10;
    public int Fiducials { get; init; } = 20;
    /// <summary>Null lets the aligner estimate it.</summary>
    public decimal? ExpectedThicknessAngstrom { get; init; }
    /// <summary>Local alignment patches; null for none.</summary>
    public int? LocalPatchesX { get; init; }
    public int? LocalPatchesY { get; init; }
    public decimal MinFieldOfViewPercent { get; init; }
    /// <summary>Deletes the aligner's files once its alignment is imported; the tilt stack stays.</summary>
    public bool DeleteIntermediateFiles { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoAxisSource>))]
public enum WarpTomoAxisSource { Estimate, Known }

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoHandedness>))]
public enum WarpTomoHandedness { Estimate, [Display(Name = "Not flipped")] NotFlipped, Flipped }

/// <summary>The tilt axis and defocus handedness checkpoint.</summary>
public sealed record WarpTomoCheckpoint
{
    /// <summary>The first imported series the tilt axis is estimated from.</summary>
    public int SeriesForTiltAxis { get; init; } = 10;
    /// <summary>
    /// AreTomo's tilt axis searches: each after the first starts from the previous one's consensus, and the last one's
    /// consensus is the axis. Etomo searches once.
    /// </summary>
    public int AxisSearchPasses { get; init; } = 3;
    /// <summary>The first imported series the defocus handedness is estimated from.</summary>
    public int SeriesForHandedness { get; init; } = 5;
    /// <summary>Reads settings saved with one count for both estimates.</summary>
    [JsonInclude, JsonPropertyName("SeriesForEstimate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private int? SeriesForEstimate
    {
        get => null;
        init { if (value is { } n) { SeriesForTiltAxis = n; SeriesForHandedness = n; } }
    }
    public WarpTomoAxisSource TiltAxis { get; init; } = WarpTomoAxisSource.Estimate;
    /// <summary>Where the axis search starts; null takes the mdoc's.</summary>
    public decimal? StartingAxisDegrees { get; init; }
    /// <summary>The axis with <see cref="WarpTomoAxisSource.Known"/>.</summary>
    public decimal? KnownAxisDegrees { get; init; }
    public WarpTomoHandedness DefocusHandedness { get; init; } = WarpTomoHandedness.Estimate;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoFailedStep>))]
public enum WarpTomoFailedStep { [Display(Name = "Keep the steps that completed")] KeepResult, [Display(Name = "Revert to the global alignment")] RevertToGlobalAlignment }

public sealed record WarpTomoMissAlignment
{
    public bool Enabled { get; init; } = true;
    /// <summary>The image warp grid its local refinement steps fit, nodes along X and Y.</summary>
    public int WarpGridX { get; init; } = 3;
    public int WarpGridY { get; init; } = 3;
    /// <summary>Patches per model evaluation: a memory and throughput setting that leaves the result as it is.</summary>
    public int PatchBatch { get; init; } = 32;
    public WarpTomoFailedStep OnFailedStep { get; init; } = WarpTomoFailedStep.KeepResult;
}

/// <summary>The series' CTF, fitted over all tilts.</summary>
public sealed record WarpTomoSeriesCtf
{
    public decimal LowResolutionAngstrom { get; init; } = 30;
    public decimal HighResolutionAngstrom { get; init; } = 7;
    public decimal DefocusMinMicrometer { get; init; } = .5m;
    public decimal DefocusMaxMicrometer { get; init; } = 8;
    public int WindowPx { get; init; } = 512;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoHalves>))]
public enum WarpTomoHalves { [Display(Name = "Odd/even frames")] Frames, [Display(Name = "Alternating tilts")] Tilts }

public sealed record WarpTomoReconstruction
{
    public decimal PixelSizeAngstrom { get; init; } = 10;
    public bool NormalizeTilts { get; init; } = true;
    public bool InvertContrast { get; init; } = true;
    /// <summary>What the half-tomograms denoising trains on are made from.</summary>
    public WarpTomoHalves HalvesFrom { get; init; } = WarpTomoHalves.Frames;
    public bool OnlyFullySampledVoxels { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoDenoiserBase>))]
public enum WarpTomoDenoiserBase { [Display(Name = "Pretrained mini, 10 Å/px")] PretrainedMini10Angstrom, [Display(Name = "Model file")] ModelFile }

public sealed record WarpTomoDenoising
{
    public bool Enabled { get; init; } = true;
    public WarpTomoDenoiserBase Base { get; init; } = WarpTomoDenoiserBase.PretrainedMini10Angstrom;
    public string ModelFile { get; init; } = "";
    public int FirstTrainingAfterTomograms { get; init; } = 5;
    public bool KeepRetraining { get; init; } = true;
    public int RetrainEveryTomograms { get; init; } = 10;
    public int TrainingIterations { get; init; } = 1500;
    /// <summary>Null trains on every tomogram.</summary>
    public int? TrainOnAtMostTomograms { get; init; }
    public bool RedenoiseAutomatically { get; init; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoTemplateSource>))]
public enum WarpTomoTemplateSource { [Display(Name = "EMDB entry")] Emdb, [Display(Name = "Map file")] File, [Display(Name = "Job output")] JobOutput }

public sealed record WarpTomoTemplateMatching
{
    public bool Enabled { get; init; }
    /// <summary>Where the template comes from; null while none is chosen.</summary>
    public WarpTomoTemplateSource? TemplateSource { get; init; }
    public int? EmdbEntry { get; init; }
    /// <summary>A map file; a relative path is taken from the space's folder.</summary>
    public string TemplatePath { get; init; } = "";
    /// <summary>A map on another job's output in this space: the job, its output port and the map's index there.</summary>
    public int? TemplateJobId { get; init; }
    public string TemplatePort { get; init; } = "";
    public int TemplateMapIndex { get; init; }
    public decimal DiameterAngstrom { get; init; } = 100;
    public string Symmetry { get; init; } = "C1";
    /// <summary>Null takes the template file's.</summary>
    public decimal? TemplatePixelSizeAngstrom { get; init; }
    public bool FlipTemplate { get; init; }
    /// <summary>HEALPix order of the angular search: 2 is 15°, 3 is 7.5°, 4 is 3.75°.</summary>
    public int SamplingHealpixOrder { get; init; } = 3;
    public decimal LowpassNyquist { get; init; } = 1;
    public decimal LowpassSigmaNyquist { get; init; } = .1m;
    public decimal? TiltRangeDegrees { get; init; }
    public int? MaxMissingTilts { get; init; }
    public int OrientationsPerVoxel { get; init; } = 8;
    public int BatchOrientations { get; init; } = 4;
    public int MaxCandidatesPerTomogram { get; init; } = 8000;
    /// <summary>Null is half the diameter.</summary>
    public decimal? PeakDistanceAngstrom { get; init; }
    public int? TophatFilter { get; init; }
    public int RefinementStartsPerPeak { get; init; } = 32;
    public decimal? PoseRefinementPixelSizeAngstrom { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoParticleType>))]
public enum WarpTomoParticleType { [Display(Name = "2D tilt series")] TiltSeries, [Display(Name = "3D subtomograms")] Subtomograms }

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoStackFormat>))]
public enum WarpTomoStackFormat { Beam, [Display(Name = "RELION")] Relion }

public sealed record WarpTomoParticleExport
{
    public bool Enabled { get; init; } = true;
    public WarpTomoParticleType ParticleType { get; init; } = WarpTomoParticleType.TiltSeries;
    public WarpTomoStackFormat StackFormat { get; init; } = WarpTomoStackFormat.Beam;
    public decimal OutputPixelSizeAngstrom { get; init; } = 2;
    /// <summary>Null takes the template's diameter.</summary>
    public decimal? DiameterAngstrom { get; init; }
    /// <summary>Null sizes the box from the diameter.</summary>
    public int? BoxPx { get; init; }
    public int? MaxTilts { get; init; }
    public int MaxMissingTilts { get; init; } = 5;
}

/// <summary>
/// The Heavy and Denoiser lanes' workers, and the GPU memory the Live lane's ask for; the rest of the Live lane's are the
/// job's own pool fields. Worker shapes need a stop to change; the worker counts change while running too. Kept with the
/// job, like the movie session's workers, not with the session: processing does not depend on them.
/// </summary>
public sealed record WarpTomoLanes
{
    public int LiveGpuMemoryGb { get; init; } = 12;
    public WarpTomoLane Heavy { get; init; } = new() { GpuMemoryGb = 24, MemoryPerProcessGb = 48, Workers = 2 };
    public WarpTomoLane Denoiser { get; init; } = new() { GpuMemoryGb = 12, MemoryPerProcessGb = 48, Workers = 1 };
}

/// <summary>One lane's workers: each is one GPU running one WarpWorker2 process.</summary>
public sealed record WarpTomoLane
{
    /// <summary>The cluster queue; null is the Live lane's.</summary>
    public int? QueueId { get; init; }
    public int GpuMemoryGb { get; init; } = 12;
    public int MemoryPerProcessGb { get; init; } = 12;
    public int Workers { get; init; } = 1;
}

/// <summary>
/// One setting by its path in the settings, "Section.Leaf" (as <see cref="WarpTomoSettingChange.Setting"/>): its type, its
/// value, the settings with it set, and its value as JSON text, which compares equal exactly when the values do.
/// </summary>
public static class WarpTomoSettingPaths
{
    /// <summary>How settings compare: enums by name, decimals without trailing zeros.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, Converters = { new JsonStringEnumConverter(), new StageKey.DecimalByValue() }
    };

    private static readonly ConcurrentDictionary<string, (PropertyInfo Section, PropertyInfo Leaf)> Properties = new(StringComparer.Ordinal);
    private static (PropertyInfo Section, PropertyInfo Leaf) PropertiesOf(string setting) => Properties.GetOrAdd(setting, path =>
    {
        var parts = path.Split('.');
        var section = parts.Length == 2 ? typeof(WarpTomoSettings).GetProperty(parts[0]) : null;
        var leaf = section?.PropertyType.GetProperty(parts[1]);
        return (section, leaf) is ({ }, { }) ? (section, leaf) : throw new ArgumentException($"No setting {path}.", nameof(setting));
    });
    public static bool Exists(string setting)
    {
        try { PropertiesOf(setting); return true; }
        catch (ArgumentException) { return false; }
    }
    public static Type TypeOf(string setting) => PropertiesOf(setting).Leaf.PropertyType;
    public static object Get(WarpTomoSettings settings, string setting)
    {
        var (section, leaf) = PropertiesOf(setting);
        return leaf.GetValue(section.GetValue(settings));
    }
    /// <summary>The settings with one setting set; the records are copied, never changed.</summary>
    public static WarpTomoSettings Set(WarpTomoSettings settings, string setting, object value)
    {
        var (section, leaf) = PropertiesOf(setting);
        var copy = Copy(section.GetValue(settings));
        leaf.SetValue(copy, value);
        var root = (WarpTomoSettings)Copy(settings);
        section.SetValue(root, copy);
        return root;
    }
    // A record's compiler-made copy, what `with` calls.
    private static object Copy(object record) => record.GetType().GetMethod("<Clone>$")!.Invoke(record, null);

    public static string Json(string setting, object value) => JsonSerializer.Serialize(value, TypeOf(setting), JsonOptions);
    public static string Json(WarpTomoSettings settings, string setting) => Json(setting, Get(settings, setting));
    public static object FromJson(string setting, string json) => JsonSerializer.Deserialize(json, TypeOf(setting), JsonOptions);
    /// <summary>A value's JSON as a change shows it: a string as it is, null as "", anything else as its JSON.</summary>
    public static string Text(JsonElement e) => e.ValueKind switch { JsonValueKind.Undefined or JsonValueKind.Null => "", JsonValueKind.String => e.GetString(), _ => e.GetRawText() };
    public static string Text(string json) { using var document = JsonDocument.Parse(json); return Text(document.RootElement); }
}
