using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    private Task RunLocalJobAsync(Job job, CancellationToken token)
    {
        if (job is LiveSessionJob sessionJob)
            return RunLiveSessionAsync(sessionJob, token);
        if (job is LiveSessionExportJob export)
            return RunSessionExportAsync(export, token);
        ((ILocalJob)job).RunLocal(token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates and queues <paramref name="template"/> as an export of <paramref name="job"/>'s session, in the session's
    /// view. The job writes the session's selection when it runs, so running it again (after clearing it) exports the
    /// session as it is then.
    /// </summary>
    private async Task<ReadOnlyJob> CreateSessionExport(ReadOnlyUser user, ReadOnlyLiveSessionJob job, LiveSessionExportJob template)
    {
        ReadOnlyJob exported = null;
        ReadOnlyView exportView = null;
        await ExecuteSpaceChange(job.Space, () =>
        {
            var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
            if (!template.IsSource(sessionJob)) throw new InvalidOperationException($"{template.TypeName} does not export this session.");
            var view = sessionJob.Space.Views.FirstOrDefault(candidate => candidate.Jobs.Any(item => item.Id == sessionJob.Id))
                ?? sessionJob.Space.Views.FirstOrDefault()
                ?? throw new InvalidOperationException("The session's space has no view for its export.");
            template.SourceWarpJobId = sessionJob.Id;
            var created = _dataRepository.CreateJob(actor, sessionJob.Space, view, template.TypeGuid, template);
            exported = created.AsReadOnly();
            exportView = view.AsReadOnly();
            return Task.CompletedTask;
        });
        await JobCreated.InvokeHierarchy(exported, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, null));
        await ViewUpdated.InvokeHierarchy(exportView, GroupName.ViewHierarchy(job.Space.Project.Id, job.Space.Id, exportView.Id));
        await QueueLocalJob(user, exported);
        return exported;
    }

    /// <summary>
    /// Writes the source session's selection into the export job's directory, as it is now. The session's job may be
    /// processing meanwhile; it cannot be cleared or deleted while one of its exports is queued or running
    /// (<see cref="HasPendingSessionExport"/>), so the files the export reads stay.
    /// </summary>
    private async Task RunSessionExportAsync(LiveSessionExportJob export, CancellationToken token)
    {
        if (export.ValidateInputs() is { Count: > 0 } errors) throw new InvalidOperationException(errors.Values.First());
        var source = (LiveSessionJob)export.Space.FindJob(export.SourceWarpJobId);
        using var lease = source.AcquireSession(this);
        // The lease spans the job update, so views redraw with what the export recorded when it ends.
        await export.ExportAsync(lease.Session, async update =>
        {
            _dataRepository.UpdateJob(export.UpdatedBy, export, _ => update());
            await JobUpdated.InvokeHierarchy(export.AsReadOnly(), GroupName.JobHierarchy(export.Space.Project.Id, export.Space.Id, export.Id));
        }, token);
    }

    /// <summary>An export job reading this session's files is queued or running.</summary>
    private bool HasPendingSessionExport(Job job) => job is LiveSessionJob && job.Space != null &&
        job.Space.Jobs.Any(other => other is LiveSessionExportJob export && export.SourceWarpJobId == job.Id && HasPendingExecution(export));

    private async Task RunLiveSessionAsync(LiveSessionJob job, CancellationToken token)
    {
        // The lease keeps the session loaded for the whole run.
        using var lease = job.AcquireSession(this);
        var session = lease.Session;
        using var progressCancellation = new CancellationTokenSource();
        var progress = ProjectLiveSessionProgressAsync(job, session, progressCancellation.Token);
        // Task windows follow each lane's live size: a resize changes the attempt's target, not the job's setup.
        job.FollowWorkers(session);
        try { await job.RunSessionAsync(this, session, token); }
        finally
        {
            progressCancellation.Cancel();
            try { await progress; } catch (OperationCanceledException) { }
            await PublishLiveSessionProgressAsync(job, session);
        }
    }

    private async Task ProjectLiveSessionProgressAsync(LiveSessionJob job, ILiveSession session, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(token))
            await PublishLiveSessionProgressAsync(job, session);
    }

    private async Task PublishLiveSessionProgressAsync(LiveSessionJob job, ILiveSession session)
    {
        var (total, failed, processed) = session.Progress;
        if (job.NItemsTotal == total && job.NItemsFailed == failed && job.NItemsProcessed == processed) return;
        _dataRepository.UpdateJob(job.UpdatedBy, job, _ =>
        {
            job.NItemsTotal = total; job.NItemsFailed = failed; job.NItemsProcessed = processed;
        });
        await JobUpdated.InvokeHierarchy(job.AsReadOnly(), GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
    }

    private (User User, LiveSessionJob Job) ResolveWritableLiveSession(ReadOnlyUser user, ReadOnlyLiveSessionJob job)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(job);
        var actor = ResolveUser(user.Id);
        var sessionJob = ResolveJob(job.Space.Project.Id, job.Space.Id, job.Id) as LiveSessionJob
            ?? throw new InvalidOperationException("This job is not a live session.");
        EnsureCanModifyLiveSession(actor, sessionJob);
        if (sessionJob.Status is JobStatus.Deleted or JobStatus.Clearing)
            throw new InvalidOperationException("The session is being removed.");
        return (actor, sessionJob);
    }

    /// <summary>
    /// Viewers and non-members may look at a session but not change it; the generic job commands and factory runs and
    /// deletions check this too.
    /// </summary>
    private static void EnsureCanModifyLiveSession(User actor, Job job)
    {
        if (job is not LiveSessionJob) return;
        var project = job.Space.Project;
        if (actor == null || actor.Role == UserRole.Viewer || (actor.Role != UserRole.Admin &&
            project.Owner?.Id != actor.Id && !project.Members.Any(member => member.Id == actor.Id)))
            throw new UnauthorizedAccessException("You do not have permission to modify this session.");
    }

    private void EnsureLiveSessionStopped(LiveSessionJob sessionJob)
    {
        if (LiveSessionActive(sessionJob)) throw new InvalidOperationException("Stop processing and wait for its workers to finish before changing setup.");
    }
    private bool LiveSessionActive(LiveSessionJob sessionJob) => _queueRepository.HasExecutionAttempt(sessionJob) || sessionJob.Status is
        JobStatus.Waiting or JobStatus.Staging or JobStatus.Running or JobStatus.Aborting or JobStatus.Finalizing;
    /// <summary>The worker targets, by lane name, of the job's execution attempt and whether it runs; null while it has none. Takes no lock.</summary>
    internal (bool Running, IReadOnlyDictionary<string, int> Targets)? AttemptWorkerTargets(LiveSessionJob job) => _queueRepository.WorkerGroupTargets(job);

    /// <summary>
    /// Under the lock, once <paramref name="job"/>'s settings changed from those that gave the lanes
    /// <paramref name="hadWork"/> work: in the running attempt, a lane that gained work gets its configured workers, and
    /// one that lost it keeps only its minimum.
    /// </summary>
    private async Task FollowLaneWork(LiveSessionJob job, IReadOnlySet<string> hadWork)
    {
        if (_queueRepository.WorkerGroupTargets(job) is not { Running: true, Targets: var targets }) return;
        foreach (var lane in job.WorkerLanes)
        {
            bool hasWork = job.LaneHasWork(lane);
            if (hasWork == hadWork.Contains(lane.Name) || !targets.TryGetValue(lane.Name, out int target)) continue;
            int wanted = hasWork ? Math.Max(target, lane.Workers) : lane.MinimumWorkers;
            if (wanted != target) await _queueRepository.ResizeWorkerGroupAsync(job, lane.Name, wanted);
        }
    }
    /// <summary>The lanes <paramref name="job"/>'s settings give work.</summary>
    private static IReadOnlySet<string> LanesWithWork(LiveSessionJob job) => job.WorkerLanes.Where(job.LaneHasWork).Select(lane => lane.Name).ToHashSet(StringComparer.Ordinal);
    /// <summary>Who applied settings, as a session's history names them.</summary>
    private static string AppliedBy(User actor) => actor.Name.Length > 0 ? actor.Name : actor.Username;

    /// <summary>
    /// Starts processing with the first lane on the given worker queue and pool size; without them, on those the session
    /// is configured for, read under the lock so a worker change that commits first is used rather than overwritten.
    /// </summary>
    public async Task StartLiveSession(ReadOnlyUser user, ReadOnlyLiveSessionJob job, int? poolQueueId = null, int? poolSize = null)
    {
        ILiveSessionLease<ILiveSession> applied = null;
        try
        {
            await ExecuteWithLock(async () =>
            {
                var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
                var first = sessionJob.Lane(null);
                applied = AcceptLiveSessionStart(actor, sessionJob, poolQueueId ?? first.QueueId, poolSize ?? first.Workers);
                await QueueAcceptedLiveSessionStart(actor, sessionJob);
            });
            await FlushLiveSession(applied);
        }
        finally { applied?.Dispose(); }
        await JobQueued.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
    }

    /// <summary>
    /// First half of a start, under the lock: checks everything that can refuse it (leaving a paused session paused) and
    /// records the first lane's worker setup; factory runs accept every session sub-job before they queue any. The caller saves the
    /// session with <see cref="FlushLiveSession"/> once it has left the lock, then disposes the returned lease.
    /// </summary>
    private ILiveSessionLease<ILiveSession> AcceptLiveSessionStart(User actor, LiveSessionJob sessionJob, int poolQueueId, int poolSize)
    {
        EnsureCanModifyLiveSession(actor, sessionJob); // factory runs come here without ResolveWritableLiveSession
        EnsureLiveSessionStopped(sessionJob);
        if (poolSize < 1) throw new InvalidOperationException("At least one GPU worker is required.");
        if (ResolveQueue(poolQueueId) is not Refund.JobQueues.ClusterQueue cluster || cluster.IsManaged || !cluster.QueueType.HasFlag(JobQueueType.GPU))
            throw new InvalidOperationException($"{sessionJob.TypeName} requires an external scheduler queue for its GPU workers.");
        cluster.ValidateSubmissionConfiguration();
        var lease = sessionJob.AcquireSession(this);
        try
        {
            var session = lease.Session;
            sessionJob.ApplySettings(session, AppliedBy(actor));
            _dataRepository.UpdateJob(actor, sessionJob, _ =>
            {
                sessionJob.KeepSettings(session);
                sessionJob.UseWorkerPool = true;
                var first = sessionJob.WorkerLanes[0];
                sessionJob.ConfigureLane(first.Name, poolQueueId, poolSize, first.ProcessesPerWorker, first.MemoryPerProcessGb, first.GpuMemoryGb);
            });
            EnsureJobInputsValid(sessionJob);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>
    /// Saves what a command changed in the session under the lock, outside it: writing a large catalog takes a while. The
    /// command has taken effect by then, so a failure is logged, not reported; the session's save loop saves again.
    /// </summary>
    private static async Task FlushLiveSession(ILiveSessionLease<ILiveSession> lease)
    {
        if (lease == null) return;
        try { await lease.Session.FlushAsync(); }
        catch (Exception ex) { Log.ForContext<DataManager>().Error(ex, "Saving the live session of job {JobId} failed", lease.Session.Identity.JobId); }
    }

    /// <summary>Second half of a start, under the same lock as <see cref="AcceptLiveSessionStart"/>.</summary>
    private async Task QueueAcceptedLiveSessionStart(User actor, LiveSessionJob sessionJob)
    {
        _dataRepository.UpdateJob(actor, sessionJob, _ =>
        {
            // Reset execution status, never the durable session directory.
            sessionJob.Status = JobStatus.Building;
            sessionJob.QueueId = _queueRepository.LocalQueue.Id;
            sessionJob.SubmittedByUsername = actor.Username;
        });
        await _queueRepository.QueueJobAsync(sessionJob, _queueRepository.LocalQueue);
    }

    public async Task StopLiveSession(ReadOnlyUser user, ReadOnlyLiveSessionJob job)
    {
        await ExecuteWithLock(async () =>
        {
            var (_, sessionJob) = ResolveWritableLiveSession(user, job);
            if (!_queueRepository.HasExecutionAttempt(sessionJob)) return;
            await _queueRepository.CancelJobAsync(sessionJob);
        });
    }

    /// <summary>
    /// Sets the workers of lane <paramref name="lane"/> (null: the first): the running attempt's target for it, or the
    /// setup the next start uses.
    /// </summary>
    public async Task ResizeLiveSession(ReadOnlyUser user, ReadOnlyLiveSessionJob job, int size, string lane = null)
    {
        await ExecuteWithLock(async () =>
        {
            var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
            var target = sessionJob.Lane(lane);
            if (size < target.MinimumWorkers) throw new ArgumentOutOfRangeException(nameof(size));
            if (_queueRepository.HasExecutionAttempt(sessionJob))
                await _queueRepository.ResizeWorkerGroupAsync(sessionJob, target.Name, size);
            else
            {
                EnsureLiveSessionStopped(sessionJob);
                _dataRepository.UpdateJob(actor, sessionJob, _ => sessionJob.ResizeLane(target.Name, size));
            }
        });
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
    }

    /// <summary>
    /// Sets the worker setup of lane <paramref name="lane"/> (null: the first) while processing is stopped. A later lane
    /// without a queue of its own (<paramref name="poolQueueId"/> null) uses the first lane's; a null
    /// <paramref name="gpuMemoryGb"/> keeps the GPU memory each worker asks for.
    /// </summary>
    public async Task ConfigureLiveSessionWorkers(ReadOnlyUser user, ReadOnlyLiveSessionJob job,
        int? poolQueueId, int poolSize, int perDevice, int memoryPerWorker, string lane = null, int? gpuMemoryGb = null)
    {
        await ExecuteWithLock(() =>
        {
            var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
            EnsureLiveSessionStopped(sessionJob);
            var target = sessionJob.Lane(lane);
            if (poolSize < target.MinimumWorkers || perDevice < 1 || memoryPerWorker < 1 || gpuMemoryGb < 1)
                throw new ArgumentOutOfRangeException(nameof(poolSize), "Worker resources must be positive.");
            if (poolQueueId == null && target != sessionJob.WorkerLanes[0])
            {
                _dataRepository.UpdateJob(actor, sessionJob, _ => sessionJob.ConfigureLane(target.Name, null, poolSize, perDevice, memoryPerWorker, gpuMemoryGb));
                return Task.CompletedTask;
            }
            if (poolQueueId is not { } queueId || ResolveQueue(queueId) is not Refund.JobQueues.ClusterQueue queue || queue.IsManaged || !queue.QueueType.HasFlag(JobQueueType.GPU))
                throw new InvalidOperationException("Select an external scheduler queue.");
            _dataRepository.UpdateJob(actor, sessionJob, _ => sessionJob.ConfigureLane(target.Name, queueId, poolSize, perDevice, memoryPerWorker, gpuMemoryGb));
            return Task.CompletedTask;
        });
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
    }

    public Task UpdateLiveSession<TSession>(ReadOnlyUser user, ReadOnlyLiveSessionJob job, Action<TSession> update) where TSession : ILiveSession =>
        UpdateLiveSession<TSession, bool>(user, job, session => { update(session); return true; });

    /// <summary>
    /// Checks the user and takes the lease under the lock, so a session being removed is not loaded again; the update runs
    /// after it, as it waits for the session's own lock, which processing can hold for a while.
    /// </summary>
    public async Task<T> UpdateLiveSession<TSession, T>(ReadOnlyUser user, ReadOnlyLiveSessionJob job, Func<TSession, T> update) where TSession : ILiveSession
    {
        using var lease = await LeaseWritableLiveSession(user, job);
        return await Task.Run(() => update((TSession)lease.Session)).ConfigureAwait(false);
    }

    private Task<ILiveSessionLease<ILiveSession>> LeaseWritableLiveSession(ReadOnlyUser user, ReadOnlyLiveSessionJob job) => ExecuteWithLock(() =>
    {
        var (_, sessionJob) = ResolveWritableLiveSession(user, job);
        return Task.FromResult(sessionJob.AcquireSession(this));
    });
}
