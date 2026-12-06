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

    /// <summary>
    /// The session's worker lanes, in order: each is one worker group with its own task queue under <c>tasks</c> and its
    /// own task logs under <c>logs</c>. The first lane's minimum is at least one worker.
    /// </summary>
    public IReadOnlyList<LiveSessionLane> WorkerLanes => DeclareLanes();
    /// <summary>The job type's lanes (see <see cref="WorkerLanes"/>).</summary>
    protected abstract IReadOnlyList<LiveSessionLane> DeclareLanes();

    /// <summary>
    /// Sets the worker setup of lane <paramref name="lane"/> while stopped. A later lane without a queue of its own
    /// (<paramref name="queueId"/> null) uses the first lane's; a null <paramref name="gpuMemoryGb"/> keeps its GPU memory.
    /// </summary>
    internal abstract void ConfigureLane(string lane, int? queueId, int workers, int processesPerWorker, int memoryPerProcessGb, int? gpuMemoryGb);
    /// <summary>Sets how many workers lane <paramref name="lane"/> starts with.</summary>
    internal abstract void ResizeLane(string lane, int workers);

    /// <summary>The lane named <paramref name="lane"/>; null names the first.</summary>
    internal LiveSessionLane Lane(string lane) => lane == null ? WorkerLanes[0]
        : WorkerLanes.FirstOrDefault(l => l.Name == lane) ?? throw new ArgumentException($"{TypeName} has no worker lane named {lane}.", nameof(lane));

    /// <summary>The task queue folder of <paramref name="lane"/>.</summary>
    internal string QueueDirectory(LiveSessionLane lane) => Identity.LaneQueue(lane.Folder);
    /// <summary>The folder the workers of <paramref name="lane"/> write task logs to.</summary>
    internal string LogDirectory(LiveSessionLane lane) => Identity.LaneLogs(lane.Folder);

    /// <summary>
    /// Whether the session issues tasks to <paramref name="lane"/> with the job's settings; a lane without work starts no
    /// workers until a change gives it work. The first lane always has work.
    /// </summary>
    internal virtual bool LaneHasWork(LiveSessionLane lane) => true;

    protected override IReadOnlyList<WorkerGroupDefinition> DeclareWorkerGroups()
    {
        // The stored queue persists across toggles, so the workers exist only while UseWorkerPool is on.
        if (!UseWorkerPool || WorkerLanes[0].QueueId <= 0) return [];
        return WorkerLanes.Select(lane => new WorkerGroupDefinition(lane.Name, lane.QueueId, LaneHasWork(lane) ? lane.Workers : 0,
            lane.MinimumWorkers, SubmissionsPerWorker: 100, WorkerRequiredModules,
            () => ComposeWorkerCommand(QueueDirectory(lane), LogDirectory(lane), lane.ProcessesPerWorker),
            workerLogDir => GetWorkerResourceValues(workerLogDir, lane.ProcessesPerWorker, lane.MemoryPerProcessGb, lane.GpuMemoryGb))).ToArray();
    }

    /// <summary>
    /// How many worker processes lane <paramref name="lane"/> (null: the first) has now: the running attempt's target for
    /// it, which a resize changes, or else the configured workers, times the processes per worker.
    /// </summary>
    internal int WorkerProcesses(string lane)
    {
        var l = Lane(lane);
        int workers = PoolGroups.FirstOrDefault(g => g.Name == l.Name)?.Desired ?? l.Workers;
        return Math.Max(l.MinimumWorkers, workers) * Math.Max(1, l.ProcessesPerWorker);
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        var lanes = WorkerLanes;
        if (!UseWorkerPool || lanes[0].QueueId <= 0) errors[nameof(PoolQueueId)] = "Select a worker cluster queue.";
        foreach (var lane in lanes)
        {
            string name = lanes.Count == 1 ? "" : lane.Name + ": ";
            if (lane.Workers < lane.MinimumWorkers)
                errors[nameof(NGpus)] = name + (lane.MinimumWorkers == 1 ? "At least one GPU worker is required." : $"At least {lane.MinimumWorkers} GPU workers are required.");
            if (lane.ProcessesPerWorker < 1) errors[nameof(PerDevice)] = name + "At least one process per GPU is required.";
        }
        return errors;
    }

    public override void Stage()
    {
        // The coordinator has drained the prior attempt before staging this one. Pending work
        // belongs to that attempt, while metadata, saved state and exports belong to the session.
        string tasks = Identity.QueueDirectory;
        // Unless another manager still holds a lane's queue (its own session object on this folder, as when the space was
        // attached twice): deleting the queue under it would lose its work and let two managers share the folder.
        foreach (var lane in WorkerLanes)
        {
            string queueLock = Path.Combine(QueueDirectory(lane), "pool.lock");
            if (File.Exists(queueLock))
                try { using (File.Open(queueLock, FileMode.Open, FileAccess.Write, FileShare.None)) { } }
                catch (IOException ex) when (ex is not FileNotFoundException) { throw new InvalidOperationException($"Another {TypeName} session is processing in this job's folder.", ex); }
        }
        // Moved aside, then deleted: the one rename of the folder that holds every lane's queue revokes every claim of the
        // old attempt's workers, including any still running untracked, so they record nothing in the new queues; and a
        // worker recreating its folder meanwhile cannot make the delete fail. A tree that cannot be deleted now is tried
        // again by the next Stage.
        if (Directory.Exists(tasks)) Directory.Move(tasks, tasks + ".old-" + Guid.NewGuid().ToString("N"));
        foreach (var lane in WorkerLanes) Directory.CreateDirectory(QueueDirectory(lane));
        foreach (string old in Directory.EnumerateDirectories(DirectoryPath, "tasks.old-*").ToArray())
            try { Directory.Delete(old, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var lane in WorkerLanes) Directory.CreateDirectory(LogDirectory(lane));
    }

    public void RunLocal(CancellationToken token) => throw new InvalidOperationException(
        $"{TypeName} sessions must run through DataManager's shared session manager.");

    // What DataManager's lifecycle commands do that depends on the session's type, so they need not know it.

    /// <summary>Leases this job's session from the manager for its type, made with the job's settings if it is new.</summary>
    internal abstract ILiveSessionLease<ILiveSession> AcquireSession(DataManager dataManager);
    /// <summary>Gives <paramref name="session"/> the job's settings without saving it, as applied by <paramref name="appliedBy"/>; DataManager saves it once out of its lock.</summary>
    internal abstract void ApplySettings(ILiveSession session, string appliedBy);
    /// <summary>Takes back the settings <paramref name="session"/> made of the job's.</summary>
    internal abstract void KeepSettings(ILiveSession session);
    /// <summary>Lets <paramref name="session"/> follow how many worker processes each lane has (<see cref="WorkerProcesses"/>).</summary>
    internal abstract void FollowWorkers(ILiveSession session);
    /// <summary>Runs <paramref name="session"/> with the job's settings until it stops; it reads the space through <paramref name="dataManager"/>.</summary>
    internal abstract Task RunSessionAsync(DataManager dataManager, ILiveSession session, CancellationToken token);
    /// <summary>
    /// Takes the job's session out of memory before its folder is cleared or deleted, saving its state file, and keeps it
    /// from loading again until the returned handle is disposed, once the folder is done with.
    /// </summary>
    internal abstract IDisposable BeginSessionRemoval(DataManager dataManager);
}

/// <summary>
/// One worker lane of a live session: <paramref name="Workers"/> GPU workers on cluster queue <paramref name="QueueId"/>,
/// each running <paramref name="ProcessesPerWorker"/> WarpWorker2 processes on the lane's task queue, the folder
/// <paramref name="Folder"/> under the job's <c>tasks</c> ("" is <c>tasks</c> itself), and writing task logs to the same
/// folder under <c>logs</c>.
/// </summary>
public sealed record LiveSessionLane(string Name, string Folder, int QueueId, int Workers, int MinimumWorkers,
    int ProcessesPerWorker, int MemoryPerProcessGb, int GpuMemoryGb);
