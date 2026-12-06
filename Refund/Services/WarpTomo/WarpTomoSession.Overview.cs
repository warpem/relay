namespace Refund.Services.WarpTomo;

/// <summary>
/// What the Overview shows: each series' tasks as they run (<see cref="WarpTomoSeries.Runs"/>) and the session's events,
/// both saved with the state, and the projection the Overview draws, made once per publish.
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>The runs kept per series, newest last.</summary>
    internal const int RunsKept = 50;
    // Under the lock.
    private readonly List<WarpTomoSessionEvent> _events = [];
    /// <summary>Under the lock: each run not collected yet, by its task's id, with its series.</summary>
    private readonly Dictionary<string, (WarpTomoSeries Series, WarpTomoTaskRun Run)> _openRuns = new(StringComparer.Ordinal);
    /// <summary>Under the lock: when each task in flight was first seen in flight, by lane and id.</summary>
    private readonly Dictionary<(string Lane, string Id), DateTime> _inFlightSince = [];
    /// <summary>Under the lock: the checkpoint's settled values as last recorded ("" for none); null while a restored state is decided.</summary>
    private string _checkpointMark = "";
    private long _publishVersion, _overviewVersion = -1;
    private WarpTomoOverview _overview = WarpTomoOverview.Empty;

    /// <summary>Processing has started at least once.</summary>
    public bool EverStarted { get { lock (_sync) return EverStartedLocked; } }
    private bool EverStartedLocked => _events.Any(e => e.Kind == WarpTomoEventKind.Started);

    /// <summary>The Overview's projection as of the latest publish, made on the first look after it.</summary>
    public WarpTomoOverview Overview
    {
        get
        {
            lock (_sync)
            {
                if (_overviewVersion != _publishVersion) { _overview = BuildOverview(); _overviewVersion = _publishVersion; }
                return _overview;
            }
        }
    }

    /// <summary>Under the lock.</summary>
    private WarpTomoOverview BuildOverview()
    {
        PublishSeries();
        var series = _seriesView; DateTime now = Clock();
        var tilts = TiltsInAcquisitionOrder();
        var windows = WarpTomoOverview.TiltWindowSizes.Select(last =>
        {
            int first = last is { } n ? Math.Max(0, tilts.Count - n) : 0;
            var part = tilts.Skip(first).ToArray();
            return new WarpTomoTiltWindow(last, first,
                WarpTomoOverview.Track("motion", part.Select(t => (t.Label, (double?)t.Tilt.MotionAngstrom, TiltStatus(t.Tilt, "motion"), false, t.Series)).ToArray()),
                WarpTomoOverview.Track("ctf", part.Select(t => (t.Label, (double?)t.Tilt.CtfAngstrom, TiltStatus(t.Tilt, "ctf"), false, t.Series)).ToArray()));
        }).ToArray();
        var acquired = series.OrderBy(s => s.AcquisitionRank).ToList();
        return new(EverStartedLocked, now, WarpTomoOverview.MapNodes(series, Settings, _picking.Applied != null), WarpTomoOverview.TracksOf(acquired, Settings), windows, LaneLoads(series, now),
            series.Select(s => WarpTomoOverview.TimelineRow(s, now, tilt => MovieFoundAt(s, tilt))).ToArray(), WarpTomoOverview.MarksOf(_events, _history));
    }

    /// <summary>Under the lock: a tilt's stage as the trends read it.</summary>
    private WarpTomoStageStatus TiltStatus(WarpTomoTilt t, string stage) =>
        WarpTomoOverview.TiltStatus(stage, _stages.Order, s => Current(t, s), t.Failed, t.Completed.ContainsKey(stage));

    /// <summary>
    /// Under the lock: when the session found a series' tilt movie; when it first read the tilt in the mdoc, before its movie
    /// is listed. Both are on the session's clock, as its runs are: a file's own time stamp comes from wherever it was
    /// written or copied, and can be years off.
    /// </summary>
    private DateTime MovieFoundAt(WarpTomoSeries s, WarpTomoSeriesTilt tilt) =>
        TiltOf(s, tilt) is { DiscoveredAt: var found } && found != default ? found : tilt.FirstSeenAt;

    /// <summary>Under the lock: the series' tilt movies in the order acquired by their mdocs' time stamps; then those of no series, in the order found.</summary>
    private List<(WarpTomoTilt Tilt, string Label, int Series)> TiltsInAcquisitionOrder()
    {
        var found = new List<(WarpTomoTilt Tilt, string Label, int Series, DateTime? At)>(_tilts.Count);
        var placed = new HashSet<int>();
        for (int i = 0; i < _series.Count; i++)
        {
            var s = _series[i];
            foreach (var tilt in s.Tilts.OrderBy(t => t.ZValue))
                if (TiltOf(s, tilt) is { } row && placed.Add(row.Index))
                    found.Add((row, $"{s.Name} · {tilt.AngleDegrees:0.#}°", i + 1, tilt.AcquiredAt == default ? null : tilt.AcquiredAt));
        }
        var ordered = WarpTomoOverview.InAcquisitionOrder(found, t => t.At).Select(t => (t.Tilt, t.Label, t.Series)).ToList();
        foreach (var t in _tilts) if (placed.Add(t.Index)) ordered.Add((t, t.Name, 0));
        return ordered;
    }

    /// <summary>Under the lock: each lane's queue, what its workers make and the series behind on it, from its tasks in flight at the latest look.</summary>
    private IReadOnlyList<WarpTomoLaneLoad> LaneLoads(IReadOnlyList<WarpTomoSeries> series, DateTime now)
    {
        var tiltSeries = new Dictionary<int, string>();
        foreach (var s in _series) foreach (var tilt in s.Tilts) if (TiltOf(s, tilt) is { } row) tiltSeries.TryAdd(row.Index, s.Name);
        return Lanes.Select(l =>
        {
            var claimed = _claimed.GetValueOrDefault(l.Name);
            var tasks = _dispatchers[l.Name].InFlight.Select(p => (Step: TaskStep(p.Value), Series: p.Value is TiltTask t ? tiltSeries.GetValueOrDefault(t.Tilt) : SeriesOf(p.Value)?.Name,
                Label: RunLabel(l.Name, p.Key, p.Value), Claimed: claimed?.Contains(p.Key) == true, Waited: now - _inFlightSince.GetValueOrDefault((l.Name, p.Key), now))).ToArray();
            var due = series.Where(s => s.State == WarpTomoSeriesState.Imported && s.ActiveStage.Length == 0 && s.PendingStages.Length > 0 && RunsOn(s.PendingStages[0]) == l.Name
                || s.MatchDue && RunsOn("match") == l.Name || s.ExportDue && RunsOn("export") == l.Name).Select(s => s.Name);
            return WarpTomoOverview.LaneLoad(l.Name, tasks, due);
        }).ToArray();
    }
    private static string TaskStep(LaneTask task) => task switch
    {
        TiltTask => "tilts",
        SeriesTask s => StepOf(s.Stages[0].Stage),
        MatchTask => "match",
        ExportTask => "export",
        HandTask => "handedness",
        _ => "training"
    };
    /// <summary>Under the lock: what a worker's task makes, with the series or tilt it makes it of; of a series task, the stage it is in.</summary>
    private string RunLabel(string lane, string id, LaneTask task) => task switch
    {
        TiltTask t => $"{_tilts[t.Tilt].Name} · {TaskLabel(task)}",
        SeriesTask s => $"{s.Series.Name} · {StageName(TaskProgress(lane, id, s).Current.Stage)}",
        _ when SeriesOf(task) is { } s => $"{s.Name} · {TaskLabel(task)}",
        _ => TaskLabel(task)
    };
    private static WarpTomoSeries SeriesOf(LaneTask task) => task switch { SeriesTask s => s.Series, MatchTask m => m.Series, ExportTask e => e.Series, _ => null };
    private static IReadOnlyList<string> RunStages(LaneTask task) => task switch
    {
        SeriesTask s => s.Stages.Select(x => x.Stage).ToArray(),
        MatchTask => ["match"],
        _ => ["export"]
    };

    /// <summary>
    /// Under the lock, on each processing tick: notes when each task was first seen in flight, opens a run for each series
    /// task issued since, marks those a worker holds now as started, and closes as discarded those taken back (no longer in
    /// flight without being collected). A run changes its series only as it opens, starts or ends.
    /// </summary>
    private void TrackRuns()
    {
        DateTime now = Clock();
        foreach (var key in _inFlightSince.Keys.Where(k => !_dispatchers.TryGetValue(k.Lane, out var d) || !d.InFlight.ContainsKey(k.Id)).ToArray()) _inFlightSince.Remove(key);
        foreach (var (lane, dispatcher) in _dispatchers)
        {
            var claimed = _claimed.GetValueOrDefault(lane);
            foreach (var (id, task) in dispatcher.InFlight)
            {
                _inFlightSince.TryAdd((lane, id), now);
                if (SeriesOf(task) is not { } s) continue;
                bool held = claimed?.Contains(id) == true;
                if (!_openRuns.TryGetValue(id, out var open))
                {
                    var run = new WarpTomoTaskRun(RunStages(task), lane, now, held ? now : null, null, WarpTomoRunOutcome.Open);
                    AddRun(s, run); _openRuns[id] = (s, run);
                }
                else if (held && open.Run.StartedAt == null) ReplaceOpenRun(id, open.Run with { StartedAt = now });
            }
        }
        foreach (var (id, open) in _openRuns.ToArray())
            if (!_dispatchers[open.Run.Lane].InFlight.ContainsKey(id)) CloseRun(id, WarpTomoRunOutcome.Discarded, now);
    }
    /// <summary>Under the lock: ends a series task's run, if it has one open.</summary>
    private void CloseRun(string id, WarpTomoRunOutcome outcome, DateTime at)
    {
        if (!_openRuns.Remove(id, out var open)) return;
        ReplaceRun(open.Series, open.Run, open.Run with { FinishedAt = at, Outcome = outcome });
    }
    private void ReplaceOpenRun(string id, WarpTomoTaskRun updated)
    {
        var open = _openRuns[id];
        ReplaceRun(open.Series, open.Run, updated); _openRuns[id] = (open.Series, updated);
    }
    private void ReplaceRun(WarpTomoSeries s, WarpTomoTaskRun old, WarpTomoTaskRun updated)
    {
        var runs = s.Runs.ToArray();
        int i = Array.FindLastIndex(runs, r => ReferenceEquals(r, old));
        if (i < 0) return;
        runs[i] = updated; s.Runs = runs; _seriesChanged = _seriesViewDirty = true;
    }
    /// <summary>Under the lock: adds a run to the series, keeping the newest <see cref="RunsKept"/>.</summary>
    private void AddRun(WarpTomoSeries s, WarpTomoTaskRun run)
    {
        s.Runs = WithRun(s.Runs, run);
        _seriesChanged = _seriesViewDirty = true;
    }
    /// <summary>The runs with one more, the newest <see cref="RunsKept"/> kept.</summary>
    internal static IReadOnlyList<WarpTomoTaskRun> WithRun(IReadOnlyList<WarpTomoTaskRun> runs, WarpTomoTaskRun run) => [.. runs.Skip(Math.Max(0, runs.Count - RunsKept + 1)), run];
    /// <summary>How a collected task's run ended: discarded when its results were left out, failed with any stage taken that failed, else done.</summary>
    internal static WarpTomoRunOutcome CollectedOutcome(bool taken, IEnumerable<bool> stagesFailed) =>
        !taken ? WarpTomoRunOutcome.Discarded
        : stagesFailed.Any(failed => failed) ? WarpTomoRunOutcome.Failed
        : WarpTomoRunOutcome.Done;

    /// <summary>Under the lock, as a run ends: the runs still in flight are interrupted, and the stop is recorded with what stopped it.</summary>
    private void EndRuns()
    {
        DateTime now = Clock();
        foreach (string id in _openRuns.Keys.ToArray()) CloseRun(id, WarpTomoRunOutcome.Interrupted, now);
        _events.Add(new(now, WarpTomoEventKind.Stopped, _runProblem));
    }

    /// <summary>
    /// While restoring: what was in flight when the state was last written ended then. A run left open is interrupted, and a
    /// start without its stop is stopped, at the state file's time: the session ended without its last save.
    /// </summary>
    private void RestoreRuns(IReadOnlyList<WarpTomoSessionEvent> events, DateTime savedAt)
    {
        bool repaired = false;
        foreach (var s in _series)
            if (s.Runs.Any(r => r.Outcome == WarpTomoRunOutcome.Open))
            {
                s.Runs = s.Runs.Select(r => r.Outcome == WarpTomoRunOutcome.Open ? r with { FinishedAt = savedAt, Outcome = WarpTomoRunOutcome.Interrupted } : r).ToArray();
                repaired = true;
            }
        _events.AddRange(events);
        if (_events.LastOrDefault(e => e.Kind is WarpTomoEventKind.Started or WarpTomoEventKind.Stopped) is { Kind: WarpTomoEventKind.Started })
        {
            _events.Add(new(savedAt, WarpTomoEventKind.Stopped));
            repaired = true;
        }
        if (repaired) _stateFile.MarkChanged();
    }

    /// <summary>The checkpoint's settled values as an event names them; "" while it is not settled on both.</summary>
    private string CheckpointMark() => _checkpointStatus is { Phase: WarpTomoCheckpointPhase.Settled, HandednessStale: false, AxisDegrees: { } axis, Flipped: { } flipped }
        ? $"{axis:0.0}° · {(flipped ? "flipped" : "not flipped")}" : "";
    /// <summary>Under the lock, once the checkpoint is decided: records it settling on new values.</summary>
    private void NoteCheckpoint()
    {
        if (_checkpointMark == null) return;
        string mark = CheckpointMark();
        if (mark == _checkpointMark) return;
        if (mark.Length > 0) _events.Add(new(Clock(), WarpTomoEventKind.Checkpoint, mark));
        _checkpointMark = mark;
    }
}
