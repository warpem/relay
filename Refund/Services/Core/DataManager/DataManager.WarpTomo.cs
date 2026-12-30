using Refund.DataModel.ReadOnly;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    // Shared like WarpSessions, and unloaded after the same idle time.
    public LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> WarpTomoSessions { get; } =
        new(Log.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Refund.Services.WarpTomo.WarpTomoSessionManager"), WarpSessionIdleUnload);

    /// <summary>
    /// Applies the settings to the job's session, also while processing runs or its start is queued (see
    /// <see cref="WarpTomoSession.Apply"/>), and keeps them on the job for the next start, all under the lock. The gain
    /// and defect references are read before it: one that cannot be read is refused while the session is active.
    /// </summary>
    public Task<WarpTomoImpact> ApplyWarpTomoSettings(ReadOnlyUser user, ReadOnlyWarpTomoJob job, WarpTomoSettings settings, bool reestimate = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return ApplyWarpTomo(user, job, _ => settings, (session, by) => session.Apply(settings, save: false, appliedBy: by, reestimate: reestimate));
    }
    /// <summary>
    /// Applies the session's draft of version <paramref name="draftVersion"/>, the one whose impact the user was shown, as
    /// <see cref="ApplyWarpTomoSettings"/> applies settings; a draft changed since is refused with what changed (see
    /// <see cref="WarpTomoSession.ApplyDraft"/>). With <paramref name="reestimate"/>, a session without a draft re-estimates
    /// the checkpoint with its applied settings.
    /// </summary>
    public Task<WarpTomoImpact> ApplyWarpTomoDraft(ReadOnlyUser user, ReadOnlyWarpTomoJob job, int draftVersion, bool reestimate = false) =>
        ApplyWarpTomo(user, job, session => session.Setup.Draft ?? session.Settings,
            (session, by) => session.ApplyDraft(draftVersion, save: false, appliedBy: by, reestimate: reestimate));

    private async Task<WarpTomoImpact> ApplyWarpTomo(ReadOnlyUser user, ReadOnlyWarpTomoJob job, Func<WarpTomoSession, WarpTomoSettings> settingsOf,
        Func<WarpTomoSession, string, WarpTomoImpact> apply)
    {
        WarpTomoImpact impact = null;
        using (var lease = await LeaseWritableLiveSession(user, job))
        {
            var session = (WarpTomoSession)lease.Session;
            var settings = settingsOf(session);
            string unreadable = await Task.Run(() =>
            {
                string problem = WarpTomoSession.UnreadableReference(settings);
                if (problem == null) session.ReviseReferences(settings);
                return problem;
            }).ConfigureAwait(false);
            await ExecuteWithLock(async () =>
            {
                var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
                if (unreadable != null && (LiveSessionActive(sessionJob) || session.Running)) throw new InvalidOperationException(unreadable);
                var hadWork = LanesWithWork(sessionJob);
                impact = apply(session, AppliedBy(actor));
                _dataRepository.UpdateJob(actor, sessionJob, _ => sessionJob.KeepSettings(session));
                await FollowLaneWork(sessionJob, hadWork);
            });
            await FlushLiveSession(lease);
        }
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
        return impact;
    }

    /// <summary>Excludes a series from particle export and every export job, or takes it back.</summary>
    public Task ExcludeWarpTomoSeries(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, bool excluded) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.SetSeriesExcluded(series, excluded, by); return WarpTomoImpact.None; });
    /// <summary>Imports a series now, keeps it waiting, or returns it to the completion signals (see <see cref="WarpTomoSession.SetCompletionOverride"/>).</summary>
    public Task SetWarpTomoCompletionOverride(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, WarpTomoCompletionOverride value) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.SetCompletionOverride(series, value, by); return WarpTomoImpact.None; });
    /// <summary>Rates a series from 1 to 5; null takes its rating away.</summary>
    public Task RateWarpTomoSeries(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, int? rating) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.SetSeriesRating(series, rating, by); return WarpTomoImpact.None; });
    /// <summary>Makes a series anew from one of its stages (see <see cref="WarpTomoSession.RedoSeriesFrom(string, string, string)"/>).</summary>
    public Task<WarpTomoImpact> RedoWarpTomoSeriesFrom(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, string stage) =>
        WarpTomoSeriesAction(user, job, (session, by) => session.RedoSeriesFrom(series, stage, by));
    /// <summary>Makes a series' failed stage again.</summary>
    public Task RetryWarpTomoSeriesStage(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.RetrySeriesStage(series, by); return WarpTomoImpact.None; });
    /// <summary>Runs every failed stage of the session's series again (see <see cref="WarpTomoSession.RetryFailedSeries"/>).</summary>
    public Task RetryWarpTomoFailedSeries(ReadOnlyUser user, ReadOnlyWarpTomoJob job) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.RetryFailedSeries(by); return WarpTomoImpact.None; });
    /// <summary>Runs MissAlignment again, with the stages after it, of every series where the tool failed.</summary>
    public Task RetryWarpTomoFailedMissAlignment(ReadOnlyUser user, ReadOnlyWarpTomoJob job) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.RetryFailedMissAlignment(by); return WarpTomoImpact.None; });
    /// <summary>Runs MissAlignment of a series again, with the stages after it.</summary>
    public Task<WarpTomoImpact> RetryWarpTomoMissAlignment(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series) =>
        WarpTomoSeriesAction(user, job, (session, by) => session.RetryMissAlignment(series, by));
    /// <summary>Sets a series' tilt edits, made from its edit count <paramref name="editVersion"/> (see <see cref="WarpTomoSession.SetTiltEdit"/>); it is imported anew.</summary>
    public Task<WarpTomoImpact> EditWarpTomoTilts(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, int editVersion, IReadOnlyCollection<WarpTomoTiltIdentity> deselected, decimal? keepDegrees) =>
        WarpTomoSeriesAction(user, job, (session, by) => session.SetTiltEdit(series, editVersion, deselected, keepDegrees, by));
    /// <summary>Re-denoises the tomograms denoised with a version older than the newest.</summary>
    public Task<WarpTomoImpact> RedenoiseOlderWarpTomo(ReadOnlyUser user, ReadOnlyWarpTomoJob job) =>
        WarpTomoSeriesAction(user, job, (session, by) => session.RedenoiseOlder(by));
    /// <summary>Makes a series' failed particle export again.</summary>
    public Task RetryWarpTomoExport(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.RetryExport(series, by); return WarpTomoImpact.None; });
    /// <summary>Estimates the checkpoint's defocus handedness again after its estimate failed (see <see cref="WarpTomoSession.RetryDefocusHandedness"/>).</summary>
    public Task RetryWarpTomoDefocusHandedness(ReadOnlyUser user, ReadOnlyWarpTomoJob job) =>
        WarpTomoSeriesAction(user, job, (session, by) => { session.RetryDefocusHandedness(by); return WarpTomoImpact.None; });
    /// <summary>Trains the denoiser again after its training failed (see <see cref="WarpTomoSession.RetryDenoiserTraining"/>); false when it no longer has.</summary>
    public async Task<bool> RetryWarpTomoDenoiserTraining(ReadOnlyUser user, ReadOnlyWarpTomoJob job)
    {
        bool retried = false;
        await WarpTomoSeriesAction(user, job, (session, by) => { retried = session.RetryDenoiserTraining(by); return WarpTomoImpact.None; });
        return retried;
    }

    /// <summary>Sets one metric's limits in the session's draft score bounds, null for an open one; returns the draft's new version.</summary>
    public Task<int> SetWarpTomoScoreRange(ReadOnlyUser user, ReadOnlyWarpTomoJob job, WarpTomoPickMetric metric, double? min, double? max) =>
        UpdateLiveSession<WarpTomoSession, int>(user, job, session => session.SetScoreRange(metric, min, max));
    /// <summary>Sets a tomogram's own minimum score in the draft score bounds, null for the session's; returns the draft's new version.</summary>
    public Task<int> SetWarpTomoTomogramMinimumScore(ReadOnlyUser user, ReadOnlyWarpTomoJob job, string series, double? minimum) =>
        UpdateLiveSession<WarpTomoSession, int>(user, job, session => session.SetTomogramMinimumScore(series, minimum));
    /// <summary>Takes the draft score bounds back to the bounds in effect; returns the draft's new version.</summary>
    public Task<int> RevertWarpTomoScoreBounds(ReadOnlyUser user, ReadOnlyWarpTomoJob job) =>
        UpdateLiveSession<WarpTomoSession, int>(user, job, session => session.RevertScoreBounds());
    /// <summary>Applies the draft score bounds of <paramref name="draftVersion"/> (see <see cref="WarpTomoSession.ApplyScoreBounds"/>); an edited draft is refused.</summary>
    public Task<WarpTomoImpact> ApplyWarpTomoScoreBounds(ReadOnlyUser user, ReadOnlyWarpTomoJob job, int draftVersion) =>
        WarpTomoSeriesAction(user, job, (session, by) => session.ApplyScoreBounds(draftVersion, by));

    /// <summary>
    /// A series action on the job's session, by the user, who must be able to change it: the lease is taken under the lock
    /// and the action runs after it (see <see cref="UpdateLiveSession{TSession, T}"/>); the session keeps it in its history.
    /// </summary>
    private async Task<WarpTomoImpact> WarpTomoSeriesAction(ReadOnlyUser user, ReadOnlyWarpTomoJob job, Func<WarpTomoSession, string, WarpTomoImpact> action)
    {
        string by = null;
        var lease = await ExecuteWithLock(() =>
        {
            var (actor, sessionJob) = ResolveWritableLiveSession(user, job);
            by = AppliedBy(actor);
            return Task.FromResult(sessionJob.AcquireSession(this));
        });
        WarpTomoImpact impact;
        using (lease)
        {
            impact = await Task.Run(() => action((WarpTomoSession)lease.Session, by)).ConfigureAwait(false);
            await FlushLiveSession(lease);
        }
        await JobUpdated.InvokeHierarchy(job, GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
        return impact;
    }

    /// <summary>
    /// Creates and queues an export job for the session's series that <paramref name="selection"/> takes. The job writes
    /// them when it runs, so running it again (after clearing it) exports the session as it is then.
    /// </summary>
    public async Task<ReadOnlyJob> ExportWarpTomoJob(ReadOnlyUser user, ReadOnlyWarpTomoJob job, WarpTomoExportSelection selection)
    {
        if (selection.MinRating is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(selection), "A rating is from 1 to 5.");
        // Counted outside the lock (see UpdateLiveSession); the count is advisory: the job exports the series as they are when it runs.
        if (await UpdateLiveSession(user, job, (WarpTomoSession session) => session.CountExportable(selection)) == 0)
            throw new InvalidOperationException(WarpTomoSession.NothingToExport(selection));
        WarpTomoExportJob template = selection.Kind switch
        {
            WarpTomoExportKind.TiltSeries => new WarpTomoTiltSeriesExportJob(),
            WarpTomoExportKind.Tomograms => new WarpTomoTomogramsExportJob { Denoised = selection.Denoised },
            _ => new WarpTomoParticlesExportJob()
        };
        template.MinRating = selection.MinRating;
        return await CreateSessionExport(user, job, template);
    }
}
