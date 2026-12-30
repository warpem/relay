using System.Globalization;
using Refund.Services.WarpTomo;
using Refund.Components.TomogramViewer;
using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>A series' unapplied tilt edits: the tilts it deselects and the high tilts it trims, ±°, null keeping all.</summary>
public sealed class WarpTomoTiltDraft
{
    public HashSet<WarpTomoTiltIdentity> Deselected { get; init; } = [];
    public decimal? TrimDegrees { get; set; }
    /// <summary>The series' <see cref="WarpTomoSeries.TiltEdits"/> the draft was made from; applying it from another is refused.</summary>
    public int Version { get; init; }

    public static WarpTomoTiltDraft Of(WarpTomoSeries s) => new() { Deselected = [.. s.Deselected], TrimDegrees = s.TrimDegrees, Version = s.TiltEdits };
    public bool Differs(WarpTomoSeries s) => TrimDegrees != s.TrimDegrees || !Deselected.SetEquals(s.Deselected);
}

/// <summary>How a tilt shows in the contact sheet: used, its movie still in Motion &amp; CTF, left out by a filter or its movie, deselected or trimmed, or its movie not found.</summary>
public enum WarpTomoTileState { Used, Pending, Excluded, Deselected, Missing }

/// <summary>
/// One mdoc tilt as the Tilts sub-tab shows it under the draft: its tilt movie (null when not found), its import, its
/// state and why it is left out, whether the draft changes it and whether the draft's trim takes it.
/// </summary>
public sealed record WarpTomoTiltRow(WarpTomoSeriesTilt Tilt, WarpTomoTilt Movie, WarpTomoImportedTilt Imported, WarpTomoTileState State,
    WarpTomoTiltExclusion? Reason, bool Changed, bool Trimmed)
{
    public bool Used => State is WarpTomoTileState.Used or WarpTomoTileState.Pending;
}

/// <summary>The Series detail's sub-tabs, which sub-tab shows each step, and the rules of its tilt draft and per-tilt plots.</summary>
public static class WarpTomoSeriesDetailModel
{
    public sealed record Tab(string Id, string Label, WarpTomoSetupPage[] Pages);

    public static readonly IReadOnlyList<Tab> Tabs =
    [
        new("tilts", "Tilts", [WarpTomoSetupPage.Import, WarpTomoSetupPage.MotionAndCtf]),
        new("alignment", "Alignment", [WarpTomoSetupPage.Alignment, WarpTomoSetupPage.Checkpoint, WarpTomoSetupPage.MissAlignment]),
        new("tsctf", "TS CTF", [WarpTomoSetupPage.SeriesCtf]),
        new("tomogram", "Tomogram", [WarpTomoSetupPage.Reconstruction, WarpTomoSetupPage.Denoising]),
        new("picking", "Picking", [WarpTomoSetupPage.TemplateMatching, WarpTomoSetupPage.ParticleExport]),
        new("history", "History", [])
    ];

    /// <summary>The sub-tab that shows a step.</summary>
    public static string TabFor(string step) => step switch
    {
        "tilts" or "import" => "tilts",
        "align" or "stack" or "miss" => "alignment",
        "ctf" => "tsctf",
        "reconstruct" or "thumbnail" or "denoise" => "tomogram",
        "match" or "export" => "picking",
        _ => "tilts"
    };

    /// <summary>The sub-tab a series opens on: its failed step's, a growing one's tilts, a held one's alignment, else its tomogram once made, else its tilts.</summary>
    public static string DefaultTab(WarpTomoSeries s)
    {
        if (s.FailedStep is { } failed) return TabFor(failed);
        if (s.Growing) return "tilts";
        if (s.HeldAtCheckpoint) return "alignment";
        return s.TomogramPath.Length > 0 ? "tomogram" : "tilts";
    }

    /// <summary>
    /// The series' mdoc tilts in angle order under <paramref name="draft"/>, with <paramref name="movies"/> their tilt
    /// movies in mdoc order. A tilt the draft deselects or trims is deselected whatever its import said; one the import
    /// left out for another reason keeps that reason.
    /// </summary>
    public static IReadOnlyList<WarpTomoTiltRow> Rows(WarpTomoSeries s, IReadOnlyList<WarpTomoTilt> movies, WarpTomoTiltDraft draft)
    {
        var imported = s.ImportedTilts.GroupBy(t => t.Identity).ToDictionary(g => g.Key, g => g.First());
        var applied = s.Deselected.ToHashSet();
        return s.Tilts.Select((t, i) => (Tilt: t, Movie: i < movies.Count ? movies[i] : null)).OrderBy(x => x.Tilt.AngleDegrees).Select(x =>
        {
            var id = x.Tilt.Identity; imported.TryGetValue(id, out var import);
            bool trimmed = SeriesImport.Trimmed(id, draft.TrimDegrees);
            bool manual = draft.Deselected.Contains(id) || trimmed, wasManual = applied.Contains(id) || SeriesImport.Trimmed(id, s.TrimDegrees);
            WarpTomoTiltExclusion? reason = import?.Excluded is { } r && r is not (WarpTomoTiltExclusion.Deselected or WarpTomoTiltExclusion.Trimmed) ? r
                : x.Movie == null ? WarpTomoTiltExclusion.MovieMissing : x.Movie.Failed ? WarpTomoTiltExclusion.MovieFailed : null;
            var state = x.Movie == null ? WarpTomoTileState.Missing
                : manual ? WarpTomoTileState.Deselected
                : reason != null ? WarpTomoTileState.Excluded
                : import == null && !double.IsFinite(x.Movie.CtfAngstrom) ? WarpTomoTileState.Pending : WarpTomoTileState.Used;
            return new WarpTomoTiltRow(x.Tilt, x.Movie, import, state, manual ? null : reason, manual != wasManual, trimmed);
        }).ToArray();
    }

    /// <summary>"Deselect −56°, −54°; use again +60°; keep ±50° → 48 of 61 used": what the draft changes and the tilts it would use.</summary>
    public static string DraftText(WarpTomoSeries s, IReadOnlyList<WarpTomoTiltRow> rows, WarpTomoTiltDraft draft)
    {
        var parts = new List<string>();
        var off = rows.Where(r => r.Changed && r.State == WarpTomoTileState.Deselected && !r.Trimmed).Select(r => Angle(r.Tilt.AngleDegrees)).ToList();
        var on = rows.Where(r => r.Changed && r.Used).Select(r => Angle(r.Tilt.AngleDegrees)).ToList();
        if (off.Count > 0) parts.Add("deselect " + string.Join(", ", off));
        if (on.Count > 0) parts.Add("use again " + string.Join(", ", on));
        if (draft.TrimDegrees != s.TrimDegrees) parts.Add(draft.TrimDegrees is { } keep ? $"keep ±{keep:0.##}°" : "no trim");
        string text = parts.Count == 0 ? "no change in the tilts used" : string.Join("; ", parts);
        return $"{char.ToUpperInvariant(text[0])}{text[1..]} → {rows.Count(r => r.Used)} of {rows.Count} used";
    }

    /// <summary>Why a tilt is left out, as its tile's tooltip says it.</summary>
    public static string ReasonText(WarpTomoTiltExclusion reason, WarpTomoImport import) => reason switch
    {
        WarpTomoTiltExclusion.Deselected => "deselected",
        WarpTomoTiltExclusion.Trimmed => "beyond the trim",
        WarpTomoTiltExclusion.MaxTilt => $"beyond the maximum tilt ±{import.MaxTiltDegrees:0.##}°",
        WarpTomoTiltExclusion.Mask => "masked",
        WarpTomoTiltExclusion.Intensity => $"intensity below {import.MinIntensityPercent:0.##} % of expected",
        WarpTomoTiltExclusion.Motion => import.MaxTiltMotionAngstrom is { } m ? $"motion above {m:0.##} Å" : "motion above the limit",
        WarpTomoTiltExclusion.CtfFit => import.WorstTiltCtfAngstrom is { } c ? $"CTF fit worse than {c:0.##} Å" : "CTF fit worse than the limit",
        WarpTomoTiltExclusion.MovieFailed => "movie failed Motion & CTF",
        WarpTomoTiltExclusion.MovieMissing => "movie not found",
        _ => reason.ToString()
    };

    /// <summary>
    /// "52 of 61 tilts used · 3 dropped by the intensity filter · 2 deselected": the applied import's tilts used, those
    /// each filter dropped and those the user left out (deselected or trimmed); "61 tilts in the mdoc" before the import.
    /// </summary>
    public static string TiltsHeading(WarpTomoSeries s, WarpTomoImport import)
    {
        var (used, of) = WarpTomoText.Tilts(s);
        if (of is not { } total) return $"{used} tilts in the mdoc";
        var parts = new List<string> { $"{used} of {total} tilts used" };
        foreach (var group in s.ImportedTilts.Where(t => t.Excluded is { } r && Filter(r) != null).GroupBy(t => t.Excluded.Value).OrderBy(g => g.Key))
            parts.Add($"{group.Count()} dropped by the {Filter(group.Key)} filter");
        int user = s.ImportedTilts.Count(t => t.Excluded is WarpTomoTiltExclusion.Deselected or WarpTomoTiltExclusion.Trimmed);
        if (user > 0) parts.Add($"{user} deselected");
        return string.Join(" · ", parts);
    }

    /// <summary>The import filter that leaves a tilt out for <paramref name="reason"/>; null for the user's and the movie's reasons.</summary>
    private static string Filter(WarpTomoTiltExclusion reason) => reason switch
    {
        WarpTomoTiltExclusion.MaxTilt => "maximum tilt",
        WarpTomoTiltExclusion.Mask => "mask",
        WarpTomoTiltExclusion.Intensity => "intensity",
        WarpTomoTiltExclusion.Motion => "motion",
        WarpTomoTiltExclusion.CtfFit => "CTF fit",
        _ => null
    };

    /// <summary>"dropped, intensity &lt; 30 %, motion &gt; 4 Å": the legend of the tilts a filter or their movie leaves out, by the session's limits; null without any.</summary>
    public static string DroppedLegend(IReadOnlyList<WarpTomoTiltRow> rows, WarpTomoImport import)
    {
        var limits = rows.Where(r => r.State == WarpTomoTileState.Excluded && r.Reason != null).Select(r => r.Reason.Value).Distinct().Order().Select(reason => reason switch
        {
            WarpTomoTiltExclusion.MaxTilt => $"beyond ±{Number(import.MaxTiltDegrees)}°",
            WarpTomoTiltExclusion.Mask => "masked",
            WarpTomoTiltExclusion.Intensity => $"intensity < {Number(import.MinIntensityPercent)} %",
            WarpTomoTiltExclusion.Motion => import.MaxTiltMotionAngstrom is { } m ? $"motion > {Number(m)} Å" : "motion",
            WarpTomoTiltExclusion.CtfFit => import.WorstTiltCtfAngstrom is { } c ? $"CTF fit > {Number(c)} Å" : "CTF fit",
            WarpTomoTiltExclusion.MovieFailed => "movie failed",
            _ => null
        }).Where(l => l != null).ToList();
        return limits.Count == 0 ? null : "dropped, " + string.Join(", ", limits);
    }

    /// <summary>A setting's value with the decimals it has: "45", "42.5".</summary>
    public static string Number(decimal value) => value.ToString("0.##", CultureInfo.CurrentCulture);

    /// <summary>"+12°", "−54°", "0°".</summary>
    public static string Angle(double degrees) => degrees.ToString("+0;−0;0", CultureInfo.InvariantCulture) + "°";

    /// <summary>A tilt-plot point set's look: used, excluded (left out or deselected), or changed by the draft.</summary>
    public static string PlotClass(WarpTomoTiltRow r) => r.Changed ? "draft" : r.Used ? "used" : "excluded";

    /// <summary>
    /// A per-tilt reading of the rows as plot sets, keyed by row: left out (or deselected), used, and changed by the draft,
    /// drawn in that order. A reading not measured (NaN) has no point.
    /// </summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> TiltSets(IReadOnlyList<WarpTomoTiltRow> rows, Func<WarpTomoTiltRow, double?> value)
    {
        var points = rows.Select((r, i) => (Class: PlotClass(r), Point: new WarpTomoTiltPlot.Point(r.Tilt.AngleDegrees, value(r) is { } v && double.IsFinite(v) ? v : null, i))).ToList();
        return new[] { "excluded", "used", "draft" }.Select(c => new WarpTomoTiltPlot.Set(c, points.Where(p => p.Class == c).Select(p => p.Point).ToList())).ToArray();
    }

    /// <summary>The angle axis's half-range: the series' largest |angle| rounded up to 10°, at least 30°.</summary>
    public static double AngleRange(IEnumerable<double> angles) => Math.Max(30, Math.Ceiling(angles.Select(Math.Abs).DefaultIfEmpty(60).Max() / 10) * 10);

    /// <summary>
    /// The session tilt of each tilt of a stage's metadata, by its tilt movie: the series' tilt whose processing path the
    /// metadata names; null where none of them is (a tilt of an earlier import).
    /// </summary>
    /// <param name="movies">The series' session tilts (<see cref="WarpTomoSession.TiltsOf"/>).</param>
    /// <param name="paths">The metadata's tilt movie paths, absolute; "" for a tilt without one.</param>
    public static IReadOnlyList<WarpTomoTilt> MetadataMovies(IReadOnlyList<WarpTomoTilt> movies, IEnumerable<string> paths) => MetadataMatches(movies, movies, paths);

    /// <summary>
    /// For each tilt of a stage's metadata, the item in the place of the session tilt its movie names (see
    /// <see cref="MetadataMovies"/>): with the series' mdoc tilts, which <see cref="WarpTomoSession.TiltsOf"/> parallels,
    /// the mdoc entry of the tilt; default where none is.
    /// </summary>
    public static IReadOnlyList<T> MetadataMatches<T>(IReadOnlyList<WarpTomoTilt> movies, IReadOnlyList<T> items, IEnumerable<string> paths)
    {
        var byPath = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < movies.Count && i < items.Count; i++)
            if (movies[i] is { ProcessingPath.Length: > 0 } movie) byPath.TryAdd(Path.GetFullPath(movie.ProcessingPath), i);
        return paths.Select(p => p.Length > 0 && byPath.TryGetValue(p, out int i) ? items[i] : default).ToArray();
    }

    /// <summary>The X/Y plots' keys: X as circles, Y as squares, apart by shape as well as colour.</summary>
    public static readonly IReadOnlyList<(string Class, string Label, string Shape)> XyKeys = [("x", "X", null), ("y", "Y", "square")];

    /// <summary>tiltalign's residual of each tilt the alignment kept (nm); a tilt without one has no point.</summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> ResidualSets(IReadOnlyList<WarpTomoAlignedTilt> tilts) =>
        [new("used", tilts.Where(t => t.Used).Select(t => new WarpTomoTiltPlot.Point(t.AngleDegrees, t.ResidualNanometer, t.Index)).ToList())];

    /// <summary>The axis offsets of the tilts the alignment kept, X and Y (Å).</summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> ShiftSets(IReadOnlyList<WarpTomoAlignedTilt> tilts) =>
        XySets(tilts.Where(t => t.Used).Select(t => (t.Index, t.AngleDegrees, t.ShiftXAngstrom, t.ShiftYAngstrom)));

    /// <summary>The tilt axis angle of each tilt the alignment kept (°), and as a reference its mdoc entry's.</summary>
    /// <param name="mdoc">Each alignment tilt's mdoc entry, by its index (<see cref="MetadataMatches{T}"/>); null where it has none.</param>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> AxisSets(IReadOnlyList<WarpTomoAlignedTilt> tilts, IReadOnlyList<WarpTomoSeriesTilt> mdoc)
    {
        var used = tilts.Where(t => t.Used).ToList();
        return
        [
            new("ref", used.Select(t => new WarpTomoTiltPlot.Point(t.AngleDegrees, mdoc.ElementAtOrDefault(t.Index)?.AxisAngleDegrees, t.Index)).ToList()),
            new("used", used.Select(t => new WarpTomoTiltPlot.Point(t.AngleDegrees, t.AxisDegrees, t.Index)).ToList())
        ];
    }

    /// <summary>The tilts the alignment viewer steps through: those the alignment kept that have a thumbnail, by angle.</summary>
    public static IReadOnlyList<WarpTomoAlignedTilt> ViewerTilts(IReadOnlyList<WarpTomoAlignedTilt> tilts, WarpTomoTiltImages images) =>
        tilts == null || images == null ? [] : tilts.Where(t => t.Used && images.Thumbnails.ContainsKey(t.Index)).OrderBy(t => t.AngleDegrees).ToList();

    /// <summary>The viewer tilt to show for the selected tilt: itself, else the nearest in angle; else the one nearest 0°.</summary>
    public static int ViewerIndex(IReadOnlyList<WarpTomoAlignedTilt> shown, IReadOnlyList<WarpTomoAlignedTilt> tilts, int? selected)
    {
        if (shown.Count == 0) return 0;
        double angle = tilts?.FirstOrDefault(t => t.Index == selected)?.AngleDegrees ?? 0;
        return shown.Select((t, i) => (i, d: t.Index == selected ? -1 : Math.Abs(t.AngleDegrees - angle))).MinBy(x => x.d).i;
    }

    /// <summary>MissAlignment's axis offset correction of each used tilt, X and Y (Å).</summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> CorrectionSets(MissAlignmentResult miss) =>
        XySets(miss.Tilts.Where(t => t.Used).Select(t => (t.Index, (double)t.Angle, (double)t.CorrectionXAngstrom, (double)t.CorrectionYAngstrom)));

    /// <summary>MissAlignment's largest image warp change of each used tilt (Å).</summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> WarpSets(MissAlignmentResult miss) =>
        [new("used", miss.Tilts.Where(t => t.Used).Select(t => new WarpTomoTiltPlot.Point(t.Angle, t.WarpDisplacementAngstrom, t.Index)).ToList())];

    private static IReadOnlyList<WarpTomoTiltPlot.Set> XySets(IEnumerable<(int Index, double Angle, double X, double Y)> tilts)
    {
        var list = tilts.ToList();
        string Tip((int Index, double Angle, double X, double Y) t) => $"{Angle(t.Angle)} · X {t.X:+0.0;−0.0;0.0} Å · Y {t.Y:+0.0;−0.0;0.0} Å";
        return
        [
            new("x", list.Select(t => new WarpTomoTiltPlot.Point(t.Angle, t.X, t.Index, Tip(t))).ToList()),
            new("y", list.Select(t => new WarpTomoTiltPlot.Point(t.Angle, t.Y, t.Index, Tip(t))).ToList(), "square")
        ];
    }

    /// <summary>"X +1.2 Å · Y −0.4 Å" of the selected tilt, or null.</summary>
    public static string XyReading(IReadOnlyList<WarpTomoTiltPlot.Set> sets, int? selected)
    {
        var x = sets[0].Points.FirstOrDefault(p => p.Key == selected)?.Y;
        var y = sets[1].Points.FirstOrDefault(p => p.Key == selected)?.Y;
        return x is { } vx && y is { } vy ? $"X {vx:+0.0;−0.0;0.0} · Y {vy:+0.0;−0.0;0.0} Å" : null;
    }

    /// <summary>
    /// The TS CTF's defocus (µm) or fit (Å) per tilt, the fit's used tilts as "used" points and those it did not use as
    /// "excluded", and the tilt movie's own as "ref" points; <paramref name="movies"/> are the metadata's tilt movies
    /// (<see cref="MetadataMovies"/>).
    /// </summary>
    public static IReadOnlyList<WarpTomoTiltPlot.Set> CtfSets(IReadOnlyList<WarpTomoCtfTilt> tilts, IReadOnlyList<WarpTomoTilt> movies, bool fit)
    {
        double? Own(int t) => t < movies.Count && movies[t] is { } m && (fit ? m.CtfAngstrom : m.DefocusMicrometer) is var v && double.IsFinite(v) ? v : null;
        WarpTomoTiltPlot.Point Fitted(WarpTomoCtfTilt t) => new(t.AngleDegrees, fit ? t.FitAngstrom : t.DefocusMicrometer, t.Index);
        return
        [
            new("ref", tilts.Select(t => new WarpTomoTiltPlot.Point(t.AngleDegrees, Own(t.Index), t.Index)).ToList()),
            new("used", tilts.Where(t => t.Used).Select(Fitted).ToList()),
            new("excluded", tilts.Where(t => !t.Used).Select(Fitted).ToList())
        ];
    }

    /// <summary>A reading's value with its unit in a muted span, or "—" when there is none.</summary>
    /// <param name="unit">Written right after the value: "°", " Å".</param>
    public static Microsoft.AspNetCore.Components.MarkupString Reading(double? value, string format, string unit) =>
        new(value is { } v && double.IsFinite(v) ? $"{v.ToString(format, CultureInfo.CurrentCulture)}<span>{System.Net.WebUtility.HtmlEncode(unit)}</span>" : "—");

    /// <summary>What an empty view of a stage's result says while the stage has none.</summary>
    public static string Waiting(StageStatus status, string what) => status switch
    {
        StageStatus.Failed => $"The {what} failed",
        StageStatus.Blocked => "An earlier stage failed",
        StageStatus.Held => "Held at the checkpoint",
        StageStatus.Off => "Off for this session",
        _ => $"Waiting for the {what}"
    };

    /// <summary>The tomogram the viewer shows: the denoised one when asked for and made, else the raw one; null before either.</summary>
    public static string ShownTomogram(WarpTomoSeries s, bool denoised) =>
        denoised && s.DenoisedTomogramPath.Length > 0 ? s.DenoisedTomogramPath : s.TomogramPath.Length > 0 ? s.TomogramPath : null;

    /// <summary>The shown tomogram's header, or why it can't be read; neither before there is a tomogram.</summary>
    public static (WarpTomoVolume Volume, string Error) ReadVolume(WarpTomoSession session, string path)
    {
        try { return (session.Volume(path), null); }
        catch (Exception e) { return (null, $"Can't read the header of {Path.GetFileName(path)}: {e.Message}"); }
    }

    /// <summary>The picks as the tomogram viewer places them in the shown volume, with their angles (rot, tilt, psi, °) and score.</summary>
    public static List<Particle> Particles(WarpTomoPicks picks, WarpTomoVolume volume) =>
        Enumerable.Range(0, picks.X.Length).Select(i => new Particle(Particle.FromFraction(new float3(picks.X[i], picks.Y[i], picks.Z[i]), new int3(volume.X, volume.Y, volume.Z)),
            Particle.WrapAngles(new float3(picks.Rot[i], picks.Tilt[i], picks.Psi[i])), picks.Score[i])).ToList();

    /// <summary>
    /// The picks as the tomogram viewer's species: drawn at the template matching's diameter in the viewer's particle
    /// colour, with the prepared template map (null without one) for its models.
    /// </summary>
    public static ParticleSpecies Species(WarpTomoPicks picks, WarpTomoVolume volume, decimal diameterAngstrom, string templatePath) =>
        new() { Name = "Within the bounds", Particles = Particles(picks, volume), Diameter = (float)diameterAngstrom, ModelVolumePath = templatePath };

    /// <summary>Scores binned as the session bins its histograms: <paramref name="bins"/> bins over 0 … <paramref name="maximum"/>, the ends taking what lies beyond.</summary>
    public static int[] Counts(IEnumerable<float> scores, double maximum, int bins)
    {
        var counts = new int[bins];
        if (maximum > 0) foreach (float v in scores) if (float.IsFinite(v)) counts[GrowingAxis.Bin(v, maximum, bins)]++;
        return counts;
    }

    /// <summary>
    /// A run of the series as History lists it: its attempt, counting the runs of its steps since the last that was not
    /// failed or interrupted (a retry that leaves out the tilt stack is the alignment's next attempt), and the error of the failure it shows, which only the latest failed run of a stage that
    /// still fails has.
    /// </summary>
    public sealed record HistoryRow(WarpTomoTaskRun Run, int Attempt, string Error)
    {
        /// <summary>From its issue to its start; null before a start was seen.</summary>
        public TimeSpan? Waited => Run.StartedAt is { } started ? started - Run.IssuedAt : null;
        /// <summary>From its start to its end; null while it runs or when no start was seen.</summary>
        public TimeSpan? Took => Run.StartedAt is { } started && Run.FinishedAt is { } finished ? finished - started : null;
    }

    // Excel's green–yellow–red colour scale.
    private static readonly (double R, double G, double B) HeatLow = (0x63, 0xBE, 0x7B), HeatMid = (0xFF, 0xEB, 0x84), HeatHigh = (0xF8, 0x69, 0x6B);

    /// <summary>
    /// Each duration's colour on Excel's 3-colour scale over the column: its shortest green, its median yellow, its
    /// longest red, interpolated between; null for a cell without a duration, and for all of them while the column has
    /// fewer than two different durations.
    /// </summary>
    public static string[] HeatColors(IReadOnlyList<TimeSpan?> durations)
    {
        var colors = new string[durations.Count];
        var sorted = durations.Where(d => d != null).Select(d => d.Value.TotalSeconds).Order().ToArray();
        if (sorted.Length < 2 || sorted[0] == sorted[^1]) return colors;
        double min = sorted[0], max = sorted[^1], at = (sorted.Length - 1) / 2.0;
        double mid = sorted[(int)Math.Floor(at)] + (sorted[(int)Math.Ceiling(at)] - sorted[(int)Math.Floor(at)]) * (at - Math.Floor(at));
        for (int i = 0; i < durations.Count; i++)
        {
            if (durations[i] is not { } d) continue;
            double v = d.TotalSeconds;
            var (from, to, f) = v <= mid ? (HeatLow, HeatMid, mid > min ? (v - min) / (mid - min) : 1) : (HeatMid, HeatHigh, (v - mid) / (max - mid));
            int C(double a, double b) => (int)Math.Round(a + (b - a) * f);
            colors[i] = $"#{C(from.R, to.R):x2}{C(from.G, to.G):x2}{C(from.B, to.B):x2}";
        }
        return colors;
    }

    /// <summary>The series' runs, newest first.</summary>
    public static IReadOnlyList<HistoryRow> History(WarpTomoSeries s)
    {
        var rows = new List<HistoryRow>();
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var run in s.Runs)
        {
            string stages = string.Join(">", run.Stages.Select(WarpTomoSession.StepOf).Distinct());
            int attempt = attempts.GetValueOrDefault(stages) + 1;
            attempts[stages] = run.Outcome is WarpTomoRunOutcome.Failed or WarpTomoRunOutcome.Interrupted ? attempt : 0;
            rows.Add(new(run, attempt, null));
        }
        var failures = new (string Stage, string Error)[]
        {
            (s.StageFailure?.Stage, s.StageFailure?.Error), ("import", s.Error), ("match", s.MatchFailure?.Error), ("export", s.ExportFailure?.Error)
        };
        foreach (var (stage, error) in failures)
        {
            if (stage == null || string.IsNullOrEmpty(error) || WarpTomoText.Status(s, WarpTomoSession.StepOf(stage)) != StageStatus.Failed) continue;
            int at = rows.FindLastIndex(r => r.Run.Stages.Contains(stage));
            if (at >= 0 && rows[at].Run.Outcome == WarpTomoRunOutcome.Failed) rows[at] = rows[at] with { Error = error };
        }
        rows.Reverse();
        return rows;
    }

    /// <summary>How a run ended, in History's words.</summary>
    public static string Outcome(WarpTomoTaskRun r) => r.Outcome switch
    {
        WarpTomoRunOutcome.Open => r.StartedAt == null ? "queued" : "running",
        WarpTomoRunOutcome.Done => "done",
        WarpTomoRunOutcome.Failed => "failed",
        WarpTomoRunOutcome.Discarded => "discarded",
        WarpTomoRunOutcome.Interrupted => "interrupted",
        _ => r.Outcome.ToString().ToLowerInvariant()
    };

    /// <summary>Changes whenever the series' collected stages may have rewritten the files its per-tilt results are read from.</summary>
    public static string EvidenceKey(WarpTomoSeries s) =>
        $"{s.Name}:{string.Join(",", new[] { "stack", "align", "miss", "ctf" }.Select(stage => s.Completed.GetValueOrDefault(stage)))}:{s.Runs.Count}:{s.Runs.LastOrDefault()?.FinishedAt?.Ticks}";
}
