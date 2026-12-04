using System.Text.Json;
using System.Text.Json.Serialization;
using Refund.Services.LiveSession;
using Refund.Services.Warp;

namespace Refund.Services.WarpTomo;

/// <summary>One setting a change sets: its path in the settings, e.g. <c>SeriesCtf.HighResolutionAngstrom</c>, and its value before and after.</summary>
public sealed record WarpTomoSettingChange(string Setting, string Before, string After);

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
/// settings it changes; the stages redone with their counts; the tasks in flight left out; the series and tilts with any
/// stage redone; the imported series held at the checkpoint, and those waiting for import settings; its checkpoint
/// effect; whether the applied score bounds are kept without being applied (the session's matching is made anew);
/// whether the denoiser trains anew; and whether it asks before it is applied, which it does when it redoes anything
/// other than particle exports, leaves series waiting, or restarts or starts estimating the checkpoint.
/// </summary>
public sealed record WarpTomoImpact(IReadOnlyList<WarpTomoSettingChange> Changes, IReadOnlyList<WarpTomoStageImpact> Redo, IReadOnlyList<WarpTomoDiscard> Discards,
    int RedoneSeries, int RedoneTilts, int HeldSeries, int WaitingSeries, WarpTomoCheckpointEffect Checkpoint, bool KeepsScoreBounds, bool RetrainsDenoiser, bool AsksFirst)
{
    public static readonly WarpTomoImpact None = new([], [], [], 0, 0, 0, 0, WarpTomoCheckpointEffect.None, false, false, false);
    public int DiscardedTasks => Discards.Sum(d => d.Count);
}

/// <summary>
/// Settings applied to a session with tilts, or a series action: when, by whom, what it changed and redid, whether the
/// checkpoint was re-estimated with it, and the series action ("" for settings).
/// </summary>
public sealed record WarpTomoAppliedChange(DateTime At, string By, WarpTomoImpact Impact, bool Reestimated, string SeriesAction = "");

/// <summary>Whether processing can start, the start button's label, and what keeps it from starting ("" when nothing does).</summary>
public sealed record WarpTomoStartGate(bool Enabled, string Label, string Reason);

/// <summary>
/// Setup as published: the settings being edited (null while they are the applied ones), what keeps them from being
/// applied (invalid, or refused while running; "" otherwise), what applying them does, the applied changes, oldest
/// first, and the start gate.
/// </summary>
public sealed record WarpTomoSetupStatus(WarpTomoSettings Draft, string DraftProblem, string RunningRefusal, WarpTomoImpact Impact,
    IReadOnlyList<WarpTomoAppliedChange> History, WarpTomoStartGate Start)
{
    public static readonly WarpTomoSetupStatus Empty = new(null, "", "", WarpTomoImpact.None, [], new(false, "Start", ""));
}

public sealed partial class WarpTomoSession
{
    // Under the lock; the history and draft are saved with the state.
    private readonly List<WarpTomoAppliedChange> _history = [];
    private WarpTomoSettings _draft;
    /// <summary>
    /// The lanes the job's execution attempt has worker groups for; null while it has none. A lane without them can take
    /// no work until the next start. The job sets it; it is read under the lock and reads only the attempts' snapshot.
    /// </summary>
    public Func<IReadOnlyCollection<string>> AttemptLanes { get; set; }
    /// <summary>Tasks a worker holds whose stages from these on were made anew by a series action: what they make of them is left out.</summary>
    private readonly Dictionary<LaneTask, HashSet<string>> _redone = new(ReferenceEqualityComparer.Instance);
    /// <summary>Set when the mdocs are to be looked at anew; the processing loop clears its looks.</summary>
    private bool _relookMdocs;
    private volatile WarpTomoSetupStatus _setup = WarpTomoSetupStatus.Empty;
    private DateTime _setupAt;
    private static readonly TimeSpan SetupRefreshInterval = TimeSpan.FromSeconds(2);
    public WarpTomoSetupStatus Setup => _setup;

    private static readonly JsonSerializerOptions ChangeOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, Converters = { new JsonStringEnumConverter(), new StageKey.DecimalByValue() }
    };
    /// <summary>The settings <paramref name="after"/> sets otherwise than <paramref name="before"/>, in their order; a list is one setting.</summary>
    internal static IReadOnlyList<WarpTomoSettingChange> SettingChanges(WarpTomoSettings before, WarpTomoSettings after)
    {
        var changes = new List<WarpTomoSettingChange>();
        static string Text(JsonElement e) => e.ValueKind switch { JsonValueKind.Undefined or JsonValueKind.Null => "", JsonValueKind.String => e.GetString(), _ => e.GetRawText() };
        void Diff(string path, JsonElement a, JsonElement b)
        {
            if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in a.EnumerateObject())
                    Diff(path.Length == 0 ? property.Name : path + "." + property.Name, property.Value, b.TryGetProperty(property.Name, out var other) ? other : default);
                return;
            }
            if (a.ValueKind == b.ValueKind && (a.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || a.GetRawText() == b.GetRawText())) return;
            changes.Add(new(path, Text(a), Text(b)));
        }
        Diff("", JsonSerializer.SerializeToElement(before, ChangeOptions), JsonSerializer.SerializeToElement(after, ChangeOptions));
        return changes;
    }

    /// <summary>
    /// Under the lock: why these settings cannot be applied while processing runs or its start is queued (the job has an
    /// execution attempt); null when they can. A lane the attempt has no workers for refuses the stages that would run on it.
    /// </summary>
    private string RunningRefusal(WarpTomoSettings draft)
    {
        var lanes = AttemptLanes?.Invoke();
        if (!Running && lanes == null) return null;
        var (now, next) = (Settings.Input, draft.Input);
        if (now.MovieFolder != next.MovieFolder || now.MoviePattern != next.MoviePattern || now.MovieSubfolders != next.MovieSubfolders)
            return "Stop processing to change where the tilt movies are found.";
        if (now.MdocDirectory != next.MdocDirectory || now.MdocPattern != next.MdocPattern || now.MdocSubfolders != next.MdocSubfolders)
            return "Stop processing to change where the mdocs are found.";
        if (lanes == null) return null;
        if (LaneHasWork(draft, Heavy) && !lanes.Contains(Heavy)) return "Stop processing to turn on MissAlignment or template matching: this run has no Heavy workers.";
        if (LaneHasWork(draft, Denoiser) && !lanes.Contains(Denoiser)) return "Stop processing to turn on denoising: this run has no Denoiser workers.";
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
        ulong handNow = HandInputs(c, s => s.HandKey), handDraft = HandInputs(c, s => import.TryGetValue(s, out var k) ? k.Hand : s.HandKey);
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
            var next = nextKeys[s] = SeriesStageKeys(draft, KeyInputs(draft, s, import[s].Key, axis, keyFlipped, template, PicksWithin(members, s.Name, appliedDraft)));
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
                HandTask h => restart || KnownHandedness(cpDraft) || h.Inputs != handDraft,
                TrainTask t => retrains || !TrainingContinues(t),
                _ => false
            };
            if (stale) discards[(TaskLabel(task), task is TiltTask, lane)] = discards.GetValueOrDefault((TaskLabel(task), task is TiltTask, lane)) + 1;
        }

        int neededNow = SeriesForEstimate(cpNow), neededDraft = SeriesForEstimate(cpDraft);
        bool handDueNow = !KnownHandedness(cpNow) && neededNow > 0 && c.Handedness?.Inputs != handNow;
        bool handDue = !KnownHandedness(cpDraft) && neededDraft > 0 && (restart || neededDraft > neededNow || c.Handedness?.Inputs != handDraft);
        // A known handedness is for the members' data, or every imported series' while nothing is estimated.
        var handSeries = c.Members.Count > 0 ? imported.Where(s => c.Members.Contains(s.Name)) : imported;
        bool handChanges = handSeries.Any(s => import.TryGetValue(s, out var k) && k.Hand != s.HandKey);
        var effect = neededNow > 0 && neededDraft == 0 ? WarpTomoCheckpointEffect.Manual
            : restart ? WarpTomoCheckpointEffect.Restarts
            : KnownHandedness(cpNow) && !KnownHandedness(cpDraft) && flipped == null ? WarpTomoCheckpointEffect.StartsEstimating
            : KnownHandedness(cpDraft) && flipped != flippedNow ? WarpTomoCheckpointEffect.KnownHandedness
            : KnownHandedness(cpDraft) && handChanges ? WarpTomoCheckpointEffect.KnownHandednessKept
            : handDue && !handDueNow ? WarpTomoCheckpointEffect.HandednessReestimated
            : EstimateSettled() && memberAligns ? WarpTomoCheckpointEffect.OffersReestimate
            : WarpTomoCheckpointEffect.None;

        static string Lane(string stage, bool tilts) => tilts ? Live : stage switch { "import" => "", "match" => Heavy, "export" => Live, _ => StageLane(stage).Lane };
        var order = TiltStages.Select(x => (x.Stage, Tilts: true)).Concat(SeriesChain(settings).Order.Union(chainDraft.Order).OrderBy(stage => Array.IndexOf(SeriesStageNames, stage))
            .Select(stage => (Stage: stage, Tilts: false)));
        var redo = order.Where(stages.ContainsKey).Select(k => new WarpTomoStageImpact(k.Stage, k.Tilts, Lane(k.Stage, k.Tilts), stages[k].Count)).ToArray();
        var left = discards.Select(d => new WarpTomoDiscard(d.Key.Task, d.Key.Tilts, d.Key.Lane, d.Value)).ToArray();
        bool trainingLeftOut = retrains && inFlight.Any(x => x.Task is TrainTask);
        int waiting = waits ? imported.Length : 0, held = holds ? imported.Length - waiting : 0;
        return new(SettingChanges(settings, draft), redo, left, stages.Where(x => !x.Key.Tilts).SelectMany(x => x.Value).Distinct().Count(), redoneTilts.Count,
            held, waiting, effect, keepsBounds, retrains && (_models.Version > 0 || trainingLeftOut),
            redo.Any(r => r.Tilts || r.Stage != "export") || waiting > 0 || effect is WarpTomoCheckpointEffect.Restarts or WarpTomoCheckpointEffect.StartsEstimating);
    }
    /// <summary>A task in flight by its stages, as the tilts and series show what they make.</summary>
    private static string TaskLabel(LaneTask task) => task switch
    {
        TiltTask t => string.Join(" → ", t.Stages.Select(x => StageLabel(x.Stage))),
        SeriesTask s => string.Join(" → ", s.Stages.Select(x => SeriesStageLabel(x.Stage))),
        MatchTask => SeriesStageLabel("match"),
        ExportTask => SeriesStageLabel("export"),
        HandTask => "defocus handedness",
        TrainTask => "denoiser training",
        _ => task.GetType().Name
    };

    /// <summary>
    /// Under the lock, while running, once the settings changed: takes back the waiting tasks whose results would be left
    /// out; what the tasks workers hold make is left out as they come in (see <see cref="TakenStages"/>). Tasks of stages
    /// held at the checkpoint stay: their results are decided when the defocus handedness estimate is in.
    /// </summary>
    private void WithdrawOutdated()
    {
        bool Outdated(LaneTask task) => task switch
        {
            TiltTask t => !t.Stages.All(stage => TiltStageTaken(stage, KeysOf(_tilts[t.Tilt].WidthPx, _tilts[t.Tilt].HeightPx))),
            SeriesTask s => TakenStages(s) < s.Stages.Length,
            MatchTask m => !MatchStillDue(m.Series, m.ImportKey, m.CtfKey, m.Key),
            ExportTask e => !ExportStillDue(e.Series, e.ImportKey, e.CtfKey, e.Key),
            HandTask h => h.Generation != _checkpoint.Generation || _handDue?.Inputs != h.Inputs,
            TrainTask t => !TrainingContinues(t),
            _ => false
        };
        foreach (var dispatcher in _dispatchers.Values)
            foreach (var task in dispatcher.Withdraw(Outdated))
                switch (task)
                {
                    case TiltTask t: _tilts[t.Tilt].ActiveStage = ""; _changedRows.Add(t.Tilt); break;
                    case SeriesTask s: s.Series.ActiveStage = ""; _seriesViewDirty = true; break;
                }
        if (_models.Pending is { } pending && !_models.Continues(pending, ModelKey(Settings), StartingModel(Settings))) _models.Pending = null;
    }

    /// <summary>Under the lock: settings that redo a member's alignment after the estimates were settled count towards re-estimating them.</summary>
    private void CountTowardsReestimate(WarpTomoImpact impact)
    {
        if (impact.Checkpoint == WarpTomoCheckpointEffect.OffersReestimate) _checkpoint.ChangesSinceEstimate++;
    }
    /// <summary>Under the lock: a series action that redoes a member's alignment after the estimates were settled counts the member as changed.</summary>
    private void CountChangedMember(WarpTomoSeries s, WarpTomoImpact impact)
    {
        var c = _checkpoint;
        if (impact.Checkpoint == WarpTomoCheckpointEffect.OffersReestimate && c.Members.Contains(s.Name) && !c.ChangedMembers.Contains(s.Name)) c.ChangedMembers = [.. c.ChangedMembers, s.Name];
    }
    /// <summary>Under the lock: the estimates are in again; changes since the earlier ones no longer count.</summary>
    private void EstimateCompleted() { _checkpoint.ChangesSinceEstimate = 0; _checkpoint.ChangedMembers = []; }
    /// <summary>Under the lock: keeps a series action in the history, by whom and what it redid.</summary>
    private void RecordSeriesAction(string by, string action, WarpTomoImpact impact) => _history.Add(new(DateTime.UtcNow, by, impact, false, action));

    /// <summary>
    /// Keeps the settings being edited in Setup, published with what applying them does (<see cref="Setup"/>); null, or the
    /// applied settings, reverts. Their gain and defect references are measured first, outside the lock.
    /// </summary>
    public void SetDraft(WarpTomoSettings draft)
    {
        if (draft != null) ReviseReferences(draft);
        lock (_sync) { _draft = draft == null || SettingChanges(Settings, draft).Count == 0 ? null : draft; PublishSetup(); Save(); }
        Publish();
    }
    /// <summary>Under the lock: Setup as published.</summary>
    private void PublishSetup()
    {
        var draft = _draft; _setupAt = DateTime.UtcNow;
        string problem = draft == null ? "" : Validate(draft) ?? "";
        string refusal = draft != null && problem.Length == 0 ? RunningRefusal(draft) ?? "" : "";
        var impact = draft == null ? WarpTomoImpact.None : problem.Length == 0 ? Project(draft) : WarpTomoImpact.None with { Changes = SettingChanges(Settings, draft) };
        _setup = new(draft, problem, refusal, impact, _history.ToArray(), StartGate(draft, problem, impact));
    }
    /// <summary>
    /// Under the lock: whether processing can start. A session that has tilts starts only with its settings applied, so
    /// that what it makes is never redone by a start; one without starts with the draft applied.
    /// </summary>
    private WarpTomoStartGate StartGate(WarpTomoSettings draft, string draftProblem, WarpTomoImpact impact)
    {
        if (Running) return new(false, "Start", "Processing is running.");
        if (draft != null && (_tilts.Count > 0 || _series.Count > 0))
            return new(false, "Start", impact.Changes.Count == 1 ? "Apply or revert the change in Setup first." : $"Apply or revert the {impact.Changes.Count} changes in Setup first.");
        string problem = draft != null ? draftProblem : Validate(Settings) ?? "";
        return new(problem.Length == 0, draft == null ? "Start" : "Apply and start", problem);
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
        RedoSeriesFrom(series, stage, by, $"Made {series} anew from the {(stage == "import" ? "import" : SeriesStageLabel(stage))}");
    private WarpTomoImpact RedoSeriesFrom(string series, string stage, string by, string action)
    {
        WarpTomoImpact impact;
        lock (_sync)
        {
            var s = SeriesNamed(series); var redo = RedoSet(s, stage);
            impact = Project(Settings, redoFrom: new Dictionary<WarpTomoSeries, string>(ReferenceEqualityComparer.Instance) { [s] = stage });
            bool Touches(LaneTask task) => task switch
            {
                SeriesTask st => ReferenceEquals(st.Series, s) && st.Stages.Any(x => redo.Contains(x.Stage)),
                MatchTask mt => ReferenceEquals(mt.Series, s) && redo.Contains("match"),
                ExportTask et => ReferenceEquals(et.Series, s) && redo.Contains("export"),
                _ => false
            };
            foreach (var dispatcher in _dispatchers.Values)
            {
                if (dispatcher.Withdraw(Touches).Any(task => task is SeriesTask)) s.ActiveStage = "";
                foreach (var task in dispatcher.InFlight.Values.Where(Touches)) _redone[task] = redo;
            }
            if (redo.Contains("match")) ForgetMatching(s);
            else if (redo.Contains("export")) ForgetExport(s);
            if (s.StageFailure is { } failure && redo.Contains(failure.Stage)) s.StageFailure = null;
            s.Completed = s.Completed.Where(c => !redo.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
            CountChangedMember(s, impact); RecordSeriesAction(by, action, impact);
            _logger.Information("Warp Tomo series {Series}: made anew from {Stage}", s.Name, stage);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
        return impact;
    }
    /// <summary>Runs MissAlignment of the series again, with the stages after it, e.g. after it failed or reverted to the alignment.</summary>
    public WarpTomoImpact RetryMissAlignment(string series, string by = "")
    {
        lock (_sync)
        {
            if (!Settings.MissAlignment.Enabled) throw new InvalidOperationException("MissAlignment is off.");
            if (SeriesNamed(series).Miss == null) throw new InvalidOperationException($"MissAlignment of {series} has not run.");
        }
        return RedoSeriesFrom(series, "miss", by, $"Ran MissAlignment of {series} again");
    }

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
        s.Deselected = edited.Deselected; s.TrimDegrees = edited.TrimDegrees;
        CountChangedMember(s, impact); RecordSeriesAction(by, action, impact);
        Commanded(); PublishSetup();
        return impact;
    }
}
