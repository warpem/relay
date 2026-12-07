using System.Text.Json.Serialization;

namespace Refund.Services.WarpTomo;

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoRunOutcome>))]
public enum WarpTomoRunOutcome
{
    /// <summary>Issued and not collected yet.</summary>
    Open,
    /// <summary>Collected, and its results taken.</summary>
    Done,
    /// <summary>Collected with a stage that failed.</summary>
    Failed,
    /// <summary>Taken back before a worker claimed it, or collected after its inputs changed: its results were left out.</summary>
    Discarded,
    /// <summary>Still in flight when processing stopped.</summary>
    Interrupted
}

/// <summary>
/// One task of a series as it ran: the stages it made, the lane it ran on ("" for the import, which the session makes
/// itself), when it was issued, when a worker was first seen holding it (null when none was) and when it was collected,
/// all on Relay's clock, and how it ended. An import whose files could not be written is tried again: its run spans the
/// tries, <see cref="Retries"/> counting those that failed.
/// </summary>
public sealed record WarpTomoTaskRun(IReadOnlyList<string> Stages, string Lane, DateTime IssuedAt, DateTime? StartedAt, DateTime? FinishedAt, WarpTomoRunOutcome Outcome,
    int Retries = 0);

[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoEventKind>))]
public enum WarpTomoEventKind { Started, Stopped, Checkpoint, Denoiser }

/// <summary>
/// Something that happened to the session as a whole, on Relay's clock: processing started or stopped (with the problem
/// that stopped it), the checkpoint settled on values, or a denoiser version was trained. <see cref="Text"/> is the
/// stop's problem, the checkpoint's values ("85.3° · flipped") or the version ("v2").
/// </summary>
public sealed record WarpTomoSessionEvent(DateTime At, WarpTomoEventKind Kind, string Text = "");

/// <summary>
/// The series by where they are, each in the first that applies: excluded, a failed step, held at the checkpoint,
/// growing (<see cref="WarpTomoSeries.Growing"/>), processing (not imported yet, or a step queued, running or outdated) or
/// done: nothing left to make until a model, score bounds or the user's input arrive.
/// </summary>
public sealed record WarpTomoSeriesByState(int Growing, int Processing, int Held, int Done, int Excluded, int Failed)
{
    public int Total => Growing + Processing + Held + Done + Excluded + Failed;

    internal static WarpTomoSeriesByState Of(IEnumerable<WarpTomoSeries> series)
    {
        int growing = 0, processing = 0, held = 0, done = 0, excluded = 0, failed = 0;
        foreach (var s in series)
        {
            if (s.Excluded) excluded++;
            else if (s.FailedStep != null) failed++;
            else if (s.HeldAtCheckpoint) held++;
            else if (s.Growing) growing++;
            else if (s.State != WarpTomoSeriesState.Imported || s.Steps.Values.Any(v => v is WarpTomoStageStatus.Queued or WarpTomoStageStatus.Running or WarpTomoStageStatus.Outdated)) processing++;
            else done++;
        }
        return new(growing, processing, held, done, excluded, failed);
    }
}

/// <summary>A step's series with one status, and the Series tab filter that lists them.</summary>
public sealed record WarpTomoStatusCount(WarpTomoStageStatus Status, int Count, string Filter);

/// <summary>
/// A step of the pipeline map: its lane ("" for the session's import), whether the applied settings leave it out, its
/// series by status (none off), and for particle export the series excluded from it and those waiting for score bounds.
/// </summary>
public sealed record WarpTomoMapNode(string Step, string Lane, bool Off, IReadOnlyList<WarpTomoStatusCount> Counts, int Excluded = 0, int WaitingForBounds = 0);

/// <summary>How a trend point is drawn and whether it counts towards the median.</summary>
public enum WarpTomoPointMark
{
    /// <summary>No result to draw: a gap.</summary>
    None,
    /// <summary>A current result, counted.</summary>
    Current,
    /// <summary>A current result done with a warning, counted.</summary>
    Warned,
    /// <summary>A result kept from before (outdated, held, being made anew): drawn, not counted.</summary>
    Stale,
    /// <summary>An excluded series' result where exclusion takes it out of the totals: drawn apart, not counted.</summary>
    Excluded,
    /// <summary>The stage failed: a red mark, no value.</summary>
    Failed,
    /// <summary>Done with a warning that left no value (MissAlignment's own failure): a mark in the warning colour, not counted.</summary>
    WarnedNoValue
}

/// <summary>
/// A point of a trend: what it is (a series "#12 TS_012", a tilt), its value (null for a gap or a failure), how it is
/// drawn, and the status of the step that made it, which names why a stale point is not counted.
/// </summary>
public readonly record struct WarpTomoTrendPoint(string Label, double? Value, WarpTomoPointMark Mark, WarpTomoStageStatus Status, int Series = 0);

/// <summary>
/// One metric over the session in acquisition order. <see cref="Median"/> is over the current points only (null without
/// any); <see cref="Latest"/> is the newest current point's index. The other counts say what the median leaves out.
/// </summary>
public sealed record WarpTomoTrack(string Metric, IReadOnlyList<WarpTomoTrendPoint> Points, double? Median, int Counted, int Stale, int Failed, int Excluded, int WarnedNoValue, int? Latest)
{
    public double? LatestValue => Latest is { } i ? Points[i].Value : null;
}

/// <summary>The tilt trends over the newest <see cref="Last"/> tilt movies (null: all), from the tilt at <see cref="First"/>.</summary>
public sealed record WarpTomoTiltWindow(int? Last, int First, WarpTomoTrack Motion, WarpTomoTrack Ctf);

/// <summary>A lane's queue: the tasks no worker has claimed, by step ("training" for the denoiser's).</summary>
public sealed record WarpTomoQueuedStep(string Step, int Tasks);

/// <summary>
/// A lane's load as of the latest look: its tasks waiting for a worker by step, what its workers make now, and the series
/// with work due on it that no worker makes (0 when it keeps up).
/// </summary>
public sealed record WarpTomoLaneLoad(string Lane, IReadOnlyList<WarpTomoQueuedStep> Queued, IReadOnlyList<string> Running, int Behind);

/// <summary>
/// A task of a series on the timeline: its stages and lane, when it was issued and when a worker held it, and when it
/// ended (the projection's time while open). <see cref="Current"/> marks the run whose results the series holds now;
/// <see cref="Band"/> is the row's track: 0 the trunk to the CTF, 1 the tomogram and its denoising, 2 matching and export.
/// </summary>
public sealed record WarpTomoTimelineSegment(IReadOnlyList<string> Stages, string Lane, DateTime IssuedAt, DateTime? StartedAt, DateTime End, WarpTomoRunOutcome Outcome,
    bool Current, int Band);

/// <summary>
/// A series on the timeline: when the session found its first and last tilt movies, when it was found
/// complete, its tasks, since when it is held at the checkpoint (null when it is not), the step it failed at (null when
/// none failed) and whether it is excluded.
/// </summary>
public sealed record WarpTomoTimelineRow(int Number, string Name, DateTime? FirstTiltAt, DateTime? LastTiltAt, DateTime? CompletedAt, IReadOnlyList<WarpTomoTimelineSegment> Segments,
    DateTime? HeldSince, string FailedStep = null, bool Excluded = false);

public enum WarpTomoMarkKind { Started, Stopped, Checkpoint, Denoiser, Applied }

/// <summary>A mark across the timeline: a start or stop, the checkpoint settling, a denoiser version, an applied change.</summary>
public sealed record WarpTomoTimelineMark(DateTime At, WarpTomoMarkKind Kind, string Text);

/// <summary>
/// The Overview as of one publish: whether processing ever started, and the map, trends, lanes and timeline, made once
/// per publish from the session's published series.
/// </summary>
public sealed record WarpTomoOverview(bool EverStarted, DateTime At, IReadOnlyList<WarpTomoMapNode> Nodes, IReadOnlyList<WarpTomoTrack> SeriesTracks,
    IReadOnlyList<WarpTomoTiltWindow> TiltWindows, IReadOnlyList<WarpTomoLaneLoad> Lanes, IReadOnlyList<WarpTomoTimelineRow> Timeline, IReadOnlyList<WarpTomoTimelineMark> Marks)
{
    public static readonly WarpTomoOverview Empty = new(false, default, [], [], [], [], [], []);

    /// <summary>The tilt windows offered.</summary>
    public static readonly IReadOnlyList<int?> TiltWindowSizes = [500, 2000, null];
    /// <summary>Above this many series the timeline opens as columns of time since each series' last tilt.</summary>
    public const int TimelineRowLimit = 60;

    public WarpTomoTrack Track(string metric) => SeriesTracks.FirstOrDefault(t => t.Metric == metric);
    public WarpTomoMapNode Node(string step) => Nodes.FirstOrDefault(n => n.Step == step);
    public bool ColumnsByDefault => Timeline.Count > TimelineRowLimit;

    /// <summary>The order the map lists a step's statuses in.</summary>
    internal static readonly WarpTomoStageStatus[] CountOrder =
    [
        WarpTomoStageStatus.Done, WarpTomoStageStatus.DoneWithWarning, WarpTomoStageStatus.Running, WarpTomoStageStatus.Queued, WarpTomoStageStatus.Waiting,
        WarpTomoStageStatus.Held, WarpTomoStageStatus.Outdated, WarpTomoStageStatus.Blocked, WarpTomoStageStatus.Failed
    ];

    /// <summary>
    /// The map's nodes, one per step: its series counted by the status the Series tab shows (so a count's filter lists
    /// exactly them), off steps without counts. Particle export also counts the excluded series it skips and, while no score
    /// bounds are applied, those waiting for them.
    /// </summary>
    internal static IReadOnlyList<WarpTomoMapNode> MapNodes(IReadOnlyList<WarpTomoSeries> series, WarpTomoSettings settings, bool boundsApplied) => WarpTomoSession.Steps.Select(step =>
    {
        string lane = step.Key == "tilts" ? WarpTomoSession.RunsOn("", tilts: true) : WarpTomoSession.RunsOn(step.Stages.Count > 0 ? step.Stages[0] : step.Key);
        bool off = step.Stages.Count > 0 && step.Stages.All(stage => WarpTomoSession.StageOff(settings, stage));
        if (off) return new WarpTomoMapNode(step.Key, lane, true, []);
        var counts = CountOrder.Select(status => new WarpTomoStatusCount(status, series.Count(s => s.Steps.GetValueOrDefault(step.Key, WarpTomoStageStatus.Off) == status), $"stage:{step.Key}:{status}"))
            .Where(c => c.Count > 0).ToArray();
        return step.Key == "export"
            ? new WarpTomoMapNode(step.Key, lane, false, counts, series.Count(s => s.Excluded), boundsApplied ? 0 : series.Count(s => s.Steps.GetValueOrDefault("export") == WarpTomoStageStatus.Waiting))
            : new WarpTomoMapNode(step.Key, lane, false, counts);
    }).ToArray();

    /// <summary>
    /// How a result is drawn, by the status of the step that made it: done (with a warning) is current; failed is a red
    /// mark whatever value is left, and done with a warning but without a value a mark in the warning colour; a value
    /// under any other status is kept from before.
    /// </summary>
    internal static WarpTomoPointMark Mark(WarpTomoStageStatus status, double? value) => status switch
    {
        WarpTomoStageStatus.Failed => WarpTomoPointMark.Failed,
        WarpTomoStageStatus.Off => WarpTomoPointMark.None,
        WarpTomoStageStatus.DoneWithWarning when value is not { } w || !double.IsFinite(w) => WarpTomoPointMark.WarnedNoValue,
        _ when value is not { } v || !double.IsFinite(v) => WarpTomoPointMark.None,
        WarpTomoStageStatus.Done => WarpTomoPointMark.Current,
        WarpTomoStageStatus.DoneWithWarning => WarpTomoPointMark.Warned,
        _ => WarpTomoPointMark.Stale
    };

    /// <summary>A track from its points' labels, values and step statuses; with <paramref name="excludedApart"/>, excluded points are drawn apart and not counted.</summary>
    internal static WarpTomoTrack Track(string metric, IReadOnlyList<(string Label, double? Value, WarpTomoStageStatus Status, bool Excluded, int Series)> inputs, bool excludedApart = false)
    {
        var points = new WarpTomoTrendPoint[inputs.Count];
        for (int i = 0; i < inputs.Count; i++)
        {
            var (label, value, status, excluded, series) = inputs[i];
            var mark = Mark(status, value);
            if (excludedApart && excluded && mark is WarpTomoPointMark.Current or WarpTomoPointMark.Warned or WarpTomoPointMark.Stale) mark = WarpTomoPointMark.Excluded;
            points[i] = new(label, mark is WarpTomoPointMark.None or WarpTomoPointMark.Failed or WarpTomoPointMark.WarnedNoValue ? null : value, mark, status, series);
        }
        var counted = points.Where(Counts).Select(p => p.Value!.Value).ToArray();
        int latest = Array.FindLastIndex(points, Counts);
        return new(metric, points, Median(counted), counted.Length, points.Count(p => p.Mark == WarpTomoPointMark.Stale), points.Count(p => p.Mark == WarpTomoPointMark.Failed),
            points.Count(p => p.Mark == WarpTomoPointMark.Excluded), points.Count(p => p.Mark == WarpTomoPointMark.WarnedNoValue), latest < 0 ? null : latest);
    }
    private static bool Counts(WarpTomoTrendPoint p) => p.Mark is WarpTomoPointMark.Current or WarpTomoPointMark.Warned;

    /// <summary>The median; null for none.</summary>
    internal static double? Median(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.Order().ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    /// <summary>
    /// Items in the order acquired, by their time stamps on the acquisition computer's clock: an item without one keeps its
    /// place after the item found before it, so items without any stay in the order found.
    /// </summary>
    internal static List<T> InAcquisitionOrder<T>(IReadOnlyList<T> found, Func<T, DateTime?> acquired)
    {
        var keys = new DateTime[found.Count];
        DateTime previous = DateTime.MinValue;
        for (int i = 0; i < found.Count; i++) keys[i] = previous = acquired(found[i]) ?? previous;
        return Enumerable.Range(0, found.Count).OrderBy(i => keys[i]).ThenBy(i => i).Select(i => found[i]).ToList();
    }

    /// <summary>Sets each series' <see cref="WarpTomoSeries.AcquisitionRank"/> from <see cref="InAcquisitionOrder"/>.</summary>
    internal static void RankByAcquisition(IReadOnlyList<WarpTomoSeries> series)
    {
        var ordered = InAcquisitionOrder(series, s => s.FirstAcquiredAt);
        for (int i = 0; i < ordered.Count; i++) ordered[i].AcquisitionRank = i;
    }

    /// <summary>
    /// A tilt's stage on a trend, from that stage alone: done while its result is current; for a movie whose task failed,
    /// failed at the first stage of <paramref name="order"/> without a current result (the task stops there) and waiting on
    /// it after; otherwise outdated with a result kept from before, else waiting.
    /// </summary>
    internal static WarpTomoStageStatus TiltStatus(string stage, IReadOnlyList<string> order, Func<string, bool> current, bool failed, bool recorded) =>
        current(stage) ? WarpTomoStageStatus.Done
        : failed ? (order.FirstOrDefault(s => !current(s)) == stage ? WarpTomoStageStatus.Failed : WarpTomoStageStatus.Blocked)
        : recorded ? WarpTomoStageStatus.Outdated
        : WarpTomoStageStatus.Waiting;

    /// <summary>
    /// The series trends, one point per series in the order given (the order acquired): tracks of stages that are off are left out; rating has
    /// no step, and an unrated series is a gap. Particles are the picks within the applied score bounds, made by template
    /// matching, with excluded series drawn apart.
    /// </summary>
    internal static IReadOnlyList<WarpTomoTrack> TracksOf(IReadOnlyList<WarpTomoSeries> series, WarpTomoSettings settings)
    {
        WarpTomoStageStatus Step(WarpTomoSeries s, string step) => s.Steps.GetValueOrDefault(step, WarpTomoStageStatus.Off);
        WarpTomoTrack Of(string metric, string step, Func<WarpTomoSeries, double?> value, bool excludedApart = false) => Track(metric,
            series.Select(s => ($"#{s.Number} {s.Name}", value(s), step == null ? (s.Rating != null ? WarpTomoStageStatus.Done : WarpTomoStageStatus.Waiting) : Step(s, step), s.Excluded, s.Number)).ToArray(),
            excludedApart);
        var tracks = new List<WarpTomoTrack> { Of("residual", "align", s => s.AlignedResidualNanometer) };
        if (!WarpTomoSession.StageOff(settings, "miss")) tracks.Add(Of("miss", "miss", s => s.Miss?.MedianCorrectionAngstrom));
        tracks.Add(Of("ctf", "ctf", s => s.CtfResolutionAngstrom));
        tracks.Add(Of("defocus", "ctf", s => s.DefocusMicrometer));
        if (!WarpTomoSession.StageOff(settings, "match")) tracks.Add(Of("particles", "match", s => s.PicksWithinBounds, excludedApart: true));
        tracks.Add(Of("rating", null, s => s.Rating));
        tracks.Add(Of("tilts", "import", s => s.ImportedFingerprint != null ? s.UsedTilts : null));
        return tracks;
    }

    /// <summary>The track a run's stages are drawn on: the trunk to the CTF, the tomogram and its denoising, or matching and export.</summary>
    internal static int Band(IReadOnlyList<string> stages) => stages.Count == 0 ? 0 : stages[0] switch
    {
        "reconstruct" or "thumbnail" or "denoise" => 1,
        "match" or "export" => 2,
        _ => 0
    };

    /// <summary>
    /// A series' row: its tilts' span and completion, and its runs. The newest finished run of a stage is current while
    /// the stage's step is done; every other run is drawn as history.
    /// </summary>
    internal static WarpTomoTimelineRow TimelineRow(WarpTomoSeries s, DateTime now, Func<WarpTomoSeriesTilt, DateTime> foundAt)
    {
        var seen = s.Tilts.Select(foundAt).Where(t => t != default).ToArray();
        var runs = s.Runs;
        var segments = new WarpTomoTimelineSegment[runs.Count];
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        for (int i = runs.Count - 1; i >= 0; i--)
        {
            var r = runs[i];
            bool current = r.Outcome == WarpTomoRunOutcome.Done && r.Stages.All(stage => !claimed.Contains(stage)
                && s.Steps.GetValueOrDefault(WarpTomoSession.StepOf(stage), WarpTomoStageStatus.Off) is WarpTomoStageStatus.Done or WarpTomoStageStatus.DoneWithWarning);
            if (r.Outcome == WarpTomoRunOutcome.Done) claimed.UnionWith(r.Stages);
            segments[i] = new(r.Stages, r.Lane, r.IssuedAt, r.StartedAt, r.FinishedAt ?? now, r.Outcome, current, Band(r.Stages));
        }
        return new(s.Number, s.Name, seen.Length > 0 ? seen.Min() : null, seen.Length > 0 ? seen.Max() : null, s.CompletedAt, segments, s.HeldAtCheckpoint ? s.HeldSince : null, s.FailedStep, s.Excluded);
    }

    /// <summary>The timeline's marks in time order: the session's events, then every applied change of settings.</summary>
    internal static IReadOnlyList<WarpTomoTimelineMark> MarksOf(IEnumerable<WarpTomoSessionEvent> events, IEnumerable<WarpTomoAppliedChange> history) =>
        events.Select(e => new WarpTomoTimelineMark(e.At, e.Kind switch
        {
            WarpTomoEventKind.Started => WarpTomoMarkKind.Started,
            WarpTomoEventKind.Stopped => WarpTomoMarkKind.Stopped,
            WarpTomoEventKind.Checkpoint => WarpTomoMarkKind.Checkpoint,
            _ => WarpTomoMarkKind.Denoiser
        }, e.Text))
        .Concat(history.Where(h => h.SeriesAction.Length == 0).Select(h => new WarpTomoTimelineMark(h.At, WarpTomoMarkKind.Applied,
            (h.By.Length > 0 ? h.By + ": " : "") + (h.Reestimated && h.Impact.Changes.Count == 0 ? "re-estimated the checkpoint" : $"{h.Impact.Changes.Count} {(h.Impact.Changes.Count == 1 ? "setting" : "settings")}" + (h.Reestimated ? ", re-estimated" : "")))))
        .OrderBy(m => m.At).ToArray();

    /// <summary>A task waits this long for a worker before its series counts as behind: workers claim a new task within a few polls.</summary>
    internal static readonly TimeSpan BehindGrace = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A lane's load from its tasks in flight (each with its step, its series by name or null, a label for what it makes,
    /// whether a worker holds it and how long it has been in flight) and the series with work due on it not yet issued:
    /// the series behind are those with due work, or a task waiting longer than <see cref="BehindGrace"/>, that no worker
    /// makes anything of yet.
    /// </summary>
    internal static WarpTomoLaneLoad LaneLoad(string lane, IReadOnlyCollection<(string Step, string Series, string Label, bool Claimed, TimeSpan Waited)> tasks, IEnumerable<string> due)
    {
        var order = WarpTomoSession.Steps.Select(s => s.Key).Append("training").ToList();
        var queued = tasks.Where(t => !t.Claimed).GroupBy(t => t.Step).OrderBy(g => order.IndexOf(g.Key)).Select(g => new WarpTomoQueuedStep(g.Key, g.Count())).ToArray();
        var running = tasks.Where(t => t.Claimed).Select(t => t.Label).ToArray();
        var made = tasks.Where(t => t.Claimed && t.Series != null).Select(t => t.Series).ToHashSet(StringComparer.Ordinal);
        var behind = tasks.Where(t => !t.Claimed && t.Series != null && t.Waited > BehindGrace).Select(t => t.Series).Concat(due).Where(s => !made.Contains(s)).Distinct(StringComparer.Ordinal).Count();
        return new(lane, queued, running, behind);
    }
}
