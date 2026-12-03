using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Fs.Warp;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    /// <summary>How long a Warp session nothing uses stays loaded; restoring one takes well under a second.</summary>
    public static readonly TimeSpan WarpSessionIdleUnload = TimeSpan.FromMinutes(10);

    // Execution and every browser circuit share this instance. It never captures a UI user. Its log source is the name
    // log filters know the movie sessions' manager by.
    public LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> WarpSessions { get; } =
        new(Log.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Refund.Services.Warp.WarpSessionManager"), WarpSessionIdleUnload);

    public IReadOnlyList<ReadOnlyJobQueue> GetWarpWorkerQueues() => _queueRepository.ClusterQueues
        .OfType<Refund.JobQueues.ClusterQueue>()
        .Where(queue => !queue.IsManaged && queue.QueueType.HasFlag(JobQueueType.GPU))
        .Select(queue => queue.AsReadOnly()).ToArray();

    public async Task ApplyWarpSettings(ReadOnlyUser user, ReadOnlyWarpJob job, WarpSettings settings)
    {
        ILiveSessionLease<WarpSession> lease = null;
        try
        {
            await ExecuteWithLock(() =>
            {
                var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
                var warpJob = (WarpJob)sessionJob;
                EnsureLiveSessionStopped(warpJob);
                lease = WarpSessions.Acquire(warpJob.Identity, warpJob.Settings);
                var session = lease.Session;
                session.Apply(settings with { OutputPath = warpJob.DirectoryPath }, save: false);
                _dataRepository.UpdateJob(actor, warpJob, _ => warpJob.Settings = session.Settings);
                return Task.CompletedTask;
            });
            await FlushLiveSession(lease);
        }
        finally { lease?.Dispose(); }
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
    }

    /// <summary>
    /// Creates and queues an export job for the session's accepted selection. The job writes the selection when it runs,
    /// so running it again (after clearing it) exports the session as it is then.
    /// </summary>
    public async Task<ReadOnlyJob> ExportWarpJob(ReadOnlyUser user, ReadOnlyWarpJob job, bool particles)
    {
        ReadOnlyJob exported = null;
        ReadOnlyView exportView = null;
        // Nothing to export yet is said here, rather than by a job that fails. Counted outside the lock (see
        // UpdateLiveSession); the count is advisory: the job exports the selection as it is when it runs.
        if (await UpdateLiveSession(user, job, (WarpSession session) => session.CountExportable(particles)) == 0)
            throw new InvalidOperationException(WarpSession.NothingToExport(particles));
        await ExecuteSpaceChange(job.Space, () =>
        {
            var (actor, warpJob) = ResolveWritableLiveSession(user, job);
            var view = warpJob.Space.Views.FirstOrDefault(candidate => candidate.Jobs.Any(item => item.Id == warpJob.Id))
                ?? warpJob.Space.Views.FirstOrDefault()
                ?? throw new InvalidOperationException("The session's space has no view for its export.");
            var template = particles ? (WarpExportJob)new WarpParticlesExportJob() : new WarpMicrographsExportJob();
            template.SourceWarpJobId = warpJob.Id;
            var created = _dataRepository.CreateJob(actor, warpJob.Space, view, template.TypeGuid, template);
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
    /// Writes the source session's accepted selection into the export job's directory, as it is now. The session's job
    /// may be processing meanwhile; it cannot be cleared or deleted while one of its exports is queued or running
    /// (<see cref="HasPendingWarpExport"/>), so the files the export reads stay.
    /// </summary>
    private async Task RunWarpExportAsync(WarpExportJob export, CancellationToken token)
    {
        var source = export.Space.FindJob(export.SourceWarpJobId) as WarpJob
            ?? throw new InvalidOperationException($"Warp session J{export.SourceWarpJobId} no longer exists.");
        if (source.Status is JobStatus.Deleted or JobStatus.Clearing)
            throw new InvalidOperationException($"Warp session J{source.Id} is being removed.");
        using var lease = WarpSessions.Acquire(source.Identity, source.Settings);
        var session = lease.Session;
        // The lease spans the job update, so views redraw with the new manifest when it ends.
        using var operation = session.BeginExportOperation();
        string root = export.Space.RootDirectory;
        var manifest = await session.ExportAsync(export.Particles, export.DirectoryPath, root, operation, token);
        export.Summarize(manifest);
        // Saved relative to the space, like the export's files, so the job's outputs hold when the space moves.
        _dataRepository.UpdateJob(export.UpdatedBy, export, _ => export.Manifest = manifest.RelativeTo(root));
        await JobUpdated.InvokeHierarchy(export.AsReadOnly(), GroupName.JobHierarchy(export.Space.Project.Id, export.Space.Id, export.Id));
    }

    /// <summary>An export job reading this Warp session's files is queued or running.</summary>
    private bool HasPendingWarpExport(Job job) => job is WarpJob && job.Space != null &&
        job.Space.Jobs.Any(other => other is WarpExportJob export && export.SourceWarpJobId == job.Id && HasPendingExecution(export));
}
