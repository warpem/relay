using System.Text.Json.Serialization;
using Refund.Services.LiveSession;
using Refund.Services.Warp;

namespace Refund.Services.WarpTomo;

/// <summary>
/// One tilt movie of the session: its raw movie, the files its processing writes, and what its Motion &amp; CTF stage
/// measured. A value not measured yet, or not measurable, is NaN (or null for the grid).
/// </summary>
public sealed record WarpTomoTilt
{
    public int Index { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string InputPath { get; set; } = "";
    public string ProcessingPath { get; set; } = "";
    public string MetadataPath { get; set; } = "";
    public string AveragePath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    public long SourceLength { get; set; }
    public long SourceWriteTicks { get; set; }
    public bool InputReady { get; set; } = true;
    public DateTime DiscoveredAt { get; set; }
    /// <summary>The raw movie's frame size, px; 0 until its header is read.</summary>
    public int WidthPx { get; set; }
    public int HeightPx { get; set; }
    /// <summary>Each finished stage's key (see <see cref="StageChain"/>).</summary>
    public Dictionary<string, ulong> Completed { get; set; } = [];
    public string ActiveStage { get; set; } = "";
    public bool Failed { get; set; }
    public string Error { get; set; } = "";
    /// <summary>Mean frame movement, Å.</summary>
    public double MotionAngstrom { get; set; } = double.NaN;
    /// <summary>Warp's CTF resolution estimate, Å.</summary>
    public double CtfAngstrom { get; set; } = double.NaN;
    /// <summary>How clearly the spectrum shows the fitted CTF (Warp's CtfSignal score).</summary>
    public double CtfSignal { get; set; } = double.NaN;
    public double DefocusMicrometer { get; set; } = double.NaN;
    public double AstigmatismMicrometer { get; set; } = double.NaN;
    public double AstigmatismAngleDegrees { get; set; } = double.NaN;
    /// <summary>The fitted defocus over the tilt, µm, as Warp's CTF grid holds it.</summary>
    public TiltGrid DefocusGrid { get; set; }
    /// <summary>The average's odd and even halves are on disk.</summary>
    public bool HalvesReady { get; set; }
    /// <summary>
    /// The current average was made asking for halves: one that came back without them (too few frames after the skips)
    /// is not asked again.
    /// </summary>
    public bool HalvesAsked { get; set; }
    /// <summary>Raised when motion or averaging rewrites the average; views reload it by this.</summary>
    public long AverageRevision { get; set; }
    public long CtfRevision { get; set; }
}

/// <summary>A grid of values over a tilt, X fastest, as Warp's cubic grids store them.</summary>
public sealed record TiltGrid(int X, int Y, int Z, float[] Values);

/// <summary>An mdoc the session listed: a series' own, or one whose name the skip list matches.</summary>
public sealed record WarpTomoMdoc
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long SourceLength { get; set; }
    public long SourceWriteTicks { get; set; }
    /// <summary>Unchanged for 2 s when last listed.</summary>
    public bool Settled { get; set; }
    public DateTime DiscoveredAt { get; set; }
    /// <summary>When the session found it gone, on Relay's clock; null while it is there.</summary>
    public DateTime? GoneAt { get; set; }
    /// <summary>Its name matches the skip list, so it makes no series.</summary>
    [JsonIgnore] public bool Skipped { get; set; }
    /// <summary>Why its last read failed; "" when it did not.</summary>
    [JsonIgnore] public string Problem { get; set; } = "";
}

/// <summary>What one refresh counted, published as a whole.</summary>
public sealed record WarpTomoCounts(int Processed, int Pending, int Outdated, int Failed)
{
    public static readonly WarpTomoCounts Empty = new(0, 0, 0, 0);
}

/// <summary>What a Warp Tomo session's card shows, saved beside its state for cards of unloaded sessions.</summary>
public sealed record WarpTomoSessionSummary(int Tilts, int Processed, int Pending, int Outdated, int Failed, int Series, int Imported,
    DateTime? LastInputAt, bool Running);

internal sealed record WarpTomoState(int Schema, WarpTomoSettings Settings, IReadOnlyList<WarpTomoTilt> Tilts,
    IReadOnlyList<WarpTomoMdoc> Mdocs, ReferenceRevision GainRevision, ReferenceRevision DefectsRevision,
    DateTime? LastInputAt, DateTime? LastResultAt, string ModelPath, int Model, int ModelRedoFloor, PendingTraining PendingTraining,
    IReadOnlyList<WarpTomoSeries> Series);
