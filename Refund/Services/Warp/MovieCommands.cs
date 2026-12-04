using System.Security.Cryptography;
using System.Text;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;
using Refund.Services.LiveSession;

namespace Refund.Services.Warp;

/// <summary>
/// What the motion, average and CTF commands of one movie take, for frame-series movies and tilt movies alike. A grid
/// dimension of 0 lets Warp size it. References not corrected for carry no path.
/// </summary>
internal sealed record MovieProcessing
{
    public decimal PixelSizeAngstrom { get; init; }
    /// <summary>The pixel size averages and fits are made at, Å.</summary>
    public decimal TargetPixelSizeAngstrom { get; init; }
    /// <summary>log2 of the target over the original pixel size.</summary>
    public decimal BinTimes { get; init; }
    public int EerGroups { get; init; }
    /// <summary>The dose of the whole movie, e⁻/Å².</summary>
    public decimal DosePerMovie { get; init; }
    public bool CorrectGain { get; init; }
    public string GainPath { get; init; } = "";
    public bool CorrectDefects { get; init; }
    public string DefectsPath { get; init; } = "";
    public bool GainFlipX { get; init; }
    public bool GainFlipY { get; init; }
    public bool GainTranspose { get; init; }
    public decimal MotionMinAngstrom { get; init; }
    public decimal MotionMaxAngstrom { get; init; }
    public decimal MotionBfactor { get; init; }
    public int MotionGridX { get; init; }
    public int MotionGridY { get; init; }
    public int MotionGridZ { get; init; }
    public int SkipFirst { get; init; }
    public int SkipLast { get; init; }
    public int CtfWindowPx { get; init; }
    public decimal CtfMinAngstrom { get; init; }
    public decimal CtfMaxAngstrom { get; init; }
    public decimal DefocusMinMicrometer { get; init; }
    public decimal DefocusMaxMicrometer { get; init; }
    public int VoltageKv { get; init; }
    public decimal CsMillimeter { get; init; }
    public decimal CcMillimeter { get; init; }
    public decimal Amplitude { get; init; }
    public bool FitPhase { get; init; }
    public bool FitThickness { get; init; }
    public int CtfGridX { get; init; }
    public int CtfGridY { get; init; }

    /// <summary>The worker options these settings make; the commands take their processing options from it.</summary>
    public OptionsWarp Options()
    {
        var o = new OptionsWarp();
        o.Import.PixelSize = PixelSizeAngstrom; o.Import.BinTimes = BinTimes; o.Import.BinnedPixelSize = TargetPixelSizeAngstrom;
        // Negative values: the number of EER groups, and the dose of the whole movie.
        o.Import.EERGroupFrames = -EerGroups; o.Import.DosePerAngstromFrame = -DosePerMovie;
        o.Import.GainPath = CorrectGain ? GainPath : ""; o.Import.CorrectGain = CorrectGain;
        o.Import.DefectsPath = CorrectDefects ? DefectsPath : ""; o.Import.CorrectDefects = CorrectDefects;
        o.Import.GainFlipX = GainFlipX; o.Import.GainFlipY = GainFlipY; o.Import.GainTranspose = GainTranspose;
        o.Movement.RangeMin = MotionMinAngstrom; o.Movement.RangeMax = MotionMaxAngstrom; o.Movement.Bfactor = MotionBfactor;
        o.Grids.MovementX = MotionGridX; o.Grids.MovementY = MotionGridY; o.Grids.MovementZ = MotionGridZ;
        o.CTF.Window = CtfWindowPx; o.CTF.RangeMin = CtfMinAngstrom; o.CTF.RangeMax = CtfMaxAngstrom;
        o.CTF.ZMin = DefocusMinMicrometer; o.CTF.ZMax = DefocusMaxMicrometer;
        o.CTF.Voltage = VoltageKv; o.CTF.Cs = CsMillimeter; o.CTF.Cc = CcMillimeter; o.CTF.Amplitude = Amplitude;
        o.CTF.DoPhase = FitPhase; o.CTF.FitThickness = FitThickness;
        o.Grids.CTFX = CtfGridX; o.Grids.CTFY = CtfGridY;
        o.Export.DoAverage = true; o.Export.DoStack = false; o.Export.SkipFirstN = SkipFirst; o.Export.SkipLastN = SkipLast;
        return o;
    }
}

/// <summary>The worker commands of a movie's motion, average and CTF stages, and the task that carries them.</summary>
internal static class MovieCommands
{
    public const int ThumbnailSize = 384;
    public const float ThumbnailRange = 3;

    /// <summary>Whether the pattern names EER movies, which are rendered without the defect map.</summary>
    public static bool IsEerPattern(string pattern) => Path.GetExtension(pattern ?? "").Equals(".eer", StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether the pattern names only TIFF or MRC movies, which have no EER frame groups.</summary>
    public static bool IsNotEerPattern(string pattern) => Path.GetExtension(pattern ?? "").ToLowerInvariant() is ".tif" or ".tiff" or ".mrc" or ".mrcs";

    /// <summary>An enabled reference Relay cannot read: every worker would fail to load it, so processing does not start.</summary>
    public static string UnreadableReference(bool correctGain, string gainPath, bool correctDefects, string defectsPath) =>
        correctGain && FileStats.Of(new FileInfo(gainPath)) == null ? "The gain reference cannot be read on Relay: " + gainPath :
        correctDefects && FileStats.Of(new FileInfo(defectsPath)) == null ? "The defect map cannot be read on Relay: " + defectsPath : null;

    public static NamedSerializableObject Load(string inputPath, MovieProcessing p) =>
        WorkerCommands.LoadStack(inputPath, p.PixelSizeAngstrom / p.TargetPixelSizeAngstrom, -p.EerGroups);

    public static NamedSerializableObject[] Motion(string inputPath, string processingPath, MovieProcessing p, OptionsWarp options) =>
        [Load(inputPath, p), WorkerCommands.MovieProcessMovement(processingPath, options.GetProcessingMovieMovement()), WorkerCommands.WaitAsyncTasks()];

    /// <summary>The average with its thumbnail and preview, and with <paramref name="halves"/> also its odd and even halves.</summary>
    public static NamedSerializableObject[] Average(string inputPath, string processingPath, string averagePath, string previewPath, int previewSize,
        bool halves, MovieProcessing p, OptionsWarp options)
    {
        var export = options.GetProcessingMovieExport();
        export.DoAverage = true; export.DoDenoise = halves; export.DoDenoiseDeconv = false; export.DoDeconv = false;
        return [Load(inputPath, p), WorkerCommands.MovieExportMovie(processingPath, export), WorkerCommands.WaitAsyncTasks(),
            WorkerCommands.MovieCreateThumbnail(processingPath, ThumbnailSize, ThumbnailRange),
            WorkerCommands.MicrographCreatePreview(averagePath, previewPath, previewSize), WorkerCommands.WaitAsyncTasks()];
    }

    /// <summary>The average's odd and even halves alone, leaving the average and its thumbnail as they are.</summary>
    public static NamedSerializableObject[] Halves(string inputPath, string processingPath, MovieProcessing p, OptionsWarp options)
    {
        var export = options.GetProcessingMovieExport();
        export.DoAverage = false; export.DoDenoise = true; export.DoDenoiseDeconv = false; export.DoDeconv = false;
        return [Load(inputPath, p), WorkerCommands.MovieExportMovie(processingPath, export), WorkerCommands.WaitAsyncTasks()];
    }

    public static NamedSerializableObject[] Ctf(string inputPath, string processingPath, MovieProcessing p, OptionsWarp options) =>
        [Load(inputPath, p), WorkerCommands.MovieProcessCTF(processingPath, options.GetProcessingMovieCTF()), WorkerCommands.WaitAsyncTasks()];

    /// <summary>
    /// The stages' commands in order, loading each movie once: a stage that loads the movie the previous one loaded reuses
    /// it. <c>Ends</c> holds the command count after each stage.
    /// </summary>
    public static (NamedSerializableObject[] Commands, int[] Ends) Batch(IReadOnlyList<NamedSerializableObject[]> stages)
    {
        var commands = new List<NamedSerializableObject>(); string loadedPath = null; var ends = new int[stages.Count];
        for (int i = 0; i < stages.Count; i++)
        {
            foreach (var command in stages[i])
            {
                if (command.Name == WorkerCommandNames.LoadStack)
                {
                    string path = (string)command.Content[0];
                    if (path == loadedPath) continue;
                    loadedPath = path;
                }
                commands.Add(command);
            }
            ends[i] = commands.Count;
        }
        return (commands.ToArray(), ends);
    }

    /// <summary>
    /// A GPU task whose workers hold the gain reference and defect map; a worker keeps its references while the init
    /// fingerprint stays the same, so a new revision of the same file (<paramref name="gainToken"/>,
    /// <paramref name="defectsToken"/>) loads anew.
    /// </summary>
    public static TaskItem Task(string id, string stage, MovieProcessing p, string gainToken, string defectsToken, NamedSerializableObject[] commands)
    {
        var item = new TaskItem
        {
            TaskId = id, Stage = stage, RequiresGpu = true,
            Init = [WorkerCommands.LoadGainRef(p.CorrectGain ? p.GainPath : "", p.GainFlipX, p.GainFlipY, p.GainTranspose, p.CorrectDefects ? p.DefectsPath : "")],
            Main = commands
        };
        item.ComputeInitFingerprint();
        item.InitFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{item.InitFingerprint}|{(p.CorrectGain ? gainToken : "")}|{(p.CorrectDefects ? defectsToken : "")}")));
        return item;
    }
}

/// <summary>
/// The gain reference or defect map the stage keys hold (<see cref="Token"/>), measured through links. Saved with the
/// session, and taken anew only while stopped: a file that cannot be read just now (moved, archived, a mount down)
/// keeps it, and so does one with the same contents (<see cref="Hash"/>) touched, or copied with the path pointed there.
/// </summary>
internal sealed record ReferenceRevision(string Path, string Token, long Length, long WriteTicks, string Hash)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, long), string> ContentHashes = new();

    /// <summary>The revision of the file at <paramref name="path"/>, keeping <paramref name="previous"/> where its contents are the same.</summary>
    public static ReferenceRevision Revise(ReferenceRevision previous, string path)
    {
        if (string.IsNullOrEmpty(path)) return previous;
        // A path that cannot be read keeps the revision results were made with: Start refuses it, and pointing back at that
        // file again (touched meanwhile) still finds its contents.
        if (FileStats.Of(new FileInfo(path)) is not { } s) return previous ?? new(path, path + "|missing", 0, 0, null);
        if (previous?.Path == path && previous.Length == s.Length && previous.WriteTicks == s.WriteTicks) return previous;
        string hash = ContentHash(path, s);
        if (hash != null && previous?.Hash == hash) return previous with { Path = path, Length = s.Length, WriteTicks = s.WriteTicks };
        return new(path, $"{path}|{s.Length}|{s.WriteTicks}", s.Length, s.WriteTicks, hash);
    }

    // Hashed once per size and time; null when unreadable, so that a new time then counts as new contents.
    internal static string ContentHash(string path, FileStats s)
    {
        if (ContentHashes.TryGetValue((path, s.Length, s.WriteTicks), out string known)) return known;
        try { using var stream = File.OpenRead(path); return ContentHashes[(path, s.Length, s.WriteTicks)] = Convert.ToHexString(SHA256.HashData(stream)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
