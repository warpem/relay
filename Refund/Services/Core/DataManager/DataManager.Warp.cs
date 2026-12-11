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

    /// <summary>
    /// Applies the settings to the job's session, also while processing runs or its start is queued (see
    /// <see cref="WarpSession.Apply"/>), and keeps them on the job for the next start, all under the lock. The gain and
    /// defect references are read before it: one that cannot be read is refused while the session is active.
    /// </summary>
    public Task<WarpImpact> ApplyWarpSettings(ReadOnlyUser user, ReadOnlyWarpJob job, WarpSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ApplyWarp(user, job, _ => settings, (session, by) => session.Apply(settings, save: false, appliedBy: by));
    }
    /// <summary>
    /// Applies the session's draft of version <paramref name="draftVersion"/>, the one whose impact the user was shown, as
    /// <see cref="ApplyWarpSettings"/> applies settings; a draft changed since is refused with what changed.
    /// </summary>
    public Task<WarpImpact> ApplyWarpDraft(ReadOnlyUser user, ReadOnlyWarpJob job, int draftVersion) =>
        ApplyWarp(user, job, session => session.Setup.Draft ?? session.Settings, (session, by) => session.ApplyDraft(draftVersion, save: false, appliedBy: by));

    private async Task<WarpImpact> ApplyWarp(ReadOnlyUser user, ReadOnlyWarpJob job, Func<WarpSession, WarpSettings> settingsOf, Func<WarpSession, string, WarpImpact> apply)
    {
        WarpImpact impact = null;
        using (var lease = await LeaseWritableLiveSession(user, job))
        {
            var session = (WarpSession)lease.Session;
            var settings = settingsOf(session);
            string unreadable = await Task.Run(() =>
            {
                string problem = WarpSession.UnreadableReference(settings);
                if (problem == null) session.ReviseReferences(settings);
                return problem;
            }).ConfigureAwait(false);
            await ExecuteWithLock(() =>
            {
                var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
                if (unreadable != null && (LiveSessionActive(sessionJob) || session.Running)) throw new InvalidOperationException(unreadable);
                impact = apply(session, AppliedBy(actor));
                _dataRepository.UpdateJob(actor, sessionJob, _ => sessionJob.KeepSettings(session));
                return Task.CompletedTask;
            });
            await FlushLiveSession(lease);
        }
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
        return impact;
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
