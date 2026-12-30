using System.Reflection;
using Refund.Services.LiveSession;
using System.Text.Json;
using Refund.Jobs.Ts.Extraction;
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
/// One setting as Setup shows it: its path in the settings (as <see cref="SettingChange.Setting"/>), the group it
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
    private static bool AreTomo(WarpTomoSettings s) => s.Alignment.Aligner is WarpTomoAligner.AreTomo2 or WarpTomoAligner.AreTomo3;
    private static bool CorrectsCamera(WarpTomoSettings s) => s.Microscope.CorrectGain || s.Microscope.CorrectDefects;
    /// <summary>A tomogram dimension's physical size at the unbinned pixel size: "6312 Å at 1.7005 Å/px".</summary>
    private static string TomogramNote(WarpTomoSettings s, int? px) =>
        px is { } n && s.Microscope.PixelSizeAngstrom is { } pixel && pixel > 0 ? $"{n * pixel:0} Å at {pixel:0.#####} Å/px" : null;
    private static string Nyquist(WarpTomoSettings s) => s.Microscope.TargetPixelSizeAngstrom is { } pixel ? $"No finer than {Number(2 * pixel)} Å (2 × {Number(pixel)} Å/px)" : null;

    public static readonly IReadOnlyList<WarpTomoSetupField> Fields =
    [
        new("Input.MovieFolder", "Tilt movies", "Movie folder", WarpTomoSetupControl.Folder,
            Help: "The folder the microscope writes the tilt movies to; new movies are picked up while processing runs."),
        new("Input.MoviePattern", "Tilt movies", "File pattern", WarpTomoSetupControl.Text, Help: "The tilt movies' file name pattern, e.g. *.eer or Position_*.tiff."),
        new("Input.MovieSubfolders", "Tilt movies", "Include subfolders", WarpTomoSetupControl.Switch, Help: "Also look for tilt movies in the movie folder's subfolders."),
        new("Input.MinimumFileSizeMb", "Tilt movies", "Minimum file size", WarpTomoSetupControl.Decimal, "MB", true, Max: 1e5,
            Help: "Movies smaller than this wait until they grow, e.g. while they are still being written."),
        new("Input.MdocFolder", "Tilt-series files (mdocs)", "mdoc folder", WarpTomoSetupControl.Folder, Placeholder: "The movie folder",
            Help: "The folder the mdoc files are written to; empty looks in the movie folder."),
        new("Input.MdocPattern", "Tilt-series files (mdocs)", "mdoc pattern", WarpTomoSetupControl.Text, Advanced: true, Help: "The mdoc files' file name pattern."),
        new("Input.MdocSubfolders", "Tilt-series files (mdocs)", "Include subfolders", WarpTomoSetupControl.Switch, Help: "Also look for mdocs in the mdoc folder's subfolders."),
        new("Input.SkipMdocsContaining", "Tilt-series files (mdocs)", "Skip mdocs containing", WarpTomoSetupControl.List, Advanced: true, Placeholder: "None",
            Help: "mdocs whose names contain any of these comma-separated texts make no series."),

        new("Microscope.CorrectGain", "Camera", "Gain correction", WarpTomoSetupControl.Switch, Help: "Correct the sensor gain pattern of the raw movies with a gain reference."),
        new("Microscope.GainPath", "Camera", "Gain reference", WarpTomoSetupControl.File, Shown: s => s.Microscope.CorrectGain,
            Help: "The gain reference file used to correct the sensor gain pattern in the raw movies."),
        new("Microscope.CorrectDefects", "Camera", "Defect correction", WarpTomoSetupControl.Switch, Help: "Replace bad pixels with the mean of nearby good pixels."),
        new("Microscope.DefectsPath", "Camera", "Defect map", WarpTomoSetupControl.File, Shown: s => s.Microscope.CorrectDefects,
            Help: "Use 0 for good pixels and 1 for defects. EER maps use the 4096 × 4096 detector grid."),
        new("Microscope.GainFlipX", "Camera", "Flip gain X", WarpTomoSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Flip the gain reference and defect map along X to match the movies."),
        new("Microscope.GainFlipY", "Camera", "Flip gain Y", WarpTomoSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Flip the gain reference and defect map along Y to match the movies."),
        new("Microscope.GainTranspose", "Camera", "Transpose gain", WarpTomoSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Transpose the gain reference and defect map (swap X and Y) to match the movies."),
        new("Microscope.EerFrameGroups", "Camera", "EER frame groups", WarpTomoSetupControl.Int, "groups", Min: 1, Max: 10000, Shown: s => !MovieCommands.IsNotEerPattern(s.Input.MoviePattern),
            Help: "The number of groups the raw EER frames of a movie are combined into, i.e. its frames."),
        new("Microscope.PixelSizeAngstrom", "Optics & dose", "Unbinned pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", Max: 100, Step: .0001, Placeholder: "Required",
            Help: "The movies' pixel size, not counting any super-resolution."),
        new("Microscope.BinnedPixelSizeAngstrom", "Optics & dose", "Binned pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", Max: 100, Step: .001, Placeholder: "Unbinned",
            Help: "The pixel size the tilt averages are binned to; every later stage reads them."),
        new("Microscope.DosePerTiltElectronsPerA2", "Optics & dose", "Dose per tilt", WarpTomoSetupControl.Decimal, "e⁻/Å²", Max: 1000, Step: .01,
            Help: "The exposure of one tilt movie."),
        new("Microscope.VoltageKv", "Optics & dose", "Voltage", WarpTomoSetupControl.Int, "kV", Max: 1000, Help: "The microscope's acceleration voltage."),
        new("Microscope.CsMillimeter", "Optics & dose", "Spherical aberration", WarpTomoSetupControl.Decimal, "mm", Max: 100, Step: .1, Help: "The microscope's spherical aberration."),
        new("Microscope.AmplitudeContrast", "Optics & dose", "Amplitude contrast", WarpTomoSetupControl.Decimal, "fraction", Max: 1, Step: .01,
            Help: "The sample's amplitude contrast, usually 0.07–0.10 for cryo."),
        new("Microscope.PhasePlate", "Optics & dose", "Phase plate", WarpTomoSetupControl.Switch, Advanced: true, Help: "Fit the phase shift of a phase plate."),

        new("MotionAndCtf.ManualMotionGrid", "Motion", "Set motion grid manually", WarpTomoSetupControl.Switch, Advanced: true,
            Help: "Use a fixed motion grid instead of one sized by each tilt's field of view and dose."),
        new("MotionAndCtf.MotionGridX", "Motion", "Motion grid X", WarpTomoSetupControl.Int, "nodes", true, 1, 100, Shown: s => s.MotionAndCtf.ManualMotionGrid,
            Help: "Motion model grid nodes along X."),
        new("MotionAndCtf.MotionGridY", "Motion", "Motion grid Y", WarpTomoSetupControl.Int, "nodes", true, 1, 100, Shown: s => s.MotionAndCtf.ManualMotionGrid,
            Help: "Motion model grid nodes along Y."),
        new("MotionAndCtf.MotionGridTime", "Motion", "Motion grid time", WarpTomoSetupControl.Int, "nodes", true, 1, 1000, Shown: s => s.MotionAndCtf.ManualMotionGrid,
            Help: "Motion model grid nodes over the frames."),
        new("MotionAndCtf.MotionLowResolutionAngstrom", "Motion", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", true, Max: 10000,
            Help: "The lowest resolution the motion fit considers."),
        new("MotionAndCtf.MotionHighResolutionAngstrom", "Motion", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", true, Max: 10000, Step: .1,
            Help: "The highest resolution the motion fit considers."),
        new("MotionAndCtf.MotionBfactorA2", "Motion", "B-factor", WarpTomoSetupControl.Decimal, "Å²", true, -1e5, 0, 10,
            Help: "Downweights higher spatial frequencies in the motion fit."),
        new("MotionAndCtf.SkipFirstGroups", "Motion", "Skip first", WarpTomoSetupControl.Int, "frames", true, Max: 10000, Note: s => Eer(s) ? "Counted in EER frame groups" : null,
            Help: "Frames left out at the start of each tilt's average."),
        new("MotionAndCtf.SkipLastGroups", "Motion", "Skip last", WarpTomoSetupControl.Int, "frames", true, Max: 10000, Note: s => Eer(s) ? "Counted in EER frame groups" : null,
            Help: "Frames left out at the end of each tilt's average."),
        new("MotionAndCtf.CtfLowResolutionAngstrom", "Tilt CTF", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000,
            Help: "The lowest resolution each tilt's CTF fit considers."),
        new("MotionAndCtf.CtfHighResolutionAngstrom", "Tilt CTF", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000, Step: .1, Note: Nyquist,
            Help: "The highest resolution each tilt's CTF fit considers."),
        new("MotionAndCtf.DefocusMinMicrometer", "Tilt CTF", "Minimum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1,
            Help: "The lowest defocus the fit explores; positive is underfocus."),
        new("MotionAndCtf.DefocusMaxMicrometer", "Tilt CTF", "Maximum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1,
            Help: "The highest defocus the fit explores; positive is underfocus."),
        new("MotionAndCtf.CtfWindowPx", "Tilt CTF", "Spectrum window", WarpTomoSetupControl.Int, "px", true, 64, 4096, 2,
            Help: "The patch size for CTF estimation, in binned pixels."),

        new("Completion.MinimumTilts", "Series", "Minimum tilts", WarpTomoSetupControl.Int, "tilts", Min: 1, Max: 1000,
            Help: "A series with fewer tilts is not complete, whatever else says it is."),
        new("Completion.ExpectedTilts", "Series", "Expected tilts", WarpTomoSetupControl.OptionalInt, "tilts", Min: 1, Max: 1000, Placeholder: "Any",
            Help: "A series with this many tilts is complete after 60 s without a new one."),
        new("Completion.QuietFloorMinutes", "Series", "Quiet time floor", WarpTomoSetupControl.Decimal, "min", Max: 1440, Step: .5,
            Help: "A series is complete once no tilt arrived for its quiet time, which is at least this long."),
        new("Completion.QuietFactorMedianGaps", "Series", "Quiet time factor", WarpTomoSetupControl.Decimal, "× median gap", true, Max: 100, Step: .5,
            Help: "The quiet time is this many median gaps between the series' tilts, between the floor and the cap."),
        new("Completion.QuietCapMinutes", "Series", "Quiet time cap", WarpTomoSetupControl.Decimal, "min", true, Max: 1440, Help: "The quiet time is at most this long."),
        new("Completion.MissingMovieTimeoutMinutes", "Missing movies", "Missing-movie timeout", WarpTomoSetupControl.Decimal, "min", true, Max: 1440,
            Help: "How long to wait for a tilt's movie once the mdoc lists the tilt."),
        new("Completion.AfterTimeout", "Missing movies", "After the timeout", WarpTomoSetupControl.Choice, Advanced: true,
            Help: "Whether a series drops the tilts whose movies are still missing, or keeps waiting for them."),

        new("Import.InvertTiltAngles", "Tilt angles", "Invert tilt angles", WarpTomoSetupControl.Switch, Help: "Inversion is usually needed to match IMOD's geometric handedness."),
        new("Import.TiltZeroing", "Tilt angles", "Tilt zeroing", WarpTomoSetupControl.Choice,
            Help: "Subtract a fixed offset from the tilt angles, or set the brightest tilt near 0° to zero."),
        new("Import.TiltOffsetDegrees", "Tilt angles", "Tilt angle offset", WarpTomoSetupControl.OptionalDecimal, "°", Min: -90, Max: 90, Step: .1, Placeholder: "None",
            Shown: s => s.Import.TiltZeroing == WarpTomoTiltZeroing.ManualOffset, Help: "Subtracted from each mdoc tilt angle to compensate for pre-tilt."),
        new("Import.MaxTiltDegrees", "Tilt exclusion", "Maximum tilt angle", WarpTomoSetupControl.Decimal, "°", Max: 90, Help: "Exclude every tilt above this absolute tilt angle."),
        new("Import.MinIntensityPercent", "Tilt exclusion", "Minimum intensity", WarpTomoSetupControl.Decimal, "%", Max: 100, Step: 5,
            Help: "Of the zero tilt × cos(angle); from the zero tilt outward, the first darker tilt is excluded with every tilt beyond it."),
        new("Import.MaxTiltMotionAngstrom", "Tilt exclusion", "Maximum tilt motion", WarpTomoSetupControl.OptionalDecimal, "Å", true, Max: 10000, Step: .1, Placeholder: "No limit",
            Help: "Exclude tilts with more mean frame motion, and tilts without a measurement."),
        new("Import.WorstTiltCtfAngstrom", "Tilt exclusion", "Worst tilt CTF fit", WarpTomoSetupControl.OptionalDecimal, "Å", true, Max: 1000, Step: .1, Placeholder: "No limit",
            Help: "Exclude tilts whose CTF fit is worse, and tilts without a fit."),
        new("Import.MinUsableTilts", "Tilt exclusion", "Minimum usable tilts", WarpTomoSetupControl.Int, "tilts", true, 1, 1000,
            Help: "A series with fewer tilts left after every exclusion fails to import."),
        new("Import.TomogramXPx", "Tomogram", "Tomogram X", WarpTomoSetupControl.OptionalInt, "unbinned px", Min: 2, Max: 1e5, Step: 2, Placeholder: "Needed for import",
            Help: "The tomogram's size along X in unbinned pixels.", Note: s => TomogramNote(s, s.Import.TomogramXPx)),
        new("Import.TomogramYPx", "Tomogram", "Tomogram Y", WarpTomoSetupControl.OptionalInt, "unbinned px", Min: 2, Max: 1e5, Step: 2, Placeholder: "Needed for import",
            Help: "The tomogram's size along Y in unbinned pixels.", Note: s => TomogramNote(s, s.Import.TomogramYPx)),
        new("Import.TomogramZPx", "Tomogram", "Tomogram Z", WarpTomoSetupControl.OptionalInt, "unbinned px", Min: 2, Max: 1e5, Step: 2, Placeholder: "Needed for import",
            Help: "The tomogram's thickness in unbinned pixels.", Note: s => TomogramNote(s, s.Import.TomogramZPx)),

        new("Alignment.Aligner", "Aligner", "Aligner", WarpTomoSetupControl.Choice, Help: "The program that aligns each tilt series."),
        new("Alignment.AlignmentPixelSizeAngstrom", "Aligner", "Alignment pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .5,
            Help: "The tilt images are rescaled to this pixel size for alignment; normally 10–15 Å for cryo data."),
        new("Alignment.PatchSizeAngstrom", "Aligner", "Patch size", WarpTomoSetupControl.Decimal, "Å", Max: 10000, Step: 10, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoPatchTracking,
            Help: "The patch size for Etomo's patch tracking."),
        new("Alignment.FiducialDiameterNanometer", "Aligner", "Fiducial diameter", WarpTomoSetupControl.Decimal, "nm", Max: 1000, Step: .5, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoFiducials,
            Help: "The diameter of the fiducial markers."),
        new("Alignment.Fiducials", "Aligner", "Fiducials to track", WarpTomoSetupControl.Int, "fiducials", true, Min: 1, Max: 1000, Shown: s => s.Alignment.Aligner == WarpTomoAligner.EtomoFiducials,
            Help: "How many fiducials Etomo finds per field of view."),
        new("Alignment.ExpectedThicknessAngstrom", "Aligner", "Expected sample thickness", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 1e5, Step: 10, Placeholder: "Estimated", Shown: AreTomo,
            Help: "The sample's thickness along Z for AreTomo; AreTomo 2 takes the tomogram's thickness without one, AreTomo 3 measures it."),
        new("Alignment.LocalPatchesX", "Aligner", "Local patches X", WarpTomoSetupControl.OptionalInt, "patches", true, Min: 1, Max: 100, Placeholder: "None", Shown: AreTomo,
            Help: "AreTomo's local alignment patches along X; none aligns globally only."),
        new("Alignment.LocalPatchesY", "Aligner", "Local patches Y", WarpTomoSetupControl.OptionalInt, "patches", true, Min: 1, Max: 100, Placeholder: "None", Shown: AreTomo,
            Help: "AreTomo's local alignment patches along Y; none aligns globally only."),
        new("Alignment.MinFieldOfViewPercent", "Results", "Minimum field of view", WarpTomoSetupControl.Decimal, "%", true, Max: 100,
            Help: "Exclude tilts that hold less of the tomogram's field of view because of excessive shifts."),
        new("Alignment.DeleteIntermediateFiles", "Results", "Delete the aligner's files", WarpTomoSetupControl.Switch, Advanced: true,
            Help: "Delete the aligner's files once its alignment is imported; the tilt stack stays."),

        new("Checkpoint.TiltAxis", "Tilt axis", "Tilt axis", WarpTomoSetupControl.Choice, Help: "Estimate the tilt axis from the first series, or use a known one."),
        new("Checkpoint.SeriesForTiltAxis", "Tilt axis", "Series for the axis", WarpTomoSetupControl.Int, "series", Min: 1, Max: 1000,
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Estimate,
            Help: "How many of the first aligned series the tilt axis is estimated from; other series wait at the checkpoint until then."),
        new("Checkpoint.AxisSearchPasses", "Tilt axis", "Search passes", WarpTomoSetupControl.Int, "passes", Min: 1, Max: 10,
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Estimate && AreTomo(s),
            Help: "AreTomo's tilt axis converges over several searches: each pass searches again from the previous pass' consensus, and the last pass' consensus is fixed."),
        new("Checkpoint.StartingAxisDegrees", "Tilt axis", "Starting axis", WarpTomoSetupControl.OptionalDecimal, "°", Min: -360, Max: 360, Step: .1, Placeholder: "From the mdoc",
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Estimate, Help: "Where the tilt axis search starts."),
        new("Checkpoint.KnownAxisDegrees", "Tilt axis", "Known axis", WarpTomoSetupControl.OptionalDecimal, "°", Min: -360, Max: 360, Step: .1, Placeholder: "Required",
            Shown: s => s.Checkpoint.TiltAxis == WarpTomoAxisSource.Known, Help: "The tilt axis every series is aligned with."),
        new("Checkpoint.DefocusHandedness", "Defocus handedness", "Defocus handedness", WarpTomoSetupControl.Choice,
            Help: "Estimate whether the defocus gradient is flipped from the first series' CTF, or set it."),
        new("Checkpoint.SeriesForHandedness", "Defocus handedness", "Series for the handedness", WarpTomoSetupControl.Int, "series", Min: 1, Max: 1000,
            Shown: s => s.Checkpoint.DefocusHandedness == WarpTomoHandedness.Estimate,
            Help: "How many of the first aligned series the defocus handedness is estimated from, once the tilt axis is in."),

        new("MissAlignment.Enabled", "", "MissAlignment", WarpTomoSetupControl.Switch, Help: "Refine each series' alignment with MissAlignment."),
        new("MissAlignment.WarpGridX", "Refinement", "Warp grid X", WarpTomoSetupControl.Int, "nodes", true, 1, 10,
            Help: "Nodes along X of the image warp grid its local refinement steps fit."),
        new("MissAlignment.WarpGridY", "Refinement", "Warp grid Y", WarpTomoSetupControl.Int, "nodes", true, 1, 10,
            Help: "Nodes along Y of the image warp grid its local refinement steps fit."),
        new("MissAlignment.PatchBatch", "Refinement", "Patch batch", WarpTomoSetupControl.Int, "patches", true, 1, 1024,
            Help: "Patches per model evaluation: sets memory use and throughput, not the result."),
        new("MissAlignment.OnFailedStep", "Refinement", "When a step fails", WarpTomoSetupControl.Choice, Advanced: true,
            Help: "Keep the steps that completed, or revert the series to its global alignment."),

        new("SeriesCtf.LowResolutionAngstrom", "Search range", "Low-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000,
            Help: "The lowest resolution the tilt-series CTF fit considers."),
        new("SeriesCtf.HighResolutionAngstrom", "Search range", "High-resolution limit", WarpTomoSetupControl.Decimal, "Å", Max: 1000, Step: .1, Note: Nyquist,
            Help: "The highest resolution the tilt-series CTF fit considers."),
        new("SeriesCtf.DefocusMinMicrometer", "Search range", "Minimum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1,
            Help: "The lowest defocus the fit explores; positive is underfocus."),
        new("SeriesCtf.DefocusMaxMicrometer", "Search range", "Maximum defocus", WarpTomoSetupControl.Decimal, "µm", Max: 100, Step: .1,
            Help: "The highest defocus the fit explores; positive is underfocus."),
        new("SeriesCtf.WindowPx", "Search range", "Spectrum window", WarpTomoSetupControl.Int, "px", true, 128, 4096, 2,
            Help: "The patch size for CTF estimation, in binned pixels."),

        new("Reconstruction.PixelSizeAngstrom", "Tomogram", "Tomogram pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .5,
            Note: s => WarpTomoSession.ReconstructionVoxels(s) is { } v ? $"{v.X} × {v.Y} × {v.Z} voxels" : null, Help: "The pixel size of the reconstructed tomograms."),
        new("Reconstruction.NormalizeTilts", "Tomogram", "Normalize tilt images", WarpTomoSetupControl.Switch, Advanced: true, Help: "Convert each tilt to contrast, I/Ī − 1, and scale the series to an RMS standard deviation of 1. Needs averages proportional to electron counts, without an offset or high-pass."),
        new("Reconstruction.InvertContrast", "Tomogram", "Invert contrast", WarpTomoSetupControl.Switch, Advanced: true,
            Help: "Invert the contrast, so density that is dark in the tilt images is bright in the tomogram."),
        new("Reconstruction.HalvesFrom", "Tomogram", "Half-tomograms from", WarpTomoSetupControl.Choice, Advanced: true,
            Help: "What the half-tomograms the denoiser trains on are reconstructed from: odd and even frames, or alternating tilts, which works less well."),
        new("Reconstruction.OnlyFullySampledVoxels", "Tomogram", "Only fully sampled voxels", WarpTomoSetupControl.Switch, Advanced: true,
            Help: "Mask out voxels some tilt images miss because of excessive shifts."),

        new("Denoising.Enabled", "", "Denoise tomograms", WarpTomoSetupControl.Switch, Help: "Denoise the tomograms with a model trained on their half-tomograms."),
        new("Denoising.Base", "Model", "Base model", WarpTomoSetupControl.Choice, Help: "The model the first training fine-tunes."),
        new("Denoising.ModelFile", "Model", "Model file", WarpTomoSetupControl.File, Shown: s => s.Denoising.Base == WarpTomoDenoiserBase.ModelFile,
            Help: "The denoiser model the first training fine-tunes."),
        new("Denoising.FirstTrainingAfterTomograms", "Training", "First training after", WarpTomoSetupControl.Int, "tomograms", Min: 1, Max: 10000,
            Help: "The denoiser trains once this many tomograms are reconstructed."),
        new("Denoising.KeepRetraining", "Training", "Keep retraining", WarpTomoSetupControl.Switch, Help: "Train the denoiser again as more tomograms are reconstructed."),
        new("Denoising.RetrainEveryTomograms", "Training", "Retrain every", WarpTomoSetupControl.Int, "tomograms", Min: 1, Max: 10000, Shown: s => s.Denoising.KeepRetraining,
            Help: "The denoiser trains again after this many more tomograms."),
        new("Denoising.TrainingIterations", "Training", "Training iterations", WarpTomoSetupControl.Int, "iterations", true, 1, 1e6, 100, Help: "Iterations of each training."),
        new("Denoising.TrainOnAtMostTomograms", "Training", "Train on at most", WarpTomoSetupControl.OptionalInt, "tomograms", true, 1, 10000, Placeholder: "All",
            Help: "The most tomograms a training uses."),
        new("Denoising.RedenoiseAutomatically", "Training", "Re-denoise earlier tomograms", WarpTomoSetupControl.Switch,
            Help: "Denoise the earlier tomograms again with each new denoiser version."),

        new("TemplateMatching.Enabled", "", "Template matching", WarpTomoSetupControl.Switch, Help: "Match a template in each tomogram to pick particles."),
        new("TemplateMatching.TemplateSource", "Template", "Template source", WarpTomoSetupControl.Template, Help: "Where the template comes from."),
        new("TemplateMatching.EmdbEntry", "Template", "EMDB entry", WarpTomoSetupControl.Template, Help: "Download the EMDB entry with this ID and use its main map."),
        new("TemplateMatching.TemplatePath", "Template", "Map file", WarpTomoSetupControl.Template, Help: "The template's map file."),
        new("TemplateMatching.TemplateJobId", "Template", "Template job", WarpTomoSetupControl.Template, Help: "The job whose output map is the template."),
        new("TemplateMatching.TemplatePort", "Template", "Template output", WarpTomoSetupControl.Template, Help: "The job output the template map comes from."),
        new("TemplateMatching.TemplateMapIndex", "Template", "Template map", WarpTomoSetupControl.Template, Help: "Which of the output's maps is the template."),
        new("TemplateMatching.DiameterAngstrom", "Template", "Template diameter", WarpTomoSetupControl.Decimal, "Å", Max: 10000, Step: 10, Help: "The template's diameter."),
        new("TemplateMatching.Symmetry", "Template", "Template symmetry", WarpTomoSetupControl.Symmetry, Help: "The template's point-group symmetry, e.g. C1, D7, O."),
        new("TemplateMatching.TemplatePixelSizeAngstrom", "Template", "Template pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", true, Max: 100, Step: .001, Placeholder: "Map header",
            Help: "The template's pixel size; empty takes the map header's."),
        new("TemplateMatching.FlipTemplate", "Template", "Flip template", WarpTomoSetupControl.Switch, Help: "Mirror the template along X to flip its handedness."),
        new("TemplateMatching.SamplingHealpixOrder", "Search", "Angular sampling", WarpTomoSetupControl.Healpix,
            Help: "The angular search step, by HEALPix order: 2 is 15°, 3 is 7.5°, 4 is 3.75°."),
        new("TemplateMatching.LowpassNyquist", "Search", "Low-pass", WarpTomoSetupControl.Decimal, "× Nyquist", true, Max: 1, Step: .05,
            Help: "A Gaussian low-pass applied to the template and tomogram; 1 is none."),
        new("TemplateMatching.LowpassSigmaNyquist", "Search", "Low-pass falloff", WarpTomoSetupControl.Decimal, "× Nyquist", true, Max: 1, Step: .05,
            Help: "The low-pass's sigma; larger falls off more slowly."),
        new("TemplateMatching.TiltRangeDegrees", "Search", "Tilt range limit", WarpTomoSetupControl.OptionalDecimal, "°", true, Max: 90, Placeholder: "None",
            Help: "Limits the angle between the template's Z axis and the tomogram's XY plane to ± this, e.g. for filaments lying flat."),
        new("TemplateMatching.MaxMissingTilts", "Search", "Coverage limit", WarpTomoSetupControl.OptionalInt, "missing tilts", true, Max: 1000, Placeholder: "None",
            Help: "Search only where at most this many tilts miss the position; none leaves visibility to the pose refinement."),
        new("TemplateMatching.BatchOrientations", "Search", "Batch", WarpTomoSetupControl.Int, "orientations", true, 1, 1024,
            Help: "Orientations evaluated at once; memory grows with it, and more than 32 rarely speeds it up."),
        new("TemplateMatching.MaxCandidatesPerTomogram", "Peaks", "Maximum candidates", WarpTomoSetupControl.Int, "per tomogram", Min: 1, Max: 1e6, Step: 100,
            Help: "The most candidate positions per tomogram; all are refined before the final spatial suppression."),
        new("TemplateMatching.PeakDistanceAngstrom", "Peaks", "Peak distance", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 10000, Placeholder: "Half the diameter",
            Help: "The smallest distance between picks."),
        new("TemplateMatching.TophatFilter", "Peaks", "Tophat filter connectivity", WarpTomoSetupControl.OptionalInt, Advanced: true, Min: 1, Max: 100, Placeholder: "Off",
            Help: "Filters peaks by sharpness with a tophat transform of this connectivity; higher filters less (Chaillet et al. 2025)."),
        new("TemplateMatching.OrientationsPerVoxel", "Pose refinement", "Orientations per voxel", WarpTomoSetupControl.Int, "orientations", true, Min: 1, Max: 1000,
            Help: "The best orientations kept per voxel for pose refinement; GPU memory is 8 bytes per orientation and padded voxel."),
        new("TemplateMatching.RefinementStartsPerPeak", "Pose refinement", "Refinement starts", WarpTomoSetupControl.Int, "per peak", true, 1, 1000,
            Help: "The most starting orientations refined per peak, taken from the best matches at the peak and the six positions next to it."),
        new("TemplateMatching.PoseRefinementPixelSizeAngstrom", "Pose refinement", "Pose refinement pixel size", WarpTomoSetupControl.OptionalDecimal, "Å/px", Max: 100, Step: .1,
            Placeholder: "Global", Help: "The finest pixel size poses are refined at, no larger than the global search's."),

        new("ParticleExport.Enabled", "", "Particle export", WarpTomoSetupControl.Switch, Help: "Export the picked particles of each tomogram."),
        new("ParticleExport.ParticleType", "Particles", "Particle type", WarpTomoSetupControl.Choice, Help: "Export particles as 2D tilt series or as subtomograms."),
        new("ParticleExport.StackFormat", "Particles", "Tilt-stack format", WarpTomoSetupControl.Choice, Shown: s => s.ParticleExport.ParticleType == WarpTomoParticleType.TiltSeries,
            Help: "Beam exports raw images, not CTF-premultiplied and not normalized; RELION exports CTF-premultiplied ones."),
        new("ParticleExport.OutputPixelSizeAngstrom", "Particles", "Output pixel size", WarpTomoSetupControl.Decimal, "Å/px", Max: 100, Step: .1, Help: "The particles' pixel size."),
        new("ParticleExport.DiameterAngstrom", "Particles", "Particle diameter", WarpTomoSetupControl.OptionalDecimal, "Å", Max: 10000, Step: 10, Placeholder: "Template's",
            Help: "The particles' diameter; empty takes the template's."),
        new("ParticleExport.BoxPx", "Particles", "Box size", WarpTomoSetupControl.OptionalInt, "px", Min: 2, Max: 4096, Step: 2, Placeholder: "From the diameter",
            Help: "The particles' box size in pixels or voxels.",
            Note: s => s.ParticleExport.BoxPx == null && s.ParticleExport.OutputPixelSizeAngstrom > 0
                ? $"{WarpTomoSession.ParticleExportSpec(s).BoxPx} px: {ParticleExportRules.DiametersPerBox} × the diameter, FFT-friendly" : null),
        new("ParticleExport.MaxTilts", "Tilts", "Maximum tilts", WarpTomoSetupControl.OptionalInt, "tilts", Min: 1, Max: 1000, Placeholder: "All",
            Help: "The most tilts exported per particle, lowest exposure first."),
        new("ParticleExport.MaxMissingTilts", "Tilts", "Maximum missing tilts", WarpTomoSetupControl.Int, "tilts", true, Max: 1000,
            Shown: s => s.ParticleExport.ParticleType == WarpTomoParticleType.TiltSeries, Help: "Particles missing from more tilts are left out.")
    ];

    private static readonly Dictionary<string, WarpTomoSetupField> BySetting = Fields.ToDictionary(f => f.Setting, StringComparer.Ordinal);
    public static WarpTomoSetupField Field(string setting) => BySetting.GetValueOrDefault(setting);
    public static IEnumerable<WarpTomoSetupField> On(WarpTomoSetupPage page) => Fields.Where(f => f.Page == page);
    /// <summary>The page a setting is on, by its section.</summary>
    public static WarpTomoSetupPage PageOf(string setting) => Enum.Parse<WarpTomoSetupPage>(setting[..setting.IndexOf('.')]);

    /// <summary>A value as Setup shows it, from its text in a <see cref="SettingChange"/>, with the unit.</summary>
    public static string Format(WarpTomoSetupField field, string text)
    {
        if (field == null) return text;
        if (string.IsNullOrEmpty(text)) return field.Placeholder.Length > 0 ? field.Placeholder.ToLowerInvariant() : "none";
        string value = field.Control switch
        {
            WarpTomoSetupControl.Switch => text == "true" ? "on" : "off",
            WarpTomoSetupControl.Choice => ChoiceLabel(SettingPaths<WarpTomoSettings>.TypeOf(field.Setting), text),
            WarpTomoSetupControl.Template when field.Setting == "TemplateMatching.TemplateSource" => ChoiceLabel(SettingPaths<WarpTomoSettings>.TypeOf(field.Setting), text),
            WarpTomoSetupControl.List => text.StartsWith('[') ? string.Join(", ", JsonSerializer.Deserialize<string[]>(text) ?? []) : text,
            WarpTomoSetupControl.Healpix => int.TryParse(text, out int order) && order is >= 0 and <= 20 ? Refund.UIFields.UiHealpix.Angle(order) : text,
            WarpTomoSetupControl.Folder or WarpTomoSetupControl.File => Path.GetFileName(text.TrimEnd('/')) is { Length: > 0 } name ? name : text,
            // A value as entered: a change in the fourth decimal of a pixel size is still a change.
            _ => decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal number) ? number.ToString("0.######") : text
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
