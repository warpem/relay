using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.Core.DataManager;
using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// A durable live session: Relay runs its processing on the session DataManager keeps loaded, and its GPU workers come
/// from the job's worker queue. Each Start owns one normal local execution attempt.
/// </summary>
[GenerateReadOnly]
public abstract class LiveSessionJob : WarpToolsJobGpu, ILocalJob
{
    public override JobQueueType QueueType => JobQueueType.Local;
    public override bool IsResumable => true;

    // A session's processing never ends on its own. It stops when someone stops it (Aborted), when Relay restarts under
    // it (Interrupted) or when an error stops it (Failed); each time its saved state keeps its results and Start resumes.
    // So the job reads as processing, pausing and paused, and only an error says so.
    public override string StatusLabel(JobStatus status) => status switch
    {
        JobStatus.Running => "Processing",
        JobStatus.Aborting => "Pausing",
        JobStatus.Finalizing => "Stopping",
        JobStatus.Aborted or JobStatus.Finished or JobStatus.Interrupted => "Paused",
        JobStatus.Failed => "Stopped by error",
        _ => base.StatusLabel(status)
    };
    public override string StatusDescription(JobStatus status) => status switch
    {
        JobStatus.Finalizing => "Stopping: waiting for the workers to exit",
        JobStatus.Aborted or JobStatus.Finished => "Paused; Start processing resumes the session",
        JobStatus.Interrupted => "Paused when Relay restarted; Start processing resumes the session",
        JobStatus.Failed => "An error stopped processing (the session shows it); Start processing resumes the session",
        _ => base.StatusDescription(status)
    };
    public override bool IsPaused(JobStatus status) => status is JobStatus.Aborted or JobStatus.Finished or JobStatus.Interrupted;
    public override string EventLabel(EventType type) => type == EventType.Interrupted ? "Paused by a Relay restart" : base.EventLabel(type);

    public override bool ControlsOwnExecution => true;
    public override int GpuCount => 0;
    public override int LocalQueueSlotCount => 0;
    // The manager runs inside Relay; its existing lifecycle log is the job-card log.
    public override string NameStdOut => Path.GetRelativePath(DirectoryPath, LifecycleFilePath);
    public override Action TrackProgressLogs() => null; // Counts come from the shared session, not WarpTools stdout.

    public LiveSessionIdentity Identity => new(Space.Project.Id, Space.Id, Id,
        DirectoryPath, Path.Combine(DirectoryPath, "tasks"), Space.RootDirectory);

    protected LiveSessionJob()
    {
        UseWorkerPool = true;
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (!UseWorkerPool || PoolQueueId <= 0) errors[nameof(PoolQueueId)] = "Select a worker cluster queue.";
        if (NGpus < 1) errors[nameof(NGpus)] = "At least one GPU worker is required.";
        if (PerDevice < 1) errors[nameof(PerDevice)] = "At least one process per GPU is required.";
        return errors;
    }

    public override void Stage()
    {
        // The coordinator has drained the prior attempt before staging this one. Pending work
        // belongs to that attempt, while metadata, saved state and exports belong to the session.
        string tasks = Identity.QueueDirectory;
        // Unless another manager still holds the queue (its own session object on this folder, as when the space was
        // attached twice): deleting the queue under it would lose its work and let two managers share the folder.
        string queueLock = Path.Combine(tasks, "pool.lock");
        if (File.Exists(queueLock))
            try { using (File.Open(queueLock, FileMode.Open, FileAccess.Write, FileShare.None)) { } }
            catch (IOException ex) when (ex is not FileNotFoundException) { throw new InvalidOperationException($"Another {TypeName} session is processing in this job's folder.", ex); }
        // Moved aside, then deleted: the one rename revokes every claim of the old attempt's workers, including any
        // still running untracked, so they record nothing in the new queue; and a worker recreating its folder meanwhile
        // cannot make the delete fail. A tree that cannot be deleted now is tried again by the next Stage.
        if (Directory.Exists(tasks)) Directory.Move(tasks, tasks + ".old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tasks);
        foreach (string old in Directory.EnumerateDirectories(DirectoryPath, "tasks.old-*").ToArray())
            try { Directory.Delete(old, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Directory.CreateDirectory(Path.Combine(DirectoryPath, "logs"));
    }

    public void RunLocal(CancellationToken token) => throw new InvalidOperationException(
        $"{TypeName} sessions must run through DataManager's shared session manager.");

    // What DataManager's lifecycle commands do that depends on the session's type, so they need not know it.

    /// <summary>Leases this job's session from the manager for its type, made with the job's settings if it is new.</summary>
    internal abstract ILiveSessionLease<ILiveSession> AcquireSession(DataManager dataManager);
    /// <summary>Gives <paramref name="session"/> the job's settings without saving it; DataManager saves it once out of its lock.</summary>
    internal abstract void ApplySettings(ILiveSession session);
    /// <summary>Takes back the settings <paramref name="session"/> made of the job's.</summary>
    internal abstract void KeepSettings(ILiveSession session);
    /// <summary>Runs <paramref name="session"/> with the job's settings until it stops.</summary>
    internal abstract Task RunSessionAsync(ILiveSession session, CancellationToken token);
    /// <summary>
    /// Takes the job's session out of memory before its folder is cleared or deleted, saving its state file, and keeps it
    /// from loading again until the returned handle is disposed, once the folder is done with.
    /// </summary>
    internal abstract IDisposable BeginSessionRemoval(DataManager dataManager);
}
