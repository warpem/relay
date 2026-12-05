using System.Reflection;
using System.Text.Json;
using Refund.Services.Warp;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>Setup's pages, in the rail's order. A page with settings is named as its section in <see cref="WarpTomoSettings"/>.</summary>
public enum WarpTomoSetupPage
{
    Summary, Input, Microscope, MotionAndCtf, Completion, Import, Alignment, Checkpoint, MissAlignment, SeriesCtf, Reconstruction, Denoising,
    TemplateMatching, ParticleExport, Lanes, History
}

/// <summary>How a setting is edited.</summary>
public enum WarpTomoSetupControl { Decimal, OptionalDecimal, Int, OptionalInt, Switch, Text, Folder, File, Choice, Symmetry, Healpix, List, Template }

/// <summary>
/// One setting as Setup shows it: its path in the settings (as <see cref="WarpTomoSettingChange.Setting"/>), the group it
/// sits in on its page, its label and unit, how it is edited, its range, and when it shows. <see cref="Note"/> is a
/// line under the field that depends on the other settings, e.g. the Nyquist limit. Template settings are edited on the
/// template card.
/// </summary>
public sealed record WarpTomoSetupField(string Setting, string Group, string Label, WarpTomoSetupControl Control, string Unit = "", bool Advanced = false,
    double Min = 0, double Max = 1e6, double Step = 1, string Placeholder = "", string Help = "", Func<WarpTomoSettings, bool> Shown = null,
    Func<WarpTomoSettings, string> Note = null)
{
    public WarpTomoSetupPage Page => Enum.Parse<WarpTomoSetupPage>(Setting[..Setting.IndexOf('.')]);
    /// <summary>The label with its unit, as the field shows it: "Unbinned pixel size (Å/px)".</summary>
    public string FullLabel => Unit.Length == 0 ? Label : $"{Label} ({Unit})";
    public bool ShownFor(WarpTomoSettings s) => Shown?.Invoke(s) ?? true;
}

/// <summary>Every Warp Tomo setting Setup edits, by page and group in pipeline order, and how Setup shows its values.</summary>
public static class WarpTomoSetupCatalog
{
    private static bool Eer(WarpTomoSettings s) => MovieCommands.IsEerPattern(s.Input.MoviePattern);
    private static string Number(decimal value) => value.ToString("0.###");
    private static string Nyquist(WarpTomoSettings s) => s.Microscope.TargetPixelSizeAngstrom is { } pixel ? $"No finer than {Number(2 * pixel)} Å (2 × {Number(pixel)} Å/px)" : null;

    public static readonly IReadOnlyList<WarpTomoSetupField> Fields =
    [
        new("Input.MovieFolder", "Tilt movies", "Movie folder", WarpTomoSetupControl.Folder, Help: "Watched while processing runs."),
        new("Input.MoviePattern", "Tilt movies", "File pattern", WarpTomoSetupControl.Text, Help: "e.g. *.eer or Position_*.tiff"),
        new("Input.MovieSubfolders", "Tilt movies", "Include subfolders", WarpTomoSetupControl.Switch),
        new("Input.MinimumFileSizeMb", "Tilt movies", "Minimum file size", WarpTomoSetupControl.Decimal, "MB", true, Max: 1e5, Help: "Smaller movies wait until they grow."),
        new("Input.MdocFolder", "Tilt-series files (mdocs)", "mdoc folder", WarpTomoSetupControl.Folder, Placeholder: "The movie folder"),
        new("Input.MdocPattern", "Tilt-series files (mdocs)", "mdoc pattern", WarpTomoSetupControl.Text, Advanced: true),
        new("Input.MdocSubfolders", "Tilt-series files (mdocs)", "Include subfolders", WarpTomoSetupControl.Switch),
        new("Input.SkipMdocsContaining", "Tilt-series files (mdocs)", "Skip mdocs containing", WarpTomoSetupControl.List, Advanced: true, Placeholder: "None",
            Help: "Comma-separated; matched anywhere in the mdoc's name."),

        new("Microscope.CorrectGain", "Camera", "Gain correction", WarpTomoSetupControl.Switch),
        new("Microscope.GainPath", "Camera", "Gain reference", WarpTomoSetupControl.File, Shown: s => s.Microscope.CorrectGain),
        new("Microscope.CorrectDefects", "Camera", "Defect correction", WarpTomoSetupControl.Switch, Shown: s => !Eer(s)),
        new("Microscope.DefectsPath", "Camera", "Defect map", WarpTomoSetupControl.File, Shown: s => s.Microscope.CorrectDefects && !Eer(s)),
        new("Microscope.GainFlipX", "Camera", "Flip gain X", WarpTomoSetupControl.Switch, Shown: s => s.Microscope.CorrectGain || WarpTomoSession.CorrectsDefects(s)),
        new("Microscope.GainFlipY", "Camera", "Flip gain Y", WarpTomoSetupControl.Switch, Shown: s => s.Microscope.CorrectGain || WarpTomoSession.CorrectsDefects(s)),
        new("Microscope.GainTranspose", "Camera", "Transpose gain", WarpTomoSetupControl.Switch, Shown: s => s.Microscope.CorrectGain || WarpTomoSession.CorrectsDefects(s)),
        new("Microscope.EerFrameGroups", "Camera", "EER frame groups", WarpTomoSetupControl.Int, "groups", Min: 1, Max: 10000, Shown: s => !MovieCommands.IsNotEerPattern(s.Input.MoviePattern)),
        new("Microscope.PixelSizeAngstrom", "Optics & dose", "Unbinned pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", Max: 100, Step: .001, Placeholder: "Required"),
        new("Microscope.BinnedPixelSizeAngstrom", "Optics & dose", "Binned pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", Max: 100, Step: .001, Placeholder: "Unbinned",
            Help: "Of the tilt averages every later stage reads."),
        new("Microscope.DosePerTiltElectronsPerA2", "Optics & dose", "Dose per tilt", WarpTomoSetupControl.Decimal, "e⁻/Å²", Max: 1000, Step: .1),
        new("Microscope.VoltageKv", "Optics & dose", "Voltage", WarpTomoSetupControl.Int, "kV", Max: 1000),
        new("Microscope.CsMillimeter", "Optics & dose", "Spherical aberration", WarpTomoSetupControl.Decimal, "mm", Max: 100, Step: .1),
        new("Microscope.AmplitudeContrast", "Optics & dose", "Amplitude contrast", WarpTomoSetupControl.Decimal, "fraction", Max: 1, Step: .01),
        new("Microscope.PhasePlate", "Optics & dose", "Phase plate", WarpTomoSetupControl.Switch, Advanced: true),
        new("Microscope.CcMillimeter", "Optics & dose", "Chromatic aberration", WarpTomoSetupControl.Decimal, "mm", true, Max: 100, Step: .1),

        new("MotionAndCtf.ManualMotionGrid", "Motion", "Set motion grid manually", WarpTomoSetupControl.Switch, Advanced: true),
        new("MotionAndCtf.MotionGridX", "Motion", "Motion grid X", WarpTomoSetupControl.Int, "nodes", true, 1, 100, Shown: s => s.MotionAndCtf.ManualMotionGrid),
        new("MotionAndCtf.MotionGridY", "Motion", "Motion grid Y", WarpTomoSetupControl.Int, "nodes", true, 1, 100, Shown: s => s.MotionAndCtf.ManualMotionGrid),
        new("MotionAndCtf.MotionGridTime", "Motion", "Motion grid time", WarpTomoSetupControl.Int, "nodes", true, 1, 1000, Shown: s => s.MotionAndCtf.ManualMotionGrid),
        new("MotionAndCtf.MotionLowResolutionAngstrom", "Motion", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", true, Max: 10000),
        new("MotionAndCtf.MotionHighResolutionAngstrom", "Motion", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", true, Max: 10000, Step: .1),
        new("MotionAndCtf.MotionBfactorA2", "Motion", "B-factor", WarpTomoSetupControl.Decimal, "Å²", true, -1e5, 0, 10),
        new("MotionAndCtf.SkipFirstGroups", "Motion", "Skip first", WarpTomoSetupControl.Int, "frames", true, Max: 10000, Note: s => Eer(s) ? "Counted in EER frame groups" : null),
        new("MotionAndCtf.SkipLastGroups", "Motion", "Skip last", WarpTomoSetupControl.Int, "frames", true, Max: 10000, Note: s => Eer(s) ? "Counted in EER frame groups" : null),
        new("MotionAndCtf.CtfLowResolutionAngstrom", "Tilt CTF", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000),
        new("MotionAndCtf.CtfHighResolutionAngstrom", "Tilt CTF", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000, Step: .1, Note: Nyquist),
        new("MotionAndCtf.DefocusMinMicrometer", "Tilt CTF", "Minimum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1, Help: "Positive is underfocus."),
        new("MotionAndCtf.DefocusMaxMicrometer", "Tilt CTF", "Maximum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1),
        new("MotionAndCtf.CtfWindowPx", "Tilt CTF", "Spectrum window", WarpTomoSetupControl.Int, "px", true, 64, 4096, 2),

        new("Completion.MinimumTilts", "Series", "Minimum tilts", WarpTomoSetupControl.Int, "tilts", Min: 1, Max: 1000),
        new("Completion.ExpectedTilts", "Series", "Expected tilts", WarpTomoSetupControl.OptionalInt, "tilts", Min: 1, Max: 1000, Placeholder: "Any",
            Help: "A series with this many tilts is complete after 60 s without a new one."),
        new("Completion.QuietFloorMinutes", "Series", "Quiet time floor", WarpTomoSetupControl.Decimal, "min", Max: 1440, Step: .5),
        new("Completion.QuietFactorMedianGaps", "Series", "Quiet time factor", WarpTomoSetupControl.Decimal, "× median gap", true, Max: 100, Step: .5),
        new("Completion.QuietCapMinutes", "Series", "Quiet time cap", WarpTomoSetupControl.Decimal, "min", true, Max: 1440),
        new("Completion.MissingMovieTimeoutMinutes", "Missing movies", "Missing-movie timeout", WarpTomoSetupControl.Decimal, "min", true, Max: 1440),
        new("Completion.AfterTimeout", "Missing movies", "After the timeout", WarpTomoSetupControl.Choice, Advanced: true),

        new("Import.InvertTiltAngles", "Tilt angles", "Invert tilt angles", WarpTomoSetupControl.Switch),
        new("Import.TiltZeroing", "Tilt angles", "Tilt zeroing", WarpTomoSetupControl.Choice),
        new("Import.TiltOffsetDegrees", "Tilt angles", "Tilt angle offset", WarpTomoSetupControl.OptionalDecimal, "°", Min: -90, Max: 90, Step: .1, Placeholder: "None",
            Shown: s => s.Import.TiltZeroing == WarpTomoTiltZeroing.ManualOffset, Help: "Subtracted from each mdoc tilt angle."),
        new("Import.MaxTiltDegrees", "Tilt exclusion", "Maximum tilt angle", WarpTomoSetupControl.Decimal, "°", Max: 90),
        new("Import.MinIntensityPercent", "Tilt exclusion", "Minimum intensity", WarpTomoSetupControl.Decimal, "%", Max: 100, Step: 5,
            Help: "Of the zero tilt × cos(angle); from the zero tilt outward, the first darker tilt is excluded with every tilt beyond it."),
        new("Import.MaxTiltMotionAngstrom", "Tilt exclusion", "Maximum tilt motion", WarpTomoSetupControl.OptionalDecimal, "Å", true, Max: 10000, Step: .1, Placeholder: "No limit"),
        new("Import.WorstTiltCtfAngstrom", "Tilt exclusion", "Worst tilt CTF fit", WarpTomoSetupControl.OptionalDecimal, "Å", true, Max: 1000, Step: .1, Placeholder: "No limit"),
        new("Import.MinUsableTilts", "Tilt exclusion", "Minimum usable tilts", WarpTomoSetupControl.Int, "tilts", true, 1, 1000),
        new("Import.TomogramXAngstrom", "Tomogram", "Tomogram X", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 1e6, Step: 10, Placeholder: "Required"),
        new("Import.TomogramYAngstrom", "Tomogram", "Tomogram Y", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 1e6, Step: 10, Placeholder: "Required"),
        new("Import.TomogramZAngstrom", "Tomogram", "Tomogram Z", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 1e6, Step: 10, Placeholder: "Required"),

        new("Alignment.Aligner", "Aligner", "Aligner", WarpTomoSetupControl.Choice),
        new("Alignment.AlignmentPixelSizeAngstrom", "Aligner", "Alignment pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .5),
        new("Alignment.PatchSizeAngstrom", "Aligner", "Patch size", WarpTomoSetupControl.Decimal, "Å", Max: 10000, Step: 10, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoPatchTracking),
        new("Alignment.FiducialDiameterNanometer", "Aligner", "Fiducial diameter", WarpTomoSetupControl.Decimal, "nm", Max: 1000, Step: .5, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoFiducials),
        new("Alignment.Fiducials", "Aligner", "Fiducials to track", WarpTomoSetupControl.Int, "fiducials", true, Min: 1, Max: 1000, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoFiducials),
        new("Alignment.ExpectedThicknessAngstrom", "Aligner", "Expected sample thickness", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 1e5, Step: 10, Placeholder: "Estimated"),
        new("Alignment.LocalPatchesX", "Aligner", "Local patches X", WarpTomoSetupControl.OptionalInt, "patches", true, Min: 1, Max: 100, Placeholder: "None"),
        new("Alignment.LocalPatchesY", "Aligner", "Local patches Y", WarpTomoSetupControl.OptionalInt, "patches", true, Min: 1, Max: 100, Placeholder: "None"),
        new("Alignment.MinFieldOfViewPercent", "Results", "Minimum field of view", WarpTomoSetupControl.Decimal, "%", true, Max: 100),
        new("Alignment.DeleteIntermediateFiles", "Results", "Delete the aligner's files", WarpTomoSetupControl.Switch, Advanced: true, Help: "Once its alignment is imported; the tilt stack stays."),

        new("Checkpoint.SeriesForEstimate", "Estimate", "Series for the estimate", WarpTomoSetupControl.Int, "series", Min: 1, Max: 100),
        new("Checkpoint.TiltAxis", "Tilt axis", "Tilt axis", WarpTomoSetupControl.Choice),
        new("Checkpoint.StartingAxisDegrees", "Tilt axis", "Starting axis", WarpTomoSetupControl.OptionalDecimal, "°", Min: -360, Max: 360, Step: .1, Placeholder: "From the mdoc",
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Estimate),
        new("Checkpoint.KnownAxisDegrees", "Tilt axis", "Known axis", WarpTomoSetupControl.OptionalDecimal, "°", Min: -360, Max: 360, Step: .1, Placeholder: "Required",
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Known),
        new("Checkpoint.DefocusHandedness", "Defocus handedness", "Defocus handedness", WarpTomoSetupControl.Choice),

        new("MissAlignment.Enabled", "", "MissAlignment", WarpTomoSetupControl.Switch),
        new("MissAlignment.WarpGridX", "Refinement", "Warp grid X", WarpTomoSetupControl.Int, "nodes", true, 1, 10),
        new("MissAlignment.WarpGridY", "Refinement", "Warp grid Y", WarpTomoSetupControl.Int, "nodes", true, 1, 10),
        new("MissAlignment.PatchBatch", "Refinement", "Patch batch", WarpTomoSetupControl.Int, "patches", true, 1, 1024, Help: "Patches per model evaluation; leaves the result as it is."),
        new("MissAlignment.OnFailedStep", "Refinement", "When a step fails", WarpTomoSetupControl.Choice, Advanced: true),

        new("SeriesCtf.LowResolutionAngstrom", "Search range", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000),
        new("SeriesCtf.HighResolutionAngstrom", "Search range", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000, Step: .1, Note: Nyquist),
        new("SeriesCtf.DefocusMinMicrometer", "Search range", "Minimum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1, Help: "Positive is underfocus."),
        new("SeriesCtf.DefocusMaxMicrometer", "Search range", "Maximum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1),
        new("SeriesCtf.WindowPx", "Search range", "Spectrum window", WarpTomoSetupControl.Int, "px", true, 128, 4096, 2),

        new("Reconstruction.PixelSizeAngstrom", "Tomogram", "Tomogram pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .5,
            Note: s => WarpTomoSession.ReconstructionVoxels(s) is { } v ? $"{v.X} × {v.Y} × {v.Z} voxels" : null),
        new("Reconstruction.NormalizeTilts", "Tomogram", "Normalize tilt images", WarpTomoSetupControl.Switch, Advanced: true),
        new("Reconstruction.InvertContrast", "Tomogram", "Invert contrast", WarpTomoSetupControl.Switch, Advanced: true),
        new("Reconstruction.HalvesFrom", "Tomogram", "Half-tomograms from", WarpTomoSetupControl.Choice, Advanced: true),
        new("Reconstruction.OnlyFullySampledVoxels", "Tomogram", "Only fully sampled voxels", WarpTomoSetupControl.Switch, Advanced: true),

        new("Denoising.Enabled", "", "Denoise tomograms", WarpTomoSetupControl.Switch),
        new("Denoising.Base", "Model", "Base model", WarpTomoSetupControl.Choice),
        new("Denoising.ModelFile", "Model", "Model file", WarpTomoSetupControl.File, Shown: s => s.Denoising.Base == WarpTomoDenoiserBase.ModelFile),
        new("Denoising.FirstTrainingAfterTomograms", "Training", "First training after", WarpTomoSetupControl.Int, "tomograms", Min: 1, Max: 10000),
        new("Denoising.KeepRetraining", "Training", "Keep retraining", WarpTomoSetupControl.Switch),
        new("Denoising.RetrainEveryTomograms", "Training", "Retrain every", WarpTomoSetupControl.Int, "tomograms", Min: 1, Max: 10000, Shown: s => s.Denoising.KeepRetraining),
        new("Denoising.TrainingIterations", "Training", "Training iterations", WarpTomoSetupControl.Int, "iterations", true, 1, 1e6, 100),
        new("Denoising.TrainOnAtMostTomograms", "Training", "Train on at most", WarpTomoSetupControl.OptionalInt, "tomograms", true, 1, 10000, Placeholder: "All"),
        new("Denoising.RedenoiseAutomatically", "Training", "Re-denoise earlier tomograms", WarpTomoSetupControl.Switch, Help: "With each new denoiser version."),

        new("TemplateMatching.Enabled", "", "Template matching", WarpTomoSetupControl.Switch),
        new("TemplateMatching.TemplateSource", "Template", "Template source", WarpTomoSetupControl.Template),
        new("TemplateMatching.EmdbEntry", "Template", "EMDB entry", WarpTomoSetupControl.Template),
        new("TemplateMatching.TemplatePath", "Template", "Map file", WarpTomoSetupControl.Template),
        new("TemplateMatching.TemplateJobId", "Template", "Template job", WarpTomoSetupControl.Template),
        new("TemplateMatching.TemplatePort", "Template", "Template output", WarpTomoSetupControl.Template),
        new("TemplateMatching.TemplateMapIndex", "Template", "Template map", WarpTomoSetupControl.Template),
        new("TemplateMatching.DiameterAngstrom", "Template", "Template diameter", WarpTomoSetupControl.Decimal, "Å", Max: 10000, Step: 10),
        new("TemplateMatching.Symmetry", "Template", "Template symmetry", WarpTomoSetupControl.Symmetry),
        new("TemplateMatching.TemplatePixelSizeAngstrom", "Template", "Template pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", true, Max: 100, Step: .001, Placeholder: "Map header"),
        new("TemplateMatching.FlipTemplate", "Template", "Flip template", WarpTomoSetupControl.Switch, Advanced: true),
        new("TemplateMatching.SamplingHealpixOrder", "Search", "Angular sampling", WarpTomoSetupControl.Healpix),
        new("TemplateMatching.LowpassNyquist", "Search", "Low-pass", WarpTomoSetupControl.Decimal, "× Nyquist", true, Max: 1, Step: .05),
        new("TemplateMatching.LowpassSigmaNyquist", "Search", "Low-pass falloff", WarpTomoSetupControl.Decimal, "× Nyquist", true, Max: 1, Step: .05),
        new("TemplateMatching.TiltRangeDegrees", "Search", "Tilt range limit", WarpTomoSetupControl.OptionalDecimal, "°", true, Max: 90, Placeholder: "None"),
        new("TemplateMatching.MaxMissingTilts", "Search", "Coverage limit", WarpTomoSetupControl.OptionalInt, "missing tilts", true, Max: 1000, Placeholder: "None"),
        new("TemplateMatching.OrientationsPerVoxel", "Search", "Orientations per voxel", WarpTomoSetupControl.Int, "orientations", true, Min: 1, Max: 1000),
        new("TemplateMatching.BatchOrientations", "Search", "Batch", WarpTomoSetupControl.Int, "orientations", true, 1, 1024),
        new("TemplateMatching.MaxCandidatesPerTomogram", "Peaks", "Maximum candidates", WarpTomoSetupControl.Int, "per tomogram", true, 1, 1e6, 100),
        new("TemplateMatching.PeakDistanceAngstrom", "Peaks", "Peak distance", WarpTomoSetupControl.OptionalDecimal, "Å", true, Max: 10000, Placeholder: "Half the diameter"),
        new("TemplateMatching.TophatFilter", "Peaks", "Tophat filter connectivity", WarpTomoSetupControl.OptionalInt, Advanced: true, Min: 1, Max: 100, Placeholder: "Off"),
        new("TemplateMatching.RefinementStartsPerPeak", "Refinement", "Refinement starts", WarpTomoSetupControl.Int, "per peak", true, 1, 1000),
        new("TemplateMatching.PoseRefinementPixelSizeAngstrom", "Refinement", "Pose refinement pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", true, Max: 100, Step: .1, Placeholder: "Matching's"),
        new("TemplateMatching.FitAmplitudeAndBfactor", "Refinement", "Fit amplitude and B-factor", WarpTomoSetupControl.Switch, Advanced: true),
        new("TemplateMatching.EnvelopeHighpassAngstrom", "Refinement", "Envelope high-pass", WarpTomoSetupControl.Decimal, "Å", true, Max: 1000),
        new("TemplateMatching.ExportTiltSpectra", "Refinement", "Export per-tilt spectra", WarpTomoSetupControl.Switch, Advanced: true),

        new("ParticleExport.Enabled", "", "Particle export", WarpTomoSetupControl.Switch),
        new("ParticleExport.ParticleType", "Particles", "Particle type", WarpTomoSetupControl.Choice),
        new("ParticleExport.StackFormat", "Particles", "Tilt-stack format", WarpTomoSetupControl.Choice, Shown: s => s.ParticleExport.ParticleType == WarpTomoParticleType.TiltSeries),
        new("ParticleExport.OutputPixelSizeAngstrom", "Particles", "Output pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .1),
        new("ParticleExport.DiameterAngstrom", "Particles", "Particle diameter", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 10000, Step: 10, Placeholder: "Template's"),
        new("ParticleExport.BoxPx", "Particles", "Box size", WarpTomoSetupControl.OptionalInt, "px", Min: 2, Max: 4096, Step: 2,
            Placeholder: "From the diameter", Note: s => s.ParticleExport.BoxPx == null && s.ParticleExport.OutputPixelSizeAngstrom > 0 ? $"{WarpTomoSession.ParticleExportSpec(s).BoxPx} px: 1.5 × the diameter, FFT-friendly" : null),
        new("ParticleExport.MaxTilts", "Tilts", "Maximum tilts", WarpTomoSetupControl.OptionalInt, "tilts", true, 1, 1000, Placeholder: "All", Help: "Lowest exposure first."),
        new("ParticleExport.MaxMissingTilts", "Tilts", "Maximum missing tilts", WarpTomoSetupControl.Int, "tilts", true, Max: 1000,
            Shown: s => s.ParticleExport.ParticleType == WarpTomoParticleType.TiltSeries)
    ];

    private static readonly Dictionary<string, WarpTomoSetupField> BySetting = Fields.ToDictionary(f => f.Setting, StringComparer.Ordinal);
    public static WarpTomoSetupField Field(string setting) => BySetting.GetValueOrDefault(setting);
    public static IEnumerable<WarpTomoSetupField> On(WarpTomoSetupPage page) => Fields.Where(f => f.Page == page);
    /// <summary>The page a setting is on, by its section.</summary>
    public static WarpTomoSetupPage PageOf(string setting) => Enum.Parse<WarpTomoSetupPage>(setting[..setting.IndexOf('.')]);

    /// <summary>A value as Setup shows it, from its text in a <see cref="WarpTomoSettingChange"/>, with the unit.</summary>
    public static string Format(WarpTomoSetupField field, string text)
    {
        if (field == null) return text;
        if (string.IsNullOrEmpty(text)) return field.Placeholder.Length > 0 ? field.Placeholder.ToLowerInvariant() : "none";
        string value = field.Control switch
        {
            WarpTomoSetupControl.Switch => text == "true" ? "on" : "off",
            WarpTomoSetupControl.Choice => ChoiceLabel(WarpTomoSettingPaths.TypeOf(field.Setting), text),
            WarpTomoSetupControl.Template when field.Setting == "TemplateMatching.TemplateSource" => ChoiceLabel(WarpTomoSettingPaths.TypeOf(field.Setting), text),
            WarpTomoSetupControl.List => text.StartsWith('[') ? string.Join(", ", JsonSerializer.Deserialize<string[]>(text) ?? []) : text,
            WarpTomoSetupControl.Healpix => int.TryParse(text, out int order) && order is >= 0 and <= 20 ? Refund.UIFields.UiHealpix.Angle(order) : text,
            WarpTomoSetupControl.Folder or WarpTomoSetupControl.File => Path.GetFileName(text.TrimEnd('/')) is { Length: > 0 } name ? name : text,
            _ => decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal number) ? Number(number) : text
        };
        return field.Unit.Length == 0 || value.Length == 0 || !char.IsDigit(value[^1]) ? value : field.Unit is "%" or "°" ? value + field.Unit : $"{value} {field.Unit}";
    }
    /// <summary>The label of an enum value as its Display name gives it, the name otherwise.</summary>
    public static string ChoiceLabel(Type type, string name)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.GetField(name)?.GetCustomAttribute<System.ComponentModel.DataAnnotations.DisplayAttribute>()?.GetName() ?? name;
    }
    public static string ChoiceLabel<T>(T value) where T : struct, Enum => ChoiceLabel(typeof(T), value.ToString());
}
