using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel.ReadOnly;
using Refund.DataModel;
using Refund.Components;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Services.Core.DataManager;

namespace Refund.Jobs.Fs.Warp;

public partial class WarpExpandedView
{
    private static readonly string[] ViewIds = ["Setup", "Overview", "Movies", "Picking", "Exports"];
    protected override IReadOnlyList<string> Views => ViewIds;
    protected override string ViewStorageName => "warp";
    /// <summary>A session with movies opens on its overview; one without, on Setup.</summary>
    protected override string DefaultView => Session.Movies.Count > 0 ? "Overview" : "Setup";
    private static string ViewLabel(string view) => view == "Picking" ? "Inspect picking" : view;
    private string _actionError;
    private readonly string _layoutId = "warp-" + Guid.NewGuid().ToString("N");
    private IJSObjectReference _layoutModule;
    private DotNetObjectReference<WarpExpandedView> _layoutSelf;
    private bool _wideScreen, _follow = true, _busy;
    private int _selected;
    private readonly WarpSetupTab.ViewState _setupState = new();
    // Particle score bounds tried in the Inspect picking tab; like the Setup draft, they follow the applied ones until edited.
    private WarpParticleBounds _bounds = new(), _lastBounds = new();
    private string _boundsError;
    private WarpMovies.ViewState _movieState = new();
    private WarpTrends _trends;
    private WarpTrends.ViewState _trendState = new();
    private WarpTrends.IndexRange _window;
    private bool BoundsDirty => _bounds != Session.Settings.ParticleBounds;
    private bool InputLate => Session.Running && InputReference.HasValue && DateTime.UtcNow - InputReference.Value > TimeSpan.FromMinutes(3);
    private DateTime? InputReference => Session.LastInputAt > Session.StartedAt ? Session.LastInputAt : Session.StartedAt ?? Session.LastInputAt;
    private WarpMovie Selected => Session.Movies.Count == 0 ? null : Session.Movies[Math.Clamp(_selected, 0, Session.Movies.Count - 1)];
    private IEnumerable<WarpMovie> WindowMovies => Session.Movies.Skip(_window.Start).Take(_window.Count);
    // A movie under a particle-count filter that nothing else decides (kept, excluded, or filtered by another metric) is
    // judged once extracted: until then it is neither accepted nor rejected.
    private bool Undecided(WarpMovie m) => Session.AwaitsParticleCount(m) && Session.Status(m) is not ("Kept" or "Excluded" or "Filtered");
    private int WindowResults => WindowMovies.Count(m => m.Done.HasFlag(WarpStage.Ctf) && !m.Failed && !Undecided(m));
    private int WindowAccepted => WindowMovies.Count(m => m.Done.HasFlag(WarpStage.Ctf) && !Undecided(m) && Session.Passes(m));
    // Picking follows the newest picks; the other views follow the newest CTF result.
    private int LatestIndex => (CurrentView == "Picking" ? Session.Movies.LastOrDefault(Session.HasCurrentParticleMetrics) : null)?.Index
        ?? Session.Movies.LastOrDefault(m => m.Done.HasFlag(WarpStage.Ctf) && !m.Failed)?.Index ?? 0;
    private string ParticleSummary => Session.ParticleCount.ToString("N0");
    private string ParticleTitle => "Particles extracted from accepted micrographs (picks within the particle score bounds)";
    // Also what disables Start, so the button and its tooltip agree.
    private string StartBlockedReason => ExecutionActive ? null : Job.PoolQueueId < 0 ? WarpSetupModel.NoQueue
        : Session.Setup.Start is { Enabled: false } gate ? (gate.Reason is { Length: > 0 } reason ? reason : "Start needs a setting first") : null;
    /// <summary>The GPU workers as the header's control shows them: the running attempt's target and workers, or the next start's.</summary>
    private LaneControl.LaneView Worker()
    {
        var lane = Job.WorkerLanes[0];
        bool active = SessionText.Workers(Job) != null;
        (int Waiting, int Running)? tasks = Session.Running ? Session.MovieTasks : null;
        string shape = $"{QueueName(lane.QueueId)} · {lane.ProcessesPerWorker} {(lane.ProcessesPerWorker == 1 ? "process" : "processes")} per GPU · {lane.MemoryPerProcessGb} GB per process";
        return new("Workers", active ? Job.PoolDesiredSize ?? lane.Workers : lane.Workers, Math.Max(1, lane.MinimumWorkers), active ? Job.PoolWorkersRunning : null,
            active ? $"{SessionText.Workers(Job)} · {SessionText.WorkerDetail(Job)}" : "not running", tasks, "Every stage, and the denoiser's training", shape,
            active && SessionText.WorkersShort(Job), active ? Job.PoolWorkersPending + Job.PoolWorkersUnknown : 0, active ? Job.PoolWorkersStopping : 0);
    }
    private string QueueName(int id) => DataManager.GetWarpWorkerQueues().FirstOrDefault(q => q.Id == id) is { } q
        ? string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias : "no queue";
    protected override ILiveSessionLease<WarpSession> AcquireSession(ReadOnlyWarpJob job) => DataManager.WarpSessions.Acquire(job.Identity, job.Settings);
    protected override bool IsCurrent(WarpSession session) => DataManager.WarpSessions.IsCurrent(session);

    protected override void SessionLeased(bool opening)
    {
        _bounds = _lastBounds = Session.Settings.ParticleBounds;
        // Opening, the view shows the latest result and the last 1000 movies; a session leased later starts over at its first.
        if (opening) { _selected = LatestIndex; _window = new(Math.Max(0, Session.Movies.Count - 1000), Session.Movies.Count); }
        else { _selected = 0; _movieState = new(); _trendState = new(); _window = new(0, Session.Movies.Count); }
    }
    protected override async Task ClientReadyAsync()
    {
        var module = await Js.InvokeAsync<IJSObjectReference>("import", "./_content/Refund/Jobs/Fs/Warp/WarpExpandedView.razor.js");
        if (Disposed) { await module.DisposeAsync(); return; }
        _layoutModule = module; _layoutSelf = DotNetObjectReference.Create(this);
        await module.InvokeVoidAsync("observe", _layoutId, _layoutSelf);
    }
    // The particle score bounds follow the applied ones until edited, and the selection the latest result while following.
    protected override void SessionChanged()
    {
        if (_bounds == _lastBounds) _bounds = Session.Settings.ParticleBounds;
        _lastBounds = Session.Settings.ParticleBounds;
        if (_follow) _selected = LatestIndex;
        _selected = Math.Clamp(_selected, 0, Math.Max(0, Session.Movies.Count - 1));
    }
    protected override void ViewChanged() { if (_follow) _selected = LatestIndex; }
    private Task SelectMovie(int index) { _selected = Math.Clamp(index, 0, Math.Max(0, Session.Movies.Count - 1)); _follow = false; return Task.CompletedTask; }
    private Task OpenMovie(int index) { _selected = index; _follow = false; if (index < _window.Start || index >= _window.End) _trendState.CenterIndex = index; return ChangeView("Overview"); }
    private Task OpenSetup(WarpSetupPage page) { _setupState.Page = page; return ChangeView("Setup"); }
    /// <summary>The movies not done at a stage.</summary>
    private Task OpenStage(string stage) { _movieState.Query = ""; _movieState.Status = ""; _movieState.Stage = stage; _movieState.PageIndex = 0; _movieState.Selected.Clear(); return ChangeView("Movies"); }
    private void FollowLatest() { _follow = true; _selected = LatestIndex; _trendState.CenterIndex = null; }
    private void SetFollow(bool follow) { if (follow) FollowLatest(); else _follow = false; }
    private void RevertBounds() { _bounds = _lastBounds = Session.Settings.ParticleBounds; _boundsError = null; }
    // Applies the bounds alone, also while processing runs: unapplied Setup changes stay in the draft.
    private async Task ApplyBounds()
    {
        if (_busy) return;
        var next = Session.Settings with { ParticleBounds = _bounds };
        // Saved settings that checks reject block Apply too; say so rather than blame the bounds. No other check reads the
        // bounds, so an error the saved settings also give with valid bounds is theirs.
        _boundsError = WarpSession.ValidateSettings(next) is not { } e ? null : e == WarpSession.ValidateSettings(Session.Settings with { ParticleBounds = new() }) ? "Fix the Setup settings first: " + e : e;
        if (_boundsError != null) return;
        _busy = true;
        try
        {
            await DataManager.ApplyWarpSettings(RelaySession.User, Job, next);
            _bounds = _lastBounds = Session.Settings.ParticleBounds;
        }
        catch (Exception ex) { _boundsError = ex.Message; }
        finally { _busy = false; }
    }
    private async Task Action(Func<Task> action) { _actionError = null; try { await action(); } catch (Exception ex) { _actionError = ex.Message; } }
    // Every shared mutation passes Relay's authenticated job authorization boundary.
    private Task UpdateSession(Action<WarpSession> update) => Action(() => DataManager.UpdateLiveSession(RelaySession.User, Job, update));
    /// <summary>Runs a command, one at a time, showing its error under the tabs.</summary>
    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true; _actionError = null;
        try { await action(); }
        catch (Exception ex) { _actionError = ex.Message; }
        finally { _busy = false; StateHasChanged(); }
    }
    private Task ToggleProcessing() => ExecutionActive ? Run(() => DataManager.StopLiveSession(RelaySession.User, Job)) : StartProcessing(Session.Setup.DraftVersion);
    /// <summary>Starts processing; a session without movies starts with the draft of the version shown, which is applied first.</summary>
    private Task StartProcessing(int draftVersion) => Run(async () =>
    {
        if (Session.Setup is { Draft: not null, Start.AppliesDraft: true }) await WarpSetupTab.ApplyDraft(DataManager, RelaySession.User, Job, draftVersion);
        await DataManager.StartLiveSession(RelaySession.User, Job);
    });
    private Task Resize(int size) => size < 1 ? Task.CompletedTask : Run(() => DataManager.ResizeLiveSession(RelaySession.User, Job, size));
    protected override IEnumerable<(string Key, string Value)> LocationState() => CurrentView == "Setup" ? [("page", _setupState.Page.ToString())] : [];
    protected override void RestoreLocation(IReadOnlyDictionary<string, string> query)
    {
        if (CurrentView == "Setup")
            _setupState.Page = Enum.TryParse(query.GetValueOrDefault("page"), out WarpSetupPage page) && Enum.IsDefined(page) ? page : WarpSetupPage.Summary;
    }
    // Setup's navigation (another page) redraws the view, which writes it into the URL.
    private static void Navigated() { }
    private static LiveSessionExportsTab.Entry DescribeExport(ReadOnlyLiveSessionExportJob job)
    {
        var export = (ReadOnlyWarpExportJob)job; var m = export.Manifest;
        return new(export.Particles ? "Particles" : "Micrographs", m == null ? null : m.Particles ? $"{m.ParticleCount:N0} particles" : $"{m.MovieCount:N0} micrographs",
            m?.Created, export.StarPath, null);
    }
    private Task Export(bool particles) => Action(async () => { await DataManager.ExportWarpJob(RelaySession.User, Job, particles); });
    private void WindowChanged(WarpTrends.IndexRange window) => _window = window;
    private void RangeChanged(WarpTrends.IndexRange? range) { if (range.HasValue) { _follow = false; _selected = Session.Movies.Skip(range.Value.Start).Take(range.Value.Count).FirstOrDefault(m => m.Done.HasFlag(WarpStage.Ctf))?.Index ?? range.Value.Start; } }
    private Task CurateRange(WarpDisposition disposition) { if (!_trendState.RangeStart.HasValue) return Task.CompletedTask; var indices=Enumerable.Range(_trendState.RangeStart.Value, _trendState.RangeEnd.Value - _trendState.RangeStart.Value).ToArray(); return UpdateSession(s => s.SetDisposition(indices, disposition)); }
    private async Task ClearRange() { if (_trends != null) await _trends.ClearRange(); }
    private Task ShowFailures() { _movieState.Query = ""; _movieState.Status = "Failed"; _movieState.PageIndex = 0; _movieState.Selected.Clear(); return ChangeView("Movies"); }
    [JSInvokable] public Task WideScreenChanged(bool wide) { if (Disposed) return Task.CompletedTask; _wideScreen = wide; return InvokeAsync(StateHasChanged); }
    protected override async ValueTask DisposeViewAsync() { if (_layoutModule != null) try { await _layoutModule.InvokeVoidAsync("dispose", _layoutId); await _layoutModule.DisposeAsync(); } catch (JSDisconnectedException) { } catch (ObjectDisposedException) { } _layoutSelf?.Dispose(); }
}
