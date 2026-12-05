using System.Globalization;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// The Gallery's rules: its sort orders, a series' tilt glyph (each acquired tilt a central slice at its angle from the
/// horizontal, so the missing wedge is the empty double cone above and below), the quiet timer while the mdoc grows, and
/// what a card's slab shows.
/// </summary>
public static class WarpTomoGalleryModel
{
    /// <summary>A Gallery sort: the Series table's <paramref name="Key"/> in one direction.</summary>
    public sealed record SortOrder(string Id, string Label, string Key, bool Descending);

    public static readonly IReadOnlyList<SortOrder> Sorts =
    [
        new("acquisition", "Acquisition", "acquired", false),
        new("newest", "Newest first", "acquired", true),
        new("rating", "Rating", "rating", true),
        new("particles", "Particles", "particles", true),
        new("ctf", "TS CTF resolution", "tsctf", false),
    ];

    /// <summary>
    /// The series matching <paramref name="filter"/> in <paramref name="sort"/>'s order, which is the Series table's for the
    /// same column: rating and particles highest first, TS CTF resolution best (lowest Å) first.
    /// </summary>
    public static List<WarpTomoSeries> Order(IReadOnlyList<WarpTomoSeries> series, string sort, string filter)
    {
        var order = Sorts.FirstOrDefault(o => o.Id == sort) ?? Sorts[0];
        return WarpTomoSeriesTable.Order(series.Where(s => WarpTomoText.Matches(s, filter)), order.Key, order.Descending, null);
    }

    /// <summary>The newest series: the last acquired.</summary>
    public static WarpTomoSeries Newest(IReadOnlyList<WarpTomoSeries> series) => series.MaxBy(s => s.AcquisitionRank);

    /// <summary>A tilt's slice in the glyph's 200 × 124 view box, from end to end through the centre.</summary>
    public sealed record GlyphSlice(double AngleDegrees, double X1, double Y1, double X2, double Y2, string State);

    public const double GlyphRadius = 60;

    /// <summary>
    /// A point of a slice at <paramref name="angle"/>° from the horizontal (positive up to the right), <paramref name="r"/>
    /// signed so that −r is the other side of the centre.
    /// </summary>
    public static (double X, double Y) Ray(double angle, double r) =>
        (100 + r * Math.Cos(angle * Math.PI / 180), 62 - r * Math.Sin(angle * Math.PI / 180));

    /// <summary>Back to front: used, Motion &amp; CTF pending, deselected, left out, missing, and the newest tilt on top.</summary>
    private static readonly string[] Layers = ["done", "processing", "manual", "auto", "missing", "latest"];

    /// <summary>
    /// The tilts as the glyph draws them: one slice per mdoc tilt in its state (used, Motion &amp; CTF pending, deselected,
    /// left out by a filter or its movie, its movie not found) at the angle the tomogram uses, so the wedge is its XZ
    /// view's; while it is acquiring, the newest acquired tilt is marked.
    /// </summary>
    /// <param name="import">The applied import settings, for the tilts the series' import did not use or before it.</param>
    public static IReadOnlyList<GlyphSlice> Glyph(WarpTomoSeries s, IReadOnlyList<WarpTomoTiltRow> rows, WarpTomoImport import)
    {
        var latest = s.Acquiring ? rows.MaxBy(r => (r.Tilt.AcquiredAt, r.Tilt.FirstSeenAt))?.Tilt : null;
        // The zeroing the import applied, read back from a tilt it used; before it, the one these settings give.
        double zero = rows.FirstOrDefault(r => r.Imported is { Excluded: null }) is { } used
            ? used.Tilt.AngleDegrees - SeriesImport.TomogramAngle(import, used.Imported.AngleDegrees)
            : SeriesImport.ZeroingDegrees(import, rows.Select(r => (double)r.Tilt.AngleDegrees));
        return rows.Select(r =>
        {
            double angle = r.Imported is { Excluded: null } imported ? imported.AngleDegrees : SeriesImport.TomogramAngle(import, r.Tilt.AngleDegrees - zero);
            string state = ReferenceEquals(r.Tilt, latest) ? "latest" : r.State switch
            {
                WarpTomoTileState.Pending => "processing",
                WarpTomoTileState.Deselected => "manual",
                WarpTomoTileState.Excluded => "auto",
                WarpTomoTileState.Missing => "missing",
                _ => "done"
            };
            var (x1, y1) = Ray(angle, -GlyphRadius);
            var (x2, y2) = Ray(angle, GlyphRadius);
            return new GlyphSlice(angle, x1, y1, x2, y2, state);
        }).OrderBy(x => Array.IndexOf(Layers, x.State)).ToList();
    }

    /// <summary>
    /// While a growing series waits for its completion signal: the quiet time so far and the quiet time the earliest signal
    /// needs, both counted from its last mdoc change on Relay's clock; null otherwise.
    /// </summary>
    public static (TimeSpan Quiet, TimeSpan Needed)? QuietTimer(WarpTomoSeries s, DateTime now)
    {
        if (!s.Acquiring || s.Override == WarpTomoCompletionOverride.KeepWaiting) return null;
        if (s.Completion.Waits.FirstOrDefault(w => w.Kind == WarpTomoWaitKind.Signal)?.Until is not { } until) return null;
        var needed = until - s.FingerprintChangedAt;
        if (needed <= TimeSpan.Zero) return null;
        var quiet = now - s.FingerprintChangedAt;
        return (quiet < TimeSpan.Zero ? TimeSpan.Zero : quiet > needed ? needed : quiet, needed);
    }

    /// <summary>The slab a card shows: the denoised one where there is one, otherwise the raw one; null before either.</summary>
    public static (string Path, string Revision, bool Denoised)? Slab(WarpTomoSeries s) =>
        s.DenoisedThumbnailPath.Length > 0 ? (s.DenoisedThumbnailPath, $"d{s.DenoiseModel}", true)
        : s.ThumbnailPath.Length > 0 ? (s.ThumbnailPath, s.ReconstructedAt?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "0", false)
        : null;

    /// <summary>What the slab shows when it is not the current result: kept while held, outdated, raw while denoising waits, an older denoiser version.</summary>
    public static (string Text, bool Stale)? SlabBadge(WarpTomoSeries s, WarpTomoDenoiserStatus denoiser)
    {
        var reconstruct = WarpTomoText.Status(s, "reconstruct");
        if (reconstruct == WarpTomoStageStatus.Held) return ("kept · held", true);
        if (reconstruct == WarpTomoStageStatus.Outdated) return ("outdated", true);
        var denoise = WarpTomoText.Status(s, "denoise");
        if (denoise == WarpTomoStageStatus.Off) return null;
        if (s.DenoisedThumbnailPath.Length == 0)
            return ("raw · " + (denoise == WarpTomoStageStatus.Running ? "denoising" : !denoiser.HasModel ? "waiting for the first model" : $"denoising {WarpTomoText.Word(s, "denoise")}"), false);
        if (s.DenoiseModel < denoiser.Version) return ($"v{s.DenoiseModel} · v{denoiser.Version} {WarpTomoText.Word(s, "denoise")}", false);
        return null;
    }

    /// <summary>
    /// A failed series' placard, "Alignment failed · 2 attempts", and what its glyph says in place of where it is: "later
    /// stages wait", "… for the next attempt" when it is tried again on its own; null for a series without a failed step.
    /// </summary>
    public static (string Placard, string Waits)? Failure(WarpTomoSeries s)
    {
        if (s.FailedStep is not { } step) return null;
        int attempts = WarpTomoText.Attempts(s, step);
        string placard = $"{WarpTomoText.Name(step)} failed" + (attempts > 0 ? $" · {WarpTomoSetupModel.Count(attempts, "attempt")}" : "");
        bool later = WarpTomoSession.Steps.SkipWhile(x => x.Key != step).Skip(1).Any(x => WarpTomoText.Status(s, x.Key) != WarpTomoStageStatus.Off);
        string waits = !later ? "" : WarpTomoText.RetriesItself(s, step) ? "later stages wait for the next attempt" : "later stages wait";
        return (placard, s.Excluded && waits.Length > 0 ? $"excluded · {waits}" : waits);
    }

    /// <summary>"23 tilts" while acquiring (with the movies not found), "41 of 43 used" once imported.</summary>
    public static (int Count, string Tail) TiltLine(WarpTomoSeries s, IReadOnlyList<WarpTomoTiltRow> rows)
    {
        var (count, of) = WarpTomoText.Tilts(s);
        int missing = rows.Count(r => r.State == WarpTomoTileState.Missing);
        if (of is { } total) return (count, $"of {total} used");
        return (count, (count == 1 ? "tilt" : "tilts") + (missing > 0 ? $" · {missing} missing" : ""));
    }
}
