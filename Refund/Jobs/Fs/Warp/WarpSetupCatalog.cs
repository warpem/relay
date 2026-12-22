using System.Globalization;
using System.Text.Json;
using Refund.Services.Warp;

namespace Refund.Jobs.Fs.Warp;

/// <summary>Setup's pages, in the rail's order: the stages' pages in pipeline order between Input and the queue.</summary>
public enum WarpSetupPage { Summary, Input, Microscope, Motion, Junk, Ctf, Denoising, Picking, Workers, History }

/// <summary>How a setting is edited; <see cref="Elsewhere"/> settings are edited by their own controls (the folder rows, presets, Inspect picking).</summary>
public enum WarpSetupControl { Decimal, Int, Switch, Text, File, Elsewhere }

/// <summary>
/// One setting as Setup shows it: its path in <see cref="WarpSettings"/> (as <see cref="Refund.Services.LiveSession.SettingChange.Setting"/>),
/// its page and the group it sits in there ("" for the stage's own switch, shown in the page header), its label and unit,
/// how it is edited, its range, and when it shows. <see cref="Note"/> is a line under the field that depends on the other
/// settings, e.g. the Nyquist limit.
/// </summary>
public sealed record WarpSetupField(string Setting, WarpSetupPage Page, string Group, string Label, WarpSetupControl Control, string Unit = "", bool Advanced = false,
    double Min = 0, double Max = 1e6, double Step = 1, string Placeholder = "", string Help = "", Func<WarpSettings, bool> Shown = null,
    Func<WarpSettings, string> Note = null)
{
    /// <summary>The label with its unit, as the field shows it: "Unbinned pixel size (Å/px)".</summary>
    public string FullLabel => Unit.Length == 0 ? Label : $"{Label} ({Unit})";
    public bool ShownFor(WarpSettings s) => Shown?.Invoke(s) ?? true;
}

/// <summary>Every movie-session setting Setup shows, by page and group in pipeline order, and how Setup shows its values.</summary>
public static class WarpSetupCatalog
{
    private static string Number(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static bool CorrectsCamera(WarpSettings s) => s.CorrectGain || s.CorrectDefects && WarpSession.MayHoldNonEer(s);
    private const string Optics = "Optics", Exposure = "Exposure", Camera = "Camera corrections", OpticsGroups = "Optics groups", Discovery = "Discovery";

    public static readonly IReadOnlyList<WarpSetupField> Fields =
    [
        new("Folders", WarpSetupPage.Input, "", "Movie folders", WarpSetupControl.Elsewhere),
        new("CorrectGain", WarpSetupPage.Input, Camera, "Gain correction", WarpSetupControl.Switch,
            Help: "Correct each movie's sensor gain pattern with its folder's gain reference."),
        new("GainFlipX", WarpSetupPage.Input, Camera, "Flip gain X", WarpSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Flip the gain references and the defect map along X to match the movies."),
        new("GainFlipY", WarpSetupPage.Input, Camera, "Flip gain Y", WarpSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Flip the gain references and the defect map along Y to match the movies."),
        new("GainTranspose", WarpSetupPage.Input, Camera, "Transpose gain", WarpSetupControl.Switch, Shown: CorrectsCamera,
            Help: "Transpose the gain references and the defect map (swap X and Y) to match the movies."),
        new("CorrectDefects", WarpSetupPage.Input, Camera, "Defect correction", WarpSetupControl.Switch, Shown: WarpSession.MayHoldNonEer,
            Help: "Correct bad pixels of TIFF and MRC movies with a defect map; EER movies are read without it."),
        new("DefectsPath", WarpSetupPage.Input, Camera, "Defect map", WarpSetupControl.File, Shown: s => s.CorrectDefects && WarpSession.MayHoldNonEer(s),
            Help: "The defect map: 0 is a good pixel, 1 a bad one."),
        new("EpuOpticsGroups", WarpSetupPage.Input, OpticsGroups, "Optics groups from EPU", WarpSetupControl.Switch,
            Help: "Export each folder's micrographs in optics groups by EPU's beam shift."),
        new("EpuGroupRadius", WarpSetupPage.Input, OpticsGroups, "Beam shift grouping radius", WarpSetupControl.Decimal, "a.u.", true, .001, 10, .005,
            Shown: s => s.EpuOpticsGroups, Help: "Beam shifts within this radius share a group: 0.05 groups by hole, about 0.01 by shot."),
        new("MinimumFileSizeMb", WarpSetupPage.Input, Discovery, "Minimum file size", WarpSetupControl.Decimal, "MB", true, 0, 1e6, 1,
            Help: "Movies smaller than this wait until they grow, e.g. while they are still being written."),

        new("Preset", WarpSetupPage.Microscope, "", "Preset", WarpSetupControl.Elsewhere),
        new("Pixel", WarpSetupPage.Microscope, Optics, "Unbinned pixel size", WarpSetupControl.Decimal, "Å/px", Min: .01, Max: 1000, Step: .0001,
            Help: "The movies' pixel size, not counting any super-resolution."),
        new("TargetPixelSize", WarpSetupPage.Microscope, Optics, "Binned pixel size", WarpSetupControl.Decimal, "Å/px", Min: .01, Max: 1000, Step: .0001,
            Help: "The pixel size the averages are binned to; every later stage reads them."),
        new("Voltage", WarpSetupPage.Microscope, Optics, "Voltage", WarpSetupControl.Int, "kV", Min: 10, Max: 2000, Step: 10),
        new("Cs", WarpSetupPage.Microscope, Optics, "Spherical aberration", WarpSetupControl.Decimal, "mm", Max: 10, Step: .01),
        new("Amplitude", WarpSetupPage.Microscope, Optics, "Amplitude contrast", WarpSetupControl.Decimal, Max: 1, Step: .01),
        new("TotalDose", WarpSetupPage.Microscope, Exposure, "Total dose", WarpSetupControl.Decimal, "e⁻/Å²", Min: .01, Max: 10000, Step: .1,
            Help: "The dose of a whole movie."),
        new("EerGrouping", WarpSetupPage.Microscope, Exposure, "EER frame groups", WarpSetupControl.Int, "groups", Min: 1, Max: WarpSession.MaxEerGroups,
            Shown: WarpSession.MayHoldEer, Help: "The number of groups an EER movie's raw frames are combined into, i.e. its frames."),

        new("MotionGridAuto", WarpSetupPage.Motion, "Motion model", "Automatic grid", WarpSetupControl.Switch,
            Help: "Size the motion grid from each movie's dose and dimensions."),
        new("MotionGrid", WarpSetupPage.Motion, "Motion model", "Grid width", WarpSetupControl.Int, Min: 1, Max: 100, Shown: s => !s.MotionGridAuto),
        new("MotionGridY", WarpSetupPage.Motion, "Motion model", "Grid height", WarpSetupControl.Int, Min: 1, Max: 100, Shown: s => !s.MotionGridAuto),
        new("MotionGridZ", WarpSetupPage.Motion, "Motion model", "Temporal grid", WarpSetupControl.Int, Min: 1, Max: 1000, Shown: s => !s.MotionGridAuto),
        new("MotionMin", WarpSetupPage.Motion, "Fit", "Low-resolution limit", WarpSetupControl.Decimal, "Å", true, 1, 10000, .1),
        new("MotionMax", WarpSetupPage.Motion, "Fit", "High-resolution limit", WarpSetupControl.Decimal, "Å", true, 1, 1000, .1),
        new("MotionBfactor", WarpSetupPage.Motion, "Fit", "B-factor", WarpSetupControl.Decimal, "Å²", true, -10000, 0, 10),
        new("SkipFirst", WarpSetupPage.Motion, "Averaging", "Skip first", WarpSetupControl.Int, "frames", true, 0, 10000,
            Note: s => WarpSession.MayHoldEer(s) ? $"EER movies skip frame groups, of {s.EerGrouping:N0}" : null),
        new("SkipLast", WarpSetupPage.Motion, "Averaging", "Skip last", WarpSetupControl.Int, "frames", true, 0, 10000,
            Note: s => WarpSession.MayHoldEer(s) ? $"Together the skips leave at least {(s.Denoise ? 2 : 1)} of the {s.EerGrouping:N0} EER frame groups" : null),

        new("DetectJunk", WarpSetupPage.Junk, "", "Junk detection", WarpSetupControl.Switch,
            Help: "Segment carbon, ice and other junk in each average."),

        new("CtfMin", WarpSetupPage.Ctf, "Fit range", "Low-resolution limit", WarpSetupControl.Decimal, "Å", Min: 1, Max: 1000, Step: .1),
        new("CtfMax", WarpSetupPage.Ctf, "Fit range", "High-resolution limit", WarpSetupControl.Decimal, "Å", Min: 1, Max: 1000, Step: .1,
            Note: s => $"No finer than {Number(2 * s.TargetPixelSize)} Å (2 × {Number(s.TargetPixelSize)} Å/px)"),
        new("DefocusMin", WarpSetupPage.Ctf, "Defocus", "Minimum defocus", WarpSetupControl.Decimal, "µm", Max: 100, Step: .01),
        new("DefocusMax", WarpSetupPage.Ctf, "Defocus", "Maximum defocus", WarpSetupControl.Decimal, "µm", Max: 100, Step: .01),
        new("CtfGridAuto", WarpSetupPage.Ctf, "Defocus", "Automatic defocus grid", WarpSetupControl.Switch,
            Help: "Size the defocus grid from each movie's dimensions."),
        new("CtfGridX", WarpSetupPage.Ctf, "Defocus", "Grid width", WarpSetupControl.Int, Min: 1, Max: 100, Shown: s => !s.CtfGridAuto),
        new("CtfGridY", WarpSetupPage.Ctf, "Defocus", "Grid height", WarpSetupControl.Int, Min: 1, Max: 100, Shown: s => !s.CtfGridAuto),
        new("FitPhase", WarpSetupPage.Ctf, "Model", "Phase plate", WarpSetupControl.Switch, Help: "Fit a phase plate's phase shift."),
        new("CtfWindow", WarpSetupPage.Ctf, "Model", "Spectrum window", WarpSetupControl.Int, "px", true, 128, 4096, 128),
        new("FitThickness", WarpSetupPage.Ctf, "Model", "Fit ice thickness", WarpSetupControl.Switch, Advanced: true),

        new("Denoise", WarpSetupPage.Denoising, "", "Denoising", WarpSetupControl.Switch,
            Help: "Denoise each average with a model trained on the session's movies; picking reads the denoised micrographs."),
        new("TrainCount", WarpSetupPage.Denoising, "Training", "Training sample", WarpSetupControl.Int, "movies", Min: 1, Max: 10000,
            Help: "The movies a model trains on; training starts once this many have training data."),
        new("PretrainedDenoiser", WarpSetupPage.Denoising, "Training", "Start from the pretrained model", WarpSetupControl.Switch,
            Help: "Start training from the pretrained model rather than from a model file or from scratch."),
        new("DenoiserStart", WarpSetupPage.Denoising, "Training", "Starting model", WarpSetupControl.File, Placeholder: "From scratch",
            Shown: s => !s.PretrainedDenoiser, Help: "The model file training starts from; empty trains from scratch."),
        new("TrainingEpochs", WarpSetupPage.Denoising, "Training", "Training epochs", WarpSetupControl.Int, Advanced: true, Min: 1, Max: 1000),
        new("FineTune", WarpSetupPage.Denoising, "Training", "Periodic fine-tuning", WarpSetupControl.Switch, Advanced: true,
            Help: "Fine-tune a new model as more movies arrive."),
        new("FineTuneEvery", WarpSetupPage.Denoising, "Training", "Fine-tune every", WarpSetupControl.Int, "movies", true, 1, 100000, 100, Shown: s => s.FineTune),
        new("EraseObjects", WarpSetupPage.Denoising, "Deconvolution", "Erase junk before deconvolution", WarpSetupControl.Switch, Advanced: true,
            Note: s => s.DetectJunk ? null : "Needs junk detection",
            Help: "Fill the junk with matched noise before deconvolving, and put it back afterwards."),

        new("PickingEnabled", WarpSetupPage.Picking, "", "Blob picking", WarpSetupControl.Switch, Help: "Pick particles and extract them from the movies."),
        new("Diameter", WarpSetupPage.Picking, "Picking", "Outer diameter", WarpSetupControl.Decimal, "Å", Min: 1, Max: 10000),
        new("InnerDiameter", WarpSetupPage.Picking, "Picking", "Inner diameter", WarpSetupControl.Decimal, "Å", Max: 10000,
            Note: s => s.InnerDiameter == 0 ? "Set a positive diameter to pick rings" :
                s.InnerDiameter > 0 && s.InnerDiameter < s.Diameter ? $"Ring width {Number((s.Diameter - s.InnerDiameter) / 2)} Å" : null),
        new("MinSeparation", WarpSetupPage.Picking, "Picking", "Minimum separation", WarpSetupControl.Decimal, "× diameter", Min: .1, Max: 5, Step: .05,
            Note: s => $"{s.Diameter * s.MinSeparation:0} Å between particle centers"),
        new("JunkDistance", WarpSetupPage.Picking, "Picking", "Distance from junk", WarpSetupControl.Decimal, "Å", Max: 10000, Step: 10, Shown: s => s.DetectJunk,
            Help: "Picks whose edge comes closer to junk than this are left out; 0 leaves out picks overlapping junk."),
        new("Box", WarpSetupPage.Picking, "Extraction", "Box size", WarpSetupControl.Int, "px", Min: 16, Max: 4096, Step: 8,
            Note: s => $"{s.Box * s.TargetPixelSize:0} Å at {Number(s.TargetPixelSize)} Å/px"),
        new("RescaleParticles", WarpSetupPage.Picking, "Extraction", "Rescale particles", WarpSetupControl.Switch),
        new("RescaledBox", WarpSetupPage.Picking, "Extraction", "Rescaled box size", WarpSetupControl.Int, "px", Min: 16, Max: 4096, Step: 2, Shown: s => s.RescaleParticles,
            Note: s => $"{Number(s.ParticlePixelSize)} Å/px"),
        new("ParticleBounds.MinCorrelation", WarpSetupPage.Picking, "", "Minimum correlation", WarpSetupControl.Elsewhere),
        new("ParticleBounds.MaxCorrelation", WarpSetupPage.Picking, "", "Maximum correlation", WarpSetupControl.Elsewhere),
        new("ParticleBounds.MinPower", WarpSetupPage.Picking, "", "Minimum power", WarpSetupControl.Elsewhere),
        new("ParticleBounds.MaxPower", WarpSetupPage.Picking, "", "Maximum power", WarpSetupControl.Elsewhere, Placeholder: "None"),
    ];

    private static readonly Dictionary<string, WarpSetupField> BySetting = Fields.ToDictionary(f => f.Setting, StringComparer.Ordinal);
    /// <summary>A setting's field; one folder's issues (<see cref="WarpSession.FolderSetting"/>) are the folders'.</summary>
    public static WarpSetupField Field(string setting) => BySetting.GetValueOrDefault(setting.StartsWith("Folders[", StringComparison.Ordinal) ? "Folders" : setting);
    public static IEnumerable<WarpSetupField> On(WarpSetupPage page) => Fields.Where(f => f.Page == page);
    /// <summary>The page a setting is on; one not in the catalog is on the summary.</summary>
    public static WarpSetupPage PageOf(string setting) => Field(setting)?.Page ?? WarpSetupPage.Summary;
    /// <summary>The folder number of a folder's issue setting; null for any other.</summary>
    public static int? FolderOf(string setting) =>
        setting.StartsWith("Folders[", StringComparison.Ordinal) && int.TryParse(setting.AsSpan(8, setting.Length - 9), out int n) ? n : null;

    /// <summary>A value as Setup shows it, from its JSON text in a <see cref="Refund.Services.LiveSession.SettingChange"/>, with the unit.</summary>
    public static string Format(WarpSetupField field, string text)
    {
        if (field == null) return text;
        if (string.IsNullOrEmpty(text)) return field.Placeholder.Length > 0 ? field.Placeholder.ToLowerInvariant() : "none";
        string value = field.Control switch
        {
            WarpSetupControl.Switch => text == "true" ? "on" : "off",
            WarpSetupControl.File => Path.GetFileName(text.TrimEnd('/')) is { Length: > 0 } name ? name : text,
            // A value as entered: a change in the fourth decimal of a pixel size is still a change.
            _ => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) ? number.ToString("0.######", CultureInfo.InvariantCulture) : text
        };
        return field.Unit.Length == 0 || value.Length == 0 || !char.IsDigit(value[^1]) ? value : $"{value} {field.Unit}";
    }

    /// <summary>The folders as a <see cref="Refund.Services.LiveSession.SettingChange"/> holds them, from its JSON text.</summary>
    public static IReadOnlyList<WarpInputFolder> Folders(string json) =>
        string.IsNullOrEmpty(json) || json == "null" ? [] : JsonSerializer.Deserialize<WarpInputFolder[]>(json, Refund.Services.LiveSession.SettingJson.Options) ?? [];
}
