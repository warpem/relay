using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.UIFields;
using Refund.Utils;

namespace Refund.Jobs;

[GenerateReadOnly]
public abstract class WarpToolsJobGpu : WarpToolsJob, IPooledJob, IPoolStatus
{
    /// <summary>
    /// True when this job runs as a pool Manager — a CPU-only orchestrator that populates the
    /// task queue and maintains the worker fleet. Enabled by the <see cref="UseWorkerPool"/> toggle
    /// (mirrors the RELION pool jobs). The pooled workers carry the GPUs, so the Manager's own cluster
    /// submission must NOT request GPUs or per-worker-scaled resources.
    /// </summary>
    public bool IsPooled => UseWorkerPool;

    public override int GpuCount => IsPooled ? 0 : NGpus;

    public override int GpuMemoryGb => IsPooled ? 0 : base.GpuMemoryGb;

    public override JobQueueType QueueType => JobQueueType.GPU;

    public override int CoreCount => IsPooled ? ManagerCoreCount : (NGpus * PerDevice) * CoresPerWorker;

    /// <summary>
    /// CPU cores requested for each worker process, in a job's own allocation and in each pool worker's. Jobs that
    /// decode movies on the CPU while the GPU waits ask for more.
    /// </summary>
    protected virtual int CoresPerWorker => 2;

    public override int MemoryGb => IsPooled ? ManagerMemoryGb : (NGpus * PerDevice) * MemoryPerWorker;

    /// <summary>CPU cores requested for the pool Manager orchestrator process (does no GPU work).</summary>
    protected virtual int ManagerCoreCount => 4;

    /// <summary>System memory (GB) requested for the pool Manager orchestrator process.</summary>
    protected virtual int ManagerMemoryGb => 16;

    [UiFieldGroup("Resources", 999)]
    [UiInt("", "Number of GPUs",
           helpText: "Number of GPUs to request for this job. When the worker pool is enabled, this is " +
                     "the number of parallel GPU workers maintained in the pool (one worker per GPU).",
           min: 1)]
    [RelayProperty]
    public virtual int NGpus { get; set; } = 1;

    [UiInt("perdevice", "Workers per GPU",
           helpText: "Number of workers to use per GPU. Higher values may improve GPU utilization, " +
                     "but will also increase GPU memory consumption.",
           min: 1)]
    [RelayProperty]
    public virtual int PerDevice { get; set; } = 2;

    [UiFieldGroup("Resources", 999)]
    [UiBool("", "Use worker pool",
            helpText: "Maintain a fleet of GPU worker cluster jobs that pull tasks from this job " +
                      "instead of running everything in one job; this job itself becomes a CPU-only " +
                      "manager. Select the worker pool's cluster queue below.")]
    [RelayProperty]
    public bool UseWorkerPool { get; set; } = false;

    [UiQueue("Pool Queue",
             helpText: "Cluster queue on which to maintain the GPU worker fleet.",
             ConditionalOnField = nameof(UseWorkerPool),
             ConditionalOnValue = true,
             IncludeLocal = false)]
    [RelayProperty]
    public int PoolQueueId { get; set; } = -1;

    /// <summary>
    /// Number of alive pool workers (present and non-terminal: running + pending) at last daemon
    /// tick. Updated by QueueRepository.
    /// </summary>
    [RelayProperty]
    [Clearable]
    public int PoolWorkersAlive { get; set; }

    /// <summary>
    /// Number of pool workers the scheduler reports as actually running (a subset of
    /// <see cref="PoolWorkersAlive"/>; the rest are pending) at last daemon tick. Updated by
    /// QueueRepository.
    /// </summary>
    [RelayProperty]
    [Clearable]
    public int PoolWorkersRunning { get; set; }

    /// <summary>Total worker submissions since this job started. Updated by QueueRepository.</summary>
    [RelayProperty]
    [Clearable]
    public int PoolWorkersSubmitted { get; set; }

    /// <summary>
    /// Gets the modules that this job can utilize if available.
    /// Includes the base supported modules plus "warp".
    /// </summary>
    public override string[] SupportedModules => base.SupportedModules.Concat(["gpu"]).ToArray();

    /// <summary>
    /// Gets the modules that must be available for this job to run.
    /// A pool Manager is a CPU-only orchestrator, so it requires the "cpu" module (CPU
    /// partition/queue directives); a non-pooled/local job does its own GPU work and requires
    /// "gpu". Mirrors the GPU/CPU module toggle used by the RELION refinement jobs.
    /// </summary>
    public override string[] RequiredModules =>
        base.RequiredModules.Concat(IsPooled ? ["cpu"] : ["gpu"]).ToArray();

    public override Dictionary<string, string> ComposeCommandArguments()
    {
        var result = base.ComposeCommandArguments();
        if (IsPooled)
            result["external_provisioner"] = "";
        return result;
    }

    /// <summary>
    /// Target number of pool workers. Derived from <see cref="NGpus"/> — each pool worker is
    /// one GPU, so the worker count equals the requested GPU count (no separate pool-size field).
    /// Public (not just an explicit interface member) so the generated read-only wrapper exposes
    /// it, letting the UI reference the pool abstraction rather than a GPU-specific field.
    /// </summary>
    public int PoolSize => NGpus;

    IReadOnlyList<WorkerGroupDefinition> IPooledJob.WorkerGroups => DeclareWorkerGroups();

    /// <summary>
    /// The job's worker groups. By default one pool of <see cref="PoolSize"/> workers on <see cref="PoolQueueId"/>, each
    /// running <see cref="PerDevice"/> WarpWorker2 processes on the job's <c>tasks</c> queue.
    /// </summary>
    // The stored [UiQueue] value persists across toggles, so the pool exists only while UseWorkerPool is on.
    protected virtual IReadOnlyList<WorkerGroupDefinition> DeclareWorkerGroups() => WorkerGroupDefinition.SinglePool(
        UseWorkerPool, PoolQueueId, PoolSize, WorkerRequiredModules,
        () => ComposeWorkerCommand(Path.Combine(DirectoryPath, "tasks"), Path.Combine(DirectoryPath, "logs"), PerDevice),
        workerLogDir => GetWorkerResourceValues(workerLogDir, PerDevice, MemoryPerWorker, WorkerGpuMemoryGb));

    /// <summary>The GPU memory (GB) a worker's one GPU must have, shared by its processes.</summary>
    protected int WorkerGpuMemoryGb => base.GpuMemoryGb;

    // Build the worker's template variables from the Manager's own GetResourceValues so the two
    // can never drift: the worker inherits every variable the template expects (and any future
    // additions), then overrides only the worker-specific profile. Execution adds the worker's job name.
    /// <summary>The template variables of one worker running <paramref name="processes"/> WarpWorker2 processes on one GPU.</summary>
    protected Dictionary<string, string> GetWorkerResourceValues(string workerLogDir, int processes, int memoryPerProcessGb, int gpuMemoryGb)
    {
        var values = GetResourceValues();
        values["n_processes"]   = "1";                              // one SLURM task; the worker processes run within it
        values["n_cores"]       = (processes * CoresPerWorker).ToString();
        values["memory_gb"]     = (processes * memoryPerProcessGb).ToString();
        values["n_gpus"]        = "1";                              // one cluster job == one GPU
        values["gpu_memory_gb"] = gpuMemoryGb.ToString();           // shared by the worker's processes
        values["std_out"]       = Path.Combine(workerLogDir, "%j.out");
        values["std_err"]       = Path.Combine(workerLogDir, "%j.err");
        return values;
    }

    // A worker runs the actual per-item GPU work, so it needs this job's full tool-module set
    // (e.g. "imod" for Etomo, "aretomo2" for AreTomo) — but on a GPU node, not the CPU partition
    // the pooled Manager runs on. Start from this job's RequiredModules (which carries the leaf
    // job's tool modules) and swap the Manager's "cpu" toggle for the worker's "gpu". Using
    // base.RequiredModules here would silently drop those tool modules and break the worker.
    protected string[] WorkerRequiredModules =>
        RequiredModules.Where(m => m != "cpu").Concat(["gpu"]).Distinct().ToArray();

    // Mirror the Manager's regular script: cd to RunDirectory first so the worker executes from
    // the same working directory (where the job's relative paths, e.g. processing.settings, resolve).
    // WarpWorker2 CLI: --queue-dir is the shared task queue the Manager populates (<output>/tasks),
    // --device is the GPU id (0: the worker's one GPU), --log-dir is for per-item <task_id>.log files.
    // The Manager creates and expects those at <output>/logs (DistributedOptions), so point --log-dir there — NOT at
    // WarpWorker2's <queue-dir>/logs default — so worker and Manager agree. (<output> == DirectoryPath.)
    //
    // One pool worker is a single-GPU cluster job, but the user's "workers per GPU" setting asks for
    // that many WarpWorker2 processes sharing the GPU — same as the non-pooled job runs PerDevice
    // processes per GPU. Launch them in the background and wait for all to exit,
    // relaunching one that exits with an error (see JobTools.ComposeBackgroundAndWait). Exit codes that
    // would only repeat stay down, so the error reaches the scheduler at once: 3 (its GPU is unusable),
    // 2 (bad arguments), 126/127 (WarpWorker2 not executable or not found).
    //
    // --persistent keeps each worker polling when the queue momentarily empties instead of exiting.
    // Without it, workers quit as soon as pending/ drains (e.g. between the Manager's task batches or
    // just before it finalizes), the pool's deficit reconciliation sees them gone, and it respawns a
    // fresh fleet that has nothing left to do. Workers still terminate on Manager heartbeat stall and
    // are cancelled wholesale when the pool dissolves, so --persistent doesn't leak them.
    //
    // WarpWorker2 disentangles concurrent workers itself: ClaimOne() is an atomic claim and per-item
    // logs are keyed by task id, so processes never double-claim or clobber each other. Worker ids
    // default to local-<pid>-gpu<device> (unique per process on a host) — but the whole pool shares
    // one queue-dir across many hosts where PIDs can repeat, so we pass an explicit, globally unique
    // id: <hostname>-<script pid>-<device>-<index>. ($$ and $(hostname) are expanded by the compute
    // node's shell at run time; the template engine only substitutes {{...}} tokens.)
    /// <summary>The script of one worker: <paramref name="processes"/> WarpWorker2 processes on the queue in <paramref name="queueDir"/>.</summary>
    protected string ComposeWorkerCommand(string queueDir, string logDir, int processes)
    {
        const int device = 0;
        var workers = Enumerable.Range(0, processes).Select(i =>
            $"WarpWorker2 --queue-dir {QuoteShellPath(queueDir)} --device {device} --log-dir {QuoteShellPath(logDir)} " +
            $"--persistent --worker-id \"$(hostname)-$$-{device}-{i}{JobTools.RelaunchSuffix}\"").ToList();
        return string.Join("\n", JobTools.ComposeBackgroundAndWait(workers, WorkerRelaunches, FinalWorkerExitCodes)
            .Prepend($"cd {QuoteShellPath(RunDirectory)}"));
    }
    internal const int WorkerRelaunches = 5;
    internal static readonly int[] FinalWorkerExitCodes = [2, 3, 126, 127];
    private static string QuoteShellPath(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

}
