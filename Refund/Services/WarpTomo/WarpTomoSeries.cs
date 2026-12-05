using System.Text.Json.Serialization;

namespace Refund.Services.WarpTomo;

/// <summary>
/// A tilt as its series' mdoc names it: the frame file's name without its extension, and the tilt angle rounded to
/// 0.01°. A series' fingerprint is the set of its tilts' identities, so reordering or rewriting the mdoc keeps it.
/// </summary>
public readonly record struct WarpTomoTiltIdentity(string Stem, int AngleHundredths)
{
    public static WarpTomoTiltIdentity Of(string movieName, float angleDegrees) =>
        new(Path.GetFileNameWithoutExtension(movieName ?? ""), (int)Math.Round(angleDegrees * 100.0, MidpointRounding.AwayFromZero));
    [JsonIgnore] public decimal AngleDegrees => AngleHundredths / 100m;
    public override string ToString() => $"{Stem} at {AngleDegrees:0.00}°";
}

/// <summary>One tilt entry of a series' mdoc, as last read.</summary>
public sealed record WarpTomoSeriesTilt
{
    public int ZValue { get; init; }
    /// <summary>The frame file's name, as the mdoc's SubFramePath ends.</summary>
    public string MovieName { get; init; } = "";
    /// <summary>The mdoc's tilt angle, rounded to 0.01°.</summary>
    public float AngleDegrees { get; init; }
    public float AxisAngleDegrees { get; init; }
    /// <summary>The mdoc's time stamp, on the acquisition computer's clock.</summary>
    public DateTime AcquiredAt { get; init; }
    /// <summary>When the session first read this tilt in the mdoc, on Relay's clock.</summary>
    public DateTime FirstSeenAt { get; init; }
    [JsonIgnore] public WarpTomoTiltIdentity Identity => WarpTomoTiltIdentity.Of(MovieName, AngleDegrees);
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoCompletionOverride>))]
public enum WarpTomoCompletionOverride { None, ImportNow, KeepWaiting }

/// <summary>What made a series complete.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoCompletionSignal>))]
public enum WarpTomoCompletionSignal { None, EndMarker, ExpectedCount, Succession, AdaptiveQuiet, ImportNow }

/// <summary>What a series waits for before it is imported.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoWaitKind>))]
public enum WarpTomoWaitKind
{
    /// <summary>The user chose Keep waiting.</summary>
    KeepWaiting,
    /// <summary>Fewer tilts than the minimum; <see cref="WarpTomoCompletionWait.Count"/> more are needed.</summary>
    MinimumTilts,
    /// <summary>No completion signal yet; <see cref="WarpTomoCompletionWait.Until"/> is when the earliest one can fire.</summary>
    Signal,
    /// <summary>Tilt movies still going through Motion &amp; CTF.</summary>
    Movies,
    /// <summary>Tilt movies the mdoc names that are not there; until they time out, or indefinitely.</summary>
    MissingMovies,
    /// <summary>Import settings not set yet.</summary>
    ImportSettings
}

/// <param name="Signal">For <see cref="WarpTomoWaitKind.Signal"/>: the signal that can fire first.</param>
public sealed record WarpTomoCompletionWait(WarpTomoWaitKind Kind, int Count = 0, DateTime? Until = null,
    WarpTomoCompletionSignal Signal = WarpTomoCompletionSignal.None);

/// <summary>
/// Where a series stands in completion: <see cref="Signal"/> is the signal that made it complete (None while it is not);
/// <see cref="Ready"/> once nothing holds its import back. <see cref="Dropped"/> are tilts the import leaves out because
/// their movie failed or did not come in time; a series with any is flagged.
/// </summary>
public sealed record WarpTomoCompletionState(WarpTomoCompletionSignal Signal, bool Ready, IReadOnlyList<WarpTomoCompletionWait> Waits,
    IReadOnlyList<(WarpTomoTiltIdentity Tilt, WarpTomoTiltExclusion Reason)> Dropped)
{
    public bool Complete => Signal != WarpTomoCompletionSignal.None;
    public static readonly WarpTomoCompletionState Unknown = new(WarpTomoCompletionSignal.None, false, [], []);
}

/// <summary>Why the import left a tilt out of the series.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoTiltExclusion>))]
public enum WarpTomoTiltExclusion
{
    /// <summary>Deselected by the user.</summary>
    Deselected,
    /// <summary>Beyond the series' trim.</summary>
    Trimmed,
    /// <summary>Beyond the maximum tilt angle.</summary>
    MaxTilt,
    /// <summary>Too much of it masked.</summary>
    Mask,
    /// <summary>Too dark, or beyond a tilt that is.</summary>
    Intensity,
    /// <summary>More motion than the maximum tilt motion, or none measured.</summary>
    Motion,
    /// <summary>A CTF fit worse than the worst tilt CTF fit allowed, or none measured.</summary>
    CtfFit,
    /// <summary>Its movie failed Motion &amp; CTF.</summary>
    MovieFailed,
    /// <summary>Its movie did not come before the missing-movie timeout.</summary>
    MovieMissing
}

/// <summary>A tilt of the series as it was imported.</summary>
public sealed record WarpTomoImportedTilt
{
    public WarpTomoTiltIdentity Identity { get; init; }
    /// <summary>The session tilt it was made from; "" when the session has no movie for it.</summary>
    public string TiltId { get; init; } = "";
    /// <summary>Why it is not in the series; null when it is.</summary>
    public WarpTomoTiltExclusion? Excluded { get; init; }
    /// <summary>The tilt angle as written to the .tomostar (°); NaN when excluded.</summary>
    public float AngleDegrees { get; init; } = float.NaN;
    /// <summary>Exposure accumulated before this tilt (e⁻/Å²); NaN when excluded.</summary>
    public float DoseElectronsPerA2 { get; init; } = float.NaN;
    /// <summary>The median of the tilt's average, as the intensity filter read it; NaN when excluded.</summary>
    public float AverageIntensity { get; init; } = float.NaN;
}

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoSeriesState>))]
public enum WarpTomoSeriesState
{
    /// <summary>Not complete yet.</summary>
    Collecting,
    /// <summary>Imported, then tilts were appended: complete again before it is imported anew.</summary>
    Reopened,
    /// <summary>Complete; waiting for its movies or the import settings.</summary>
    Waiting,
    /// <summary>The import made from its current inputs is on disk.</summary>
    Imported,
    /// <summary>Imported from inputs that changed since.</summary>
    Outdated,
    /// <summary>The import failed with the current inputs; see <see cref="WarpTomoSeries.Error"/>.</summary>
    Failed
}

/// <summary>
/// A tilt series: one mdoc, the tilts it lists, its completion and its import. Lists and dictionaries are replaced, not
/// changed, so a published copy stays as it was.
/// </summary>
public sealed record WarpTomoSeries
{
    /// <summary>The series' name, which its .tomostar and metadata are named after: the mdoc's, unless another series has it.</summary>
    public string Name { get; set; } = "";
    public string MdocPath { get; set; } = "";
    public DateTime DiscoveredAt { get; set; }
    public IReadOnlyList<WarpTomoSeriesTilt> Tilts { get; set; } = [];
    /// <summary>When the fingerprint last changed, on Relay's clock; quiet times count from here.</summary>
    public DateTime FingerprintChangedAt { get; set; }
    public WarpTomoCompletionOverride Override { get; set; }
    /// <summary>The signal that made the series complete; None while it is collecting. Kept while the fingerprint stays.</summary>
    public WarpTomoCompletionSignal CompletedBy { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>Tilts the user deselected.</summary>
    public IReadOnlyList<WarpTomoTiltIdentity> Deselected { get; set; } = [];
    /// <summary>The series keeps only tilts within ±this angle (°); null keeps all.</summary>
    public decimal? TrimDegrees { get; set; }
    /// <summary>Counts the changes to <see cref="Deselected"/> and <see cref="TrimDegrees"/>; a tilt edit names the count it was made from.</summary>
    public int TiltEdits { get; set; }
    /// <summary>Each finished series stage's key; "import" for the import.</summary>
    public IReadOnlyDictionary<string, ulong> Completed { get; set; } = new Dictionary<string, ulong>();
    /// <summary>The fingerprint of the last import; null before the first.</summary>
    public IReadOnlyList<WarpTomoTiltIdentity> ImportedFingerprint { get; set; }
    /// <summary>Every tilt of the last import, used or not, by mdoc angle.</summary>
    public IReadOnlyList<WarpTomoImportedTilt> ImportedTilts { get; set; } = [];
    public DateTime? ImportedAt { get; set; }
    public string TomostarPath { get; set; } = "";
    public string MetadataPath { get; set; } = "";
    /// <summary>Why the import failed with the inputs of <see cref="FailedKey"/>; "" otherwise.</summary>
    public string Error { get; set; } = "";
    public ulong? FailedKey { get; set; }
    /// <summary>When the current alignment was imported.</summary>
    public DateTime? AlignedAt { get; set; }
    /// <summary>The alignment settings the current alignment was made with; null before it.</summary>
    public WarpTomoAlignment AlignedWith { get; set; }
    /// <summary>The tilt axis the current alignment found, ° within (−180, 180]; null with <see cref="AlignedAxisProblem"/>.</summary>
    public double? AlignedAxisDegrees { get; set; }
    public string AlignedAxisProblem { get; set; } = "";
    /// <summary>The current alignment's mean residual error as the aligner reported it (nm); null where it reports none.</summary>
    public double? AlignedResidualNanometer { get; set; }
    /// <summary>What the current MissAlignment run did; null before it ran.</summary>
    public WarpTomoMissOutcome Miss { get; set; }
    /// <summary>The tilt-series CTF settings the current fit was made with; null before it.</summary>
    public WarpTomoSeriesCtf CtfFittedWith { get; set; }
    /// <summary>The current tilt-series CTF fit's resolution (Å); null before the CTF is fitted.</summary>
    public double? CtfResolutionAngstrom { get; set; }
    /// <summary>The current tilt-series CTF's defocus at the tilt nearest 0° (µm, underfocus positive); null before the CTF is fitted, or where the fit has none.</summary>
    public double? DefocusMicrometer { get; set; }
    /// <summary>The series stage that failed, under the key it failed with; null when none did.</summary>
    public WarpTomoStageFailure StageFailure { get; set; }
    /// <summary>The current tomogram and its slab thumbnail; "" before they are made.</summary>
    public string TomogramPath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    /// <summary>When the current tomogram was reconstructed; null before it is.</summary>
    public DateTime? ReconstructedAt { get; set; }
    /// <summary>What the current tomogram's half-tomograms were made from; null when it was made without them.</summary>
    public WarpTomoHalves? Halves { get; set; }
    /// <summary>
    /// The denoised tomogram and its slab thumbnail, named by the denoiser version they were made with; "" before they are
    /// made. They are kept while denoising is off, when its stage shows Off.
    /// </summary>
    public string DenoisedTomogramPath { get; set; } = "";
    public string DenoisedThumbnailPath { get; set; } = "";
    /// <summary>The denoiser version the denoised tomogram was made with; 0 before it is made.</summary>
    public int DenoiseModel { get; set; }
    /// <summary>
    /// Template matching's picks table, score volume and orientation volume; "" before they are made. Matching runs beside
    /// the stages after the CTF, so it fails on its own (<see cref="MatchFailure"/>).
    /// </summary>
    public string MatchTablePath { get; set; } = "";
    public string MatchScorePath { get; set; } = "";
    public string MatchAnglesPath { get; set; } = "";
    public WarpTomoStageFailure MatchFailure { get; set; }
    /// <summary>The current matching's picks, and those within the applied score bounds; null without either.</summary>
    public int? Picks { get; set; }
    public int? PicksWithinBounds { get; set; }
    /// <summary>
    /// The particle export's table and its particles, made from the picks within the applied score bounds; "" and null
    /// before the first. It fails on its own (<see cref="ExportFailure"/>). <see cref="ExportedWith"/> fingerprints the
    /// export settings and CTF it was made with, and <see cref="ExportOrigin"/> records the bounds, matching and template
    /// of its picks: while the bounds are kept but not applied, a finished export with the kept bounds, settings and CTF is current.
    /// </summary>
    public string ExportTablePath { get; set; } = "";
    public int? ExportedParticles { get; set; }
    public WarpTomoStageFailure ExportFailure { get; set; }
    public ulong? ExportedWith { get; set; }
    public WarpTomoExportOrigin ExportOrigin { get; set; }
    /// <summary>The picks within the bounds the particle export left out as missing from more than the maximum missing tilts; null without an export.</summary>
    [JsonIgnore] public int? ExportDroppedByMissingTilts => ExportOrigin is { } origin && ExportedParticles is { } particles ? origin.Picks - particles : null;
    /// <summary>Left out of particle export and of every export job; the series is processed as any other.</summary>
    public bool Excluded { get; set; }
    /// <summary>The user's rating, 1 to 5, which export jobs filter by; null when unrated.</summary>
    public int? Rating { get; set; }
    /// <summary>Since when it is held at the checkpoint, on Relay's clock; null while it is not.</summary>
    public DateTime? HeldSince { get; set; }
    /// <summary>Its tasks as they ran, oldest first, the import's among them; the newest <see cref="WarpTomoSession.RunsKept"/> are kept.</summary>
    public IReadOnlyList<WarpTomoTaskRun> Runs { get; set; } = [];

    /// <summary>The series' place among the session's series, from 1 in the order they were found.</summary>
    [JsonIgnore] public int Number { get; set; }
    /// <summary>The series' place in acquisition order, from 0 (see <see cref="WarpTomoOverview.InAcquisitionOrder"/>).</summary>
    [JsonIgnore] public int AcquisitionRank { get; set; }
    /// <summary>When its first tilt was acquired, on the acquisition computer's clock; null without a time stamp.</summary>
    [JsonIgnore] public DateTime? FirstAcquiredAt => Tilts.Where(t => t.AcquiredAt != default).Select(t => (DateTime?)t.AcquiredAt).Min();
    /// <summary>The tilts its last import used.</summary>
    [JsonIgnore] public int UsedTilts => ImportedTilts.Count(t => t.Excluded == null);
    /// <summary>The mdoc's tilts whose movie a worker task is to make (issued), of them those a worker has claimed, and those whose movie failed Motion &amp; CTF.</summary>
    [JsonIgnore] public (int Issued, int Running, int Failed) TiltMovies { get; set; }
    /// <summary>Where completion stands, as of the session's latest look.</summary>
    [JsonIgnore] public WarpTomoCompletionState Completion { get; set; } = WarpTomoCompletionState.Unknown;
    [JsonIgnore] public WarpTomoSeriesState State { get; set; }
    /// <summary>Its completion is still open, so Import now and Keep waiting apply: still acquiring, imported and then appended to, or waiting for missing movies.</summary>
    [JsonIgnore] public bool Growing => Acquiring || AwaitsMovies;
    /// <summary>Still acquiring, or imported and then appended to.</summary>
    [JsonIgnore] public bool Acquiring => State is WarpTomoSeriesState.Collecting or WarpTomoSeriesState.Reopened;
    /// <summary>Waiting for tilt movies its mdoc names that are not there.</summary>
    [JsonIgnore] public bool AwaitsMovies => Completion.Waits.Any(w => w.Kind == WarpTomoWaitKind.MissingMovies);
    /// <summary>Held at the tilt axis &amp; defocus handedness checkpoint: its alignment, or a stage after it.</summary>
    [JsonIgnore] public bool HeldAtCheckpoint => Steps.Where(x => x.Key is "align" or "miss" or "ctf" or "reconstruct").Any(x => x.Value == WarpTomoStageStatus.Held);
    /// <summary>The first of <see cref="WarpTomoSession.Steps"/> that failed, by key; null when none did.</summary>
    [JsonIgnore] public string FailedStep => WarpTomoSession.Steps.FirstOrDefault(step => Steps.GetValueOrDefault(step.Key) == WarpTomoStageStatus.Failed)?.Key;
    /// <summary>The import's key for the current inputs; null while they are not all there.</summary>
    [JsonIgnore] public ulong? ImportKey { get; set; }
    /// <summary>What the checkpoint's defocus handedness takes of the series as a member; null while its import's inputs are not all there.</summary>
    [JsonIgnore] public ulong? HandKey { get; set; }
    /// <summary>Each series stage's status, from the stack to the particle export; each waits before the series is imported.</summary>
    [JsonIgnore] public IReadOnlyDictionary<string, WarpTomoStageStatus> Stages { get; set; } = new Dictionary<string, WarpTomoStageStatus>();
    /// <summary>
    /// The status of each of <see cref="WarpTomoSession.Steps"/>, the series' progress as shown: the Motion &amp; CTF of its
    /// tilts, its import, and its stages, the stack counted with the alignment and the slab thumbnail with the reconstruction.
    /// </summary>
    [JsonIgnore] public IReadOnlyDictionary<string, WarpTomoStageStatus> Steps { get; set; } = new Dictionary<string, WarpTomoStageStatus>();
    /// <summary>The stages a worker task is making now, e.g. "stack → align"; "" when none.</summary>
    [JsonIgnore] public string ActiveStage { get; set; } = "";
    /// <summary>The series stages' keys under the current settings and checkpoint; a stage without one is held.</summary>
    [JsonIgnore] internal IReadOnlyDictionary<string, ulong> StageKeys { get; set; } = new Dictionary<string, ulong>();
    /// <summary>The stages to make next, in order, up to the first one held back.</summary>
    [JsonIgnore] internal string[] PendingStages { get; set; } = [];
    /// <summary>Template matching is to be made: its CTF is current and nothing holds it.</summary>
    [JsonIgnore] internal bool MatchDue { get; set; }
    /// <summary>Particle export is to be made: its picks within the applied score bounds are counted from its current matching.</summary>
    [JsonIgnore] internal bool ExportDue { get; set; }
    /// <summary>Why particle export does not run, besides its status: "excluded", "waiting for score bounds", or "".</summary>
    [JsonIgnore] public string ExportReason { get; set; } = "";
}

/// <summary>
/// A step of a series' progress as shown (<see cref="WarpTomoSeries.Steps"/>): its key, its name, and the stages whose
/// statuses it shows, in pipeline order; "tilts" and "import" are the series' Motion &amp; CTF and import.
/// </summary>
public sealed record WarpTomoStep(string Key, string Name, IReadOnlyList<string> Stages);

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoStageStatus>))]
public enum WarpTomoStageStatus
{
    /// <summary>Turned off in the settings; particle export also for an excluded series.</summary>
    Off,
    /// <summary>Waiting for the stages before it; particle export also for applied score bounds.</summary>
    Waiting,
    /// <summary>Held at the tilt axis &amp; defocus handedness checkpoint; template matching also until its template is prepared.</summary>
    Held,
    /// <summary>Issued to a worker task that no worker has claimed yet.</summary>
    Queued,
    /// <summary>A worker is making it now.</summary>
    Running,
    Done,
    /// <summary>Done, with something to look at: MissAlignment steps that failed, or a run that failed and was skipped.</summary>
    DoneWithWarning,
    /// <summary>Made under inputs that changed since; it is made anew.</summary>
    Outdated,
    /// <summary>
    /// Failed with its current inputs; see <see cref="WarpTomoSeries.StageFailure"/> (<see cref="WarpTomoSeries.MatchFailure"/>
    /// for template matching, <see cref="WarpTomoSeries.ExportFailure"/> for particle export).
    /// </summary>
    Failed,
    /// <summary>Made from a stage that failed.</summary>
    Blocked
}

/// <summary>
/// A series stage that failed under <see cref="Key"/>. A file-system error is tried again from <see cref="RetryAt"/>, on
/// Relay's clock; any other failure holds until the stage's inputs change or it is retried. A denoising failed with the
/// denoiser version <see cref="Model"/>, and is tried again with the next one.
/// </summary>
public sealed record WarpTomoStageFailure(string Stage, ulong Key, string Error, DateTime? RetryAt = null, int Model = 0);

/// <summary>
/// What a series' particle export was cut from: its picks within <see cref="Bounds"/>, the session's score bounds with
/// <see cref="OwnMinimumScore"/> in place of their minimum score when the series has its own (<see cref="BoundsKey"/>:
/// <see cref="WarpTomoScoreBounds"/>' key for the series), <see cref="Picks"/> of them, from the matching made under
/// <see cref="MatchKey"/> with <see cref="Template"/>; <see cref="WithinKey"/> is their fingerprint (<see cref="WarpTomoSession.WithinPicks"/>).
/// </summary>
public sealed record WarpTomoExportOrigin(WarpTomoScoreBounds Bounds, double? OwnMinimumScore, ulong BoundsKey, WarpTomoTemplateIdentity Template, ulong MatchKey, int Picks,
    ulong? WithinKey)
{
    /// <summary>The bounds the series' picks were cut within, its own minimum score in place.</summary>
    internal WarpTomoScoreBounds BoundsFor(string series) => Bounds with
    {
        TomogramMinimumScores = OwnMinimumScore is { } own ? new Dictionary<string, double> { [series] = own } : new Dictionary<string, double>()
    };
}

/// <summary>A template as matching used it: its source, the name of its files, its contents' SHA-256, its pixel size and whether it was mirrored.</summary>
public sealed record WarpTomoTemplateIdentity(string Source, string Name, string Hash, decimal PixelSizeAngstrom, bool Flipped)
{
    internal static WarpTomoTemplateIdentity Of(WarpTomoTemplate t) => t == null ? null : new(t.Source, t.Name, t.Hash, t.PixelSizeAngstrom, t.Flipped);
}

/// <summary>
/// What a MissAlignment run did to a series: its refinement steps, those that failed (1-based), and the median axis offset
/// correction over used tilts (Å). <see cref="Error"/> says why the tool itself failed (it exited with an error or left no
/// usable refinement); the series then goes on from its alignment. <see cref="MadeWith"/> is the MissAlignment settings
/// it ran with.
/// </summary>
public sealed record WarpTomoMissOutcome(int StepsTotal, int StepsFailed, IReadOnlyList<int> FailedSteps, double? MedianCorrectionAngstrom, string Error,
    WarpTomoMissAlignment MadeWith = null);

/// <summary>How a series' fingerprint compares with the one it was imported with.</summary>
internal enum WarpTomoSeriesChange
{
    /// <summary>The same tilts.</summary>
    Same,
    /// <summary>Every imported tilt and more.</summary>
    Appended,
    /// <summary>Some imported tilts are gone, perhaps for others.</summary>
    Replaced,
    /// <summary>No imported tilt is left: other files under the same name.</summary>
    NewSeries
}
