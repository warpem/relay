using System.Collections.Immutable;
using Refund.Services.LiveSession;

namespace Refund.Services.Warp;

/// <summary>A stage a change makes anew or starts, and for how many movies.</summary>
public sealed record WarpStageImpact(string Stage, int Movies);

/// <summary>
/// What applying settings makes anew, from the stage keys they give against those of now: the settings they change; the
/// stages whose current results they redo, with the movies of each; the movies with any current result redone; the stages
/// they turn on, with the movies that will run them; the tasks in flight whose results they leave out (waiting ones are
/// taken back, running ones finish and are redone); the folders listed anew; and whether the denoiser trains anew.
/// </summary>
public sealed record WarpImpact(IReadOnlyList<SettingChange> Changes, IReadOnlyList<WarpStageImpact> Redo, int RedoneMovies, IReadOnlyList<WarpStageImpact> Starts,
    int DiscardedTasks, IReadOnlyList<int> Listed, bool RetrainsDenoiser)
{
    public static readonly WarpImpact None = new([], [], 0, [], 0, [], false);
    /// <summary>Apply asks first: it redoes current results, or drops the denoiser.</summary>
    public bool AsksFirst => RedoneMovies > 0 || RetrainsDenoiser;
}

/// <summary>Settings applied to a session with movies: when, by whom, and what they changed and redid.</summary>
public sealed record WarpAppliedChange(DateTime At, string By, WarpImpact Impact);

/// <summary>
/// Setup as published: the settings being edited (null while they are the applied ones) and the draft's version, which
/// Apply names; the draft settings applied otherwise meanwhile; what keeps the draft from being applied ("" when nothing
/// does); the issues of the settings being edited, or of the applied ones without a draft; what applying the draft does;
/// the applied changes, oldest first; and the start gate.
/// </summary>
public sealed record WarpSetupStatus(WarpSettings Draft, int DraftVersion, IReadOnlyList<DraftConflict> Conflicts, string DraftProblem,
    IReadOnlyList<SettingIssue> Issues, WarpImpact Impact, IReadOnlyList<WarpAppliedChange> History, StartGate Start)
{
    public static readonly WarpSetupStatus Empty = new(null, 0, [], "", [], WarpImpact.None, [], new(false, StartGate.StartProcessing, ""));
}

/// <summary>
/// One folder as Setup shows it: its movies and when the last arrived; what kept discovery from reading it, or what it
/// found there instead of movies ("" when nothing); and the movies not added because their names were already in the
/// session, with the first few names. A folder no longer looked in has no discovery problems.
/// </summary>
public sealed record WarpFolderStatus(int Number, int Movies, DateTime? LastInputAt, string Problem, int Duplicates, IReadOnlyList<string> DuplicateNames);

public sealed partial class WarpSession
{
    private readonly SettingsDraft<WarpSettings> _draft = new();
    private readonly List<WarpAppliedChange> _history = [];
    private volatile WarpSetupStatus _setup = WarpSetupStatus.Empty;
    private DateTime _setupAt;
    private static readonly TimeSpan SetupRefreshInterval = TimeSpan.FromSeconds(2);
    public WarpSetupStatus Setup => _setup;
    private volatile IReadOnlyList<WarpFolderStatus> _folderStatus = [];
    /// <summary>The folders of the applied settings and of removed folders whose movies stay, by number.</summary>
    public IReadOnlyList<WarpFolderStatus> FolderStatus => _folderStatus;

    /// <summary>
    /// Sets or reverts settings of the draft Setup edits (see <see cref="SettingsDraft{TSettings}"/>), published with what
    /// applying it does. The draft's references are measured first, outside the lock. Returns the draft's new version.
    /// </summary>
    public int EditDraft(IReadOnlyList<DraftPatch> patches)
    {
        WarpSettings candidate;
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
    /// Applies the draft of version <paramref name="version"/>, also while processing runs; a draft edited, or settings
    /// applied, since that version is refused with what changed, and so is a draft with conflicts.
    /// </summary>
    public WarpImpact ApplyDraft(int version, bool save = true, string appliedBy = "") => Applied(() =>
    {
        _draft.CheckApplicable(version);
        return ApplyLocked(_draft.Settings(Settings) ?? Settings, appliedBy);
    }, save);
    /// <summary>Applies the settings, also while processing runs (see <see cref="ApplyLocked"/>).</summary>
    /// <param name="save">Write the checkpoint before returning; DataManager passes false and calls <see cref="FlushAsync"/>
    /// once it has left its lock.</param>
    public WarpImpact Apply(WarpSettings settings, bool save = true, string appliedBy = "") => Applied(() => ApplyLocked(settings, appliedBy), save);
    private WarpImpact Applied(Func<WarpImpact> apply, bool save)
    {
        WarpImpact impact;
        lock (_sync) impact = apply();
        if (save) SaveAsync().GetAwaiter().GetResult();
        Publish();
        return impact;
    }

    /// <summary>
    /// Under the lock: applies the settings. The stage keys are made anew, with the references measured again; waiting tasks
    /// whose stages they change are taken back, and what running ones make of those stages arrives outdated and is made
    /// again. Settings that change processing clear failures. The draft is taken onto them, and with movies in the
    /// session the change is kept in the history.
    /// </summary>
    private WarpImpact ApplyLocked(WarpSettings settings, string appliedBy)
    {
        if (ValidateSettings(settings) is { } error) throw new ArgumentException(error);
        var next = NormalizeSettings(settings) with { OutputPath = Path.Combine(Identity.SessionDirectory, "processing") };
        // A folder's movies take their gain reference and EPU metadata from it: a folder with movies is removed, not dropped.
        if (_movies.Select(m => m.Folder).Distinct().FirstOrDefault(n => next.Folders.All(f => f.Number != n)) is var dropped and > 0)
            throw new ArgumentException($"Folder {dropped} has movies: remove it instead, so they keep its gain reference.");
        var changes = SettingPaths<WarpSettings>.Changes(Settings, next);
        var (gainsBefore, defectsBefore) = (_gainRevisions, _defectsRevision);
        var keysBefore = KeyCombinations().ToDictionary(c => c, c => KeysOf(c.Folder, c.Eer));
        var impact = Project(next);
        bool retrains = Retrains(next);
        var required = RequiredStages;
        bool pickingWas = Settings.PickingEnabled;
        Settings = next; RecomputeStageKeys(true);
        bool processingChanged = keysBefore.Any(k => !KeysOf(k.Key.Folder, k.Key.Eer).SequenceEqual(k.Value));
        // The model learned from inputs prepared the old way, or descends from another starting model; the next one trains
        // from the starting model now chosen (or from scratch).
        if (retrains) _models.Forget();
        // A training under way that no longer makes the model the session would train is left out as it comes back.
        if (_models.Pending is { } pending && !_models.Continues(pending, ModelKey, StartingModel(Settings))) _models.Pending = null;
        // Fewer required stages (picking turned off) also clear failures: a picking error no longer keeps a movie out.
        if (processingChanged || (required & ~RequiredStages) != 0)
            foreach (var m in _movies.Where(m => m.Failed)) { m.Failed = false; m.Error = ""; _changedRows.Add(m.Index); }
        // The histogram shows every pick's scores, so only new picks make it start over (not new score bounds).
        if (impact.Redo.Any(r => r.Stage == "pick") || pickingWas != Settings.PickingEnabled) ResetHistogram();
        if (Running) WithdrawOutdatedTasks();
        RefreshStates();
        var at = DateTime.UtcNow;
        if (changes.Count > 0 && _movies.Count > 0) _history.Add(new(at, appliedBy, impact));
        if (changes.Count > 0) _draft.Rebase(Settings, appliedBy, at);
        PublishSetup();
        // The same settings applied again (every Start does) leave nothing to write, unless something else is unsaved.
        if (changes.Count > 0 || !_gainRevisions.SequenceEqual(gainsBefore) || _defectsRevision != defectsBefore || _changedRows.Count > 0) Save();
        _processingChanged = true;
        return impact;
    }
    /// <summary>Under the lock: the folders and kinds of the session's movies, whose keys a change may make anew.</summary>
    private IEnumerable<(int Folder, bool Eer)> KeyCombinations() => _movies.Select(m => (m.Folder, IsEerFile(m.InputPath))).Distinct();
    /// <summary>
    /// Under the lock, while running: takes back the waiting tasks a stage of which is now made under another key; what a
    /// worker already holds finishes as issued and arrives outdated.
    /// </summary>
    private void WithdrawOutdatedTasks()
    {
        bool Outdated(PendingTask task) => task.MovieIndex >= 0 ? (task.Completions ?? []).Any(c => KeysOf(_movies[task.MovieIndex])[c.Stage] != c.Fingerprint)
            : _models.Pending?.OutputModel != task.OutputModel;
        foreach (var task in _dispatcher.Withdraw(Outdated))
            if (task.MovieIndex < 0) { Training = false; TrainingProgress = null; }
            else { var m = _movies[task.MovieIndex]; m.ActiveStage = ""; _changedRows.Add(m.Index); }
    }

    /// <summary>Under the lock: applying <paramref name="next"/> drops the denoiser, whose results are still current.</summary>
    private bool Retrains(WarpSettings next) => Model > 0 && _models.RedoFloor <= Model && RetrainsModel(Settings, next);
    /// <summary>The stages <paramref name="s"/> leaves off: junk detection without it, picking and extraction without picking.</summary>
    private static bool StageOff(WarpSettings s, string stage) => stage switch { "junk" => !s.DetectJunk, "pick" or "extract" => !s.PickingEnabled, _ => false };
    /// <summary>
    /// Under the lock, changing nothing: what applying <paramref name="draft"/> would make anew. A movie's current result is
    /// redone when the draft gives its stage another key, or drops the denoiser that made it; a stage the draft turns off is
    /// set aside, not redone. A stage it turns on starts for every movie without a current result of it.
    /// </summary>
    private WarpImpact Project(WarpSettings draft)
    {
        var next = NormalizeSettings(draft) with { OutputPath = Settings.OutputPath };
        var changes = SettingPaths<WarpSettings>.Changes(Settings, next);
        if (changes.Count == 0) return WarpImpact.None;
        var (gains, defects) = RevisedReferences(next);
        var keys = new Dictionary<(int, bool), Dictionary<string, ulong>>();
        Dictionary<string, ulong> Next(WarpMovie m)
        {
            var kind = (m.Folder, IsEerFile(m.InputPath));
            if (!keys.TryGetValue(kind, out var k)) keys[kind] = k = StageKeys(next, kind.Item2, gains.GetValueOrDefault(m.Folder)?.Token, defects?.Token);
            return k;
        }
        bool retrains = Retrains(next);
        var redo = _stages.Order.ToDictionary(s => s, _ => 0); var starts = _stages.Order.ToDictionary(s => s, _ => 0);
        int movies = 0;
        foreach (var m in _movies)
        {
            bool any = false; var after = Next(m); var now = KeysOf(m);
            foreach (string stage in _stages.Order)
            {
                if (StageOff(next, stage)) continue;
                if (StageOff(Settings, stage)) { if (!(m.Completed.TryGetValue(stage, out ulong k) && k == after[stage])) starts[stage]++; continue; }
                if (!Current(m, stage)) continue;
                if (after[stage] != now[stage] || retrains && stage is "denoise" or "pick" or "extract" && Settings.Denoise && next.Denoise) { redo[stage]++; any = true; }
            }
            if (any) movies++;
        }
        int discarded = Running ? _dispatcher.InFlight.Values.Count(t => t.MovieIndex >= 0 && (t.Completions ?? []).Any(c => Next(_movies[t.MovieIndex])[c.Stage] != c.Fingerprint)) : 0;
        var listed = next.Folders.Where(f => !f.Removed && (Settings.Folders.FirstOrDefault(o => o.Number == f.Number) is not { Removed: false } o
            || o.Path != f.Path || o.Pattern != f.Pattern || o.Subfolders != f.Subfolders || next.MinimumFileSizeMb != Settings.MinimumFileSizeMb)).Select(f => f.Number).ToArray();
        return new(changes, Stages(redo), movies, Stages(starts), discarded, listed, retrains);
        // Motion and averaging are one stage to the user.
        IReadOnlyList<WarpStageImpact> Stages(Dictionary<string, int> counts) => _stages.Order.Where(s => s != "average" && counts[s] + (s == "motion" ? counts["average"] : 0) > 0)
            .Select(s => new WarpStageImpact(s, s == "motion" ? Math.Max(counts[s], counts["average"]) : counts[s])).ToArray();
    }

    /// <summary>Under the lock: Setup as published; while a draft waits, at most every <see cref="SetupRefreshInterval"/> from the processing loop.</summary>
    private void PublishSetup()
    {
        var draft = _draft.Settings(Settings); _setupAt = DateTime.UtcNow;
        var issues = SettingIssues(draft ?? Settings).ToArray();
        string problem = draft == null ? "" : issues.FirstOrDefault(i => i.Blocks)?.Message ?? "";
        var impact = draft == null ? WarpImpact.None : problem.Length == 0 ? Project(draft) : WarpImpact.None with { Changes = SettingPaths<WarpSettings>.Changes(Settings, draft) };
        _setup = new(draft, _draft.Version, _draft.Conflicts, problem, issues, impact, _history.ToArray(),
            StartGateOf(draft, draft == null ? issues.FirstOrDefault(i => i.Blocks)?.Message ?? "" : problem, impact));
    }
    /// <summary>Under the lock: Setup published anew if a draft waits and its impact may have moved on.</summary>
    private void RefreshSetup() { if (!_draft.IsEmpty && DateTime.UtcNow - _setupAt >= SetupRefreshInterval) PublishSetup(); }
    /// <summary>
    /// Under the lock: whether processing can start. A session with movies starts only with its settings applied, so that
    /// a start never redoes what it made; one without starts with the draft applied.
    /// </summary>
    /// <param name="problem">What keeps the draft, or the applied settings without one, from starting; "" when nothing does.</param>
    private StartGate StartGateOf(WarpSettings draft, string problem, WarpImpact impact)
    {
        if (Running) return new(false, StartGate.StartProcessing, "Processing is running.");
        if (draft != null && _movies.Count > 0)
            return new(false, StartGate.StartProcessing, impact.Changes.Count == 1 ? "Apply or revert the change in Setup first." : $"Apply or revert the {impact.Changes.Count} changes in Setup first.");
        return new(problem.Length == 0, draft == null ? StartGate.StartProcessing : StartGate.ApplyAndStart, problem);
    }

    /// <summary>Under the lock: each folder's movies and discovery state, as <see cref="FolderStatus"/> publishes them.</summary>
    private void PublishFolderStatus()
    {
        var counts = _movies.GroupBy(m => m.Folder).ToDictionary(g => g.Key, g => (Movies: g.Count(), Last: g.Max(m => (DateTime?)m.DiscoveredAt)));
        _folderStatus = [.. Settings.Folders.Where(f => !f.Removed || counts.ContainsKey(f.Number)).Select(f =>
        {
            var (movies, last) = counts.GetValueOrDefault(f.Number);
            var d = _discovery.GetValueOrDefault(f.Number);
            string where = Settings.Folders.Count(x => !x.Removed) == 1 ? "the movie folder" : $"folder {f.Number}";
            return new WarpFolderStatus(f.Number, movies, last, d?.Problem.Replace("{folder}", where) ?? "", d?.Duplicates ?? 0, d?.DuplicateNames.ToArray() ?? []);
        })];
    }
}
