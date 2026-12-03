using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel.ReadOnly;
using Refund.DataModel;
using Refund.Components;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Services.Core.DataManager;

namespace Refund.Jobs.Fs.Warp;

public partial class WarpExpandedView
{
    // View ids are also the saved view in localStorage, so a label can change without losing it.
    private static readonly string[] Views = ["Setup", "Monitor", "Picking", "Movies", "Exports"];
    private static string ViewLabel(string view) => view == "Picking" ? "Inspect picking" : view;
    private WarpSession Session;
    private ReadOnlyWarpJob _job;
    private string _view = "Setup", _parameterError, _actionError;
    private readonly string _layoutId = "warp-" + Guid.NewGuid().ToString("N");
    private IJSObjectReference _layoutModule;
    private DotNetObjectReference<WarpExpandedView> _layoutSelf;
    private bool _wideScreen, _follow = true, _disposed, _clientReady, _busy;
    private readonly List<GroupEventSubscription> _exportSubscriptions = [];
    // Keeps the session loaded while this view is open; idle sessions are unloaded (LiveSessionManager).
    private ILiveSessionLease<WarpSession> _lease;
    // Why the session could not be leased (being removed, its folder open as another job's, or an unreadable checkpoint);
    // the next job update tries again.
    private string _leaseError;
    private static string LeaseError(Exception ex) => ex is InvalidOperationException ? ex.Message : "The session could not be loaded: " + ex.Message;
    private WarpSession Lease(ReadOnlyWarpJob job)
    {
        var next = DataManager.WarpSessions.Acquire(job.Identity, job.Settings);
        _lease?.Dispose();
        _lease = next; _leaseError = null;
        return next.Session;
    }
    private bool _resourcesOpen;
    private int _perDevice, _memoryPerWorker;
    private string _resourceError;
    private bool ResourceDirty => _perDevice != _job.PerDevice || _memoryPerWorker != _job.MemoryPerWorker;
    private int _selected, _queueId = -1, _poolSize = 1, _refreshQueued;
    private WarpSettings _draft, _lastSettings;
    // Particle score bounds tried in the Inspect picking tab; like the Setup draft, they follow the applied ones until edited.
    private WarpParticleBounds _bounds = new(), _lastBounds = new();
    private string _boundsError;
    private WarpMovies.ViewState _movieState = new();
    private WarpTrends _trends;
    private WarpTrends.ViewState _trendState = new();
    private WarpTrends.IndexRange _window;
    private string ViewStorageKey => $"relay.warp.{_job.Identity.Key}.view";
    private bool ExecutionActive => Session?.Running == true || _job.Status == JobStatus.Waiting || _job.Status.IsUnsettled();
    private bool Stopping => _job.Status is JobStatus.Aborting or JobStatus.Finalizing;
    // Worded like the job's status everywhere else (LiveSessionJob.StatusLabel): pausing and paused, or stopped by an error.
    private string ExecutionLabel => Stopping ? _job.StatusLabel(_job.Status) : Session.Running ? "Processing" : ExecutionActive ? "Starting"
        : _job.IsPaused(_job.Status) || _job.Status == JobStatus.Failed ? _job.StatusLabel(_job.Status) : "Not started";
    // Why an error stopped processing when the session has no problem to show (an error before processing started, or
    // before the session was last loaded): the job's error log.
    private string FailureProblem => _job.Status != JobStatus.Failed || !string.IsNullOrEmpty(Session.Problem) ? null
        : _failure is { Length: > 0 } ? "Processing stopped: " + _failure : "An error stopped processing; the job's error log has the details.";
    private string _failure;
    // A failed run's error log ends with the error's message, after its stack trace; one that ends in the trace (a failed
    // clear, or a restart before the message was written) has no headline.
    private void LoadFailure()
    {
        _failure = null;
        if (_job.Status != JobStatus.Failed) return;
        try { if (File.Exists(_job.ErrorFilePath)) _failure = File.ReadLines(_job.ErrorFilePath).LastOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (_failure != null && (_failure.StartsWith("at ", StringComparison.Ordinal) || _failure.StartsWith("---", StringComparison.Ordinal))) _failure = null;
    }
    private bool Dirty => _draft != Session.Settings;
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
    private int LatestIndex => (_view == "Picking" ? Session.Movies.LastOrDefault(Session.HasCurrentParticleMetrics) : null)?.Index
        ?? Session.Movies.LastOrDefault(m => m.Done.HasFlag(WarpStage.Ctf) && !m.Failed)?.Index ?? 0;
    private string ParticleSummary => Session.ParticleCount.ToString("N0");
    private string ParticleTitle => "Particles extracted from accepted micrographs (picks within the particle score bounds)";
    private string RunStateClass => Stopping || ExecutionActive && !Session.Running ? "pending" : Session.Running ? "running" : _job.Status == JobStatus.Failed ? "failed" : "stopped";
    // Also what disables Start, so the button and its tooltip agree.
    private string StartBlockedReason => ExecutionActive ? null : _queueId < 0 ? "Configure a GPU worker queue first" : Dirty ? "Apply or revert the settings changes first" : BoundsDirty ? "Apply or revert the particle score bounds in Inspect picking first" :
        _resourcesOpen && ResourceDirty ? "Apply or revert the worker resources first" : null;
    private bool HasWorkerQueues => DataManager.GetWarpWorkerQueues().Count > 0;
    private IEnumerable<SelectOption<string>> QueueOptions {
        get {
            var queues = DataManager.GetWarpWorkerQueues();
            return queues.Count == 0
                ? [new SelectOption<string> { Value = "-1", Text = "No GPU queues configured" }]
                : queues.Select(q => new SelectOption<string> { Value = q.Id.ToString(), Text = string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias });
        }
    }
    private static string Age(DateTime? timestamp) => WarpSessionText.Age(timestamp);

    protected override Task InitializeViewAsync()
    {
        _job = ExpandedViewService.CurrentJob as ReadOnlyWarpJob;
        if (_job == null) return Task.CompletedTask;
        LoadFailure();
        ExpandedViewService.OnJobUpdated += JobUpdated;
        // The Exports tab lists this session's export jobs with their state.
        string spaceJobs = GroupName.Job(_job.Space.Project.Id, _job.Space.Id, null);
        Func<GroupEventArgs<ReadOnlyJob>, Task> exportChanged = args => args.Object is ReadOnlyWarpExportJob export && export.SourceWarpJobId == _job.Id && !_disposed
            ? InvokeAsync(StateHasChanged) : Task.CompletedTask;
        _exportSubscriptions.Add(DataManager.JobUpdated.Add(spaceJobs, exportChanged));
        _exportSubscriptions.Add(DataManager.JobCreated.Add(spaceJobs, exportChanged));
        _exportSubscriptions.Add(DataManager.JobDeleted.Add(spaceJobs, exportChanged));
        if (_job.Status is JobStatus.Clearing or JobStatus.Deleted) return Task.CompletedTask;
        try { Session = Lease(_job); } catch (Exception ex) { _leaseError = LeaseError(ex); return Task.CompletedTask; }
        _draft = _lastSettings = Session.Settings;
        _bounds = _lastBounds = Session.Settings.ParticleBounds;
        _queueId = _job.PoolQueueId;
        if (_queueId < 0) _queueId = DataManager.GetWarpWorkerQueues().FirstOrDefault()?.Id ?? -1;
        _poolSize = Math.Max(1, _job.PoolDesiredSize ?? _job.PoolSize);
        _selected = LatestIndex;
        _window = new(Math.Max(0, Session.Movies.Count - 1000), Session.Movies.Count);
        Session.Changed += Updated;
        return Task.CompletedTask;
    }
    // Job updates arrive on thread-pool threads, also after disposal: the view changes, leases and subscribes only on its
    // dispatcher and never once disposed, so no lease or handler outlives it. It takes updates of its own job only: the
    // service may already report another job, whose view replaces this one.
    private Task JobUpdated() => _disposed ? Task.CompletedTask : InvokeAsync(() =>
    {
        if (_disposed) return;
        if (ExpandedViewService.CurrentJob is ReadOnlyWarpJob job && job.Identity.Key == _job.Identity.Key) {
            _job = job; LoadFailure(); if (ExecutionActive) _resourcesOpen = false; _poolSize = Math.Max(1, job.PoolDesiredSize ?? job.PoolSize);
            if (job.Status is JobStatus.Clearing or JobStatus.Deleted) { StateHasChanged(); return; }
            WarpSession current;
            // Until the removal ends, an open view keeps showing the session it has; the job's next update leases again.
            try { current = DataManager.WarpSessions.IsCurrent(Session) ? Session : Lease(job); }
            catch (Exception ex) { _leaseError = LeaseError(ex); StateHasChanged(); return; }
            if (!ReferenceEquals(current, Session)) {
                if (Session != null) Session.Changed -= Updated; Session = current; Session.Changed += Updated;
                _draft = _lastSettings = Session.Settings; _bounds = _lastBounds = Session.Settings.ParticleBounds; _selected = 0;
                _queueId = job.PoolQueueId;
                if (_queueId < 0) _queueId = DataManager.GetWarpWorkerQueues().FirstOrDefault()?.Id ?? -1;
                _movieState = new(); _trendState = new();
                _window = new(0, Session.Movies.Count);
            }
        }
        StateHasChanged();
    });
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_clientReady || Session == null || _disposed) return;
        _clientReady = true;
        try {
            var module = await Js.InvokeAsync<IJSObjectReference>("import", "./_content/Refund/Jobs/Fs/Warp/WarpExpandedView.razor.js");
            if (_disposed) { await module.DisposeAsync(); return; }
            _layoutModule = module; _layoutSelf = DotNetObjectReference.Create(this);
            await module.InvokeVoidAsync("observe", _layoutId, _layoutSelf);
            var saved = await Js.InvokeAsync<string>("localStorage.getItem", ViewStorageKey);
            if (Views.Contains(saved)) { _view = saved; StateHasChanged(); }
        } catch (JSDisconnectedException) { } catch (JSException) { }
    }
    private void Updated()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = InvokeAsync(() => {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (_disposed) return;
            if (_draft == _lastSettings) _draft = Session.Settings;
            _lastSettings = Session.Settings;
            if (_bounds == _lastBounds) _bounds = Session.Settings.ParticleBounds;
            _lastBounds = Session.Settings.ParticleBounds;
            if (_follow) _selected = LatestIndex;
            _selected = Math.Clamp(_selected, 0, Math.Max(0, Session.Movies.Count - 1));
            StateHasChanged();
        });
    }
    private async Task ChangeView(string view) { _view = view; if (_follow) _selected = LatestIndex; if (_clientReady) try { await Js.InvokeVoidAsync("localStorage.setItem", ViewStorageKey, view); } catch (JSException) { } }
    private Task SelectMovie(int index) { _selected = Math.Clamp(index, 0, Math.Max(0, Session.Movies.Count - 1)); _follow = false; return Task.CompletedTask; }
    private Task OpenMovie(int index) { _selected = index; _follow = false; if (index < _window.Start || index >= _window.End) _trendState.CenterIndex = index; return ChangeView("Monitor"); }
    private void FollowLatest() { _follow = true; _selected = LatestIndex; _trendState.CenterIndex = null; }
    private void SetFollow(bool follow) { if (follow) FollowLatest(); else _follow = false; }
    // Applying derives TrainAfter and BinTimes; the draft derives them too, so once applied it equals the settings.
    private void DraftChanged(WarpSettings value) { _draft = WarpSession.NormalizeSettings(value); _parameterError = null; }
    private void RevertSettings() { _draft = _lastSettings = Session.Settings; _parameterError = null; }
    private async Task ApplySettings() { _parameterError = WarpSession.ValidateSettings(_draft); if (_parameterError != null) return; await Action(() => DataManager.ApplyWarpSettings(RelaySession.User, _job, _draft)); }
    private void RevertBounds() { _bounds = _lastBounds = Session.Settings.ParticleBounds; _boundsError = null; }
    // Applies the bounds alone: other unapplied Setup changes stay in the draft, which takes the new bounds.
    private async Task ApplyBounds()
    {
        if (ExecutionActive || _busy) return;
        var next = Session.Settings with { ParticleBounds = _bounds };
        // Saved settings that checks reject block Apply too; say so rather than blame the bounds. No other check reads the
        // bounds, so an error the saved settings also give with valid bounds is theirs.
        _boundsError = WarpSession.ValidateSettings(next) is not { } e ? null : e == WarpSession.ValidateSettings(Session.Settings with { ParticleBounds = new() }) ? "Fix the Setup settings first: " + e : e;
        if (_boundsError != null) return;
        _busy = true;
        try
        {
            await DataManager.ApplyWarpSettings(RelaySession.User, _job, next);
            _draft = _draft with { ParticleBounds = Session.Settings.ParticleBounds };
            _bounds = _lastBounds = Session.Settings.ParticleBounds;
        }
        catch (Exception ex) { _boundsError = ex.Message; }
        finally { _busy = false; }
    }
    private async Task Action(Func<Task> action) { _actionError = null; try { await action(); } catch (Exception ex) { _actionError = ex.Message; } }
    // Every shared mutation passes Relay's authenticated job authorization boundary.
    private Task UpdateSetupSession(Action<WarpSession> update) => DataManager.UpdateLiveSession(RelaySession.User, _job, update);
    private Task UpdateSession(Action<WarpSession> update) => Action(() => DataManager.UpdateLiveSession(RelaySession.User, _job, update));
    private void OpenResources() { _perDevice = _job.PerDevice; _memoryPerWorker = _job.MemoryPerWorker; _resourceError = null; _resourcesOpen = !_resourcesOpen; }
    private void RevertResources() { _perDevice = _job.PerDevice; _memoryPerWorker = _job.MemoryPerWorker; _resourceError = null; }
    private async Task SaveResources() {
        if (ExecutionActive || _busy) return;
        _busy = true; _resourceError = null;
        try { await DataManager.ConfigureLiveSessionWorkers(RelaySession.User, _job, _queueId, _poolSize, _perDevice, _memoryPerWorker); _resourcesOpen = false; }
        catch (Exception ex) { _resourceError = ex.Message; }
        finally { _busy = false; }
    }
    private async Task ToggleProcessing() { if (_busy) return; _busy = true; try { await Action(() => ExecutionActive ? DataManager.StopLiveSession(RelaySession.User, _job) : DataManager.StartLiveSession(RelaySession.User, _job, _queueId, _poolSize)); } finally { _busy = false; } }
    private async Task Resize(int size) { if (size < 1 || _busy) return; _busy = true; try { await Action(async () => { await DataManager.ResizeLiveSession(RelaySession.User, _job, size); _poolSize = size; }); } finally { _busy = false; } }
    // Each export is its own Relay job; the session's record finds it by the captured STAR it was made from.
    /// <summary>This session's export jobs, newest first.</summary>
    private List<ReadOnlyWarpExportJob> ExportJobs() =>
        _job.Space.Jobs.OfType<ReadOnlyWarpExportJob>().Where(e => e.SourceWarpJobId == _job.Id).OrderByDescending(e => e.Id).ToList();
    private static string ExportState(ReadOnlyWarpExportJob job) => job.Status switch
    {
        JobStatus.Building => "Not run",
        JobStatus.Waiting or JobStatus.Staging => "Waiting to run",
        JobStatus.Running or JobStatus.Finalizing => "Writing STAR file…",
        JobStatus.Failed => "Failed; see the job's log",
        var status => status.ToString()
    };
    private Task Export(bool particles) => Action(async () => { await DataManager.ExportWarpJob(RelaySession.User, _job, particles); });
    private void WindowChanged(WarpTrends.IndexRange window) => _window = window;
    private void RangeChanged(WarpTrends.IndexRange? range) { if (range.HasValue) { _follow = false; _selected = Session.Movies.Skip(range.Value.Start).Take(range.Value.Count).FirstOrDefault(m => m.Done.HasFlag(WarpStage.Ctf))?.Index ?? range.Value.Start; } }
    private Task CurateRange(WarpDisposition disposition) { if (!_trendState.RangeStart.HasValue) return Task.CompletedTask; var indices=Enumerable.Range(_trendState.RangeStart.Value, _trendState.RangeEnd.Value - _trendState.RangeStart.Value).ToArray(); return UpdateSession(s => s.SetDisposition(indices, disposition)); }
    private async Task ClearRange() { if (_trends != null) await _trends.ClearRange(); }
    private Task ShowFailures() { _movieState.Query = ""; _movieState.Status = "Failed"; _movieState.PageIndex = 0; _movieState.Selected.Clear(); return ChangeView("Movies"); }
    [JSInvokable] public Task WideScreenChanged(bool wide) { if (_disposed) return Task.CompletedTask; _wideScreen = wide; return InvokeAsync(StateHasChanged); }
    public async ValueTask DisposeAsync() { if (_disposed) return; _disposed = true; _exportSubscriptions.UnsubscribeAndClear(); _lease?.Dispose(); _lease = null; if (Session != null) Session.Changed -= Updated; ExpandedViewService.OnJobUpdated -= JobUpdated; if (_layoutModule != null) try { await _layoutModule.InvokeVoidAsync("dispose", _layoutId); await _layoutModule.DisposeAsync(); } catch (JSDisconnectedException) { } catch (ObjectDisposedException) { } _layoutSelf?.Dispose(); }
}
