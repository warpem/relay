using System.Globalization;
using Refund.Components.ThumbnailPanel;
using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>Inspect picking's readings: the tomogram strip, the counts, the bounds bar and the kept-bounds notice.</summary>
public static class WarpTomoPickingModel
{
    public static readonly WarpTomoPickMetric[] Metrics = [WarpTomoPickMetric.Score, WarpTomoPickMetric.Depth, WarpTomoPickMetric.Amplitude];
    public static string Label(WarpTomoPickMetric m) => m switch { WarpTomoPickMetric.Score => "Score", WarpTomoPickMetric.Depth => "Depth Z", _ => "Amplitude" };
    public static string Unit(WarpTomoPickMetric m) => m switch { WarpTomoPickMetric.Score => "σ", WarpTomoPickMetric.Depth => "Å", _ => null };
    /// <summary>The step the histogram's fields and handles move in.</summary>
    public static decimal Step(WarpTomoPickMetric m) => m switch { WarpTomoPickMetric.Score => 0.05m, WarpTomoPickMetric.Depth => 10m, _ => 0.01m };

    /// <summary>The bounds keep every pick: no limit and no tomogram's own minimum.</summary>
    public static bool Open(WarpTomoScoreBounds b) => b.MinScore == null && b.MaxScore == null && b.MinDepthAngstrom == null && b.MaxDepthAngstrom == null
        && b.MinAmplitude == null && b.MaxAmplitude == null && b.TomogramMinimumScores.Count == 0;

    /// <summary>
    /// A histogram's range as limits, from the <paramref name="current"/> ones: a handle not moved keeps its limit, one
    /// beyond the axis included; a handle moved to the axis' end leaves that side open.
    /// </summary>
    public static (double? Min, double? Max) Limits(decimal start, decimal end, double maximum, (double? Min, double? Max) current) =>
        (start == Handle(current.Min, maximum, false) ? current.Min : start <= 0 ? null : (double)start,
         end == Handle(current.Max, maximum, true) ? current.Max : end >= Handle(null, maximum, true) ? null : (double)end);
    /// <summary>
    /// A limit as the histogram's handle: an open side sits at the axis' end, a limit beyond it at the end. Rounded to
    /// the fields' 0.01 precision, so an axis end from a single-precision size reads 789.4, not 789.399963.
    /// </summary>
    public static decimal Handle(double? limit, double maximum, bool upper) =>
        Math.Round((decimal)Math.Clamp(limit ?? (upper ? maximum : 0), 0, maximum), 2);
    /// <summary>"max 900 beyond the axis end": the limits the histogram's handles cannot show; null when it shows both.</summary>
    public static string BeyondAxis(double? min, double? max, double maximum)
    {
        var parts = new List<string>();
        if (min < 0) parts.Add($"min {Number(min.Value)} below the axis start");
        if (min > maximum) parts.Add($"min {Number(min.Value)} beyond the axis end");
        if (max > maximum) parts.Add($"max {Number(max.Value)} beyond the axis end");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>The strip's status bar: the tomogram's particle export; grey for an excluded series.</summary>
    public static ProcessingStatus StripStatus(WarpTomoTomogramPicking t) => t.Excluded ? ProcessingStatus.Deselected : t.Export switch
    {
        StageStatus.Done or StageStatus.DoneWithWarning => ProcessingStatus.Processed,
        StageStatus.Queued or StageStatus.Running => ProcessingStatus.Partial,
        StageStatus.Outdated => ProcessingStatus.Outdated,
        StageStatus.Failed or StageStatus.Blocked => ProcessingStatus.Failed,
        StageStatus.Off => ProcessingStatus.Deselected,
        _ => ProcessingStatus.Unprocessed
    };
    /// <summary>"2,842 picks" before any bounds; "651 → 601" from the bounds in effect to the draft; "601" while they keep the same.</summary>
    public static string StripCount(WarpTomoTomogramPicking t, WarpTomoPickingStatus p) =>
        p.Reference == null && Open(p.Draft) || t.WithinDraft is not { } within ? PicksText(t.Picks)
        : t.WithinReference is { } reference && reference != within ? $"{reference:N0} → {within:N0}" : within.ToString("N0");
    public static string StripNote(WarpTomoTomogramPicking t) => t.Excluded ? "excluded" : t.OwnMinimum is { } own ? $"own ≥ {Number(own)}" : null;

    /// <summary>
    /// "5 of 10 matched · 1 running · 1 queued · 3 waiting for reconstruction · 1 failed, won't be matched · 1 excluded,
    /// not counted · 2 with their own bound": the imported series and their template matching.
    /// </summary>
    public static string MatchLine(IEnumerable<WarpTomoSeries> series, WarpTomoPickingStatus p)
    {
        var imported = series.Where(s => s.State == WarpTomoSeriesState.Imported).ToArray();
        int Count(params StageStatus[] states) => imported.Count(s => !p.TomogramRows.Any(r => r.Series == s.Name) && s.Stages.TryGetValue("match", out var m) && states.Contains(m));
        var parts = new List<string> { $"{p.TomogramRows.Count:N0} of {imported.Length:N0} matched" };
        void Add(int n, string text) { if (n > 0) parts.Add($"{n:N0} {text}"); }
        Add(Count(StageStatus.Running), "running");
        Add(Count(StageStatus.Queued, StageStatus.Outdated), "queued");
        Add(Count(StageStatus.Waiting, StageStatus.Held), "waiting for reconstruction");
        Add(Count(StageStatus.Failed, StageStatus.Blocked), "failed, won't be matched");
        Add(p.TomogramRows.Count(r => r.Excluded), "excluded, not counted");
        int own = p.TomogramRows.Count(r => r.OwnMinimum != null);
        Add(own, own == 1 ? "with its own bound" : "with their own bound");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// The picks and those the draft keeps: "15,652 picks · no score bounds yet"; "41,463 picks → 8,459 particles
    /// (applied: 7,701)" where the draft keeps other picks than the applied bounds; "15,377 picks → 3,344 within the kept
    /// bounds"; "…" while picks are being read.
    /// </summary>
    public static string Counts(long picks, long? withinDraft, long? withinReference, WarpTomoPickingStatus p)
    {
        if (p.Reference == null && Open(p.Draft)) return $"{PicksText(picks)} · no score bounds yet";
        string within = withinDraft is { } w ? ParticlesText(w) : "… particles", reference = withinReference?.ToString("N0") ?? "…";
        bool differs = withinDraft == null || withinReference == null || withinDraft != withinReference;
        if (p.Applied != null) return $"{PicksText(picks)} → {within}" + (p.DraftPending && differs ? $" (applied: {reference})" : "");
        if (p.Kept != null) return p.DraftPending && differs ? $"{PicksText(picks)} → {within} (kept: {reference})" : $"{PicksText(picks)} → {withinDraft?.ToString("N0") ?? "…"} within the kept bounds";
        return $"{PicksText(picks)} → {within}";
    }

    /// <summary>The bounds bar's state: a draft to apply (always, before any bounds are applied), kept bounds to apply again, or all applied.</summary>
    public enum BarState { Draft, Kept, Applied }
    public static BarState Bar(WarpTomoPickingStatus p) => p.DraftPending ? BarState.Draft : p.Kept != null ? BarState.Kept : BarState.Applied;
    /// <summary>
    /// What applying the draft, or the kept bounds as they are, does to particle export: "Redo particle export for 12
    /// series · start it for 3 series"; "Particle export stays as it is"; with the tomograms whose picks are not read yet.
    /// </summary>
    public static string Impact(WarpTomoPickingStatus p)
    {
        var i = p.Impact;
        var parts = new List<string>();
        if (i.Redo > 0) parts.Add($"Redo particle export for {Series(i.Redo)}");
        if (i.Start > 0) parts.Add(parts.Count == 0 ? $"Start particle export for {Series(i.Start)}" : $"start it for {Series(i.Start)}");
        if (parts.Count == 0) parts.Add(p.Reference == null ? "Particle export starts as series are matched" : "Particle export stays as it is");
        if (i.Unread > 0) parts.Add($"picks of {i.Unread:N0} {(i.Unread == 1 ? "tomogram" : "tomograms")} still being read");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Why the bounds are kept: "Template matching made anew by Template diameter 300 Å → 250 Å (03:41); Flip template off → on
    /// (03:45)", each setting changed since the bounds were applied once, from its value then to its value now (see
    /// <see cref="WarpTomoSetupModel.NetChangeLine"/>); "Template matching was made anew" when no setting explains it.
    /// </summary>
    public static string KeptCause(IReadOnlyList<WarpTomoNetChange> changes, TimeZoneInfo zone = null) => changes.Count == 0
        ? "Template matching was made anew"
        : "Template matching made anew by " + string.Join("; ", changes.Select(c => WarpTomoSetupModel.NetChangeLine(c, zone)));

    private static string PicksText(long picks) => picks == 1 ? "1 pick" : $"{picks:N0} picks";
    private static string ParticlesText(long particles) => particles == 1 ? "1 particle" : $"{particles:N0} particles";
    public static string Number(double value) => value.ToString("0.##", CultureInfo.CurrentCulture);
    private static string Series(int n) => $"{n:N0} series";
}
