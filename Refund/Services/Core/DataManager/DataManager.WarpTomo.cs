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
