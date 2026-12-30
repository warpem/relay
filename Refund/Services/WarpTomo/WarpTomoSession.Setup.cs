using System.Text.Json;
using System.Text.Json.Serialization;
using Refund.Services.LiveSession;
using Refund.Services.Warp;

namespace Refund.Services.WarpTomo;

/// <summary>
/// A stage a change makes anew: of the tilts or of the series, the worker lane it runs on ("" for the import, which Relay
/// makes), and how many of its current results it redoes.
/// </summary>
public sealed record WarpTomoStageImpact(string Stage, bool Tilts, string Lane, int Count);

/// <summary>Tasks in flight a change leaves out: the task by its stages ("motion → average → CTF"), whether of tilts, its lane, and how many.</summary>
public sealed record WarpTomoDiscard(string Task, bool Tilts, string Lane, int Count);

/// <summary>What a change does to the tilt axis &amp; defocus handedness checkpoint.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WarpTomoCheckpointEffect>))]
public enum WarpTomoCheckpointEffect
{
    None,
    /// <summary>The settings now know both values: nothing is estimated any more.</summary>
    Manual,
    /// <summary>The estimates are dropped and made anew; every series waits after its stack until they are.</summary>
    Restarts,
    /// <summary>
    /// The settings no longer know the defocus handedness: it is estimated from the members, and every series is held after
    /// its alignment until it is. An estimate that agrees keeps their stages; one that flips makes them anew.
    /// </summary>
    StartsEstimating,
    /// <summary>The settings now give another defocus handedness: the stages after the alignment are made anew.</summary>
    KnownHandedness,
    /// <summary>The members' data change, but the settings know the defocus handedness: it stays as it is. Review it.</summary>
    KnownHandednessKept,
    /// <summary>
    /// The members' data change: the defocus handedness is estimated again, and every series is held after its alignment
    /// meanwhile. An estimate that agrees keeps their stages; one that flips makes them anew.
    /// </summary>
    HandednessReestimated,
    /// <summary>The settled estimates are kept, but a member's alignment they were made from is made anew: re-estimating is offered.</summary>
    OffersReestimate
}

/// <summary>
/// What applying settings, or a series action, makes anew, from the stage keys it gives against those of now: the
/// settings it changes; the stages redone with their counts; the tasks in flight left out; the series with finished
/// results other than their particle export replaced, and those exported anew; the tilts with any stage redone; the
/// imported series held at the checkpoint, and those waiting for import settings; its checkpoint effect; whether the
/// applied score bounds are kept without being applied (the session's matching is made anew); whether the denoiser
/// trains anew; and whether it asks before it is applied, which it does when it replaces results other than particle
/// exports, leaves series waiting or held, estimates the checkpoint anew, or drops the denoiser.
/// </summary>
public sealed record WarpTomoImpact(IReadOnlyList<SettingChange> Changes, IReadOnlyList<WarpTomoStageImpact> Redo, IReadOnlyList<WarpTomoDiscard> Discards,
    int ReplacedSeries, int ReexportedSeries, int RedoneTilts, int HeldSeries, int WaitingSeries, WarpTomoCheckpointEffect Checkpoint, bool KeepsScoreBounds,
    bool RetrainsDenoiser, bool AsksFirst)
{
    public static readonly WarpTomoImpact None = new([], [], [], 0, 0, 0, 0, 0, WarpTomoCheckpointEffect.None, false, false, false);
    /// <summary>The stages the change turns on, each with the imported series it runs for.</summary>
    public IReadOnlyList<WarpTomoStageImpact> Starts { get; init; } = [];
    /// <summary>The input whose location the change moves, "tilt movies" or "mdocs": it is listed anew there; what was found stays.</summary>
    public IReadOnlyList<string> Relisted { get; init; } = [];
    public int DiscardedTasks => Discards.Sum(d => d.Count);
}

/// <summary>
/// Settings applied to a session with tilts, or a series action: when, by whom, what it changed and redid, whether the
/// checkpoint was re-estimated with it, and the series action ("" for settings).
/// </summary>
public sealed record WarpTomoAppliedChange(DateTime At, string By, WarpTomoImpact Impact, bool Reestimated, string SeriesAction = "")
{
    /// <summary>The settings that alone make the checkpoint's estimates stale; what Revert setting sets back.</summary>
    public IReadOnlyList<string> CheckpointSettings { get; init; } = [];
}

/// <summary>
/// Setup as published: the settings being edited (null while they are the applied ones) and the version of the draft,
/// which Apply names; the draft settings applied otherwise meanwhile; what keeps the draft from being applied (invalid,
/// or refused while running; "" otherwise) with the settings the refusal concerns; what applying it does; the issues of
/// the settings being edited, or of the applied ones without a draft; the applied changes, oldest first; and the start
/// gate.
/// </summary>
public sealed record WarpTomoSetupStatus(WarpTomoSettings Draft, int DraftVersion, IReadOnlyList<DraftConflict> Conflicts, string DraftProblem,
    string RunningRefusal, IReadOnlyList<string> RefusedSettings, WarpTomoImpact Impact, IReadOnlyList<SettingIssue> Issues,
    IReadOnlyList<WarpTomoAppliedChange> History, StartGate Start)
{
    public static readonly WarpTomoSetupStatus Empty = new(null, 0, [], "", "", [], WarpTomoImpact.None, [], [], new(false, StartGate.StartProcessing, ""));
}

public sealed partial class WarpTomoSession
{
    // Under the lock; the history and draft are saved with the state.
    private readonly List<WarpTomoAppliedChange> _history = [];
    private readonly SettingsDraft<WarpTomoSettings> _draft = new();
    /// <summary>
    /// The worker targets, by lane, of the job's execution attempt and whether it runs; null while it has none. The job
    /// sets it; it is read under the lock and reads only the attempts' snapshot.
    /// </summary>
    public Func<(bool Running, IReadOnlyDictionary<string, int> Targets)?> AttemptWorkers { get; set; }
    /// <summary>Tasks a worker holds whose stages from these on were made anew by a series action: what they make of them is left out.</summary>
    private readonly Dictionary<LaneTask, HashSet<string>> _redone = new(ReferenceEqualityComparer.Instance);
    /// <summary>Set when the mdocs are to be looked at anew; the processing loop clears its looks.</summary>
    private bool _relookMdocs;
    private volatile WarpTomoSetupStatus _setup = WarpTomoSetupStatus.Empty;
    private DateTime _setupAt;
    private static readonly TimeSpan SetupRefreshInterval = TimeSpan.FromSeconds(2);
    public WarpTomoSetupStatus Setup => _setup;

    /// <summary>
    /// Under the lock: why these settings cannot be applied now, with the settings that concern it; null when they can.
    /// Applied while processing runs, a change that gives a queue work starts its workers; until a queued start runs, its
    /// queues' worker targets are fixed, so one without workers refuses the stages that would run on it.
    /// </summary>
    private (string Reason, string[] Settings)? RunningRefusal(WarpTomoSettings draft)
    {
        if (AttemptWorkers?.Invoke() is not { Running: false, Targets: var targets }) return null;
        bool Idle(string lane) => LaneHasWork(draft, lane) && !LaneHasWork(Settings, lane) && targets.GetValueOrDefault(lane) == 0;
        if (Idle(Heavy))
            return ("Processing is starting: turn on MissAlignment or template matching once it runs.",
                [.. new[] { ("MissAlignment.Enabled", draft.MissAlignment.Enabled), ("TemplateMatching.Enabled", draft.TemplateMatching.Enabled) }.Where(x => x.Item2).Select(x => x.Item1)]);
        if (Idle(Denoiser)) return ("Processing is starting: turn on denoising once it runs.", ["Denoising.Enabled"]);
        return null;
    }

    /// <summary>Under the lock: the estimates are settled, so a change that redoes a member's alignment counts towards re-estimating them.</summary>
    private bool EstimateSettled() => SeriesForEstimate(Settings.Checkpoint) > 0 && _checkpointStatus.Phase == WarpTomoCheckpointPhase.Settled;

    /// <summary>
    /// Under the lock, changing nothing: what applying <paramref name="draft"/> would make anew. A current result is
    /// redone when the draft gives its stage another key, or another condition it is current under (halves exported, the
    /// denoiser version, the score bounds); a task in flight is left out once a stage of it is made under another key. A
    /// series with a used tilt's motion, average or CTF redone is imported anew. Series keep their stages under the
    /// latest defocus handedness while it is estimated, held; a checkpoint estimate made anew is taken to agree with the
    /// one now, except the axis of a restarted checkpoint, which every series aligns with anew. Import settings cleared
    /// leave the imported series waiting for them. <paramref name="reestimate"/> restarts the checkpoint;
    /// <paramref name="redoFrom"/> redoes series from a stage whatever the keys; <paramref name="edit"/> takes a series
    /// with other tilt edits.
    /// </summary>
    private WarpTomoImpact Project(WarpTomoSettings draft, bool reestimate = false, IReadOnlyDictionary<WarpTomoSeries, string> redoFrom = null,
        (WarpTomoSeries Series, WarpTomoSeries As)? edit = null)
    {
        var settings = Settings;
        var stages = new Dictionary<(string Stage, bool Tilts), HashSet<string>>();
        void Redo(string stage, bool tilts, string item)
        {
            if (!stages.TryGetValue((stage, tilts), out var items)) stages[(stage, tilts)] = items = new(StringComparer.Ordinal);
            items.Add(item);
        }
        var discards = new Dictionary<(string Task, bool Tilts, string Lane), int>();
        var inFlight = _dispatchers.SelectMany(d => d.Value.InFlight.Values.Select(task => (Lane: d.Key, Task: task))).ToArray();

        var (gain, defects) = References(draft);
        var draftKeys = new Dictionary<(int, int), Dictionary<string, ulong>>();
        Dictionary<string, ulong> DraftKeys(WarpTomoTilt t)
        {
            if (!draftKeys.TryGetValue((t.WidthPx, t.HeightPx), out var keys)) draftKeys[(t.WidthPx, t.HeightPx)] = keys = StageKeys(draft, gain?.Token, defects?.Token, t.WidthPx, t.HeightPx);
            return keys;
        }
        bool TiltRedone(WarpTomoTilt t, string stage) =>
            KeysOf(t.WidthPx, t.HeightPx) is { } now && TiltCurrent(t, stage, settings, now) && !TiltCurrent(t, stage, draft, DraftKeys(t));
        var redoneTilts = new HashSet<int>();
        foreach (var t in _tilts)
            foreach (var (stage, _) in TiltStages)
                if (TiltRedone(t, stage)) { Redo(stage, true, t.Id); redoneTilts.Add(t.Index); }

        var imported = _series.Where(s => s.State == WarpTomoSeriesState.Imported).ToArray();
        bool waits = SeriesImport.MissingSettings(draft.Import) != null;
        ulong TiltKey(WarpTomoTilt t, string stage) => TiltRedone(t, stage) ? DraftKeys(t)[stage] : t.Completed[stage];
        var import = new Dictionary<WarpTomoSeries, (ulong Key, ulong Hand)>(ReferenceEqualityComparer.Instance);
        if (!waits)
            foreach (var s in imported)
                import[s] = ImportKey(draft, edit is { } e && ReferenceEquals(e.Series, s) ? e.As : s, s.Tilts.Select(t => TiltOf(s, t)).ToArray(), s.Completion.Dropped, TiltKey);

        var c = _checkpoint; var cpNow = settings.Checkpoint; var cpDraft = draft.Checkpoint;
        bool restart = HasEstimates(c) && (reestimate || CheckpointBasis(cpDraft) != c.Basis);
        double? axis = KnownAxis(cpDraft) ? (double)cpDraft.KnownAxisDegrees!.Value : restart ? null : c.AxisDegrees;
        ulong handNow = HandInputs(cpNow, c, s => s.HandKey), handDraft = HandInputs(cpDraft, c, s => import.TryGetValue(s, out var k) ? k.Hand : s.HandKey);
        bool? flippedNow = CheckpointFlipped(cpNow, c, handNow);
        bool? flipped = restart && !KnownHandedness(cpDraft) ? null : CheckpointFlipped(cpDraft, c, handDraft);
        bool? keyFlipped = flipped ?? flippedNow ?? c.KeptFlipped;
        bool holds = axis == null || flipped == null;
        ulong? spec = draft.TemplateMatching.Enabled ? TemplateSpec(draft.TemplateMatching) : null;
        ulong? template = TemplateFingerprint(draft) ?? (spec is { } named && named != _template?.Spec ? StageKey.Fingerprint(new { Prepared = named }) : null);
        var applied = _picking.Applied;
        bool keepsBounds = applied != null && (restart && !KnownAxis(cpDraft) || SessionMatchKey(draft, axis, keyFlipped, template) is { } match && match != _picking.AppliedMatchKey);
        var (appliedDraft, keptDraft) = keepsBounds ? (null, applied) : (applied, _picking.Kept);
        var members = _picking.Members.ToDictionary(m => m.Series, StringComparer.Ordinal);

        var chainDraft = SeriesChain(draft);
        HashSet<string> Forced(WarpTomoSeries s) => redoFrom != null && redoFrom.TryGetValue(s, out string from) ? StagesFrom(settings, from) : [];
        bool retrains = RetrainsModel(settings, draft);
        var nextKeys = new Dictionary<WarpTomoSeries, Dictionary<string, ulong>>(ReferenceEqualityComparer.Instance);
        bool memberAligns = false;
        foreach (var s in import.Keys)
        {
            var next = nextKeys[s] = SeriesStageKeys(draft, KeyInputs(draft, s, import[s].Key, axis, restart ? null : SearchFrom(c), keyFlipped, template, PicksWithin(members, s.Name, appliedDraft)));
            var forced = Forced(s);
            foreach (string stage in chainDraft.Order)
            {
                bool current = stage == "import" || (stage == "export" ? ExportCurrent(s, settings) : StageCurrent(s, stage, settings));
                if (!current || !forced.Contains(stage) && !(stage == "denoise" && retrains && _models.Version > 0)
                    && (stage == "export" ? ExportCurrent(s, draft, next, appliedDraft, keptDraft) : StageCurrent(s, stage, draft, next))) continue;
                Redo(stage, false, s.Name);
                memberAligns |= stage == "align" && c.Members.Contains(s.Name);
            }
        }
        static bool Same(Dictionary<string, ulong> keys, string stage, ulong key) => keys.TryGetValue(stage, out ulong value) && value == key;
        foreach (var (lane, task) in inFlight)
        {
            bool stale = task switch
            {
                TiltTask tt => tt.Stages.Any(stage => !TiltStageTaken(stage, DraftKeys(_tilts[tt.Tilt]))),
                SeriesTask st when nextKeys.TryGetValue(st.Series, out var next) =>
                    st.Stages.Any(stage => !Same(next, "import", st.ImportKey) || Forced(st.Series).Contains(stage.Stage) || !SeriesStageTaken(st, stage, next, draft)),
                MatchTask mt when nextKeys.TryGetValue(mt.Series, out var next) =>
                    Forced(mt.Series).Contains("match") || !Same(next, "import", mt.ImportKey) || !Same(next, "ctf", mt.CtfKey) || !Same(next, "match", mt.Key),
                ExportTask et when nextKeys.TryGetValue(et.Series, out var next) =>
                    Forced(et.Series).Contains("export") || appliedDraft == null || et.Series.Excluded || !Same(next, "import", et.ImportKey) || !Same(next, "ctf", et.CtfKey)
                    || !Same(next, "export", et.Key),
                TrainTask t => retrains || !TrainingContinues(t),
                _ => false
            };
            if (stale) discards[(TaskLabel(task), task is TiltTask, lane)] = discards.GetValueOrDefault((TaskLabel(task), task is TiltTask, lane)) + 1;
        }

        int neededNow = SeriesForEstimate(cpNow), neededDraft = SeriesForEstimate(cpDraft);
        bool handDueNow = HandSeries(cpNow) > 0 && c.Handedness?.Inputs != handNow;
        bool handDue = HandSeries(cpDraft) > 0 && (restart || HandSeries(cpDraft) > HandSeries(cpNow) || c.Handedness?.Inputs != handDraft);
        // A known handedness is for the members' data, or every imported series' while nothing is estimated.
        var handMembers = HandMembers(cpDraft, c).ToHashSet(StringComparer.Ordinal);
        var handSeries = handMembers.Count > 0 ? imported.Where(s => handMembers.Contains(s.Name)) : imported;
        bool handChanges = handSeries.Any(s => import.TryGetValue(s, out var k) && k.Hand != s.HandKey);
        // A restart with the tilt axis known estimates only the defocus handedness: the series keep their alignment.
        var effect = neededNow > 0 && neededDraft == 0 ? WarpTomoCheckpointEffect.Manual
            : restart && KnownAxis(cpDraft) ? WarpTomoCheckpointEffect.HandednessReestimated
            : restart ? WarpTomoCheckpointEffect.Restarts
            : KnownHandedness(cpNow) && !KnownHandedness(cpDraft) && flipped == null ? WarpTomoCheckpointEffect.StartsEstimating
            : KnownHandedness(cpDraft) && flipped != flippedNow ? WarpTomoCheckpointEffect.KnownHandedness
            : KnownHandedness(cpDraft) && handChanges ? WarpTomoCheckpointEffect.KnownHandednessKept
            : handDue && !handDueNow ? WarpTomoCheckpointEffect.HandednessReestimated
            : EstimateSettled() && memberAligns ? WarpTomoCheckpointEffect.OffersReestimate
            : WarpTomoCheckpointEffect.None;

        var order = TiltStages.Select(x => (x.Stage, Tilts: true)).Concat(SeriesChain(settings).Order.Union(chainDraft.Order).OrderBy(stage => Array.IndexOf(SeriesStageNames, stage))
            .Select(stage => (Stage: stage, Tilts: false)));
        var redo = order.Where(stages.ContainsKey).Select(k => new WarpTomoStageImpact(k.Stage, k.Tilts, RunsOn(k.Stage, k.Tilts), stages[k].Count)).ToArray();
        var left = discards.Select(d => new WarpTomoDiscard(d.Key.Task, d.Key.Tilts, d.Key.Lane, d.Value)).ToArray();
        bool trainingLeftOut = retrains && inFlight.Any(x => x.Task is TrainTask);
        int waiting = waits ? imported.Length : 0, held = holds ? imported.Length - waiting : 0;
        int replaced = stages.Where(x => !x.Key.Tilts && x.Key.Stage != "export").SelectMany(x => x.Value).Distinct().Count();
        int reexported = stages.GetValueOrDefault(("export", false))?.Count ?? 0;
        bool dropsDenoiser = retrains && (_models.Version > 0 || trainingLeftOut);
        // A stage turned on runs for the imported series; the particle export only once score bounds are applied.
        var chainNow = SeriesChain(settings).Order;
        var starts = chainDraft.Order.Except(chainNow)
            .Select(stage => new WarpTomoStageImpact(stage, false, RunsOn(stage, false),
                stage == "export" ? appliedDraft == null ? 0 : import.Keys.Count(s => !s.Excluded) : import.Count))
            .Where(x => x.Count > 0).ToArray();
        return new(SettingPaths<WarpTomoSettings>.Changes(settings, draft), redo, left, replaced, reexported, redoneTilts.Count, held, waiting, effect, keepsBounds, dropsDenoiser,
            redo.Any(r => r.Tilts || r.Stage != "export") || waiting > 0 || dropsDenoiser
            || effect is WarpTomoCheckpointEffect.Restarts or WarpTomoCheckpointEffect.StartsEstimating or WarpTomoCheckpointEffect.HandednessReestimated)
        {
            Starts = starts,
            Relisted = [.. new[] { ("tilt movies", MovieFolder(settings) != MovieFolder(draft)), ("mdocs", MdocFolder(settings) != MdocFolder(draft)) }.Where(x => x.Item2).Select(x => x.Item1)]
        };
    }
    /// <summary>A task in flight by its stages, as the tilts and series show what they make.</summary>
    private static string TaskLabel(LaneTask task) => task switch
    {
        TiltTask t => string.Join(" → ", t.Stages.Select(x => StageLabel(x.Stage))),
        SeriesTask s => string.Join(" → ", s.Stages.Select(x => StageName(x.Stage)).Distinct()),
        MatchTask => StageName("match"),
        ExportTask => StageName("export"),
        TrainTask => TaskName("training"),
        _ => task.GetType().Name
    };

    /// <summary>
    /// Under the lock, while running, every tick and as settings are applied: takes back the waiting tasks whose results
    /// would be left out, and says whether it took any. What the tasks workers hold make is left out as they come in (see
    /// <see cref="TakenStages"/>); one that comes back to the queue for another attempt, or from a lost worker, is taken
    /// back then. Tasks of stages held at the checkpoint stay: their results are decided when the defocus handedness
    /// estimate is in.
    /// </summary>
    private bool WithdrawOutdated()
    {
        bool Outdated(LaneTask task) => task switch
        {
            TiltTask t => !t.Stages.All(stage => TiltStageTaken(stage, KeysOf(_tilts[t.Tilt].WidthPx, _tilts[t.Tilt].HeightPx))),
            SeriesTask s => TakenStages(s) < s.Stages.Length,
            MatchTask m => !MatchStillDue(m.Series, m.ImportKey, m.CtfKey, m.Key),
            ExportTask e => !ExportStillDue(e.Series, e.ImportKey, e.CtfKey, e.Key),
            TrainTask t => !TrainingContinues(t),
            _ => false
        };
        bool any = false;
        foreach (var dispatcher in _dispatchers.Values)
            foreach (var task in dispatcher.Withdraw(Outdated))
            {
                any = true;
                switch (task)
                {
                    case TiltTask t: _tilts[t.Tilt].ActiveStage = ""; _changedRows.Add(t.Tilt); break;
                    case SeriesTask s: s.Series.ActiveStage = ""; _seriesViewDirty = true; break;
                }
            }
        return any;
    }

    /// <summary>Under the lock: a series action that redoes a member's alignment after the estimates were settled counts the member as changed.</summary>
    private void CountChangedMember(WarpTomoSeries s, WarpTomoImpact impact)
    {
        var c = _checkpoint;
        if (impact.Checkpoint == WarpTomoCheckpointEffect.OffersReestimate && c.Members.Contains(s.Name) && !c.ChangedMembers.Contains(s.Name)) c.ChangedMembers = [.. c.ChangedMembers, s.Name];
    }
    /// <summary>Under the lock: the estimates are in again, under the settings now; changes since the earlier ones no longer count.</summary>
    private void EstimateCompleted() { _checkpoint.EstimatedUnder = Settings; _checkpoint.ChangedMembers = []; }

    private (WarpTomoSettings Under, WarpTomoSettings Now, IReadOnlyList<string> Members, int History, IReadOnlyList<WarpTomoNetChange> Changes) _sinceEstimate;
    /// <summary>Under the lock: the applied settings the estimates predate that give a member another alignment input (<see cref="NetChanges"/>).</summary>
    private IReadOnlyList<WarpTomoNetChange> SinceEstimate()
    {
        var c = _checkpoint; var then = c.EstimatedUnder; var now = Settings;
        if (then == null) return [];
        if (ReferenceEquals(_sinceEstimate.Under, then) && ReferenceEquals(_sinceEstimate.Now, now) && ReferenceEquals(_sinceEstimate.Members, c.Members)
            && _sinceEstimate.History == _history.Count) return _sinceEstimate.Changes;
        var members = c.Members.Select(name => _series.FirstOrDefault(s => s.Name == name)).Where(s => s != null).ToArray();
        IReadOnlyList<WarpTomoNetChange> changes = [];
        if (members.Length > 0)
        {
            double? axis = CheckpointAxis(now.Checkpoint, c);
            var inputs = AlignmentInputs(now, members, axis);
            changes = NetChanges(then, now, setBack => !AlignmentInputs(setBack, members, axis).SequenceEqual(inputs));
        }
        _sinceEstimate = (then, now, c.Members, _history.Count, changes);
        return changes;
    }
    /// <summary>
    /// Under the lock: the settings that differ between <paramref name="then"/> and <paramref name="now"/> and that,
    /// set back alone to their value then, make <paramref name="alters"/> true; one per setting, with its value then and
    /// now and when it was last applied. A setting changed and changed back is not listed.
    /// </summary>
    private IReadOnlyList<WarpTomoNetChange> NetChanges(WarpTomoSettings then, WarpTomoSettings now, Func<WarpTomoSettings, bool> alters)
    {
        var differ = SettingPaths<WarpTomoSettings>.Changes(then, now);
        if (differ.Count == 0) return [];
        // A setting is a section's property; a change inside a list or nested value is set back with the whole property.
        static string Property(string path) => string.Join('.', path.Split('.').Take(2));
        var altering = differ.Select(d => Property(d.Setting)).Distinct()
            .Where(p => alters(SettingPaths<WarpTomoSettings>.Set(now, p, SettingPaths<WarpTomoSettings>.Get(then, p)))).ToHashSet(StringComparer.Ordinal);
        DateTime? LastApplied(string setting) => _history.LastOrDefault(h => h.SeriesAction.Length == 0 && h.Impact.Changes.Any(x => x.Setting == setting))?.At;
        return differ.Where(d => altering.Contains(Property(d.Setting))).Select(d => new WarpTomoNetChange(d.Setting, d.Before, d.After, LastApplied(d.Setting))).ToArray();
    }
    /// <summary>Under the lock: each member's alignment key under <paramref name="settings"/>, from its tilts as made under them; null without a pixel size.</summary>
    private ulong?[] AlignmentInputs(WarpTomoSettings settings, WarpTomoSeries[] members, double? axis)
    {
        if (settings.Microscope.PixelSizeAngstrom is null) return members.Select(_ => (ulong?)null).ToArray();
        var (gain, defects) = References(settings);
        var keys = new Dictionary<(int, int), Dictionary<string, ulong>>();
        ulong TiltKey(WarpTomoTilt t, string stage)
        {
            if (!keys.TryGetValue((t.WidthPx, t.HeightPx), out var k)) keys[(t.WidthPx, t.HeightPx)] = k = StageKeys(settings, gain?.Token, defects?.Token, t.WidthPx, t.HeightPx);
            return k?[stage] ?? 0;
        }
        return members.Select(s =>
        {
            ulong import = ImportKey(settings, s, s.Tilts.Select(t => TiltOf(s, t)).ToArray(), s.Completion.Dropped, TiltKey).Key;
            return SeriesStageKeys(settings, KeyInputs(settings, s, import, axis, SearchFrom(_checkpoint), null, null, null)).TryGetValue("align", out ulong align) ? align : (ulong?)null;
        }).ToArray();
    }
    /// <summary>Under the lock: keeps a series action in the history, by whom and what it redid.</summary>
    private void RecordSeriesAction(string by, string action, WarpTomoImpact impact) => Record(new(DateTime.UtcNow, by, impact, false, action));
    /// <summary>Under the lock: keeps an entry in the history; one that makes the checkpoint's estimates stale is what they are stale by.</summary>
    private void Record(WarpTomoAppliedChange entry)
    {
        _history.Add(entry);
        if (entry.Reestimated || StaleEffect(entry.Impact.Checkpoint)) _checkpoint.StaleBy = entry.At;
    }
    private static bool StaleEffect(WarpTomoCheckpointEffect effect) => effect is WarpTomoCheckpointEffect.Restarts or WarpTomoCheckpointEffect.HandednessReestimated;
    /// <summary>
    /// Under the lock: the settings of a change to <paramref name="settings"/> that alone make the checkpoint's estimates
    /// stale, by the rule <paramref name="impact"/> was projected with; all its settings when none does alone, none when
    /// the change does not.
    /// </summary>
    private IReadOnlyList<string> StaleSettings(WarpTomoSettings settings, WarpTomoImpact impact)
    {
        if (!StaleEffect(impact.Checkpoint)) return [];
        var alone = impact.Changes.Select(c => c.Setting)
            .Where(setting => StaleEffect(Project(SettingPaths<WarpTomoSettings>.Set(Settings, setting, SettingPaths<WarpTomoSettings>.Get(settings, setting))).Checkpoint)).ToArray();
        return alone.Length > 0 ? alone : [.. impact.Changes.Select(c => c.Setting)];
    }

    /// <summary>
    /// Sets or reverts settings of the draft Setup edits, published with what applying it does (<see cref="Setup"/>); a
    /// setting set to its applied value leaves the draft. Each patch changes only its setting, so viewers editing other
    /// settings keep theirs, and setting one that settings applied meanwhile set otherwise keeps the draft's value. The
    /// draft's gain and defect references are measured first, outside the lock. Returns the draft's new version.
    /// </summary>
    public int EditDraft(IReadOnlyList<DraftPatch> patches)
    {
        WarpTomoSettings candidate;
        lock (_sync) candidate = _draft.WithPatches(Settings, patches);
        ReviseReferences(candidate);
        int version;
        lock (_sync) { version = _draft.Edit(Settings, patches); PublishSetup(); Save(); }
        Publish();
        return version;
    }
    /// <summary>Reverts every setting of the draft.</summary>
    public int RevertDraft()
    {
        int version;
        lock (_sync) { version = _draft.Revert(); PublishSetup(); Save(); }
        Publish();
        return version;
    }
    /// <summary>
    /// Applies the draft of version <paramref name="version"/> (see <see cref="Apply"/>); a draft edited, or settings
    /// applied, since that version is refused with what changed, and so is a draft with conflicts.
    /// </summary>
    public WarpTomoImpact ApplyDraft(int version, bool save = true, string appliedBy = "", bool reestimate = false) => Applied(() =>
    {
        _draft.CheckApplicable(version);
        return ApplyLocked(_draft.Settings(Settings) ?? Settings, appliedBy, reestimate);
    }, save);
    /// <summary>What re-estimating the checkpoint does with the applied settings, or with the draft applied alongside (its "Apply and re-estimate").</summary>
    public WarpTomoImpact ReestimateImpact(bool withDraft)
    {
        lock (_sync) return Project(withDraft ? _draft.Settings(Settings) ?? Settings : Settings, reestimate: HasEstimates(_checkpoint));
    }
    /// <summary>Under the lock: Setup as published.</summary>
    private void PublishSetup()
    {
        var draft = _draft.Settings(Settings); _setupAt = DateTime.UtcNow;
        var issues = SettingIssues(draft ?? Settings).ToArray();
        string problem = draft == null ? "" : issues.FirstOrDefault(i => i.Blocks)?.Message ?? "";
        var refusal = draft != null && problem.Length == 0 ? RunningRefusal(draft) : null;
        var impact = draft == null ? WarpTomoImpact.None : problem.Length == 0 ? Project(draft) : WarpTomoImpact.None with { Changes = SettingPaths<WarpTomoSettings>.Changes(Settings, draft) };
        _setup = new(draft, _draft.Version, _draft.Conflicts, problem, refusal?.Reason ?? "", refusal?.Settings ?? [], impact, issues, _history.ToArray(),
            StartGateOf(draft, draft == null ? issues.FirstOrDefault(i => i.Blocks)?.Message ?? "" : problem, impact));
    }
    /// <summary>
    /// Under the lock: whether processing can start. A session that has tilts starts only with its settings applied, so
    /// that what it makes is never redone by a start; one without starts with the draft applied.
    /// </summary>
    /// <param name="problem">What keeps the draft, or the applied settings without one, from starting; "" when nothing does.</param>
    private StartGate StartGateOf(WarpTomoSettings draft, string problem, WarpTomoImpact impact)
    {
        if (Running) return new(false, StartGate.StartProcessing, "Processing is running.");
        if (draft != null && (_tilts.Count > 0 || _series.Count > 0))
            return new(false, StartGate.StartProcessing, impact.Changes.Count == 1 ? "Apply or revert the change in Setup first." : $"Apply or revert the {impact.Changes.Count} changes in Setup first.");
        return new(problem.Length == 0, draft == null ? StartGate.StartProcessing : StartGate.ApplyAndStart, problem);
    }

    /// <summary>The stages making a series anew from <paramref name="stage"/> redoes with <paramref name="settings"/>: it and every stage made from it.</summary>
    private static HashSet<string> StagesFrom(WarpTomoSettings settings, string stage)
    {
        var chain = SeriesChain(settings);
        return chain.Redo(chain.Order.ToDictionary(x => x, _ => 0UL), new HashSet<string> { stage });
    }
    /// <summary>Under the lock: the stages making the imported series anew from <paramref name="stage"/> redoes.</summary>
    private HashSet<string> RedoSet(WarpTomoSeries s, string stage)
    {
        if (s.State != WarpTomoSeriesState.Imported) throw new InvalidOperationException($"{s.Name} is not imported.");
        if (!SeriesChain(Settings).Order.Contains(stage)) throw new ArgumentException($"{s.Name} has no stage {stage} with these settings.", nameof(stage));
        return StagesFrom(Settings, stage);
    }
    /// <summary>What making the series anew from <paramref name="stage"/> redoes (see <see cref="RedoSeriesFrom"/>).</summary>
    public WarpTomoImpact RedoImpact(string series, string stage)
    {
        lock (_sync)
        {
            var s = SeriesNamed(series); RedoSet(s, stage);
            return Project(Settings, redoFrom: new Dictionary<WarpTomoSeries, string>(ReferenceEqualityComparer.Instance) { [s] = stage });
        }
    }
    /// <summary>
    /// Makes the series anew from <paramref name="stage"/> with its current inputs, whatever its keys: its waiting tasks
    /// of those stages are taken back, and what a worker holds makes of them is left out. Making it anew from the import
    /// imports it again.
    /// </summary>
    public WarpTomoImpact RedoSeriesFrom(string series, string stage, string by = "") =>
        RedoSeriesFrom(() => [SeriesNamed(series)], stage, by, _ => $"Made {series} anew from {StageName(stage)}").Impact;
    /// <summary>
    /// Under one history entry: makes the series <paramref name="select"/> picks under the lock anew from
    /// <paramref name="stage"/>, as <see cref="RedoSeriesFrom(string, string, string)"/> does one; none, and nothing is recorded.
    /// </summary>
    private (WarpTomoImpact Impact, int Count) RedoSeriesFrom(Func<IReadOnlyList<WarpTomoSeries>> select, string stage, string by, Func<int, string> action)
    {
        WarpTomoImpact impact; IReadOnlyList<WarpTomoSeries> series;
        lock (_sync)
        {
            series = select();
            if (series.Count == 0) return (WarpTomoImpact.None, 0);
            var redo = series.Select(s => RedoSet(s, stage)).ToArray();
            var from = new Dictionary<WarpTomoSeries, string>(ReferenceEqualityComparer.Instance);
            foreach (var s in series) from[s] = stage;
            impact = Project(Settings, redoFrom: from);
            for (int i = 0; i < series.Count; i++)
            {
                var s = series[i]; var stages = redo[i];
                bool Touches(LaneTask task) => task switch
                {
                    SeriesTask st => ReferenceEquals(st.Series, s) && st.Stages.Any(x => stages.Contains(x.Stage)),
                    MatchTask mt => ReferenceEquals(mt.Series, s) && stages.Contains("match"),
                    ExportTask et => ReferenceEquals(et.Series, s) && stages.Contains("export"),
                    _ => false
                };
                foreach (var dispatcher in _dispatchers.Values)
                {
                    if (dispatcher.Withdraw(Touches).Any(task => task is SeriesTask)) s.ActiveStage = "";
                    foreach (var task in dispatcher.InFlight.Values.Where(Touches)) _redone[task] = stages;
                }
                if (stages.Contains("match")) ForgetMatching(s);
                else if (stages.Contains("export")) ForgetExport(s);
                if (s.StageFailure is { } failure && stages.Contains(failure.Stage)) s.StageFailure = null;
                s.Completed = s.Completed.Where(c => !stages.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
                CountChangedMember(s, impact);
                _logger.Information("Warp Tomo series {Series}: made anew from {Stage}", s.Name, stage);
            }
            RecordSeriesAction(by, action(series.Count), impact);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
        return (impact, series.Count);
    }
    /// <summary>Runs MissAlignment of the series again, with the stages after it, e.g. after it failed or reverted to the alignment.</summary>
    public WarpTomoImpact RetryMissAlignment(string series, string by = "")
    {
        lock (_sync)
        {
            if (!Settings.MissAlignment.Enabled) throw new InvalidOperationException("MissAlignment is off.");
            if (SeriesNamed(series).Miss == null) throw new InvalidOperationException($"MissAlignment of {series} has not run.");
        }
        return RedoSeriesFrom(() => [SeriesNamed(series)], "miss", by, _ => $"Ran MissAlignment of {series} again").Impact;
    }
    /// <summary>
    /// Runs MissAlignment again, with the stages after it, of every imported series where the tool failed and the series
    /// went on from its alignment (<see cref="WarpTomoMissOutcome.Error"/>); returns how many.
    /// </summary>
    public int RetryFailedMissAlignment(string by = "")
    {
        lock (_sync) if (!Settings.MissAlignment.Enabled) throw new InvalidOperationException("MissAlignment is off.");
        return RedoSeriesFrom(() => _series.Where(MissAlignmentFailed).ToArray(), "miss", by, n => $"Ran MissAlignment of {n:N0} series again").Count;
    }
    /// <summary>The tool failed on the imported series, which went on from its alignment; not while it runs again.</summary>
    internal static bool MissAlignmentFailed(WarpTomoSeries s) => s.State == WarpTomoSeriesState.Imported && s.Completed.ContainsKey("miss") && s.Miss is { Error.Length: > 0 };

    /// <summary>What editing the series' tilts to <paramref name="deselected"/> and <paramref name="keepDegrees"/> redoes: it is imported anew.</summary>
    public WarpTomoImpact EditImpact(string series, IReadOnlyCollection<WarpTomoTiltIdentity> deselected, decimal? keepDegrees)
    {
        lock (_sync) { var s = SeriesNamed(series); return Project(Settings, edit: (s, Edited(s, deselected, keepDegrees))); }
    }
    /// <summary>Under the lock: the series with these tilt edits, checked.</summary>
    private static WarpTomoSeries Edited(WarpTomoSeries s, IReadOnlyCollection<WarpTomoTiltIdentity> deselected, decimal? keepDegrees)
    {
        if (keepDegrees is { } keep && keep is <= 0 or > 90) throw new ArgumentException("The trim keeps tilts within more than 0° and at most ±90°.");
        var known = s.Tilts.Select(t => t.Identity).ToHashSet();
        if (deselected.FirstOrDefault(t => !known.Contains(t)) is { Stem: not null } unknown) throw new ArgumentException($"{s.Name} has no tilt {unknown}.");
        return s with { Deselected = deselected.Distinct().OrderBy(t => t.Stem, StringComparer.Ordinal).ThenBy(t => t.AngleHundredths).ToArray(), TrimDegrees = keepDegrees };
    }
    /// <summary>Under the lock: takes the series' tilt edits, which import it anew, as a series action.</summary>
    private WarpTomoImpact EditTilts(WarpTomoSeries s, WarpTomoSeries edited, string by, string action)
    {
        var impact = Project(Settings, edit: (s, edited));
        s.Deselected = edited.Deselected; s.TrimDegrees = edited.TrimDegrees; s.TiltEdits++; _seriesChanged = _seriesViewDirty = true;
        CountChangedMember(s, impact); RecordSeriesAction(by, action, impact);
        Commanded(); PublishSetup();
        return impact;
    }
}
