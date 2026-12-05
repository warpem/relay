namespace Refund.JobExecution;

/// <summary>
/// The single mutable authority for execution attempts. This class is deliberately synchronous:
/// callers serialize access to it, reconcile and persist its state, then execute planned effects
/// outside the coordinator. No backend code runs here.
/// </summary>
public sealed class ExecutionCoordinator
{
    internal static readonly TimeSpan UnconfirmedWorkerRetryDelay = TimeSpan.FromMinutes(2);
    // A worker that ran this long did useful work: its end is routine turnover, not a failure.
    internal static readonly TimeSpan HealthyWorkerLifetime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MaxReplacementBackoff = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ReplacementBackoffBase = TimeSpan.FromSeconds(15);
    // Marks the health detail the worker pool sets, so it never replaces (or clears) the manager's own.
    private const string PoolWarningPrefix = "Worker pool: ";
    // Recognize warnings persisted by versions that treated worker uncertainty as parent failure.
    private const string LegacyUntraceableWorkerDetail =
        "A worker submission has an unknown outcome and no scheduler receipt; " +
        "Relay cannot prove that all worker processes stopped.";

    private readonly Dictionary<int, ExecutionQueuePolicy> _queues;
    private readonly Dictionary<Guid, ExecutionAttempt> _attempts = new();
    private readonly Dictionary<JobAddress, Guid> _currentAttempts = new();
    private readonly TimeProvider _timeProvider;
    private long _nextSequence;

    public ExecutionCoordinator(IEnumerable<ExecutionQueuePolicy> queues, TimeProvider timeProvider = null)
    {
        _queues = queues.ToDictionary(queue => queue.QueueId);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyCollection<ExecutionAttempt> Attempts => _attempts.Values;

    public void UpsertQueue(ExecutionQueuePolicy queue)
    {
        _queues[queue.QueueId] = queue;
    }

    public void RemoveQueue(int queueId)
    {
        if (_attempts.Values.Any(attempt => attempt.QueueId == queueId && !attempt.IsTerminal))
            throw new InvalidOperationException($"Queue {queueId} still has active attempts.");

        _queues.Remove(queueId);
    }

    public ExecutionCoordinatorSnapshot CreateSnapshot() => new(
        _nextSequence,
        _attempts.Values
            .OrderBy(attempt => attempt.CreatedAt)
            .Select(attempt => attempt.CreateSnapshot())
            .ToArray());

    public void Restore(ExecutionCoordinatorSnapshot snapshot)
    {
        if (_attempts.Count > 0)
            throw new InvalidOperationException("Execution state can only be restored into an empty coordinator.");

        _nextSequence = snapshot.NextSequence;

        foreach (var attemptSnapshot in snapshot.Attempts ?? Array.Empty<ExecutionAttemptSnapshot>())
        {
            if (!_queues.ContainsKey(attemptSnapshot.QueueId))
                _queues.Add(attemptSnapshot.QueueId, new ExecutionQueuePolicy(
                    attemptSnapshot.QueueId,
                    attemptSnapshot.BackendKind,
                    null,
                    attemptSnapshot.BackendConfiguration));

            var attempt = new ExecutionAttempt(attemptSnapshot);
            _attempts.Add(attempt.Id, attempt);

            if (!attempt.IsTerminal)
            {
                if (_currentAttempts.ContainsKey(attempt.Job))
                    throw new InvalidOperationException($"Job {attempt.Job} has multiple active attempts in the snapshot.");

                _currentAttempts.Add(attempt.Job, attempt.Id);
            }
        }

        long highestSequence = _attempts.Values
            .Where(attempt => attempt.EnqueueSequence.HasValue)
            .Select(attempt => attempt.EnqueueSequence.Value)
            .DefaultIfEmpty(0)
            .Max();
        _nextSequence = Math.Max(_nextSequence, highestSequence);
    }

    public ExecutionAttempt CurrentAttempt(JobAddress job)
    {
        return _currentAttempts.TryGetValue(job, out var attemptId)
            ? _attempts[attemptId]
            : null;
    }

    public void ForgetTerminalAttempts(IEnumerable<Guid> attemptIds)
    {
        foreach (var attemptId in attemptIds.Distinct())
        {
            if (!_attempts.TryGetValue(attemptId, out var attempt))
                continue;
            if (!attempt.IsTerminal)
                throw new InvalidOperationException(
                    $"Attempt {attemptId} cannot be forgotten before it becomes terminal.");

            _attempts.Remove(attemptId);
            if (_currentAttempts.TryGetValue(attempt.Job, out var currentId) &&
                currentId == attemptId)
                _currentAttempts.Remove(attempt.Job);
        }
    }

    public ExecutionAttempt RequestRun(
        JobAddress job,
        int queueId,
        ResourceVector resourceRequest,
        bool dependenciesReady,
        IReadOnlyList<WorkerGroupRequest> workerGroups = null)
    {
        if (!_queues.TryGetValue(queueId, out var queue))
            throw new InvalidOperationException($"Queue {queueId} does not exist.");

        if (!resourceRequest.IsValid)
            throw new InvalidOperationException("Resource requests cannot contain negative values.");

        var requests = workerGroups ?? Array.Empty<WorkerGroupRequest>();
        var workerQueues = WorkerQueues(requests);

        EnsureJobHasNoAttempt(job);

        var phase = dependenciesReady
            ? ExecutionPhase.Preparing
            : ExecutionPhase.WaitingForDependencies;
        var attempt = new ExecutionAttempt(
            Guid.NewGuid(), job, queueId, queue.BackendKind,
            queue.BackendConfiguration,
            ExecutionPurpose.Run,
            resourceRequest,
            requests.Zip(workerQueues, (request, workerQueue) =>
                new WorkerGroupState(request, workerQueue.BackendConfiguration)).ToArray(),
            phase, Now());

        _attempts.Add(attempt.Id, attempt);
        _currentAttempts[job] = attempt.Id;

        if (dependenciesReady)
            AssignSequence(attempt);
        return attempt;
    }

    // Checks the groups a run asks for and returns each group's worker queue. Names become part of worker script file
    // names and scheduler job names, so they are limited to letters, digits, '-' and '_', and differ beyond case.
    private ExecutionQueuePolicy[] WorkerQueues(IReadOnlyList<WorkerGroupRequest> requests)
    {
        if (requests.Any(request => string.IsNullOrEmpty(request.Name) ||
                                    !request.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidOperationException(
                "Worker group names must be non-empty and contain only letters, digits, '-' and '_'.");
        if (requests.Select(request => request.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
            requests.Count)
            throw new InvalidOperationException("Worker group names must differ beyond letter case.");
        if (requests.Count > 0 && requests[0].MinimumSize < 1)
            throw new InvalidOperationException("The first worker group needs a minimum of at least one worker.");

        return requests.Select(request =>
            _queues.TryGetValue(request.QueueId, out var workerQueue) &&
            workerQueue.BackendKind == ExecutionBackendKind.ExternalScheduler
                ? workerQueue
                : throw new InvalidOperationException("Worker groups require an external scheduler queue.")).ToArray();
    }

    public ExecutionAttempt RequestFinalization(
        JobAddress job,
        int queueId)
    {
        if (!_queues.TryGetValue(queueId, out var queue))
            throw new InvalidOperationException($"Queue {queueId} does not exist.");

        EnsureJobHasNoAttempt(job);

        var attempt = new ExecutionAttempt(
            Guid.NewGuid(), job, queueId, queue.BackendKind,
            queue.BackendConfiguration, ExecutionPurpose.FinalizeOnly,
            ResourceVector.None, Array.Empty<WorkerGroupState>(), ExecutionPhase.Finalizing, Now())
        {
            PendingOutcome = ExecutionOutcome.Succeeded
        };

        _attempts.Add(attempt.Id, attempt);
        _currentAttempts[job] = attempt.Id;
        return attempt;
    }

    public void DependenciesSatisfied(Guid attemptId)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase != ExecutionPhase.WaitingForDependencies)
            return;

        AssignSequence(attempt);
        attempt.TransitionTo(ExecutionPhase.Preparing, Now());
    }

    private void EnsureJobHasNoAttempt(JobAddress job)
    {
        if (_attempts.Values.Any(attempt => attempt.Job == job))
            throw new InvalidOperationException($"Job {job} already has an execution attempt.");
    }

    public void DependencyCheckFailed(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase != ExecutionPhase.WaitingForDependencies)
            return;

        attempt.TransitionTo(ExecutionPhase.Failed, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    public void PreparationCompleted(Guid attemptId)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Preparing or ExecutionPhase.Cancelling))
            return;

        if (attempt.Phase == ExecutionPhase.Cancelling)
        {
            attempt.TransitionTo(ExecutionPhase.Canceled, Now());
            _currentAttempts.Remove(attempt.Job);
            return;
        }

        foreach (var group in attempt.WorkerGroups)
            group.Prepared = true;
        attempt.TransitionTo(ExecutionPhase.Queued, Now());
    }

    public void PreparationFailed(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Preparing or ExecutionPhase.Cancelling))
            return;

        var terminal = attempt.Phase == ExecutionPhase.Cancelling
            ? ExecutionPhase.Canceled
            : ExecutionPhase.Failed;
        attempt.TransitionTo(terminal, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    public void StartCompleted(
        Guid attemptId,
        BackendReceipt receipt,
        bool isRunning)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Starting or ExecutionPhase.Cancelling))
            return;

        attempt.Receipt = receipt ?? throw new ArgumentNullException(nameof(receipt));
        attempt.Health = ExecutionHealth.Healthy;
        attempt.HealthDetail = null;

        if (attempt.Phase == ExecutionPhase.Cancelling)
            return;

        if (attempt.BackendKind == ExecutionBackendKind.Managed)
        {
            if (isRunning)
                throw new InvalidOperationException("An already-running backend cannot require activation.");
            return;
        }

        attempt.TransitionTo(isRunning ? ExecutionPhase.Running : ExecutionPhase.Pending, Now());
    }

    public void ActivationCompleted(Guid attemptId)
    {
        if (!TryGetCurrent(attemptId, out var attempt) || attempt.Receipt == null)
            return;

        if (attempt.Phase == ExecutionPhase.Cancelling)
            return;
        if (attempt.Phase != ExecutionPhase.Starting)
            return;

        attempt.TransitionTo(ExecutionPhase.Running, Now());
    }

    public void ActivationFailed(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Starting or ExecutionPhase.Cancelling))
            return;

        Release(attempt);
        var terminal = attempt.Phase == ExecutionPhase.Cancelling
            ? ExecutionPhase.Canceled
            : ExecutionPhase.Failed;
        attempt.TransitionTo(terminal, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    public void ActivationIndeterminate(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Starting or ExecutionPhase.Cancelling))
            return;

        attempt.PendingOutcome = attempt.Phase == ExecutionPhase.Cancelling
            ? ExecutionOutcome.Canceled
            : ExecutionOutcome.Failed;
        attempt.Health = ExecutionHealth.Indeterminate;
        attempt.HealthDetail = detail;
        attempt.TransitionTo(ExecutionPhase.Cancelling, Now(), detail);
    }

    public void StartFailed(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Starting or ExecutionPhase.Cancelling))
            return;

        Release(attempt);
        var terminal = attempt.Phase == ExecutionPhase.Cancelling
            ? ExecutionPhase.Canceled
            : ExecutionPhase.Failed;
        attempt.TransitionTo(terminal, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    public void StartIndeterminate(Guid attemptId, string detail)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase is not (ExecutionPhase.Starting or ExecutionPhase.Cancelling))
            return;

        Release(attempt);
        attempt.Health = ExecutionHealth.Indeterminate;
        attempt.HealthDetail = detail;
        attempt.TransitionTo(ExecutionPhase.Interrupted, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    public void Observe(Guid attemptId, BackendObservation observation)
    {
        if (!TryGetCurrent(attemptId, out var attempt) || attempt.IsTerminal)
            return;

        switch (observation.Kind)
        {
            case BackendObservationKind.AbsentFromActiveView:
            case BackendObservationKind.Unreachable:
            case BackendObservationKind.Unparseable:
            case BackendObservationKind.Indeterminate:
                attempt.Health = ExecutionHealth.Indeterminate;
                attempt.HealthDetail = observation.Detail;
                return;

            case BackendObservationKind.Pending:
                MarkObservationHealthy(attempt);
                if (attempt.Phase == ExecutionPhase.Starting)
                    attempt.TransitionTo(ExecutionPhase.Pending, Now());
                return;

            case BackendObservationKind.Running:
                MarkObservationHealthy(attempt);
                bool enteredRunning = attempt.Phase is ExecutionPhase.Starting or ExecutionPhase.Pending;
                if (enteredRunning)
                    attempt.TransitionTo(ExecutionPhase.Running, Now());
                return;

            case BackendObservationKind.Succeeded:
                BeginFinalization(attempt, ExecutionOutcome.Succeeded, observation.Detail);
                return;

            case BackendObservationKind.Failed:
                BeginFinalization(attempt, ExecutionOutcome.Failed, observation.Detail);
                return;

            case BackendObservationKind.Canceled:
                BeginFinalization(attempt, ExecutionOutcome.Canceled, observation.Detail);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(observation));
        }
    }

    public void RequestCancel(Guid attemptId)
    {
        if (!TryGetCurrent(attemptId, out var attempt) || attempt.IsTerminal ||
            attempt.Phase is ExecutionPhase.Cancelling or ExecutionPhase.Stopping or ExecutionPhase.Finalizing)
            return;

        if (attempt.Phase is ExecutionPhase.WaitingForDependencies or ExecutionPhase.Queued)
        {
            Release(attempt);
            attempt.TransitionTo(ExecutionPhase.Canceled, Now());
            _currentAttempts.Remove(attempt.Job);
            return;
        }

        attempt.TransitionTo(ExecutionPhase.Cancelling, Now());
    }

    public void CancelCompleted(Guid attemptId, BackendObservation observation)
    {
        if (!TryGetCurrent(attemptId, out var attempt) ||
            attempt.Phase != ExecutionPhase.Cancelling)
            return;

        Observe(attemptId, observation);
        if (attempt.Phase == ExecutionPhase.Cancelling)
            attempt.TransitionTo(ExecutionPhase.Stopping, Now(), observation.Detail);
    }

    public void FinalizationCompleted(Guid attemptId, string failure = null)
    {
        if (!TryGetCurrent(attemptId, out var attempt) || attempt.Phase != ExecutionPhase.Finalizing)
            return;

        var phase = failure != null
            ? ExecutionPhase.Failed
            : attempt.PendingOutcome switch
            {
                ExecutionOutcome.Succeeded => ExecutionPhase.Succeeded,
                ExecutionOutcome.Canceled => ExecutionPhase.Canceled,
                ExecutionOutcome.Interrupted => ExecutionPhase.Interrupted,
                _ => ExecutionPhase.Failed
            };

        string detail = failure ?? (phase is ExecutionPhase.Failed or ExecutionPhase.Interrupted
            ? attempt.HealthDetail ?? attempt.History.LastOrDefault()?.Detail
            : null);
        attempt.TransitionTo(phase, Now(), detail);
        _currentAttempts.Remove(attempt.Job);
    }

    /// <summary>An attempt whose execution ends with this Relay process: local or under its managed host.</summary>
    private static bool OwnerBound(ExecutionAttempt attempt) =>
        !attempt.IsTerminal && attempt.BackendKind != ExecutionBackendKind.ExternalScheduler;

    /// <summary>
    /// As Relay stops: marks the scheduled workers of owner-bound attempts for cancellation and returns the requests
    /// that cancel them, as no one else stops them before the next start. Workers still being submitted are left to
    /// recovery, which also cancels the receipts that are not confirmed cancelled.
    /// </summary>
    public IReadOnlyList<CancelWorkers> CancelOwnerBoundWorkers()
    {
        var requests = new List<CancelWorkers>();
        foreach (var attempt in _attempts.Values.Where(OwnerBound))
        foreach (var group in attempt.WorkerGroups)
        {
            var workers = group.Workers
                .Where(worker => worker.Receipt != null && worker.Phase is WorkerPhase.Pending or WorkerPhase.Running or WorkerPhase.Cancelling)
                .ToArray();
            foreach (var worker in workers)
                worker.Phase = WorkerPhase.Cancelling;
            if (workers.Length > 0)
                requests.Add(new CancelWorkers(attempt.Id, group.Name, workers.Select(worker => worker.Receipt).ToArray()));
        }
        return requests;
    }

    public void InterruptOwnerBoundAttempts()
    {
        var interrupted = _attempts.Values.Where(OwnerBound).ToList();

        foreach (var attempt in interrupted)
        {
            Release(attempt);
            if (attempt.AliveWorkerCount > 0)
            {
                attempt.PendingOutcome = ExecutionOutcome.Interrupted;
                attempt.TransitionTo(ExecutionPhase.Finalizing, Now());
            }
            else
            {
                attempt.TransitionTo(ExecutionPhase.Interrupted, Now());
                _currentAttempts.Remove(attempt.Job);
            }
        }
    }

    private void BeginFinalization(
        ExecutionAttempt attempt,
        ExecutionOutcome observedOutcome,
        string detail)
    {
        if (attempt.Phase is not (ExecutionPhase.Starting
            or ExecutionPhase.Pending
            or ExecutionPhase.Running
            or ExecutionPhase.Cancelling
            or ExecutionPhase.Stopping))
            return;

        var outcome = attempt.PendingOutcome ?? (attempt.Phase is ExecutionPhase.Cancelling or ExecutionPhase.Stopping
            ? ExecutionOutcome.Canceled
            : observedOutcome);
        if (attempt.PendingOutcome == ExecutionOutcome.Failed)
            detail = attempt.History.LastOrDefault(entry => entry.Phase == ExecutionPhase.Cancelling)?.Detail
                     ?? detail;

        // The manager determines the job's outcome. Missing worker receipts affect pool
        // accounting, not the validity of completed results. Known workers still drain below.
        Release(attempt);
        attempt.PendingOutcome = outcome;
        MarkObservationHealthy(attempt);
        attempt.TransitionTo(ExecutionPhase.Finalizing, Now(), detail);
    }

    public void WorkerStarted(
        Guid attemptId,
        string group,
        Guid operationId,
        BackendReceipt receipt,
        bool isRunning)
    {
        if (!TryGetCurrentGroup(attemptId, group, out var attempt, out var workerGroup))
            return;

        var worker = workerGroup.Workers.FirstOrDefault(item => item.OperationId == operationId);
        if (worker is not { Phase: WorkerPhase.Starting or WorkerPhase.Cancelling })
            return;

        worker.Receipt = receipt ?? throw new ArgumentNullException(nameof(receipt));
        if (worker.Phase == WorkerPhase.Cancelling || attempt.Phase == ExecutionPhase.Finalizing)
        {
            worker.Phase = WorkerPhase.Cancelling;
            return;
        }

        worker.Phase = isRunning ? WorkerPhase.Running : WorkerPhase.Pending;
        if (isRunning)
            worker.RunningSince ??= Now();
    }

    public void WorkerStartFailed(
        Guid attemptId,
        string group,
        Guid operationId,
        string detail)
    {
        if (!TryGetCurrentGroup(attemptId, group, out var attempt, out var workerGroup))
            return;

        var worker = workerGroup.Workers.FirstOrDefault(item => item.OperationId == operationId);
        if (worker is not { Phase: WorkerPhase.Starting or WorkerPhase.Cancelling })
            return;

        EndWorker(attempt, workerGroup, worker);
    }

    public void WorkerStartIndeterminate(
        Guid attemptId,
        string group,
        Guid operationId,
        string detail)
    {
        if (!TryGetCurrentGroup(attemptId, group, out var attempt, out var workerGroup))
            return;

        var worker = workerGroup.Workers.FirstOrDefault(item => item.OperationId == operationId);
        if (worker is not { Phase: WorkerPhase.Starting or WorkerPhase.Cancelling })
            return;

        worker.Phase = attempt.Phase == ExecutionPhase.Finalizing
            ? WorkerPhase.Ended
            : WorkerPhase.Indeterminate;
        worker.RetryAfter = Now() + UnconfirmedWorkerRetryDelay;
    }

    // Receipt ids are unique only within one scheduler, so observations are matched within their group.
    public void ObserveWorkers(
        Guid attemptId,
        string group,
        IReadOnlyList<WorkerObservation> observations)
    {
        if (!TryGetCurrentGroup(attemptId, group, out var attempt, out var workerGroup))
            return;

        var byReceipt = observations
            .GroupBy(observation => observation.ReceiptId)
            .ToDictionary(item => item.Key, item => item.Last());

        foreach (var worker in workerGroup.Workers.Where(worker =>
                     worker.Receipt != null && worker.Phase != WorkerPhase.Ended))
        {
            if (!byReceipt.TryGetValue(worker.Receipt.Id, out var observation))
                continue;

            switch (observation.Kind)
            {
                case BackendObservationKind.Pending:
                    if (worker.Phase is WorkerPhase.Starting or WorkerPhase.Pending)
                        worker.Phase = WorkerPhase.Pending;
                    break;
                case BackendObservationKind.Running:
                    if (worker.Phase is WorkerPhase.Starting or WorkerPhase.Pending or WorkerPhase.Running)
                    {
                        worker.Phase = WorkerPhase.Running;
                        worker.RunningSince ??= Now();
                    }
                    break;
                case BackendObservationKind.Succeeded:
                case BackendObservationKind.Failed:
                case BackendObservationKind.Canceled:
                    EndWorker(attempt, workerGroup, worker, observation.Preempted);
                    break;
            }
        }

    }

    public void WorkerCancellationCompleted(
        Guid attemptId,
        string group,
        IReadOnlyList<WorkerObservation> observations)
    {
        if (!TryGetCurrentGroup(attemptId, group, out _, out var workerGroup))
            return;

        ObserveWorkers(attemptId, group, observations);
        var accepted = observations.Select(observation => observation.ReceiptId).ToHashSet();
        foreach (var worker in workerGroup.Workers)
            if (worker.Phase == WorkerPhase.Cancelling &&
                worker.Receipt != null && accepted.Contains(worker.Receipt.Id))
                worker.Phase = WorkerPhase.Stopping;
    }

    public void ResizeWorkerGroup(Guid attemptId, string group, int desiredCount)
    {
        // A target is checked first; without a known group it is held to the first group's minimum of one.
        TryGetCurrentGroup(attemptId, group, out _, out var workerGroup);
        int minimumSize = workerGroup?.MinimumSize ?? 1;
        if (desiredCount < minimumSize)
            throw new InvalidOperationException($"Worker pool size must be at least {minimumSize}.");
        if (!TryGetCurrent(attemptId, out var attempt))
            throw new InvalidOperationException($"Execution attempt {attemptId} is no longer active.");
        if (attempt.Phase != ExecutionPhase.Running)
            throw new InvalidOperationException("Worker pools can only be resized while their job is running.");
        if (workerGroup == null)
            throw new InvalidOperationException(attempt.WorkerGroups.Count == 0
                ? "This job does not have a worker pool."
                : $"This job has no worker group named {group}.");

        // A target above the peak brings submissions for the new workers, as if the attempt had started with them.
        int raise = Math.Max(0, desiredCount - workerGroup.PeakDesiredCount) * workerGroup.SubmissionsPerWorker;
        int remainingSubmissions = workerGroup.RemainingSubmissions + raise;
        int retainedWorkers = workerGroup.Workers.Count(worker => worker.Phase is not (
            WorkerPhase.Ended or WorkerPhase.Cancelling or WorkerPhase.Stopping));
        int maximumSize = retainedWorkers + remainingSubmissions;
        if (desiredCount > workerGroup.DesiredCount && desiredCount > maximumSize)
            throw new InvalidOperationException(
                $"Worker pool size cannot exceed {maximumSize}; this attempt's " +
                $"remaining lifetime submission budget is {remainingSubmissions}.");

        workerGroup.DesiredCount = desiredCount;
        workerGroup.SubmissionLimit += raise;
        workerGroup.PeakDesiredCount = Math.Max(workerGroup.PeakDesiredCount, desiredCount);
    }

    public void Recover()
    {
        foreach (var attempt in _attempts.Values.Where(attempt => !attempt.IsTerminal))
            RecoverReceiptlessWorkers(attempt);

        InterruptOwnerBoundAttempts();

        foreach (var attempt in _attempts.Values.Where(attempt =>
                     !attempt.IsTerminal && attempt.BackendKind == ExecutionBackendKind.ExternalScheduler))
        {
            switch (attempt.Phase)
            {
                case ExecutionPhase.Starting when attempt.Receipt == null:
                    Release(attempt);
                    attempt.Health = ExecutionHealth.Indeterminate;
                    attempt.HealthDetail = "Submission outcome is unknown after restart.";
                    attempt.TransitionTo(
                        ExecutionPhase.Interrupted,
                        Now(),
                        attempt.HealthDetail);
                    _currentAttempts.Remove(attempt.Job);
                    break;
                case ExecutionPhase.Starting:
                    attempt.TransitionTo(ExecutionPhase.Pending, Now());
                    break;
                case ExecutionPhase.Cancelling or ExecutionPhase.Stopping when attempt.Receipt == null:
                    Release(attempt);
                    attempt.Health = ExecutionHealth.Indeterminate;
                    attempt.HealthDetail = "Cancellation could not be resumed without a scheduler receipt.";
                    attempt.TransitionTo(
                        ExecutionPhase.Interrupted,
                        Now(),
                        attempt.HealthDetail);
                    _currentAttempts.Remove(attempt.Job);
                    break;
            }
        }
    }

    public IReadOnlyList<ExecutionEffect> PlanEffects()
    {
        var effects = new List<ExecutionEffect>();

        foreach (var attempt in _attempts.Values.Where(attempt =>
                     !attempt.IsTerminal && attempt.Phase == ExecutionPhase.Running))
            ReconcileWorkers(attempt);
        // The pool's warning describes a running pool; a stopping or ended attempt reports its own outcome.
        foreach (var attempt in _attempts.Values.Where(attempt => attempt.Phase != ExecutionPhase.Running))
            SetPoolWarning(attempt, null);

        foreach (var attempt in _attempts.Values.Where(attempt =>
                     !attempt.IsTerminal && attempt.Phase == ExecutionPhase.Finalizing))
            PrepareFinalization(attempt);

        foreach (var queueId in _queues.Keys)
            ReconcileQueue(queueId);

        foreach (var attempt in _attempts.Values
                     .Where(attempt => !attempt.IsTerminal)
                     .OrderBy(attempt => attempt.EnqueueSequence ?? long.MaxValue)
                     .ThenBy(attempt => attempt.CreatedAt))
        {
            switch (attempt.Phase)
            {
                case ExecutionPhase.Preparing:
                    effects.Add(new PrepareExecution(attempt.Id));
                    break;
                case ExecutionPhase.Starting when attempt.Receipt == null:
                    effects.Add(new StartExecution(attempt.Id, attempt.GpuIndices));
                    break;
                case ExecutionPhase.Starting when
                    attempt.BackendKind == ExecutionBackendKind.Managed:
                    effects.Add(new ActivateExecution(attempt.Id));
                    break;
                case ExecutionPhase.Cancelling when attempt.Receipt != null:
                    effects.Add(new CancelExecution(attempt.Id, attempt.Receipt));
                    break;
                case ExecutionPhase.Finalizing when attempt.AliveWorkerCount == 0:
                    effects.Add(new FinalizeExecution(
                        attempt.Id,
                        attempt.PendingOutcome ?? ExecutionOutcome.Failed));
                    break;
            }

            foreach (var group in attempt.WorkerGroups)
            {
                foreach (var worker in group.Workers.Where(worker =>
                             worker.Receipt == null &&
                             worker.Phase is WorkerPhase.Starting or WorkerPhase.Cancelling))
                    effects.Add(new StartWorker(attempt.Id, group.Name, worker.OperationId));

                var receipts = group.Workers
                    .Where(worker => worker.Phase == WorkerPhase.Cancelling && worker.Receipt != null)
                    .Select(worker => worker.Receipt)
                    .ToArray();
                if (receipts.Length > 0)
                    effects.Add(new CancelWorkers(attempt.Id, group.Name, receipts));
            }
        }

        return effects;
    }

    private void ReconcileWorkers(ExecutionAttempt attempt)
    {
        if (attempt.WorkerGroups.Count == 0 || attempt.WorkerGroups.Any(group => !group.Prepared) ||
            attempt.Phase != ExecutionPhase.Running)
            return;

        // Each group reports its own condition; with several, each part names its group.
        var warnings = attempt.WorkerGroups
            .Select(group => (group.Name, Warning: ReconcileWorkerGroup(attempt, group)))
            .Where(item => item.Warning != null)
            .Select(item => attempt.WorkerGroups.Count == 1 ? item.Warning : $"{item.Name}: {item.Warning}")
            .ToArray();
        SetPoolWarning(attempt, warnings.Length == 0 ? null : string.Join(" ", warnings));
    }

    // Moves one group toward its target and returns what its warning should say, if anything.
    private string ReconcileWorkerGroup(ExecutionAttempt attempt, WorkerGroupState workerGroup)
    {
        // Unknown submissions must not permanently occupy pool capacity. Retire the
        // attempt after a grace period and use a new operation ID for its replacement.
        // A lost receipt can mean an extra worker exists; the submission cap still applies.
        foreach (var worker in workerGroup.Workers.Where(worker => worker.Phase == WorkerPhase.Indeterminate))
        {
            worker.RetryAfter ??= Now() + UnconfirmedWorkerRetryDelay;
            // Usually sbatch exited non-zero or timed out: a failed submission, so it backs off like one.
            if (Now() >= worker.RetryAfter.Value)
                EndWorker(attempt, workerGroup, worker);
        }

        // A worker that started running since the last early end has kept running: replacements work again.
        if (workerGroup.QuickEnds > 0 && workerGroup.Workers.Any(worker => worker.Phase == WorkerPhase.Running &&
                worker.RunningSince is { } since && since >= workerGroup.LastQuickEnd &&
                Now() - since >= HealthyWorkerLifetime))
            ResetBackoff(workerGroup);

        int excess = workerGroup.AliveCount - workerGroup.DesiredCount;
        if (excess > 0)
        {
            int retiring = workerGroup.Workers.Count(worker =>
                worker.Phase is WorkerPhase.Cancelling or WorkerPhase.Stopping);
            foreach (var worker in workerGroup.Workers
                         .Where(worker => worker.Phase is
                             WorkerPhase.Starting or WorkerPhase.Pending or WorkerPhase.Running)
                         .Reverse()
                         .Take(Math.Max(0, excess - retiring)))
            {
                worker.Phase = WorkerPhase.Cancelling;
            }
            return null;
        }

        int deficit = -excess;
        int availableSubmissions = workerGroup.RemainingSubmissions;
        int toStart = Math.Min(Math.Min(deficit, availableSubmissions), 5);
        // While workers keep ending soon after starting (a broken node, module or scheduler), submit one replacement at
        // a time, ever further apart, instead of spending the whole budget in seconds.
        var backoff = ReplacementBackoff(workerGroup.QuickEnds);
        if (backoff > TimeSpan.Zero && toStart > 0)
        {
            toStart = Now() >= (workerGroup.StartAfter ?? DateTimeOffset.MinValue) ? 1 : 0;
            if (toStart > 0)
                workerGroup.StartAfter = Now() + backoff;
        }
        for (int index = 0; index < toStart; index++)
            workerGroup.AddStartingWorker();

        return deficit > 0 && availableSubmissions == 0
            ? $"no worker submissions are left ({workerGroup.TotalSubmissions} made; a worker gives its " +
              $"submission back only after running {HealthyWorkerLifetime.TotalMinutes:0} minutes or being preempted), so " +
              $"{workerGroup.AliveCount} of {workerGroup.DesiredCount} workers remain. Raise the target above " +
              $"{workerGroup.PeakDesiredCount} workers, or restart, to submit more."
            // Shown for as long as the backoff holds, not only between probes.
            : workerGroup.QuickEnds >= 3
                ? $"workers ended soon after starting {workerGroup.QuickEnds} times in a row. Until one keeps running for " +
                  $"{HealthyWorkerLifetime.TotalMinutes:0} minutes, replacements are submitted one at a time, " +
                  $"{(backoff >= TimeSpan.FromMinutes(1) ? $"{backoff.TotalMinutes:0} min" : $"{backoff.TotalSeconds:0} s")} apart."
                : null;
    }

    // Ends a worker and, unless the pool stopped it itself, classifies the end. One that ran long enough, or was
    // preempted, gives its submission back; one that ended soon after starting, or never ran, delays the next
    // replacement exponentially.
    private void EndWorker(
        ExecutionAttempt attempt,
        WorkerGroupState workerGroup,
        WorkerLaunchState worker,
        bool preempted = false)
    {
        var previous = worker.Phase;
        worker.Phase = WorkerPhase.Ended;
        if (attempt.Phase != ExecutionPhase.Running || previous is WorkerPhase.Cancelling or WorkerPhase.Stopping)
            return;

        bool ranLong = Now() - worker.RunningSince >= HealthyWorkerLifetime;
        if (ranLong || preempted)
        {
            workerGroup.RenewedSubmissions++;
            if (ranLong && worker.RunningSince >= workerGroup.LastQuickEnd)
                ResetBackoff(workerGroup);
            return;
        }

        // Workers submitted before the last counted early end that end too (a module failure hitting the whole pool)
        // are the same incident; only replacements that also end early make the loop longer.
        if (workerGroup.QuickEnds > 0 && !(worker.Submission > workerGroup.QuickEndSubmission))
            return;
        workerGroup.QuickEnds++;
        workerGroup.QuickEndSubmission = workerGroup.TotalSubmissions;
        workerGroup.LastQuickEnd = Now();
        workerGroup.StartAfter = Now() + ReplacementBackoff(workerGroup.QuickEnds);
    }

    // The first early end is replaced at once (other schedulers report a preemption as a plain failure); then 15 s,
    // 30 s, ... up to 30 min.
    private static TimeSpan ReplacementBackoff(int quickEnds) => quickEnds <= 1
        ? TimeSpan.Zero
        : TimeSpan.FromTicks(Math.Min(MaxReplacementBackoff.Ticks,
            ReplacementBackoffBase.Ticks << Math.Min(quickEnds - 2, 20)));

    private static void ResetBackoff(WorkerGroupState workerGroup)
    {
        workerGroup.QuickEnds = 0;
        workerGroup.LastQuickEnd = null;
        workerGroup.StartAfter = null;
    }

    private static void SetPoolWarning(ExecutionAttempt attempt, string warning)
    {
        bool current = attempt.HealthDetail?.StartsWith(PoolWarningPrefix, StringComparison.Ordinal) == true;
        if (warning != null && (current || attempt.Health == ExecutionHealth.Healthy))
        {
            attempt.Health = ExecutionHealth.Indeterminate;
            attempt.HealthDetail = PoolWarningPrefix + warning;
        }
        else if (warning == null && current)
            MarkObservationHealthy(attempt);
    }

    private void PrepareFinalization(ExecutionAttempt attempt)
    {
        foreach (var worker in attempt.WorkerGroups
                     .SelectMany(group => group.Workers)
                     .Where(worker => worker.Phase != WorkerPhase.Ended))
        {
            if (worker.Phase is WorkerPhase.Starting)
                worker.Phase = WorkerPhase.Cancelling;
            else if (worker.Phase is WorkerPhase.Indeterminate)
                worker.Phase = WorkerPhase.Ended;
            else if (worker.Phase is WorkerPhase.Pending or WorkerPhase.Running)
                worker.Phase = WorkerPhase.Cancelling;
        }
    }

    private void RecoverReceiptlessWorkers(ExecutionAttempt attempt)
    {
        foreach (var worker in attempt.WorkerGroups.SelectMany(group => group.Workers).Where(worker =>
                     worker.Receipt == null && worker.Phase is WorkerPhase.Starting or WorkerPhase.Cancelling or WorkerPhase.Indeterminate))
        {
            worker.Phase = WorkerPhase.Indeterminate;
            worker.RetryAfter ??= Now() + UnconfirmedWorkerRetryDelay;
        }

        if (attempt.HealthDetail == LegacyUntraceableWorkerDetail)
            MarkObservationHealthy(attempt);
    }

    private void ReconcileQueue(int queueId)
    {
        var queue = _queues[queueId];
        var ordered = _attempts.Values
            .Where(attempt => attempt.QueueId == queueId &&
                              attempt.EnqueueSequence.HasValue &&
                              attempt.Phase is ExecutionPhase.Preparing or ExecutionPhase.Queued)
            .OrderBy(attempt => attempt.EnqueueSequence)
            .ToList();

        bool serializeStarts = queue.BackendKind == ExecutionBackendKind.ExternalScheduler;
        if (serializeStarts && _attempts.Values.Any(attempt =>
                attempt.QueueId == queueId && attempt.Phase == ExecutionPhase.Starting))
            return;

        foreach (var attempt in ordered)
        {
            if (attempt.Phase == ExecutionPhase.Preparing)
                break;

            switch (TryAllocate(attempt, queue))
            {
                case AllocationResult.Busy:
                    return;

                case AllocationResult.Rejected:
                    continue;
            }

            attempt.TransitionTo(ExecutionPhase.Starting, Now());
            if (serializeStarts)
                return;
        }
    }

    private AllocationResult TryAllocate(ExecutionAttempt attempt, ExecutionQueuePolicy queue)
    {
        if (queue.Capacity is not { } capacity)
        {
            attempt.HasAllocation = true;
            return AllocationResult.Allocated;
        }

        if (!attempt.ResourceRequest.FitsWithin(capacity))
        {
            attempt.TransitionTo(
                ExecutionPhase.Failed,
                Now(),
                $"The request {attempt.ResourceRequest} exceeds queue capacity {capacity}.");
            _currentAttempts.Remove(attempt.Job);
            return AllocationResult.Rejected;
        }

        var allocatedAttempts = _attempts.Values.Where(other =>
            other.QueueId == queue.QueueId &&
            other.Id != attempt.Id &&
            other.HasAllocation);

        var used = ResourceVector.None;
        var usedGpus = new HashSet<int>();
        foreach (var allocated in allocatedAttempts)
        {
            used += allocated.ResourceRequest;
            usedGpus.UnionWith(allocated.GpuIndices);
        }

        var available = capacity - used;
        if (!attempt.ResourceRequest.FitsWithin(available))
            return AllocationResult.Busy;

        attempt.GpuIndices = Enumerable.Range(0, capacity.Gpus)
            .Where(index => !usedGpus.Contains(index))
            .Take(attempt.ResourceRequest.Gpus)
            .ToArray();
        attempt.HasAllocation = true;
        return AllocationResult.Allocated;
    }

    private void Release(ExecutionAttempt attempt)
    {
        attempt.HasAllocation = false;
        attempt.GpuIndices = Array.Empty<int>();
    }

    private static void MarkObservationHealthy(ExecutionAttempt attempt)
    {
        attempt.Health = ExecutionHealth.Healthy;
        attempt.HealthDetail = null;
    }

    private bool TryGetCurrent(Guid attemptId, out ExecutionAttempt attempt)
    {
        if (!_attempts.TryGetValue(attemptId, out attempt))
            return false;

        return _currentAttempts.TryGetValue(attempt.Job, out var currentId) && currentId == attemptId;
    }

    // Group names are unique ignoring case, so a caller's name finds its group in any casing.
    private bool TryGetCurrentGroup(
        Guid attemptId,
        string group,
        out ExecutionAttempt attempt,
        out WorkerGroupState workerGroup)
    {
        workerGroup = TryGetCurrent(attemptId, out attempt)
            ? attempt.WorkerGroups.FirstOrDefault(item => string.Equals(item.Name, group, StringComparison.OrdinalIgnoreCase))
            : null;
        return workerGroup != null;
    }

    private void AssignSequence(ExecutionAttempt attempt)
    {
        attempt.EnqueueSequence ??= ++_nextSequence;
    }

    private DateTimeOffset Now() => _timeProvider.GetUtcNow();

    private enum AllocationResult
    {
        Allocated,
        Busy,
        Rejected
    }
}
