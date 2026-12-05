using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.Components.Jobs.ExpandedView;
using Refund.DataModel;
using Refund.Services;
using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// An expanded view of a live session: it keeps the job's session leased while open, follows the job's updates (leasing
/// again when a clear replaced the session, or once one that could not be leased can be), redraws when the session
/// changes, and remembers the open view.
/// </summary>
public abstract class LiveSessionViewBase<TJob, TSession> : LoadingExpandedViewBase, IAsyncDisposable
    where TJob : ReadOnlyLiveSessionJob where TSession : class, ILiveSession
{
    [Inject] protected ExpandedJobViewService ExpandedViewService { get; set; }
    [Inject] protected IJSRuntime Js { get; set; }

    protected TJob Job { get; private set; }
    /// <summary>The leased session; null until leased, or while it cannot be (<see cref="LeaseError"/> says why).</summary>
    protected TSession Session { get; private set; }
    // Keeps the session loaded while this view is open; idle sessions are unloaded (LiveSessionManager).
    private ILiveSessionLease<TSession> _lease;
    // Why the session could not be leased (being removed, its folder open as another job's, or an unreadable state file);
    // the next job update tries again.
    protected string LeaseError { get; private set; }
    private static string LeaseMessage(Exception ex) => ex is InvalidOperationException ? ex.Message : "The session could not be loaded: " + ex.Message;
    private TSession Lease(TJob job)
    {
        var next = AcquireSession(job);
        _lease?.Dispose();
        _lease = next; LeaseError = null;
        return next.Session;
    }
    private int _refreshQueued;
    private bool _clientReady;
    protected bool Disposed { get; private set; }
    private string _view;

    /// <summary>The view ids, in tab order.</summary>
    /// <remarks>View ids are also the saved view in localStorage, so a label can change without losing it.</remarks>
    protected abstract IReadOnlyList<string> Views { get; }
    /// <summary>The view that opens unless another was saved, decided once the session is leased.</summary>
    protected virtual string DefaultView => Views[0];
    protected string CurrentView => _view ?? Views[0];
    /// <summary>The session type's part of the saved view's localStorage key, <c>relay.{name}.{job key}.view</c>.</summary>
    protected abstract string ViewStorageName { get; }
    private string ViewStorageKey => $"relay.{ViewStorageName}.{Job.Identity.Key}.view";

    protected bool ExecutionActive => Session?.Running == true || Job.Status == JobStatus.Waiting || Job.Status.IsUnsettled();
    protected bool Stopping => Job.Status is JobStatus.Aborting or JobStatus.Finalizing;
    // Worded like the job's status everywhere else (LiveSessionJob.StatusLabel): pausing and paused, or stopped by an error.
    protected string ExecutionLabel => Stopping ? Job.StatusLabel(Job.Status) : Session.Running ? "Processing" : ExecutionActive ? "Starting"
        : Job.IsPaused(Job.Status) || Job.Status == JobStatus.Failed ? Job.StatusLabel(Job.Status) : "Not started";
    protected string RunStateClass => Stopping || ExecutionActive && !Session.Running ? "pending" : Session.Running ? "running" : Job.Status == JobStatus.Failed ? "failed" : "stopped";

    /// <summary>
    /// Why an error stopped processing when the session has no problem of its own to show (an error before processing
    /// started, or before the session was last loaded): the job's error log.
    /// </summary>
    protected string FailureProblem() => Job.Status != JobStatus.Failed || !string.IsNullOrEmpty(Session?.Problem) ? null
        : _failure is { Length: > 0 } ? "Processing stopped: " + _failure : "An error stopped processing; the job's error log has the details.";
    private string _failure;
    // A failed run's error log ends with the error's message, after its stack trace; one that ends in the trace (a failed
    // clear, or a restart before the message was written) has no headline.
    private void LoadFailure()
    {
        _failure = null;
        if (Job.Status != JobStatus.Failed) return;
        try { if (File.Exists(Job.ErrorFilePath)) _failure = File.ReadLines(Job.ErrorFilePath).LastOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (_failure != null && (_failure.StartsWith("at ", StringComparison.Ordinal) || _failure.StartsWith("---", StringComparison.Ordinal))) _failure = null;
    }

    /// <summary>Leases <paramref name="job"/>'s session from the manager for its type.</summary>
    protected abstract ILiveSessionLease<TSession> AcquireSession(TJob job);
    /// <summary>Whether <paramref name="session"/> is still the one loaded for its job (not replaced by a clear or unloaded).</summary>
    protected abstract bool IsCurrent(TSession session);
    /// <summary>Takes up <see cref="Job"/> when the view opens and after each update of it, before the session is leased.</summary>
    protected virtual void JobChanged() { }
    /// <summary>Takes up a newly leased <see cref="Session"/>.</summary>
    /// <param name="opening">Leased as the view opened; otherwise a job update leased it, after a clear replaced the session
    /// shown or once one that could not be leased could be.</param>
    protected abstract void SessionLeased(bool opening);
    /// <summary>Runs on the view's dispatcher before it redraws for changes of the session.</summary>
    protected virtual void SessionChanged() { }
    /// <summary>Runs after the user opens another view, before it is saved.</summary>
    protected virtual void ViewChanged() { }
    /// <summary>Runs once after the first render with a session, before the saved view is restored.</summary>
    protected virtual Task ClientReadyAsync() => Task.CompletedTask;
    protected virtual ValueTask DisposeViewAsync() => ValueTask.CompletedTask;

    protected override Task InitializeViewAsync()
    {
        // The base renders before it initializes: a view closed in between leases and subscribes to nothing.
        if (Disposed) return Task.CompletedTask;
        Job = ExpandedViewService.CurrentJob as TJob;
        if (Job == null) return Task.CompletedTask;
        LoadFailure(); JobChanged();
        ExpandedViewService.OnJobUpdated += JobUpdated;
        if (Job.Status is JobStatus.Clearing or JobStatus.Deleted) return Task.CompletedTask;
        try { Session = Lease(Job); } catch (Exception ex) { LeaseError = LeaseMessage(ex); return Task.CompletedTask; }
        SessionLeased(opening: true);
        _view ??= DefaultView;
        Session.Changed += Updated;
        return Task.CompletedTask;
    }
    // Job updates arrive on thread-pool threads, also after disposal: the view changes, leases and subscribes only on its
    // dispatcher and never once disposed, so no lease or handler outlives it. It takes updates of its own job only: the
    // service may already report another job, whose view replaces this one.
    private Task JobUpdated() => Disposed ? Task.CompletedTask : InvokeAsync(() =>
    {
        if (Disposed) return;
        if (ExpandedViewService.CurrentJob is TJob job && job.Identity.Key == Job.Identity.Key) {
            Job = job; LoadFailure(); JobChanged();
            if (job.Status is JobStatus.Clearing or JobStatus.Deleted) { StateHasChanged(); return; }
            TSession current;
            // Until the removal ends, an open view keeps showing the session it has; the job's next update leases again.
            try { current = IsCurrent(Session) ? Session : Lease(job); }
            catch (Exception ex) { LeaseError = LeaseMessage(ex); StateHasChanged(); return; }
            if (!ReferenceEquals(current, Session)) {
                if (Session != null) Session.Changed -= Updated; Session = current; Session.Changed += Updated;
                SessionLeased(opening: false);
                _view ??= DefaultView;
            }
        }
        StateHasChanged();
    });
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_clientReady || Session == null || Disposed) return;
        _clientReady = true;
        try {
            await ClientReadyAsync();
            if (Disposed) return;
            var saved = await Js.InvokeAsync<string>("localStorage.getItem", ViewStorageKey);
            if (Views.Contains(saved)) { _view = saved; StateHasChanged(); }
        } catch (JSDisconnectedException) { } catch (JSException) { }
    }
    // Sessions report each change; the view redraws once for all that arrive before it gets to.
    private void Updated()
    {
        if (Disposed || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = InvokeAsync(() => {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (Disposed) return;
            SessionChanged();
            StateHasChanged();
        });
    }
    protected async Task ChangeView(string view) { _view = view; ViewChanged(); if (_clientReady) try { await Js.InvokeVoidAsync("localStorage.setItem", ViewStorageKey, view); } catch (JSException) { } }
    public async ValueTask DisposeAsync() { if (Disposed) return; Disposed = true; _lease?.Dispose(); _lease = null; if (Session != null) Session.Changed -= Updated; ExpandedViewService.OnJobUpdated -= JobUpdated; await DisposeViewAsync(); }
}
