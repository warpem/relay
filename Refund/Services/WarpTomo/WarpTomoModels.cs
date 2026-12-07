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
    /// <summary>The halves stage left the average's odd and even halves on disk; a movie of too few frames after the skips has none.</summary>
    public bool HalvesReady { get; set; }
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

/// <summary>
/// What a Warp Tomo session's header and card show, saved beside its state for cards of unloaded sessions: its tilts
/// (<see cref="Failed"/> counts tilt movies that failed) and the rate they arrive at, its series and tomograms, the series
/// held at the tilt axis &amp; defocus handedness checkpoint, growing (<see cref="WarpTomoSeries.Growing"/>), or waiting
/// for missing movies, the series with a failed step, and the picks within the applied score bounds of the series not
/// excluded (null without applied bounds or template matching); for the card, the series by where they are, the
/// checkpoint's estimate (without its members) and the denoiser. A saved summary without these does not read.
/// </summary>
/// <param name="TiltRate">Tilt movies found per hour over the last 10 minutes of the run; null while stopped or without an estimate.</param>
public sealed record WarpTomoSessionSummary(int Tilts, int Processed, int Pending, int Outdated, int Failed, int Series, int Imported,
    DateTime? LastInputAt, bool Running, int Tomograms, DateTime? LastTomogramAt, int Held, int Growing, int AwaitingMovies,
    IReadOnlyList<WarpTomoSeriesFailure> FailedSeries, long? Particles, double? TiltRate,
    [property: JsonRequired] WarpTomoSeriesByState ByState, [property: JsonRequired] WarpTomoCheckpointStatus Checkpoint, [property: JsonRequired] WarpTomoDenoiserStatus Denoiser);

/// <summary>A series with a failed step: its number and name, and the first step that failed (a <see cref="WarpTomoStep.Key"/>).</summary>
public sealed record WarpTomoSeriesFailure(int Number, string Series, string Step);

internal sealed record WarpTomoState(int Schema, WarpTomoSettings Settings, IReadOnlyList<WarpTomoTilt> Tilts,
    IReadOnlyList<WarpTomoMdoc> Mdocs, ReferenceRevision GainRevision, ReferenceRevision DefectsRevision,
    DateTime? LastInputAt, DateTime? LastResultAt, string ModelPath, int Model, int ModelRedoFloor, PendingTraining PendingTraining,
    ulong ModelKey, int LastTrainingCount, int ModelDroppedBelow, IReadOnlyList<WarpTomoSeries> Series, WarpTomoCheckpointState Checkpoint,
    WarpTomoTemplate Template, WarpTomoPickingState Picking, IReadOnlyList<WarpTomoAppliedChange> History, IReadOnlyList<WarpTomoDraftEdit> DraftEdits,
    IReadOnlyList<WarpTomoSessionEvent> Events);

/// <summary>
/// The denoiser as published: its newest version (0 before the first) and whether its model file is there to denoise
/// with, a training in flight and how far it is, the tomograms with half-tomograms it trains on, the count at which the
/// next training starts (null when none is due), why the last training failed ("" when it did not), and the denoised
/// tomograms made with an older version and with a dropped one.
/// </summary>
public sealed record WarpTomoDenoiserStatus(bool Enabled, int Version, bool HasModel, bool Training, int TrainingPercent, int Prepared, int? NextTrainingAt,
    string Problem, int OlderModel, int DroppedModel)
{
    public static readonly WarpTomoDenoiserStatus Unknown = new(false, 0, false, false, 0, 0, null, "", 0, 0);
}

/// <summary>
/// The tilt axis &amp; defocus handedness checkpoint as estimated so far. <see cref="Generation"/> counts its restarts: an
/// estimate made for an earlier one is dropped. <see cref="Basis"/> is the fingerprint of the axis settings it was
/// estimated under (source, known axis, starting axis); a new one restarts it.
/// </summary>
public sealed record WarpTomoCheckpointState
{
    public int Generation { get; set; }
    public ulong? Basis { get; set; }
    /// <summary>The series the estimates are made from, by name, in the order they joined.</summary>
    public IReadOnlyList<string> Members { get; set; } = [];
    /// <summary>The members before Re-estimate, which this restart takes only after every other imported series.</summary>
    public IReadOnlyList<string> Previous { get; set; } = [];
    /// <summary>The restart whose estimates are being made anew; null once they are in.</summary>
    public WarpTomoCheckpointRestart Restart { get; set; }
    /// <summary>
    /// The <see cref="WarpTomoAppliedChange.At"/> of the applied change or series action that made the estimates stale:
    /// it restarted the checkpoint or has its defocus handedness estimated again. Null while they are not stale, and for
    /// a Re-estimate on its own.
    /// </summary>
    public DateTime? StaleBy { get; set; }
    /// <summary>The consensus of each tilt axis search pass before the last, °, the next pass searching from the latest.</summary>
    public IReadOnlyList<double> AxisPasses { get; set; } = [];
    /// <summary>The members' consensus tilt axis, °; null until estimated, or with <see cref="AxisProblem"/>.</summary>
    public double? AxisDegrees { get; set; }
    public IReadOnlyList<WarpTomoAxisMember> AxisMembers { get; set; } = [];
    /// <summary>Why the members give no consensus axis; "" otherwise.</summary>
    public string AxisProblem { get; set; } = "";
    /// <summary>The latest defocus handedness estimate; null before the first.</summary>
    public WarpTomoHandednessEstimate Handedness { get; set; }
    /// <summary>Why the estimate for the members' data of <see cref="HandednessErrorInputs"/> failed; "" otherwise.</summary>
    public string HandednessError { get; set; } = "";
    public ulong? HandednessErrorInputs { get; set; }
    /// <summary>
    /// The latest defocus handedness series were keyed with, known or estimated: while it is estimated again, series keep
    /// their stages under it, held, until the estimate agrees (they are current) or flips (they are made anew).
    /// </summary>
    public bool? KeptFlipped { get; set; }
    /// <summary>The settings the estimates were settled under; null while none are.</summary>
    public WarpTomoSettings EstimatedUnder { get; set; }
    /// <summary>The members, by name, whose alignment a series action redid since the estimates were settled.</summary>
    public IReadOnlyList<string> ChangedMembers { get; set; } = [];
}

/// <summary>When the checkpoint restarted, on Relay's clock, and the tilt axis, °, and defocus handedness it had then (null for one it had not).</summary>
public sealed record WarpTomoCheckpointRestart(DateTime At, double? AxisDegrees, bool? Flipped);

/// <summary>One member's tilt axis, °, and its signed difference from the consensus; or why it has none.</summary>
public sealed record WarpTomoAxisMember(string Series, double? AxisDegrees, double? DeviationDegrees, string MissingReason);

/// <summary>
/// A defocus handedness estimate: <see cref="Flipped"/> null when undecided; the pooled slope k with its standard error
/// and how many usable members agree with its sign. <see cref="Inputs"/> is the fingerprint of the members' data it was
/// made from. <see cref="Members"/> holds each member's own slope.
/// </summary>
public sealed record WarpTomoHandednessEstimate(bool? Flipped, double? Slope, double? SlopeStandardError, int? AgreeingMembers, int UsableMembers, ulong Inputs,
    IReadOnlyList<WarpTomoHandMember> Members)
{
    // The members compare by value, so an estimate equals itself reloaded.
    public bool Equals(WarpTomoHandednessEstimate other) => other is not null && (Flipped, Slope, SlopeStandardError, AgreeingMembers, UsableMembers, Inputs)
        == (other.Flipped, other.Slope, other.SlopeStandardError, other.AgreeingMembers, other.UsableMembers, other.Inputs)
        && Members.SequenceEqual(other.Members);
    public override int GetHashCode() => HashCode.Combine(Flipped, Slope, SlopeStandardError, AgreeingMembers, UsableMembers, Inputs, Members.Count);
}

/// <summary>A member's part of the defocus handedness estimate: its own slope k, null with why it has none ("" otherwise).</summary>
public sealed record WarpTomoHandMember(string Series, double? Slope, string MissingReason);

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoCheckpointPhase>))]
public enum WarpTomoCheckpointPhase
{
    /// <summary>Both values are known from the settings; nothing is estimated and nothing holds.</summary>
    Manual,
    /// <summary>Fewer members than the estimate needs have aligned: with a search for an estimated axis, else with the known one.</summary>
    Collecting,
    /// <summary>The members are in; the estimates are being made.</summary>
    Estimating,
    /// <summary>Both values are there.</summary>
    Settled,
    /// <summary>The members give no consensus axis, or the defocus handedness is undecided: set the value as known, or re-estimate from other series.</summary>
    NeedsInput,
    /// <summary>The defocus handedness estimate failed for the members' current data; it can be tried again on its own.</summary>
    Failed
}

/// <summary>
/// The checkpoint as published: its phase, members collected of those needed, the values series use (null while
/// unavailable), and whether series are held after alignment. <see cref="HandednessStale"/> marks a settled checkpoint
/// whose defocus handedness is estimated again because a member's data changed.
/// </summary>
public sealed record WarpTomoCheckpointStatus(WarpTomoCheckpointPhase Phase, int Collected, int Needed, double? AxisDegrees, bool? Flipped,
    bool HandednessStale, bool Holds, string Problem, WarpTomoCheckpointState State)
{
    public static readonly WarpTomoCheckpointStatus Unknown = new(WarpTomoCheckpointPhase.Collecting, 0, 0, null, null, false, true, "", new());
    /// <summary>The applied settings the estimates predate that change a member's alignment input, in the settings' order.</summary>
    public IReadOnlyList<WarpTomoNetChange> SinceEstimate { get; init; } = [];
    /// <summary>While the tilt axis is searched: the pass the members align for (from 1), and how many there are.</summary>
    public int AxisPass { get; init; }
    public int AxisPassCount { get; init; }
}

/// <summary>
/// A setting changed since something was made under it, such as the checkpoint's estimates or the applied score
/// bounds: its value then and now, as JSON, and when it was last applied (null when the history no longer has it).
/// </summary>
public sealed record WarpTomoNetChange(string Setting, string Before, string After, DateTime? LastAppliedAt);
