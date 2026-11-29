using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.Warp;

namespace Refund.Jobs.Fs.Warp;

/// <summary>
/// The session figures the Warp view's header and the job card both show, worded the same way, from its summary (and
/// its workers, from the job).
/// </summary>
public static class WarpSessionText
{
    /// <summary>
    /// The session's GPU workers the scheduler runs, of the target, e.g. "3 of 4 running"; null unless the job is active
    /// (an Interrupted job keeps its last pool figures; a clear is unsettled but runs no workers).
    /// </summary>
    public static string Workers(ReadOnlyWarpJob job) => job?.PoolDesiredSize is { } target && (job.Status == JobStatus.Waiting || (job.Status.IsUnsettled() && job.Status != JobStatus.Clearing))
        ? $"{job.PoolWorkersRunning:N0} of {target:N0} running" : null;

    /// <summary>
    /// The rest of the pool, e.g. "1 pending · 9 submitted": workers still in the scheduler's queue, stopping or without a
    /// receipt, and every worker this run submitted, replacements for ended ones included.
    /// </summary>
    public static string WorkerDetail(ReadOnlyWarpJob job)
    {
        int pending = Math.Max(0, job.PoolWorkersAlive - job.PoolWorkersRunning - job.PoolWorkersStopping - job.PoolWorkersUnknown);
        var parts = new List<string>();
        if (pending > 0) parts.Add($"{pending:N0} pending");
        if (job.PoolWorkersStopping > 0) parts.Add($"{job.PoolWorkersStopping:N0} stopping");
        if (job.PoolWorkersUnknown > 0) parts.Add($"{job.PoolWorkersUnknown:N0} awaiting retry");
        parts.Add($"{job.PoolWorkersSubmitted:N0} submitted");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Changes when the average, its thumbnail or its preview is rewritten (the average stage; junk detection draws its
    /// mask into the preview). New stage keys tell a redo with new inputs; MotionRevision one of a changed source movie,
    /// which keeps the keys. ResultRevision changes with every task, and HashCode would change every URL with each restart.
    /// </summary>
    public static long ImageRevision(WarpMovie m) => unchecked(MaskRevision(m) + (long)((m.Completed?.GetValueOrDefault("average") ?? 0) * 0xC2B2AE3D27D4EB4FUL));

    /// <summary>Changes when the denoised micrograph or the average's thumbnail beside it is rewritten.</summary>
    public static long EnhancedRevision(WarpMovie m) => unchecked(ImageRevision(m) + (long)((ulong)m.DenoiseRevision * 0xD6E8FEB86659FD93UL));

    /// <summary>Changes when junk detection rewrites the mask; its key follows the average and JunkNet's revision.</summary>
    public static long MaskRevision(WarpMovie m) => unchecked(m.MotionRevision + (long)((m.Completed?.GetValueOrDefault("junk") ?? 0) * 0x9E3779B97F4A7C15UL));

    /// <summary>Fewer workers run than the target, or execution reports a problem.</summary>
    public static bool WorkersShort(ReadOnlyWarpJob job) => job.PoolWorkersRunning < job.PoolDesiredSize || !string.IsNullOrWhiteSpace(job.ExecutionWarning);

    /// <summary>How long ago, e.g. "3 min ago"; "waiting" before the first event.</summary>
    public static string Age(DateTime? timestamp)
    {
        if (!timestamp.HasValue) return "waiting";
        var age = DateTime.UtcNow - timestamp.Value;
        return age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes} min ago" : $"{Math.Max(0, (int)age.TotalSeconds)} s ago";
    }

    // Run state lives elsewhere (the run label, the card's status icon); this reports only the backlog, keeping
    // "caught up" for automation.
    public static string Queue(WarpSessionSummary session) =>
        !session.Running ? $"{session.Pending:N0} waiting" + (session.Outdated > 0 ? $", {session.Outdated:N0} outdated" : "")
        : session.Pending == 0 && session.Outdated == 0 ? "caught up" : $"{session.Pending + session.Outdated:N0} waiting";

    public static string Denoiser(WarpSessionSummary session) =>
        !session.Denoise ? "Off"
        : session.Training ? $"Training {session.TrainingPercent}%"
        : session.HasModel ? $"Model v{session.Model}"
        : $"Collecting {Math.Min(session.TrainingMoviesReady, session.TrainAfter):N0}/{session.TrainAfter:N0}";

    /// <summary>Movies processed per hour, e.g. "1,290 / h"; null without an estimate.</summary>
    /// <summary>New movies discovery has seen and not yet added, shown under the received count; null when there are none.</summary>
    public static string Incoming(WarpDiscoveryProgress p) => p.Adding > 0 ? $"adding {p.Adding:N0}" : p.Waiting > 0 ? $"{p.Waiting:N0} found" : null;
    public static string IncomingDetail(WarpDiscoveryProgress p)
    {
        string waiting = p.Waiting == 0 ? "" : $"{p.Waiting:N0} new {(p.Waiting == 1 ? "movie was" : "movies were")} found. A movie is added once a second look finds its file unchanged for 2 s, so one still being copied is not read early; "
            + (p.Checking ? "they are being looked at again now." : p.NextCheck is { } next && next > DateTime.UtcNow ? $"the next look starts in {Math.Ceiling((next - DateTime.UtcNow).TotalSeconds):N0} s." : "the next look starts shortly.");
        string adding = p.Adding == 0 ? "" : $"{p.Adding:N0} {(p.Adding == 1 ? "movie is" : "movies are")} being added to the session.";
        return string.Join(" ", new[] { adding, waiting }.Where(t => t.Length > 0));
    }
    public static string Rate(WarpSessionSummary session) => session.ProcessingRate is { } rate ? $"{rate:N0} / h" : null;
}
