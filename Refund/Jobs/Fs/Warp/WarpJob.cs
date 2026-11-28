using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.Warp;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Fs.Warp;

/// <summary>A durable preprocessing session. Each Start owns one normal local execution attempt.</summary>
[GenerateReadOnly]
public class WarpJob : WarpToolsJobGpu, ILocalJob
{
    public const string GuidString = "3ed171b9-d182-47d8-a381-e922a5ec4bf3";
    public override string TypeGuid => GuidString;
    public override string TypeCategory => "Frame-series.Motion & CTF.Warp";
    public override string TypeName => "Warp";
    public override string TypeNameShort => "Warp";
    public override string TypeDescription => "On-the-fly motion correction, CTF estimation, denoising and particle picking";
    // Wide enough for the movie status pie beside the session figures (WarpCardContent).
    public override int2 CardSquareCount { get; set; } = new(4, 1);
    public override Type CardViewType => typeof(WarpCardContent);
    public override JobQueueType QueueType => JobQueueType.Local;
    public override Type ExpandedViewType => typeof(WarpExpandedView);
    public override bool IsResumable => true;

    // A session's processing never ends on its own. It stops when someone stops it (Aborted), when Relay restarts under
    // it (Interrupted) or when an error stops it (Failed); each time the checkpoint keeps its results and Start resumes.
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

    [RelayProperty]
    public WarpSettings Settings { get; set; } = new();

    /// <summary>
    /// Clearing removes the session's results but keeps its filter thresholds, which are configuration like
    /// <see cref="Settings"/>. The session was disposed (and its checkpoint saved) before this runs.
    /// </summary>
    public override void Clear()
    {
        var filters = WarpSession.ReadSavedFilters(DirectoryPath);
        base.Clear();
        if (filters != null) WarpSession.KeepFilters(DirectoryPath, filters);
    }

    public WarpSessionIdentity Identity => new(Space.Project.Id, Space.Id, Id,
        DirectoryPath, Path.Combine(DirectoryPath, "tasks"), Space.RootDirectory);

    public WarpJob()
    {
        UseWorkerPool = true;
        PortsIn = new(new Dictionary<string, PortIn>());
        PortsOut = new(new Dictionary<string, PortOut>());
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (!UseWorkerPool || PoolQueueId <= 0) errors[nameof(PoolQueueId)] = "Select a worker cluster queue.";
        if (NGpus < 1) errors[nameof(NGpus)] = "At least one GPU worker is required.";
        if (PerDevice < 1) errors[nameof(PerDevice)] = "At least one process per GPU is required.";
        if (string.IsNullOrWhiteSpace(Settings.InputPath)) errors[nameof(Settings)] = "Select an input directory.";
        return errors;
    }

    public override void Stage()
    {
        // The coordinator has drained the prior attempt before staging this one. Pending work
        // belongs to that attempt, while metadata, checkpoints and exports belong to the session.
        string tasks = Identity.QueueDirectory;
        // Unless another manager still holds the queue (its own session object on this folder, as when the space was
        // attached twice): deleting the queue under it would lose its work and let two managers share the folder.
        string queueLock = Path.Combine(tasks, "pool.lock");
        if (File.Exists(queueLock))
            try { using (File.Open(queueLock, FileMode.Open, FileAccess.Write, FileShare.None)) { } }
            catch (IOException ex) when (ex is not FileNotFoundException) { throw new InvalidOperationException("Another Warp session is processing in this job's folder.", ex); }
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
        "Warp sessions must run through DataManager's shared session manager.");
}
