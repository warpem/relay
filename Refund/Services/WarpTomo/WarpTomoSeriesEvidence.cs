using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Refund.Services.LiveSession;
using Warp;
using Warp.Headers;
using Warp.Tools;
using SkiaSharp;

namespace Refund.Services.WarpTomo;

/// <summary>
/// One tilt of a series' alignment, by its index in the series' metadata: its angle (°), whether the aligner kept it,
/// its tilt axis angle (Warp's TiltAxisAngles, °), its axis offsets (Warp's TiltAxisOffsetX/Y, Å), IMOD tiltalign's
/// residual for its view (nm), null where tiltalign reported none (AreTomo, a view tiltalign left out, a log in pixels),
/// and its tilt movie's processing path (Warp's TiltMoviePaths, made absolute), whose name names its tilt-stack thumbnail.
/// </summary>
public sealed record WarpTomoAlignedTilt(int Index, double AngleDegrees, bool Used, double AxisDegrees, double ShiftXAngstrom, double ShiftYAngstrom, double? ResidualNanometer,
    string MoviePath = "");

/// <summary>
/// The tilt-stack thumbnails of the tilts an alignment kept, by their index in its metadata, and the thumbnails' pixel
/// size (Å/px): the stack's, scaled by the stack's width over the thumbnails'.
/// </summary>
public sealed record WarpTomoTiltImages(IReadOnlyDictionary<int, string> Thumbnails, double PixelSizeAngstrom);

/// <summary>
/// One tilt of a series' tilt-series CTF fit, by its index in the fit's metadata: its angle (°), whether the fit used it,
/// its tilt movie's processing path (Warp's TiltMoviePaths, made absolute), its defocus (µm), astigmatism (defocus U − V, µm, and its
/// angle, °), the exposure before it (e⁻/Å²) and its fit resolution (Å), each null where it has none.
/// </summary>
public sealed record WarpTomoCtfTilt(int Index, double AngleDegrees, bool Used, string MoviePath, double? DefocusMicrometer, double? AstigmatismMicrometer,
    double? AstigmatismAngleDegrees, double? DoseElectronsPerA2, double? FitAngstrom);

/// <summary>
/// What a series' collected stages left per tilt: its alignment, the MissAlignment result collected with it and its
/// tilt-series CTF fit, each empty (null) before the stage was collected. <see cref="CtfSeriesPath"/> is the CTF fit's
/// metadata, its power spectra beside it, for the spectrum viewer; null without both. <see cref="AlignedImages"/> are the
/// thumbnails of the alignment's tilts; null without the alignment, the stack or any thumbnail. <see cref="ResidualError"/>
/// says why tiltalign's residuals could not be read beside the alignment; <see cref="ReadError"/> why the files could not
/// be read, with nothing else.
/// </summary>
public sealed record WarpTomoSeriesEvidence(IReadOnlyList<WarpTomoAlignedTilt> Alignment, MissAlignmentResult Miss, IReadOnlyList<WarpTomoCtfTilt> Ctf, string CtfSeriesPath,
    string ResidualError = null, string ReadError = null, WarpTomoTiltImages AlignedImages = null)
{
    public static readonly WarpTomoSeriesEvidence Empty = new(null, null, null, null);
    public static WarpTomoSeriesEvidence Unreadable(string error) => new(null, null, null, null, ReadError: error);
}

/// <summary>A volume as its MRC header gives it: its size in voxels and its pixel size (Å/px).</summary>
public sealed record WarpTomoVolume(int X, int Y, int Z, double PixelSizeAngstrom);

/// <summary>
/// The residuals IMOD's tiltalign wrote in its log: the mean of its last global fit (nm) and, from its last per-view table,
/// each view's (1-based view number, nm). A log in pixels gives neither; a fit solving for compression has no per-view
/// residuals.
/// </summary>
internal sealed partial record TiltAlignLog(double? MeanResidualNanometer, IReadOnlyDictionary<int, double> ViewResidualNanometer)
{
    /// <summary>
    /// Finds a table's columns by their header, "view" and "resid-nm", so the columns a fit adds for the parameters it
    /// solves for are read past; a table ends at the first line that is not one of its rows.
    /// </summary>
    /// <exception cref="InvalidDataException">A table in nm whose first line is not a row.</exception>
    public static TiltAlignLog Parse(IEnumerable<string> lines)
    {
        double? mean = null;
        Dictionary<int, double> last = null, table = null;
        int columns = 0, residualColumn = 0, lineNumber = 0;
        foreach (string line in lines)
        {
            lineNumber++;
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int residual = Array.FindIndex(words, w => ResidualHeader().IsMatch(w));
            if (residual >= 0 && words[0].Equals("view", StringComparison.OrdinalIgnoreCase))
            {
                bool nanometer = words[residual].EndsWith("nm", StringComparison.OrdinalIgnoreCase);
                table = nanometer ? new() : null;
                if (nanometer) (last, columns, residualColumn) = (table, words.Length, residual);
                continue;
            }
            if (table != null)
            {
                if (words.Length == columns && int.TryParse(words[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int view)
                    && double.TryParse(words[residualColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    table[view] = value;
                else if (table.Count == 0) throw new InvalidDataException($"Line {lineNumber} is not a row of the per-view residual table above it: '{line.Trim()}'");
                else table = null;
            }
            if (!line.Contains("(Local area", StringComparison.Ordinal) && MeanLine().Match(line) is { Success: true } m && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double meanValue)) mean = meanValue;
        }
        return new(mean, last ?? new Dictionary<int, double>());
    }

    [GeneratedRegex(@"^resid-(nm|pixels)$", RegexOptions.IgnoreCase)]
    private static partial Regex ResidualHeader();
    [GeneratedRegex(@"Residual error mean and sd:\s*([-+0-9.eE]+)\s+[-+0-9.eE]+\s*\(?nm\)?", RegexOptions.IgnoreCase)]
    private static partial Regex MeanLine();
}

/// <summary>
/// Reads a series' per-tilt results from the files its stages were collected into, outside the session's lock; each
/// file is read once per size and write time.
/// </summary>
internal sealed class WarpTomoEvidenceReader
{
    private readonly ConcurrentDictionary<string, (FileStats Stats, object Value)> _cache = new(StringComparer.Ordinal);

    /// <summary>The value read from <paramref name="path"/> by <paramref name="read"/>, or null when the file is not there.</summary>
    private T Cached<T>(string path, Func<string, T> read) where T : class
    {
        if (FileStats.Of(new FileInfo(path)) is not { } stats) { _cache.TryRemove(path, out _); return null; }
        if (_cache.TryGetValue(path, out var hit) && hit.Stats == stats && hit.Value is T value) return value;
        value = read(path);
        _cache[path] = (stats, value);
        return value;
    }

    /// <param name="stack">The tilt-stack snapshot: its used tilts are the stack's views, in order.</param>
    /// <param name="align">The alignment snapshot.</param>
    /// <param name="log">The tiltalign log copied with the alignment; there is none for AreTomo.</param>
    /// <param name="seriesDirectory">The folder of the series' .tomostar, which the alignment's movie paths are relative to.</param>
    /// <returns>The tilts, with their residuals when the log has them, and why the log's residuals can't be read.</returns>
    public (IReadOnlyList<WarpTomoAlignedTilt> Tilts, string ResidualError) Alignment(string stack, string align, string log, string seriesDirectory)
    {
        var tilts = Cached(align, path => ReadAlignment(new TiltSeries(path), seriesDirectory));
        if (tilts == null) return (null, null);
        TiltAlignLog views;
        try { views = Cached(log, path => TiltAlignLog.Parse(File.ReadLines(path))); }
        catch (InvalidDataException e) { return (tilts, $"Can't read the residuals in tiltalign's log: {e.Message}"); }
        if (views == null || views.ViewResidualNanometer.Count == 0) return (tilts, null);
        var used = Cached(stack, path => new TiltSeries(path).UseTilt.ToArray());
        return (WithResiduals(tilts, used, views), null);
    }

    internal static WarpTomoAlignedTilt[] ReadAlignment(TiltSeries s, string seriesDirectory) => Enumerable.Range(0, s.NTilts)
        .Select(t => new WarpTomoAlignedTilt(t, s.Angles[t], s.UseTilt[t], s.TiltAxisAngles[t], s.TiltAxisOffsetX[t], s.TiltAxisOffsetY[t], null,
            s.TiltMoviePaths.ElementAtOrDefault(t) is { Length: > 0 } movie ? Path.GetFullPath(movie, seriesDirectory) : "")).ToArray();

    /// <summary>
    /// The thumbnails <paramref name="thumbnail"/> names for the tilts the alignment kept, those that are there, with
    /// their pixel size from the stack's header; null without the stack, its pixel size or any thumbnail.
    /// </summary>
    /// <param name="stack">The series' tilt stack, which the thumbnails were made with.</param>
    /// <param name="thumbnail">The thumbnail path of a tilt movie.</param>
    public WarpTomoTiltImages TiltImages(IReadOnlyList<WarpTomoAlignedTilt> tilts, string stack, Func<string, string> thumbnail)
    {
        var paths = tilts.Where(t => t.Used && t.MoviePath.Length > 0).Select(t => (t.Index, Path: thumbnail(t.MoviePath))).Where(t => File.Exists(t.Path))
            .ToDictionary(t => t.Index, t => t.Path);
        if (paths.Count == 0 || Volume(stack) is not { X: > 0, PixelSizeAngstrom: > 0 } header) return null;
        using var codec = SKCodec.Create(paths.Values.First());
        if (codec is not { Info.Width: > 0 }) return null;
        return new(paths, header.PixelSizeAngstrom * header.X / codec.Info.Width);
    }

    /// <summary>
    /// The tilts with tiltalign's residual of their view: view k is the k-th tilt the stack holds (those <paramref name="stackUsed"/>,
    /// every tilt without it), and a tilt the aligner did not keep has none.
    /// </summary>
    internal static WarpTomoAlignedTilt[] WithResiduals(IReadOnlyList<WarpTomoAlignedTilt> tilts, IReadOnlyList<bool> stackUsed, TiltAlignLog log)
    {
        var result = tilts.ToArray();
        int view = 0;
        for (int t = 0; t < result.Length; t++)
        {
            if (stackUsed != null && stackUsed.Count == result.Length && !stackUsed[t]) continue;
            view++;
            if (result[t].Used && log.ViewResidualNanometer.TryGetValue(view, out double residual)) result[t] = result[t] with { ResidualNanometer = residual };
        }
        return result;
    }

    public MissAlignmentResult Miss(string path) => Cached(path, MissAlignmentResult.Load);

    public WarpTomoVolume Volume(string path) => Cached(path, p => MapHeader.ReadFromFile(p) is var h ? new WarpTomoVolume(h.Dimensions.X, h.Dimensions.Y, h.Dimensions.Z, h.PixelSize.X) : null);

    /// <param name="seriesDirectory">The folder of the series' .tomostar, which the fit's movie paths are relative to.</param>
    public IReadOnlyList<WarpTomoCtfTilt> Ctf(string path, string seriesDirectory) => Cached(path, p => ReadCtf(new TiltSeries(p), seriesDirectory));

    /// <summary>
    /// Each tilt's defocus and astigmatism from the fit's grids, its dose and its fit resolution, as Warp estimates it from
    /// the tilt's fit quality.
    /// </summary>
    internal static WarpTomoCtfTilt[] ReadCtf(TiltSeries s, string seriesDirectory)
    {
        if (s.OptionsCTF == null) return [];
        float[] defocus = s.GridCTFDefocus?.FlatValues ?? [], delta = s.GridCTFDefocusDelta?.FlatValues ?? [], angle = s.GridCTFDefocusAngle?.FlatValues ?? [];
        static double? At(float[] values, int t) => t < values.Length && float.IsFinite(values[t]) ? values[t] : null;
        return Enumerable.Range(0, s.NTilts).Select(t =>
        {
            double? d = At(defocus, t) is { } v && v != 0 ? v : null;
            var quality = s.TiltCTFQuality.ElementAtOrDefault(t);
            decimal fit = d != null && quality is { Length: > 0 } ? CtfFitDiagnostics.EstimateResolution(quality, s.GetTiltCTF(t)) : 0;
            return new WarpTomoCtfTilt(t, s.Angles[t], s.UseTilt[t], s.TiltMoviePaths.ElementAtOrDefault(t) is { Length: > 0 } movie ? Path.GetFullPath(movie, seriesDirectory) : "", d,
                d == null ? null : At(delta, t), d == null ? null : At(angle, t), t < s.Dose.Length ? s.Dose[t] : null, fit > 0 ? (double)fit : null);
        }).ToArray();
    }
}
