using System.Text.Json.Serialization;
using Refund.Services.LiveSession;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The template the session matches with, as prepared from its source for the template settings of <see cref="Spec"/>:
/// the source file's size, time and contents, and the map workers match against (the source, or its mirrored copy with
/// Flip template). Its identity in the stage keys is <see cref="Fingerprint"/>, made from the contents, not the path.
/// </summary>
public sealed record WarpTomoTemplate
{
    public ulong Spec { get; init; }
    /// <summary>What the source is, e.g. "EMD-1234", a file path or "J5 · Map 1".</summary>
    public string Source { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public long SourceLength { get; init; }
    public long SourceWriteTicks { get; init; }
    /// <summary>SHA-256 of the source file.</summary>
    public string Hash { get; init; } = "";
    public string Path { get; init; } = "";
    /// <summary>The name Warp gives the matching's files.</summary>
    public string Name { get; init; } = "";
    public int[] DimensionsPx { get; init; } = [];
    public decimal PixelSizeAngstrom { get; init; }
    public bool PixelSizeFromHeader { get; init; }
    public bool Flipped { get; init; }
    /// <summary>The EMDB entry it was downloaded from; null for other sources, or while its metadata could not be fetched.</summary>
    public EmdbEntry Emdb { get; init; }
    [JsonIgnore] public ulong Fingerprint => FingerprintOf(Hash, PixelSizeAngstrom, Flipped);
    internal static ulong FingerprintOf(string hash, decimal pixelSizeAngstrom, bool flipped) => StageKey.Fingerprint(new { Hash = hash, PixelSizeAngstrom = pixelSizeAngstrom, Flipped = flipped });
}

/// <summary>
/// The template as published: the one prepared (null before the first), whether it is the one the settings name and is
/// there to match with, and why not ("" otherwise). <see cref="Preparing"/> is set while it is downloaded or prepared.
/// </summary>
public sealed record WarpTomoTemplateStatus(WarpTomoTemplate Template, bool Ready, bool Preparing, string Problem)
{
    public static readonly WarpTomoTemplateStatus None = new(null, false, false, "");
}

/// <summary>A pick metric the score bounds limit: score (σ), depth along Z in the tomogram (Å) and amplitude.</summary>
public enum WarpTomoPickMetric { Score, Depth, Amplitude }

/// <summary>
/// Score bounds on the picks: score (σ), depth along Z in the tomogram (Å) and amplitude, each limit null when open. A tomogram's own minimum score replaces <see cref="MinScore"/> for it.
/// </summary>
public sealed record WarpTomoScoreBounds
{
    public double? MinScore { get; init; }
    public double? MaxScore { get; init; }
    public double? MinDepthAngstrom { get; init; }
    public double? MaxDepthAngstrom { get; init; }
    public double? MinAmplitude { get; init; }
    public double? MaxAmplitude { get; init; }
    public IReadOnlyDictionary<string, double> TomogramMinimumScores { get; init; } = new Dictionary<string, double>();

    /// <summary>A metric's limits.</summary>
    public (double? Min, double? Max) Range(WarpTomoPickMetric metric) => metric switch
    {
        WarpTomoPickMetric.Score => (MinScore, MaxScore),
        WarpTomoPickMetric.Depth => (MinDepthAngstrom, MaxDepthAngstrom),
        _ => (MinAmplitude, MaxAmplitude)
    };
    /// <summary>The bounds with a metric's limits replaced.</summary>
    public WarpTomoScoreBounds With(WarpTomoPickMetric metric, double? min, double? max) => metric switch
    {
        WarpTomoPickMetric.Score => this with { MinScore = min, MaxScore = max },
        WarpTomoPickMetric.Depth => this with { MinDepthAngstrom = min, MaxDepthAngstrom = max },
        _ => this with { MinAmplitude = min, MaxAmplitude = max }
    };
    /// <summary>The tomogram's own minimum score; null while it takes the session's.</summary>
    public double? OwnMinimumScore(string series) => TomogramMinimumScores.TryGetValue(series, out double own) ? own : null;
    /// <summary>The bounds keep the same picks of every tomogram as <paramref name="other"/>: the same limits and own minimum scores.</summary>
    public bool Same(WarpTomoScoreBounds other) => other != null && MinScore == other.MinScore && MaxScore == other.MaxScore
        && MinDepthAngstrom == other.MinDepthAngstrom && MaxDepthAngstrom == other.MaxDepthAngstrom && MinAmplitude == other.MinAmplitude && MaxAmplitude == other.MaxAmplitude
        && TomogramMinimumScores.Count == other.TomogramMinimumScores.Count
        && TomogramMinimumScores.All(t => other.TomogramMinimumScores.TryGetValue(t.Key, out double v) && v == t.Value);

    /// <summary>The bounds as one line: "score ≥ 7.5 · depth 100–800 Å"; "no bounds" while all are open.</summary>
    [JsonIgnore]
    public string Text
    {
        get
        {
            static string Range(double? min, double? max, string unit) => (min, max) switch
            {
                ({ } lo, { } hi) => $"{lo:0.##}–{hi:0.##}{unit}",
                ({ } lo, null) => $"≥ {lo:0.##}{unit}",
                (null, { } hi) => $"≤ {hi:0.##}{unit}",
                _ => null
            };
            int own = TomogramMinimumScores.Count;
            var parts = new[]
            {
                Range(MinScore, MaxScore, "") is { } score ? $"score {score}" : null,
                Range(MinDepthAngstrom, MaxDepthAngstrom, " Å") is { } depth ? $"depth {depth}" : null,
                Range(MinAmplitude, MaxAmplitude, "") is { } amplitude ? $"amplitude {amplitude}" : null,
                own > 0 ? $"own minimum score for {own} {(own == 1 ? "tomogram" : "tomograms")}" : null
            }.Where(p => p != null).ToArray();
            return parts.Length == 0 ? "no bounds" : string.Join(" · ", parts);
        }
    }

    /// <summary>The bounds one tomogram's picks are counted with.</summary>
    internal ulong For(string series) => StageKey.Fingerprint(new
    {
        Score = new[] { OwnMinimumScore(series) ?? MinScore, MaxScore },
        Depth = new[] { MinDepthAngstrom, MaxDepthAngstrom }, Amplitude = new[] { MinAmplitude, MaxAmplitude }
    });
    /// <summary>Whether a pick is within the bounds for <paramref name="series"/>; one with a value that is not finite never is.</summary>
    internal bool Contains(string series, float score, float depthAngstrom, float amplitude)
    {
        double? minScore = OwnMinimumScore(series) ?? MinScore;
        static bool In(float v, double? min, double? max) => float.IsFinite(v) && !(v < min) && !(v > max);
        return In(score, minScore, MaxScore) && In(depthAngstrom, MinDepthAngstrom, MaxDepthAngstrom) && In(amplitude, MinAmplitude, MaxAmplitude);
    }
}

/// <summary>A histogram over one pick metric, from 0 to <see cref="Maximum"/> in <see cref="Counts"/>.Length bins.</summary>
public sealed record WarpTomoPickAxis(double Maximum, int[] Counts);

/// <summary>
/// One tomogram's matching in the histograms: the key it was matched under, its picks and its counts per metric (the
/// axes' bins, widened with them). <see cref="CountedFor"/> is the bounds its picks within the applied bounds were counted
/// with, and <see cref="WithinKey"/> their fingerprint (<see cref="WarpTomoSession.WithinPicks"/>), which the particle
/// export's key takes. <see cref="InTotals"/>: its counts are in the session's histograms, as they are while its series is not excluded.
/// </summary>
public sealed record WarpTomoPickMember
{
    public string Series { get; init; } = "";
    public ulong Key { get; init; }
    public int Picks { get; init; }
    public int[] Score { get; set; } = [];
    public int[] Depth { get; set; } = [];
    public int[] Amplitude { get; set; } = [];
    public ulong? CountedFor { get; set; }
    public ulong? WithinKey { get; set; }
    [JsonIgnore] internal bool InTotals { get; set; }
}

/// <summary>
/// The picking's saved state: each axis' range, the tomograms whose current matching the histograms count, and the score
/// bounds: the draft being edited and its version (see <see cref="WarpTomoSession.ApplyScoreBounds"/>), the bounds applied
/// (null until applied) with the session's matching key and the settings they were applied under, and the ones kept but
/// no longer applied after a change that made matching anew (null otherwise).
/// </summary>
public sealed record WarpTomoPickingState
{
    public double ScoreMaximum { get; set; }
    public double DepthMaximum { get; set; }
    public double AmplitudeMaximum { get; set; }
    public List<WarpTomoPickMember> Members { get; set; } = [];
    public WarpTomoScoreBounds Draft { get; set; } = new();
    public int Version { get; set; }
    public WarpTomoScoreBounds Applied { get; set; }
    public ulong? AppliedMatchKey { get; set; }
    public WarpTomoSettings AppliedUnder { get; set; }
    public WarpTomoScoreBounds Kept { get; set; }
}

/// <summary>
/// What applying the draft score bounds does to particle export: the series whose export it redoes, those it starts
/// exporting (no bounds are applied), and the tomograms with current matching whose picks are not read yet, so are not
/// counted in either.
/// </summary>
public sealed record WarpTomoBoundsImpact(int Redo, int Start, int Unread)
{
    public static readonly WarpTomoBoundsImpact None = new(0, 0, 0);
}

/// <summary>
/// One tomogram with current matching in Inspect picking: its series and number, the key it was matched under, its
/// picks, those within the draft and
/// within the bounds in effect (applied, or kept while kept; null while its picks are not read, or without such bounds),
/// its own minimum score in the draft and in the bounds in effect, whether its series is excluded, its particle export's
/// status, and its slab thumbnail ("" before one).
/// </summary>
public sealed record WarpTomoTomogramPicking(string Series, int Number, ulong MatchKey, int Picks, int? WithinDraft, int? WithinReference, double? OwnMinimum,
    double? ReferenceOwnMinimum, bool Excluded, WarpTomoStageStatus Export, string Thumbnail);

/// <summary>
/// The picking as published: the histograms over every tomogram with current matching that is not excluded, their count
/// and picks, and the same histograms of the picks within the draft; the score bounds and the draft's version, which
/// Apply names; the picks within the applied bounds (null while none are applied, or a tomogram is not counted under them
/// yet), within the draft and within the bounds in effect (null while a tomogram's picks are not read); the tomograms with
/// current matching whose series is excluded; every tomogram with current matching, excluded or not; what applying the
/// draft does; and, while bounds are kept, the settings changed since they were applied that make matching anew.
/// </summary>
public sealed record WarpTomoPickingStatus
{
    public WarpTomoPickAxis Score { get; init; } = new(1, []);
    public WarpTomoPickAxis Depth { get; init; } = new(1, []);
    public WarpTomoPickAxis Amplitude { get; init; } = new(1, []);
    public int[] DraftScore { get; init; } = [];
    public int[] DraftDepth { get; init; } = [];
    public int[] DraftAmplitude { get; init; } = [];
    public int Tomograms { get; init; }
    public long Picks { get; init; }
    public WarpTomoScoreBounds Draft { get; init; } = new();
    public int DraftVersion { get; init; }
    public WarpTomoScoreBounds Applied { get; init; }
    public WarpTomoScoreBounds Kept { get; init; }
    public IReadOnlyList<WarpTomoNetChange> KeptBy { get; init; } = [];
    public long? PicksWithinBounds { get; init; }
    public long? PicksWithinDraft { get; init; }
    public long? PicksWithinReference { get; init; }
    public int ExcludedTomograms { get; init; }
    public IReadOnlyList<WarpTomoTomogramPicking> TomogramRows { get; init; } = [];
    public WarpTomoBoundsImpact Impact { get; init; } = WarpTomoBoundsImpact.None;

    /// <summary>The bounds in effect: the applied ones, or the kept ones while kept; null before any.</summary>
    public WarpTomoScoreBounds Reference => Applied ?? Kept;
    /// <summary>The draft keeps other picks than the bounds in effect, or there are none.</summary>
    public bool DraftPending => Reference is not { } reference || !Draft.Same(reference);
    public WarpTomoPickAxis Axis(WarpTomoPickMetric metric) => metric switch { WarpTomoPickMetric.Score => Score, WarpTomoPickMetric.Depth => Depth, _ => Amplitude };
    public int[] DraftCounts(WarpTomoPickMetric metric) => metric switch { WarpTomoPickMetric.Score => DraftScore, WarpTomoPickMetric.Depth => DraftDepth, _ => DraftAmplitude };

    public static readonly WarpTomoPickingStatus Empty = new();
}

/// <summary>
/// One tomogram's picks for Inspect picking: its histograms over the session's axes, the same of its picks within the
/// draft, and the picks within the draft that the bounds in effect keep too (all within the draft without such bounds)
/// and those only the draft keeps.
/// </summary>
public sealed record WarpTomoTomogramPicks(WarpTomoPickAxis Score, WarpTomoPickAxis Depth, WarpTomoPickAxis Amplitude, int[] DraftScore, int[] DraftDepth, int[] DraftAmplitude,
    WarpTomoPicks Kept, WarpTomoPicks Gained)
{
    public WarpTomoPickAxis Axis(WarpTomoPickMetric metric) => metric switch { WarpTomoPickMetric.Score => Score, WarpTomoPickMetric.Depth => Depth, _ => Amplitude };
    public int[] DraftCounts(WarpTomoPickMetric metric) => metric switch { WarpTomoPickMetric.Score => DraftScore, WarpTomoPickMetric.Depth => DraftDepth, _ => DraftAmplitude };
}

/// <summary>Picks of one tomogram: positions as fractions of the volume along X, Y and Z, angles (rot, tilt, psi, °) and scores (σ).</summary>
public sealed record WarpTomoPicks(float[] X, float[] Y, float[] Z, float[] Rot, float[] Tilt, float[] Psi, float[] Score);
