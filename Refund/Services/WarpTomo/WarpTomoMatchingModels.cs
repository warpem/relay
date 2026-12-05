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

/// <summary>
/// Score bounds on the picks: score (σ), depth along Z (voxels of the matching volume) and amplitude, each limit null
/// when open. A tomogram's own minimum score replaces <see cref="MinScore"/> for it.
/// </summary>
public sealed record WarpTomoScoreBounds
{
    public double? MinScore { get; init; }
    public double? MaxScore { get; init; }
    public double? MinDepthVoxels { get; init; }
    public double? MaxDepthVoxels { get; init; }
    public double? MinAmplitude { get; init; }
    public double? MaxAmplitude { get; init; }
    public IReadOnlyDictionary<string, double> TomogramMinimumScores { get; init; } = new Dictionary<string, double>();

    /// <summary>The bounds one tomogram's picks are counted with.</summary>
    internal ulong For(string series) => StageKey.Fingerprint(new
    {
        Score = new[] { TomogramMinimumScores.TryGetValue(series, out double own) ? own : MinScore, MaxScore },
        Depth = new[] { MinDepthVoxels, MaxDepthVoxels }, Amplitude = new[] { MinAmplitude, MaxAmplitude }
    });
    /// <summary>Whether a pick is within the bounds for <paramref name="series"/>; one with a value that is not finite never is.</summary>
    internal bool Contains(string series, float score, float depthVoxels, float amplitude)
    {
        double? minScore = TomogramMinimumScores.TryGetValue(series, out double own) ? own : MinScore;
        static bool In(float v, double? min, double? max) => float.IsFinite(v) && !(v < min) && !(v > max);
        return In(score, minScore, MaxScore) && In(depthVoxels, MinDepthVoxels, MaxDepthVoxels) && In(amplitude, MinAmplitude, MaxAmplitude);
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
/// bounds: the draft being edited, the bounds applied (null until applied) with the session's matching key they were
/// applied under, and the ones kept but no longer applied after a change that made matching anew (null otherwise).
/// </summary>
public sealed record WarpTomoPickingState
{
    public double ScoreMaximum { get; set; }
    public double DepthMaximum { get; set; }
    public double AmplitudeMaximum { get; set; }
    public List<WarpTomoPickMember> Members { get; set; } = [];
    public WarpTomoScoreBounds Draft { get; set; } = new();
    public WarpTomoScoreBounds Applied { get; set; }
    public ulong? AppliedMatchKey { get; set; }
    public WarpTomoScoreBounds Kept { get; set; }
}

/// <summary>
/// The picking as published: the histograms over every tomogram with current matching that is not excluded, their count
/// and picks, the score bounds, and their picks within the applied ones (null while none are applied, or a tomogram is
/// not counted under them yet); and the tomograms with current matching whose series is excluded.
/// </summary>
public sealed record WarpTomoPickingStatus(WarpTomoPickAxis Score, WarpTomoPickAxis Depth, WarpTomoPickAxis Amplitude, int Tomograms, long Picks,
    WarpTomoScoreBounds Draft, WarpTomoScoreBounds Applied, WarpTomoScoreBounds Kept, long? PicksWithinBounds, int ExcludedTomograms)
{
    public static readonly WarpTomoPickingStatus Empty = new(new(1, []), new(1, []), new(1, []), 0, 0, new(), null, null, null, 0);
}

/// <summary>Picks of one tomogram: positions as fractions of the volume along X, Y and Z, angles (rot, tilt, psi, °) and scores (σ).</summary>
public sealed record WarpTomoPicks(float[] X, float[] Y, float[] Z, float[] Rot, float[] Tilt, float[] Psi, float[] Score);
