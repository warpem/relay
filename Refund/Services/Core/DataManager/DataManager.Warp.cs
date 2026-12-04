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
        // Nothing to export yet is said here, rather than by a job that fails. Counted outside the lock (see
        // UpdateLiveSession); the count is advisory: the job exports the selection as it is when it runs.
        if (await UpdateLiveSession(user, job, (WarpSession session) => session.CountExportable(particles)) == 0)
            throw new InvalidOperationException(WarpSession.NothingToExport(particles));
        return await CreateSessionExport(user, job, particles ? new WarpParticlesExportJob() : new WarpMicrographsExportJob());
    }
}
