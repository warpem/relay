using Refund.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// The session figures a live session's view header and its job card both show, worded the same way: its workers (from
/// the job), its backlog and processing rate, and how long ago something happened.
/// </summary>
public static class SessionText
{
    /// <summary>
    /// The session's GPU workers the scheduler runs, of the target, e.g. "3 of 4 running"; null unless the job is active
    /// (an Interrupted job keeps its last pool figures; a clear is unsettled but runs no workers).
    /// </summary>
    public static string Workers(ReadOnlyLiveSessionJob job) => job?.PoolDesiredSize is { } target && (job.Status == JobStatus.Waiting || (job.Status.IsUnsettled() && job.Status != JobStatus.Clearing))
        ? $"{job.PoolWorkersRunning:N0} of {target:N0} running" : null;

    /// <summary>
    /// The rest of the pool, e.g. "1 pending · 9 submitted": workers still in the scheduler's queue, stopping or without a
    /// receipt, and every worker this run submitted, replacements for ended ones included.
    /// </summary>
    public static string WorkerDetail(ReadOnlyLiveSessionJob job)
    {
        var parts = new List<string>();
        if (job.PoolWorkersPending > 0) parts.Add($"{job.PoolWorkersPending:N0} pending");
        if (job.PoolWorkersStopping > 0) parts.Add($"{job.PoolWorkersStopping:N0} stopping");
        if (job.PoolWorkersUnknown > 0) parts.Add($"{job.PoolWorkersUnknown:N0} awaiting retry");
        parts.Add($"{job.PoolWorkersSubmitted:N0} submitted");
        return string.Join(" · ", parts);
    }

    /// <summary>Fewer workers run than the target, or execution reports a problem.</summary>
    public static bool WorkersShort(ReadOnlyLiveSessionJob job) => job.PoolWorkersRunning < job.PoolDesiredSize || !string.IsNullOrWhiteSpace(job.ExecutionWarning);

    /// <summary>How long ago, e.g. "3 min ago" or "2 d ago"; "waiting" before the first event.</summary>
    public static string Age(DateTime? timestamp) => timestamp.HasValue ? Age(DateTime.UtcNow - timestamp.Value) : "waiting";
    /// <summary>"40 s ago", "3 min ago", "5 h ago", "2 d ago".</summary>
    public static string Age(TimeSpan age) => age < TimeSpan.FromMinutes(1) ? $"{Math.Max(0, (int)age.TotalSeconds)} s ago"
        : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago" : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago" : $"{(int)age.TotalDays} d ago";

    /// <summary>
    /// The backlog, e.g. "12 waiting"; "caught up" while running with nothing left, which automation waits for. Run
    /// state is shown elsewhere (the run label, the card's status icon).
    /// </summary>
    /// <param name="running">Processing is on; a stopped session lists its outdated items separately.</param>
    /// <param name="pending">Items waiting for processing.</param>
    /// <param name="outdated">Processed items whose results predate the current settings.</param>
    public static string Queue(bool running, int pending, int outdated) =>
        !running ? $"{pending:N0} waiting" + (outdated > 0 ? $", {outdated:N0} outdated" : "")
        : pending == 0 && outdated == 0 ? "caught up" : $"{pending + outdated:N0} waiting";

    /// <summary>The session's name in its header: its microscope preset, else its movie folder's last part.</summary>
    public static string Identity(string preset, string folder) => !string.IsNullOrWhiteSpace(preset) ? preset
        : string.IsNullOrWhiteSpace(folder) ? "" : Path.GetFileName(folder.TrimEnd('/', '\\')) is { Length: > 0 } leaf ? leaf : folder;

    /// <summary>What <see cref="Identity"/> names, for its tooltip.</summary>
    public static string IdentityTitle(string preset, string folder) => !string.IsNullOrWhiteSpace(preset) ? "Microscope preset" : $"Movie folder: {folder}";

    /// <summary>Items processed per hour, e.g. "1,290 / h"; null without an estimate.</summary>
    public static string Rate(double? perHour) => perHour is { } rate ? $"{rate:N0} / h" : null;

    /// <summary>
    /// The worker queue select's options: the GPU queues, with "Select a queue" while <paramref name="current"/> is none
    /// (-1), so the select never shows a queue as chosen that is not.
    /// </summary>
    public static IEnumerable<SelectOption<string>> QueueOptions(IReadOnlyList<ReadOnlyJobQueue> queues, int current)
    {
        if (queues.Count == 0) return [new SelectOption<string> { Value = "-1", Text = "No GPU queues configured" }];
        var options = queues.Select(q => new SelectOption<string> { Value = q.Id.ToString(), Text = string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias });
        return queues.Any(q => q.Id == current) ? options : options.Prepend(new SelectOption<string> { Value = "-1", Text = "Select a queue" });
    }
}
