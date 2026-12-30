using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.JobExecution;
using Refund.JobQueues;
using Serilog;

namespace Refund.Services.Core.Repositories;

public sealed class QueueRepository
{
    private readonly string _statePath;
    private readonly object _queuesLock = new();
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly ILogger _logger = Log.ForContext<QueueRepository>();
    private readonly Func<Job, Action<Job>, Task> _updateJob;
    private readonly LocalQueue _localQueue = new();
    private readonly List<JobQueue> _clusterQueues = new();
    private readonly ExecutionCoordinator _coordinator;
    private readonly RelayExecutionOperations _operations;
    private readonly ExecutionRuntime _runtime;
    private CancellationTokenSource _daemonCancellation;
    private Task _daemonTask;
    private DataRepository _dataRepository;
    private int _shutdownStarted;

    public QueueRepository(
        string statePath,
        Func<Job, Action<Job>, Task> updateJob,
        Func<Job, CancellationToken, Task> runLocal = null)
    {
        _statePath = statePath;
        _updateJob = updateJob;

        var localPolicy = PolicyFor(_localQueue);
        _coordinator = new ExecutionCoordinator([localPolicy]);
        _operations = new RelayExecutionOperations(
            address => _dataRepository?.FindJob(
                address.ProjectId,
                address.SpaceId,
                address.JobId),
            updateJob, runLocal);
        _runtime = new ExecutionRuntime(
            _coordinator,
            _operations,
            new JsonExecutionStateStore($"{statePath}.executions"),
            ProjectAttemptAsync);

        _localQueue.SetJobsProvider(() => ActiveJobs(_localQueue.Id));
    }

    public JobQueue LocalQueue => _localQueue;

    public ReadOnlyCollection<JobQueue> ClusterQueues
    {
        get
        {
            lock (_queuesLock)
                return _clusterQueues.ToList().AsReadOnly();
        }
    }

    public void LoadQueues(DataRepository dataRepository)
    {
        _dataRepository = dataRepository ?? throw new ArgumentNullException(nameof(dataRepository));
        LoadConfiguration();

        foreach (var queue in ClusterQueues)
            _coordinator.UpsertQueue(PolicyFor(queue));

        _runtime.InitializeAsync().GetAwaiter().GetResult();
        MarkUnownedJobsInterruptedAsync().GetAwaiter().GetResult();
    }

    public async Task<JobQueue> CreateClusterQueueAsync(
        ClusterQueue template = null,
        CancellationToken cancellationToken = default)
    {
        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            var queue = template == null ? new ClusterQueue() : Clone(template);
            lock (_queuesLock)
            {
                ManagedQueueRules.ValidateOnly(_clusterQueues.OfType<ClusterQueue>(), queue);
                queue.Id = _clusterQueues.Select(item => item.Id).DefaultIfEmpty(0).Max() + 1;
                queue.SetJobsProvider(() => ActiveJobs(queue.Id));
                _clusterQueues.Add(queue);
            }

            bool configurationSaved = false;
            try
            {
                SaveConfiguration();
                configurationSaved = true;
                await _runtime.UpsertQueueAsync(PolicyFor(queue), CancellationToken.None);
            }
            catch
            {
                lock (_queuesLock)
                    _clusterQueues.Remove(queue);
                if (configurationSaved)
                    SaveConfiguration();
                throw;
            }

            return queue;
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    public async Task UpdateQueueAsync(
        JobQueue queue,
        Action<JobQueue> updateAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(updateAction);

        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            JsonNode original = queue.ToJson();
            if (queue is ClusterQueue cluster)
            {
                var proposed = Clone(cluster);
                updateAction(proposed);
                proposed.Id = cluster.Id;
                ManagedQueueRules.ValidateChange(
                    cluster,
                    proposed,
                    ClusterQueues.OfType<ClusterQueue>(),
                    IsQueueInUse(cluster.Id));
                cluster.ReadFromJson(proposed.ToJson());
                ManagedQueueRules.DisableDuplicateManagedQueues(
                    ClusterQueues.OfType<ClusterQueue>());
            }
            else
            {
                updateAction(queue);
                queue.Id = _localQueue.Id;
                queue.QueueType = JobQueueType.Local;
            }

            bool configurationSaved = false;
            try
            {
                SaveConfiguration();
                configurationSaved = true;
                await _runtime.UpsertQueueAsync(PolicyFor(queue), CancellationToken.None);
            }
            catch
            {
                queue.ReadFromJson(original);
                ManagedQueueRules.DisableDuplicateManagedQueues(
                    ClusterQueues.OfType<ClusterQueue>());
                if (configurationSaved)
                {
                    SaveConfiguration();
                    await _runtime.UpsertQueueAsync(PolicyFor(queue), CancellationToken.None);
                }
                throw;
            }
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    public async Task DeleteClusterQueueAsync(
        ClusterQueue queue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            ManagedQueueRules.ValidateDelete(
                queue,
                IsQueueInUse(queue.Id));

            int index;
            lock (_queuesLock)
            {
                index = _clusterQueues.IndexOf(queue);
                if (index < 0)
                    throw new InvalidOperationException($"Queue {queue.Id} does not exist.");
                _clusterQueues.RemoveAt(index);
            }

            bool configurationSaved = false;
            try
            {
                SaveConfiguration();
                configurationSaved = true;
                await _runtime.RemoveQueueAsync(queue.Id, CancellationToken.None);
            }
            catch
            {
                lock (_queuesLock)
                    _clusterQueues.Insert(index, queue);
                if (configurationSaved)
                {
                    SaveConfiguration();
                    await _runtime.UpsertQueueAsync(PolicyFor(queue), CancellationToken.None);
                }
                throw;
            }

            ManagedQueueRules.DisableDuplicateManagedQueues(
                ClusterQueues.OfType<ClusterQueue>());
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    public async Task ReorderClusterQueueAsync(
        JobQueue queue,
        int newPosition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            int currentPosition;
            lock (_queuesLock)
            {
                currentPosition = _clusterQueues.IndexOf(queue);
                if (currentPosition < 0)
                    throw new InvalidOperationException($"Queue {queue.Id} does not exist.");
                if (newPosition < 0 || newPosition >= _clusterQueues.Count)
                    throw new ArgumentOutOfRangeException(nameof(newPosition));

                _clusterQueues.RemoveAt(currentPosition);
                _clusterQueues.Insert(newPosition, queue);
            }

            try
            {
                SaveConfiguration();
            }
            catch
            {
                lock (_queuesLock)
                {
                    _clusterQueues.Remove(queue);
                    _clusterQueues.Insert(currentPosition, queue);
                }
                throw;
            }
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    public async Task QueueJobAsync(
        Job job,
        JobQueue queue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(queue);

        await _configurationGate.WaitAsync(cancellationToken);
        try
        {
            var registeredQueue = FindQueue(queue.Id);
            if (!ReferenceEquals(registeredQueue, queue))
                throw new InvalidOperationException($"Queue {queue.Id} is no longer registered.");
            if (queue is ClusterQueue { ManagedDisabledReason: { Length: > 0 } reason })
                throw new InvalidOperationException(reason);
            // Every way of queuing comes through here. A job that controls its own execution (a Warp session) runs in
            // Relay; scheduler preparation would reset the directory it resumes from and submit an empty command.
            if (job.ControlsOwnExecution && queue is not Refund.JobQueues.LocalQueue)
                throw new InvalidOperationException(
                    $"{job.QualifiedName} controls its own execution and runs only on the local queue, not on {queue.QualifiedName}.");
            // A local-only job has no scheduler command: a cluster queue would submit an empty script and report success.
            if (queue is ClusterQueue && job is not IClusterJob)
                throw new InvalidOperationException(
                    $"{job.QualifiedName} runs in Relay and has nothing to submit to a scheduler, so it cannot be queued on {queue.QualifiedName}. Queue it locally.");

            var workerGroups = job is IPooledJob pooled
                ? pooled.WorkerGroups.Select(WorkerGroupRequestFor).ToList()
                : [];

            // Recovery uses this frozen definition. Persist it before the execution intent
            // so a restart cannot combine a new resource request with old job parameters.
            _dataRepository.SaveSpaceImmediately(job.Space);
            await _runtime.RequestRunAsync(
                AddressOf(job),
                queue.Id,
                RequestFor(job, queue),
                job.IsReadyToStage(),
                workerGroups,
                cancellationToken);
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    // The first group's errors read as those of a job's only worker pool; later ones name their group.
    private WorkerGroupRequest WorkerGroupRequestFor(WorkerGroupDefinition group, int index)
    {
        var workerQueue = FindQueue(group.QueueId) as ClusterQueue
            ?? throw new InvalidOperationException(index == 0
                ? $"Worker queue {group.QueueId} does not exist."
                : $"Worker queue {group.QueueId} of worker group {group.Name} does not exist.");
        if (workerQueue.IsManaged)
            throw new InvalidOperationException(index == 0
                ? "Worker pools require an external scheduler queue."
                : $"Worker group {group.Name} requires an external scheduler queue.");

        return new WorkerGroupRequest(
            group.Name,
            workerQueue.Id,
            group.Size,
            group.MinimumSize,
            group.Size * group.SubmissionsPerWorker,
            group.SubmissionsPerWorker);
    }

    public Task CancelJobAsync(
        Job job,
        CancellationToken cancellationToken = default) =>
        _runtime.RequestCancelAsync(AddressOf(job), cancellationToken);

    public Task FinalizeJobAsync(
        Job job,
        CancellationToken cancellationToken = default)
    {
        _dataRepository.SaveSpaceImmediately(job.Space);
        return _runtime.RequestFinalizationAsync(
            AddressOf(job),
            _localQueue.Id,
            cancellationToken);
    }

    public Task ResizeWorkerGroupAsync(
        Job job,
        string group,
        int desiredCount,
        CancellationToken cancellationToken = default) =>
        _runtime.ResizeWorkerGroupAsync(
            AddressOf(job),
            group,
            desiredCount,
            cancellationToken);

    /// <summary>Every execution attempt the runtime holds now, for diagnostics.</summary>
    public IReadOnlyList<ExecutionAttemptSnapshot> ExecutionAttempts => _runtime.Attempts;

    public bool HasExecutionAttempt(Job job) =>
        _runtime.Attempts.Any(attempt => attempt.Job == AddressOf(job));

    /// <summary>
    /// The worker targets of the job's execution attempt by group name, and whether it is running (only then can a group be
    /// resized); null while it has no attempt. Reads the runtime's snapshot only.
    /// </summary>
    public (bool Running, IReadOnlyDictionary<string, int> Targets)? WorkerGroupTargets(Job job) =>
        _runtime.Attempts.FirstOrDefault(attempt => attempt.Job == AddressOf(job)) is { } attempt
            ? (attempt.Phase == ExecutionPhase.Running, attempt.WorkerGroups.ToDictionary(group => group.Name, group => group.DesiredCount, StringComparer.Ordinal))
            : null;

    public bool IsWaitingForDependencies(Job job) =>
        _runtime.Attempts.Any(attempt => attempt.Job == AddressOf(job) &&
                                         attempt.Phase == ExecutionPhase.WaitingForDependencies);

    public JobQueue FindQueue(int id)
    {
        if (id == _localQueue.Id)
            return _localQueue;

        lock (_queuesLock)
            return _clusterQueues.FirstOrDefault(queue => queue.Id == id);
    }

    public void StartDaemon(int milliseconds)
    {
        if (_daemonTask != null)
            throw new InvalidOperationException("The execution daemon is already running.");
        if (milliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));

        _daemonCancellation = new CancellationTokenSource();
        _daemonTask = RunDaemonAsync(
            TimeSpan.FromMilliseconds(milliseconds),
            _daemonCancellation.Token);
    }

    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        if (_daemonCancellation != null)
        {
            _daemonCancellation.Cancel();
            try
            {
                await _daemonTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        await _runtime.ShutdownAsync();
        SaveConfiguration();
    }

    internal static JobStatus StatusFor(ExecutionAttemptSnapshot attempt) =>
        attempt.Phase switch
        {
            ExecutionPhase.WaitingForDependencies or
            ExecutionPhase.Preparing or
            ExecutionPhase.Queued => JobStatus.Waiting,
            ExecutionPhase.Starting or
            ExecutionPhase.Pending => JobStatus.Staging,
            ExecutionPhase.Running => JobStatus.Running,
            ExecutionPhase.Cancelling or
            ExecutionPhase.Stopping => JobStatus.Aborting,
            ExecutionPhase.Finalizing => JobStatus.Finalizing,
            ExecutionPhase.Succeeded => JobStatus.Finished,
            ExecutionPhase.Failed => JobStatus.Failed,
            ExecutionPhase.Canceled => JobStatus.Aborted,
            ExecutionPhase.Interrupted => JobStatus.Interrupted,
            _ => throw new ArgumentOutOfRangeException(nameof(attempt.Phase))
        };

    private async Task ProjectAttemptAsync(ExecutionAttemptSnapshot attempt)
    {
        var job = _dataRepository?.FindJob(
            attempt.Job.ProjectId,
            attempt.Job.SpaceId,
            attempt.Job.JobId);
        if (job == null)
            return;

        JobStatus projectedStatus = StatusFor(attempt);
        string detail = attempt.History.LastOrDefault()?.Detail;
        if (job.Status != projectedStatus && !string.IsNullOrWhiteSpace(detail) &&
            projectedStatus is JobStatus.Failed or JobStatus.Interrupted)
            await job.WriteToErrorLog(detail);

        if (JobProjection.Of(job) != JobProjection.For(job, attempt))
            await _updateJob(job, mutable => ApplyProjection(mutable, attempt));

        if (attempt.Phase.IsTerminal())
            _dataRepository.SaveSpaceImmediately(job.Space);
    }

    internal static bool ApplyProjection(Job job, ExecutionAttemptSnapshot attempt)
    {
        var projection = JobProjection.For(job, attempt);
        if (JobProjection.Of(job) == projection)
            return false;

        job.PoolDesiredSize = projection.PoolDesiredSize;
        job.PoolWorkersStopping = projection.PoolWorkersStopping;
        job.PoolWorkersUnknown = projection.PoolWorkersUnknown;
        job.PoolGroups = projection.PoolGroups;
        job.ExecutionWarning = projection.ExecutionWarning;
        job.QueueId = projection.QueueId;
        job.ClusterJobId = projection.ClusterJobId;
        if (job is IPooledJob pooled)
        {
            pooled.PoolWorkersAlive = projection.PoolWorkersAlive.Value;
            pooled.PoolWorkersRunning = projection.PoolWorkersRunning.Value;
            pooled.PoolWorkersSubmitted = projection.PoolWorkersSubmitted.Value;
        }

        if (job.Status != projection.Status)
        {
            job.Status = projection.Status;
            job.AddEvent(projection.Status.ToEventType(), job.UpdatedBy);
        }
        return true;
    }

    // Everything an attempt writes onto its job. The Pool* worker counters are sums over the attempt's groups and
    // PoolGroups lists each group; the target and the group list are cleared once the attempt ends.
    // PoolWorkersAlive, PoolWorkersRunning and PoolWorkersSubmitted exist only on pooled jobs.
    private sealed record JobProjection(
        JobStatus Status,
        int? PoolDesiredSize,
        int PoolWorkersStopping,
        int PoolWorkersUnknown,
        WorkerGroupStatus[] PoolGroups,
        string ExecutionWarning,
        int? QueueId,
        string ClusterJobId,
        int? PoolWorkersAlive,
        int? PoolWorkersRunning,
        int? PoolWorkersSubmitted)
    {
        public static JobProjection For(Job job, ExecutionAttemptSnapshot attempt)
        {
            var workers = WorkerCounts.For(attempt.WorkerGroups);
            bool active = !attempt.Phase.IsTerminal() && attempt.WorkerGroups.Length > 0;
            bool pooled = job is IPooledJob;
            return new(
                StatusFor(attempt),
                active ? workers.Desired : null,
                workers.Stopping,
                workers.Unknown,
                active ? attempt.WorkerGroups.Select(StatusOf).ToArray() : [],
                attempt.Health == ExecutionHealth.Healthy ? null : attempt.HealthDetail,
                attempt.QueueId,
                attempt.Receipt?.Id,
                pooled ? workers.Alive : null,
                pooled ? workers.Running : null,
                pooled ? workers.Submitted : null);
        }

        public static JobProjection Of(Job job)
        {
            var pooled = job as IPooledJob;
            return new(
                job.Status,
                job.PoolDesiredSize,
                job.PoolWorkersStopping,
                job.PoolWorkersUnknown,
                job.PoolGroups,
                job.ExecutionWarning,
                job.QueueId,
                job.ClusterJobId,
                pooled?.PoolWorkersAlive,
                pooled?.PoolWorkersRunning,
                pooled?.PoolWorkersSubmitted);
        }

        private static WorkerGroupStatus StatusOf(WorkerGroupSnapshot group)
        {
            var workers = WorkerCounts.For(group);
            return new(group.Name, workers.Desired, group.MinimumSize,
                workers.Running, workers.Pending, workers.Stopping, workers.Unknown, workers.Submitted);
        }

        public bool Equals(JobProjection other) =>
            other is not null &&
            Status == other.Status &&
            PoolDesiredSize == other.PoolDesiredSize &&
            PoolWorkersStopping == other.PoolWorkersStopping &&
            PoolWorkersUnknown == other.PoolWorkersUnknown &&
            PoolGroups.AsSpan().SequenceEqual(other.PoolGroups) &&
            ExecutionWarning == other.ExecutionWarning &&
            QueueId == other.QueueId &&
            ClusterJobId == other.ClusterJobId &&
            PoolWorkersAlive == other.PoolWorkersAlive &&
            PoolWorkersRunning == other.PoolWorkersRunning &&
            PoolWorkersSubmitted == other.PoolWorkersSubmitted;

        public override int GetHashCode() => HashCode.Combine(Status, PoolDesiredSize, ExecutionWarning, QueueId);
    }

    private async Task MarkUnownedJobsInterruptedAsync()
    {
        var owned = _runtime.Attempts
            .Select(attempt => attempt.Job)
            .ToHashSet();

        foreach (var project in _dataRepository.Projects)
        foreach (var space in project.Spaces)
        foreach (var job in space.Jobs)
        {
            if (job.Status != JobStatus.Waiting && !job.Status.IsUnsettled() ||
                owned.Contains(AddressOf(job)))
                continue;

            await _updateJob(job, mutable =>
            {
                mutable.Status = JobStatus.Interrupted;
                mutable.AddEvent(EventType.Interrupted);
            });
        }
    }

    private IReadOnlyList<Job> ActiveJobs(int queueId)
    {
        if (_dataRepository == null)
            return Array.Empty<Job>();

        return _runtime.ActiveAttempts(queueId)
            .Select(attempt => _dataRepository.FindJob(
                attempt.Job.ProjectId,
                attempt.Job.SpaceId,
                attempt.Job.JobId))
            .Where(job => job != null)
            .ToArray();
    }

    private bool IsQueueInUse(int queueId) => _runtime.Attempts.Any(attempt =>
        !attempt.Phase.IsTerminal() &&
        (attempt.QueueId == queueId || attempt.WorkerGroups.Any(group => group.QueueId == queueId)));

    private async Task RunDaemonAsync(
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                await _runtime.TickAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Execution daemon tick failed");
            }
        }
    }

    private void LoadConfiguration()
    {
        if (!File.Exists(_statePath))
            return;

        var root = JsonNode.Parse(File.ReadAllText(_statePath)) as JsonObject
            ?? throw new InvalidDataException($"Queue configuration {_statePath} is invalid.");

        if (root["Local"] is JsonNode local)
            _localQueue.ReadFromJson(local);
        _localQueue.Id = -1;
        _localQueue.QueueType = JobQueueType.Local;

        if (root["Cluster"] is JsonArray clusterNodes)
        {
            lock (_queuesLock)
            {
                _clusterQueues.Clear();
                foreach (var node in clusterNodes)
                {
                    if (node == null)
                        continue;
                    var queue = new ClusterQueue();
                    queue.ReadFromJson(node);
                    if (queue.Id == _localQueue.Id ||
                        _clusterQueues.Any(existing => existing.Id == queue.Id))
                        throw new InvalidDataException(
                            $"Queue configuration contains duplicate ID {queue.Id}.");
                    queue.SetJobsProvider(() => ActiveJobs(queue.Id));
                    _clusterQueues.Add(queue);
                }
            }
        }

        foreach (var disabled in ManagedQueueRules.DisableDuplicateManagedQueues(
                     ClusterQueues.OfType<ClusterQueue>()))
            _logger.Error(
                "Queue {QueueId} is disabled: {Reason}",
                disabled.Id,
                disabled.ManagedDisabledReason);
    }

    private void SaveConfiguration()
    {
        JsonNode[] queues;
        lock (_queuesLock)
            queues = _clusterQueues.Select(queue => queue.ToJson()).ToArray();

        var document = new JsonObject
        {
            ["Local"] = _localQueue.ToJson(),
            ["Cluster"] = new JsonArray(queues)
        };
        string json = document.ToJsonString(_jsonOptions);
        string directory = Path.GetDirectoryName(_statePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath =
            $"{_statePath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _statePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static ExecutionQueuePolicy PolicyFor(JobQueue queue)
    {
        if (queue is LocalQueue)
            return new ExecutionQueuePolicy(
                queue.Id,
                ExecutionBackendKind.Local,
                new ResourceVector(Environment.ProcessorCount, int.MaxValue, 0));

        var cluster = (ClusterQueue)queue;
        return new ExecutionQueuePolicy(
            cluster.Id,
            cluster.IsManaged
                ? ExecutionBackendKind.Managed
                : ExecutionBackendKind.ExternalScheduler,
            cluster.IsManaged
                ? new ResourceVector(
                    Math.Max(0, cluster.ManagedCores),
                    Math.Max(0, cluster.ManagedMemoryGb),
                    Math.Max(0, cluster.ManagedGpus))
                : null,
            cluster.ToJson().ToJsonString());
    }

    internal static ResourceVector RequestFor(Job job, JobQueue queue)
    {
        if (queue is LocalQueue)
        {
            if (job.LocalQueueSlotCount < 0)
                throw new InvalidOperationException("Local execution slots cannot be negative.");
            return new ResourceVector(job.LocalQueueSlotCount, 0, 0);
        }

        long cores = Math.Min(
            (long)Math.Max(0, job.ProcessCount) * Math.Max(0, job.CoreCount),
            int.MaxValue);
        return new ResourceVector(
            (int)cores,
            Math.Max(0, job.MemoryGb),
            Math.Max(0, job.GpuCount));
    }

    private static JobAddress AddressOf(Job job) =>
        new(job.Space.Project.Id, job.Space.Id, job.Id);

    private static ClusterQueue Clone(ClusterQueue queue)
    {
        var clone = new ClusterQueue();
        clone.ReadFromJson(queue.ToJson());
        return clone;
    }
}
