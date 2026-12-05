using System.Collections.Concurrent;
using Refund.JobExecution;

namespace Refund.Tests.JobExecution;

public class ExecutionRuntimeTests
{
    private static readonly ExecutionQueuePolicy LocalQueue =
        new(-1, ExecutionBackendKind.Local, new ResourceVector(1, 8, 0));

    [Fact]
    public async Task AdmissionReturnsWhileSynchronousPreparationIsStillBlocked()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new FakeOperations
        {
            OnPrepare = () =>
            {
                started.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        await using var runtime = new ExecutionRuntime(new ExecutionCoordinator([LocalQueue]),
            operations, new RecordingStateStore(), _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        try
        {
            var request = Task.Run(() => runtime.RequestRunAsync(
                new JobAddress(1, 1, 1), -1, ResourceVector.None, true));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var admitted = await request.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.Equal(ExecutionPhase.Preparing, admitted.Phase);
            Assert.Equal(0, operations.StartCalls);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task SynchronousWorkerCompletionsDoNotDispatchStaleStarts()
    {
        var operations = new FakeOperations();
        var workerQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.ExternalScheduler);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, workerQueue]),
            operations,
            new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();

        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, ResourceVector.None, true,
            SinglePool.Request(2, desiredCount: 2, submissionLimit: 2));

        await WaitForPoolAsync(runtime, 2);
        Assert.Equal(2, operations.WorkerStarts.Count);
        Assert.Equal(2, operations.WorkerStarts.Distinct().Count());
    }

    [Fact]
    public async Task UnconfirmedWorkerIsProjectedAndSuccessfulParentUnblocksDependentJob()
    {
        var submission = new TaskCompletionSource<BackendStartResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new JobAddress(1, 1, 1);
        var child = new JobAddress(1, 1, 2);
        var projected = new ConcurrentQueue<ExecutionAttemptSnapshot>();
        var operations = new FakeOperations
        {
            WorkerStartHandler = (_, _) => submission.Task,
            DependenciesReadyHandler = _ => projected.Any(attempt =>
                attempt.Job == parent && attempt.Phase == ExecutionPhase.Succeeded)
        };
        var workerQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.ExternalScheduler);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, workerQueue]), operations, new RecordingStateStore(),
            attempt =>
            {
                projected.Enqueue(attempt);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(parent, -1, ResourceVector.None, true,
            SinglePool.Request(2, 1, 1));
        await runtime.RequestRunAsync(child, -1, ResourceVector.None, false);
        await WaitUntilAsync(() => operations.WorkerStarts.Count == 1);
        await WaitUntilAsync(() => projected.Any(attempt => attempt.Job == parent &&
            attempt.WorkerGroups.SingleOrDefault()?.Workers.Any(worker => worker.Phase == WorkerPhase.Starting) == true));
        projected.Clear();

        submission.SetException(new IndeterminateBackendStartException("submission timed out"));
        await WaitUntilAsync(() => projected.Any(attempt => attempt.Job == parent &&
            attempt.WorkerGroups.SingleOrDefault()?.Workers.Any(worker => worker.Phase == WorkerPhase.Indeterminate) == true));
        Assert.All(projected.Where(attempt => attempt.Job == parent), attempt =>
        {
            Assert.Equal(ExecutionHealth.Healthy, attempt.Health);
            Assert.Null(attempt.HealthDetail);
        });

        operations.ObserveResult = new BackendObservation(BackendObservationKind.Succeeded);
        await runtime.TickAsync();
        await WaitUntilAsync(() => projected.Any(attempt =>
            attempt.Job == parent && attempt.Phase == ExecutionPhase.Succeeded));
        await runtime.TickAsync();
        await WaitUntilAsync(() => operations.PreparedJobs.Contains(child));
        Assert.Single(operations.WorkerStarts);
    }

    [Fact]
    public async Task FurtherWorkerCancellationsDispatchAsSoonAsThePreviousBatchSettles()
    {
        var firstCancellation = new TaskCompletionSource<IReadOnlyList<WorkerObservation>>();
        int calls = 0;
        var operations = new FakeOperations
        {
            WorkerCancellationHandler = (_, receipts) => ++calls == 1
                ? firstCancellation.Task
                : Task.FromResult<IReadOnlyList<WorkerObservation>>(receipts.Select(receipt =>
                    new WorkerObservation(receipt.Id, BackendObservationKind.Indeterminate)).ToArray())
        };
        var workerQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.ExternalScheduler);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, workerQueue]),
            operations,
            new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(
            address, -1, ResourceVector.None, true,
            SinglePool.Request(2, desiredCount: 3, submissionLimit: 3));
        await WaitForPoolAsync(runtime, 3);

        await runtime.ResizeWorkerGroupAsync(address, "Workers", 2);
        await WaitUntilAsync(() => operations.WorkerCancellations.Count == 1);
        var first = Assert.Single(operations.WorkerCancellations);
        await runtime.ResizeWorkerGroupAsync(address, "Workers", 1);
        Assert.Single(operations.WorkerCancellations);
        Assert.Equal(2, Assert.Single(runtime.Attempts).WorkerGroups.Single().Workers.Count(worker =>
            worker.Phase == WorkerPhase.Cancelling));

        firstCancellation.SetResult(first.Select(receipt =>
            new WorkerObservation(receipt.Id, BackendObservationKind.Indeterminate)).ToArray());

        await WaitUntilAsync(() => runtime.Attempts.Single().WorkerGroups.Single().Workers.Count(worker =>
            worker.Phase == WorkerPhase.Stopping) == 2);
        Assert.Equal(2, operations.WorkerCancellations.Count);
        Assert.Equal(2, operations.WorkerCancellations.SelectMany(receipts => receipts).Count());
        Assert.Equal(2, operations.WorkerCancellations.SelectMany(receipts => receipts)
            .Select(receipt => receipt.Id).Distinct().Count());
        Assert.Equal(2, Assert.Single(runtime.Attempts).WorkerGroups.Single().Workers.Count(worker =>
            worker.Phase == WorkerPhase.Stopping));
    }

    [Fact]
    public async Task FailedWorkerCancellationDoesNotImmediatelyRetryAnUnchangedBatch()
    {
        var operations = new FakeOperations
        {
            WorkerCancellationHandler = (_, _) => Task.FromException<IReadOnlyList<WorkerObservation>>(
                new IOException("scheduler unavailable"))
        };
        var workerQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.ExternalScheduler);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, workerQueue]), operations, new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(address, -1, ResourceVector.None, true,
            SinglePool.Request(2, desiredCount: 2, submissionLimit: 2));
        await WaitForPoolAsync(runtime, 2);

        await runtime.ResizeWorkerGroupAsync(address, "Workers", 1);

        await WaitUntilAsync(() => operations.WorkerCancellations.Count == 1);
        Assert.Single(operations.WorkerCancellations);
        Assert.Single(Assert.Single(runtime.Attempts).WorkerGroups.Single().Workers,
            worker => worker.Phase == WorkerPhase.Cancelling);
    }

    [Fact]
    public async Task ResizeImmediatelyCancelsExcessWorkersAndProjectsTargetOnlyChanges()
    {
        var cancellation = new TaskCompletionSource<IReadOnlyList<WorkerObservation>>();
        var operations = new FakeOperations { WorkerCancellationHandler = (_, _) => cancellation.Task };
        var projected = new ConcurrentQueue<ExecutionAttemptSnapshot>();
        var store = new RecordingStateStore();
        var workerQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.ExternalScheduler);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, workerQueue]), operations, store,
            attempt =>
            {
                projected.Enqueue(attempt);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(address, -1, ResourceVector.None, true,
            SinglePool.Request(2, desiredCount: 3, submissionLimit: 6));
        await WaitForPoolAsync(runtime, 3);
        projected.Clear();

        await runtime.ResizeWorkerGroupAsync(address, "Workers", 2);

        await WaitUntilAsync(() => operations.WorkerCancellations.Count == 1);
        var canceled = Assert.Single(Assert.Single(operations.WorkerCancellations));
        var shrunk = Assert.Single(projected);
        Assert.Equal(2, shrunk.WorkerGroups.Single().DesiredCount);
        Assert.Equal(WorkerPhase.Cancelling,
            Assert.Single(shrunk.WorkerGroups.Single().Workers, worker => worker.Receipt.Id == canceled.Id).Phase);
        Assert.Equal(2, Assert.Single(store.Snapshot.Attempts).WorkerGroups.Single().DesiredCount);

        // The worker already being stopped stays alive until terminal evidence arrives.
        // Increasing the target now changes no phase, receipt, or worker counters.
        await runtime.ResizeWorkerGroupAsync(address, "Workers", 3);
        await runtime.ResizeWorkerGroupAsync(address, "Workers", 3);

        Assert.Equal(2, projected.Count);
        var grown = projected.Last();
        Assert.Equal(3, grown.WorkerGroups.Single().DesiredCount);
        Assert.Equal(shrunk.WorkerGroups.Single().Workers, grown.WorkerGroups.Single().Workers);
        Assert.Equal(6, grown.WorkerGroups.Single().SubmissionLimit);
        Assert.Equal(3, grown.WorkerGroups.Single().TotalSubmissions);
        Assert.Equal(3, operations.WorkerStarts.Count);
        cancellation.SetResult([new WorkerObservation(canceled.Id, BackendObservationKind.Indeterminate)]);
    }

    [Fact]
    public async Task ResizeOfAJobWithoutAnActiveAttemptReportsAnError()
    {
        var operations = new FakeOperations();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]), operations, new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ResizeWorkerGroupAsync(new JobAddress(1, 1, 1), "Workers", 2));

        Assert.Contains("no active execution attempt", error.Message);
        Assert.Empty(operations.WorkerStarts);
        Assert.Empty(operations.WorkerCancellations);
    }

    [Fact]
    public async Task AmbiguousActivationKeepsCapacityUntilTheBackendIsKnownStopped()
    {
        var operations = new FakeOperations
        {
            StartResult = new BackendStartResult(new BackendReceipt("runner"), false),
            ActivationException = new IndeterminateBackendStartException("runner cleanup is incomplete"),
            CancelResult = new BackendObservation(BackendObservationKind.Indeterminate)
        };
        var projected = new ConcurrentQueue<ExecutionAttemptSnapshot>();
        var queue = LocalQueue with { BackendKind = ExecutionBackendKind.Managed };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([queue]), operations, new RecordingStateStore(),
            attempt =>
            {
                projected.Enqueue(attempt);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();

        var first = await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true);
        var second = await runtime.RequestRunAsync(
            new JobAddress(1, 1, 2), -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => runtime.Attempts.Any(attempt =>
            attempt.Id == first.Id && attempt.Phase == ExecutionPhase.Stopping));
        await WaitUntilAsync(() => runtime.Attempts.Any(attempt =>
            attempt.Id == second.Id && attempt.Phase == ExecutionPhase.Queued));
        first = runtime.Attempts.Single(attempt => attempt.Id == first.Id);
        second = runtime.Attempts.Single(attempt => attempt.Id == second.Id);
        Assert.Equal(ExecutionPhase.Stopping, first.Phase);
        Assert.True(first.HasAllocation);
        Assert.Equal(ExecutionPhase.Queued, second.Phase);
        Assert.Equal(1, operations.StartCalls);

        operations.ObserveResult = new BackendObservation(BackendObservationKind.Canceled);
        await runtime.TickAsync();

        await WaitUntilAsync(() => projected.Any(attempt =>
            attempt.Id == first.Id && attempt.Phase == ExecutionPhase.Failed));
        var failed = Assert.Single(projected, attempt =>
            attempt.Id == first.Id && attempt.Phase == ExecutionPhase.Failed);
        Assert.Contains(failed.History, entry => entry.Detail == "runner cleanup is incomplete");
        Assert.False(failed.HasAllocation);
    }

    [Fact]
    public async Task PersistsAndProjectsBeforeStartingAnEffect()
    {
        var events = new ConcurrentQueue<string>();
        var operations = new FakeOperations(events) { HoldPreparation = true };
        var store = new RecordingStateStore(events);
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            store,
            attempt =>
            {
                events.Enqueue($"project:{attempt.Phase}");
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        events.Clear();

        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => operations.PrepareCalls == 1);

        Assert.Equal(
            ["save", "project:Preparing", "prepare"],
            events.Take(3));

        operations.ReleasePreparation();
    }

    [Fact]
    public async Task FailedPersistenceDoesNotLaunchAndTheNextTickRetriesTheCommit()
    {
        var operations = new FakeOperations();
        var store = new RecordingStateStore { FailNextSave = false };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            store,
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        store.FailNextSave = true;

        await Assert.ThrowsAsync<IOException>(() => runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true));

        Assert.Equal(0, operations.PrepareCalls);

        await runtime.TickAsync();
        await WaitUntilAsync(() => operations.PrepareCalls == 1);

        Assert.True(store.SaveCalls >= 3);
    }

    [Fact]
    public async Task RepeatedReconciliationDoesNotDuplicateAnInFlightEffect()
    {
        var operations = new FakeOperations { HoldPreparation = true };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();

        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => operations.PrepareCalls == 1);

        await runtime.TickAsync();
        await runtime.TickAsync();

        Assert.Equal(1, operations.PrepareCalls);
        operations.ReleasePreparation();
    }

    [Fact]
    public async Task CancelDuringPreparationSettlesAsCanceled()
    {
        var operations = new FakeOperations { HoldPreparation = true };
        var projected = new ConcurrentQueue<ExecutionPhase>();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            new RecordingStateStore(),
            attempt =>
            {
                projected.Enqueue(attempt.Phase);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(
            address, -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => operations.PrepareCalls == 1);

        await runtime.RequestCancelAsync(address);
        await WaitUntilAsync(() => projected.Contains(ExecutionPhase.Canceled));

        Assert.Contains(ExecutionPhase.Cancelling, projected);
        Assert.Empty(runtime.Attempts);
        Assert.Equal(0, operations.StartCalls);
    }

    [Fact]
    public async Task CommitFailureAfterManagedHandshakeDoesNotMisclassifyTheStart()
    {
        var managedQueue = LocalQueue with { BackendKind = ExecutionBackendKind.Managed };
        var store = new RecordingStateStore();
        var operations = new FakeOperations
        {
            StartResult = new BackendStartResult(
                new BackendReceipt("runner"),
                IsRunning: false),
            OnStart = () => store.FailNextSave = true
        };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([managedQueue]),
            operations,
            store,
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => operations.StartCalls == 1);
        await WaitUntilAsync(() => store.FailNextSave == false);

        await runtime.TickAsync();
        await WaitUntilAsync(() => operations.ActivateCalls == 1);
        await WaitUntilAsync(() => runtime.Attempts.Single().Phase == ExecutionPhase.Running);

        Assert.Equal(1, operations.StartCalls);
        Assert.Equal(ExecutionPhase.Running, runtime.Attempts.Single().Phase);
    }

    [Fact]
    public async Task JsonStoreRoundTripsTheCoordinatorSnapshot()
    {
        string directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        string path = Path.Combine(directory, "execution.json");
        try
        {
            var coordinator = new ExecutionCoordinator([LocalQueue]);
            var attempt = coordinator.RequestRun(
                new JobAddress(2, 3, 4), -1, new ResourceVector(1, 2, 0), true);
            var store = new JsonExecutionStateStore(path);

            await store.SaveAsync(coordinator.CreateSnapshot(), CancellationToken.None);
            var loaded = await new JsonExecutionStateStore(path).LoadAsync(CancellationToken.None);

            var restored = Assert.Single(loaded.Attempts);
            Assert.Equal(attempt.Id, restored.Id);
            Assert.Equal(attempt.History, restored.History);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task UnchangedObservationsAreNotProjectedAgain()
    {
        int projectionCount = 0;
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            new FakeOperations(),
            new RecordingStateStore(),
            _ =>
            {
                projectionCount++;
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), true);
        await WaitUntilAsync(() => runtime.Attempts.Single().Phase == ExecutionPhase.Running);
        await WaitUntilAsync(() => projectionCount >= 3);
        int afterStart = projectionCount;

        await runtime.TickAsync();
        await runtime.TickAsync();

        Assert.Equal(afterStart, projectionCount);
    }

    [Fact]
    public async Task ObservationHealthChangesAreProjectedWithoutRepeatingUnchangedWarnings()
    {
        var operations = new FakeOperations();
        var projected = new ConcurrentQueue<ExecutionAttemptSnapshot>();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]), operations, new RecordingStateStore(),
            attempt =>
            {
                projected.Enqueue(attempt);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(new JobAddress(1, 1, 1), -1, ResourceVector.None, true);
        await WaitUntilAsync(() => projected.Any(attempt => attempt.Phase == ExecutionPhase.Running));
        projected.Clear();

        operations.ObserveResult = new BackendObservation(
            BackendObservationKind.Unreachable, "scheduler unavailable");
        await runtime.TickAsync();
        await runtime.TickAsync();
        var warning = Assert.Single(projected);
        Assert.Equal(ExecutionPhase.Running, warning.Phase);
        Assert.Equal(ExecutionHealth.Indeterminate, warning.Health);
        Assert.Equal("scheduler unavailable", warning.HealthDetail);

        operations.ObserveResult = new BackendObservation(BackendObservationKind.Running);
        await runtime.TickAsync();
        Assert.Equal(2, projected.Count);
        Assert.Equal(ExecutionHealth.Healthy, projected.Last().Health);
    }

    [Fact]
    public async Task DependencyCheckFailureSettlesInsteadOfRetryingForever()
    {
        var operations = new FakeOperations
        {
            DependenciesReadyHandler = _ => throw new InvalidOperationException("invalid graph")
        };
        var projected = new ConcurrentQueue<ExecutionAttemptSnapshot>();
        var store = new RecordingStateStore();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            store,
            attempt =>
            {
                projected.Enqueue(attempt);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, new ResourceVector(1, 1, 0), false);

        await runtime.TickAsync();
        await runtime.TickAsync();

        var attempt = projected.Last(item => item.Phase == ExecutionPhase.Failed);
        Assert.Equal(ExecutionPhase.Failed, attempt.Phase);
        Assert.Single(attempt.History, entry =>
            entry.Detail == "Dependency readiness check failed: invalid graph");
        Assert.Empty(runtime.Attempts);
        Assert.Empty(store.Snapshot.Attempts);
        Assert.Equal(0, operations.PrepareCalls);
    }

    [Fact]
    public async Task TerminalAttemptBlocksRerunUntilProjectionSucceeds()
    {
        var operations = new FakeOperations
        {
            DependenciesReadyHandler = _ => throw new InvalidOperationException("invalid graph")
        };
        var store = new RecordingStateStore();
        bool rejectTerminalProjection = true;
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            store,
            attempt =>
            {
                if (attempt.Phase.IsTerminal() && rejectTerminalProjection)
                    throw new IOException("space unavailable");
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        var first = await runtime.RequestRunAsync(
            address, -1, ResourceVector.None, false);

        await runtime.TickAsync();

        Assert.Equal(ExecutionPhase.Failed, Assert.Single(runtime.Attempts).Phase);
        Assert.Equal(ExecutionPhase.Failed, Assert.Single(store.Snapshot.Attempts).Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RequestRunAsync(
            address, -1, ResourceVector.None, false));

        rejectTerminalProjection = false;
        await runtime.TickAsync();

        Assert.Empty(runtime.Attempts);
        Assert.Empty(store.Snapshot.Attempts);

        var rerun = await runtime.RequestRunAsync(
            address, -1, ResourceVector.None, false);
        Assert.NotEqual(first.Id, rerun.Id);
    }

    [Fact]
    public async Task InitializationProjectsAndPrunesStoredTerminalAttempts()
    {
        var coordinator = new ExecutionCoordinator([LocalQueue]);
        var attempt = coordinator.RequestRun(
            new JobAddress(1, 1, 1), -1, ResourceVector.None, true);
        coordinator.PreparationFailed(attempt.Id, "invalid input");
        var store = new RecordingStateStore();
        await store.SaveAsync(coordinator.CreateSnapshot(), CancellationToken.None);
        var projected = new ConcurrentQueue<ExecutionPhase>();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            new FakeOperations(),
            store,
            snapshot =>
            {
                projected.Enqueue(snapshot.Phase);
                return Task.CompletedTask;
            });

        await runtime.InitializeAsync();

        Assert.Contains(ExecutionPhase.Failed, projected);
        Assert.Empty(runtime.Attempts);
        Assert.Empty(store.Snapshot.Attempts);
    }

    [Fact]
    public async Task ActiveAttemptSupersedesStoredTerminalHistoryForTheSameAddress()
    {
        var externalQueue = new ExecutionQueuePolicy(1, ExecutionBackendKind.ExternalScheduler);
        var address = new JobAddress(1, 1, 1);
        var coordinator = new ExecutionCoordinator([externalQueue]);
        var oldAttempt = coordinator.RequestRun(address, 1, ResourceVector.None, true);
        coordinator.PreparationFailed(oldAttempt.Id, "old failure");
        var oldSnapshot = oldAttempt.CreateSnapshot();
        coordinator.ForgetTerminalAttempts([oldAttempt.Id]);
        var activeAttempt = coordinator.RequestRun(address, 1, ResourceVector.None, false);
        var activeSnapshot = activeAttempt.CreateSnapshot();
        var store = new RecordingStateStore();
        await store.SaveAsync(
            new ExecutionCoordinatorSnapshot(
                oldAttempt.EnqueueSequence!.Value,
                [oldSnapshot, activeSnapshot]),
            CancellationToken.None);
        var projected = new ConcurrentQueue<Guid>();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([externalQueue]),
            new FakeOperations(),
            store,
            snapshot =>
            {
                projected.Enqueue(snapshot.Id);
                return Task.CompletedTask;
            });

        await runtime.InitializeAsync();

        Assert.Equal(activeAttempt.Id, Assert.Single(projected));
        Assert.Equal(activeAttempt.Id, Assert.Single(runtime.Attempts).Id);
        Assert.Equal(activeAttempt.Id, Assert.Single(store.Snapshot.Attempts).Id);
    }

    [Fact]
    public async Task ProjectionFailureDoesNotWithholdExecutionAndIsRetried()
    {
        var firstQueue = new ExecutionQueuePolicy(1, ExecutionBackendKind.Local);
        var secondQueue = new ExecutionQueuePolicy(2, ExecutionBackendKind.Local);
        var operations = new FakeOperations();
        bool failFirstProjection = true;
        int firstProjectionCalls = 0;
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([firstQueue, secondQueue]),
            operations,
            new RecordingStateStore(),
            attempt =>
            {
                if (attempt.Job.JobId == 1)
                {
                    Interlocked.Increment(ref firstProjectionCalls);
                    if (failFirstProjection)
                        throw new IOException("projection unavailable");
                }
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), 1, ResourceVector.None, true);
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 2), 2, ResourceVector.None, true);

        await WaitUntilAsync(() => operations.PreparedJobs.Count == 2);
        Assert.Contains(new JobAddress(1, 1, 1), operations.PreparedJobs);
        Assert.Contains(new JobAddress(1, 1, 2), operations.PreparedJobs);

        int failedProjectionCalls = Volatile.Read(ref firstProjectionCalls);
        failFirstProjection = false;
        await runtime.TickAsync();
        Assert.True(Volatile.Read(ref firstProjectionCalls) > failedProjectionCalls);
    }

    [Fact]
    public async Task AcceptedCancellationIsNotSentAgainWhileWaitingForTerminalEvidence()
    {
        var externalQueue = new ExecutionQueuePolicy(1, ExecutionBackendKind.ExternalScheduler);
        var operations = new FakeOperations
        {
            StartResult = new BackendStartResult(new BackendReceipt("scheduler-1"), IsRunning: false),
            CancelResult = new BackendObservation(
                BackendObservationKind.Indeterminate,
                "cancellation accepted"),
            ObserveResult = new BackendObservation(BackendObservationKind.Indeterminate)
        };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([externalQueue]),
            operations,
            new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(address, 1, ResourceVector.None, true);
        await WaitUntilAsync(() => runtime.Attempts.Single().Phase == ExecutionPhase.Pending);

        await runtime.RequestCancelAsync(address);
        await WaitUntilAsync(() => runtime.Attempts.Single().Phase == ExecutionPhase.Stopping);
        await runtime.TickAsync();
        await runtime.TickAsync();

        Assert.Equal(1, operations.CancelCalls);
    }

    [Fact]
    public async Task ShutdownClosesAdmissionAndIsIdempotent()
    {
        var operations = new FakeOperations();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            new RecordingStateStore(),
            _ => Task.CompletedTask);
        await runtime.InitializeAsync();

        await Task.WhenAll(runtime.ShutdownAsync(), runtime.ShutdownAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, ResourceVector.None, true));
        Assert.Equal(1, operations.ShutdownCalls);
    }

    [Fact]
    public async Task ShutdownPersistsAnInflightSchedulerReceiptWithoutAdmittingMoreWork()
    {
        var submission = new TaskCompletionSource<BackendStartResult>();
        var operations = new FakeOperations { StartHandler = _ => submission.Task };
        var queue = LocalQueue with { BackendKind = ExecutionBackendKind.ExternalScheduler };
        var store = new RecordingStateStore();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([queue]), operations, store, _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        var first = await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, ResourceVector.None, true);
        var second = await runtime.RequestRunAsync(
            new JobAddress(1, 1, 2), -1, ResourceVector.None, true);
        await WaitUntilAsync(() => operations.StartCalls == 1 &&
            runtime.Attempts.Any(attempt => attempt.Id == second.Id && attempt.Phase == ExecutionPhase.Queued));

        var shutdown = runtime.ShutdownAsync();
        Assert.False(shutdown.IsCompleted);
        submission.SetResult(new BackendStartResult(new BackendReceipt("scheduler-123"), false));
        await shutdown;

        Assert.Equal(1, operations.StartCalls);
        var recovered = new ExecutionCoordinator([queue]);
        recovered.Restore(store.Snapshot);
        recovered.Recover();
        var accepted = recovered.CurrentAttempt(first.Job);
        Assert.Equal("scheduler-123", accepted.Receipt.Id);
        Assert.Equal(ExecutionPhase.Pending, accepted.Phase);
        Assert.Equal(ExecutionPhase.Queued, recovered.CurrentAttempt(second.Job).Phase);
    }

    // Nothing else stops the workers of an attempt this process owns before the next start: shutting down cancels
    // them, and the saved state records the cancellation.
    [Fact]
    public async Task ShutdownCancelsTheWorkersOfAttemptsThisProcessOwns()
    {
        var operations = new FakeOperations();
        var store = new RecordingStateStore();
        var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, LiveWorkerQueue, HeavyWorkerQueue]), operations, store, _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(new JobAddress(1, 1, 1), -1, ResourceVector.None, true, LiveAndHeavy(2, 1, liveLimit: 2));
        await WaitForGroupsAsync(runtime, 2, 1);
        var receipts = runtime.Attempts.Single().WorkerGroups.SelectMany(group => group.Workers).Select(worker => worker.Receipt.Id).Order().ToArray();

        await runtime.DisposeAsync();

        Assert.Equal(["Heavy", "Live"], operations.WorkerCancellationGroups.Order());
        Assert.Equal(receipts, operations.WorkerCancellations.SelectMany(cancelled => cancelled).Select(receipt => receipt.Id).Order());
        var saved = Assert.Single(store.Snapshot.Attempts);
        Assert.All(saved.WorkerGroups.SelectMany(group => group.Workers), worker => Assert.NotEqual(WorkerPhase.Running, worker.Phase));
        Assert.All(saved.WorkerGroups.SelectMany(group => group.Workers), worker => Assert.NotEqual(WorkerPhase.Pending, worker.Phase));
    }

    [Fact]
    public async Task FinalizationWaitsForOutstandingProgressTracking()
    {
        var operations = new FakeOperations { HoldMaintenance = true };
        var projected = new ConcurrentQueue<ExecutionPhase>();
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue]),
            operations,
            new RecordingStateStore(),
            attempt =>
            {
                projected.Enqueue(attempt.Phase);
                return Task.CompletedTask;
            });
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(
            new JobAddress(1, 1, 1), -1, ResourceVector.None, true);
        await WaitUntilAsync(() => runtime.Attempts.Single().Phase == ExecutionPhase.Running);

        await runtime.TickAsync();
        await operations.MaintenanceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        operations.ObserveResult = new BackendObservation(BackendObservationKind.Succeeded);

        await runtime.TickAsync();
        Assert.Equal(0, operations.FinalizeCalls);

        operations.ReleaseMaintenance();
        await WaitUntilAsync(() => projected.Contains(ExecutionPhase.Succeeded));
        Assert.Empty(runtime.Attempts);
        Assert.Equal(1, operations.FinalizeCalls);
    }

    [Fact]
    public async Task OneGroupsCancellationDoesNotHoldBackAnothers()
    {
        var liveCancellation = new TaskCompletionSource<IReadOnlyList<WorkerObservation>>();
        var operations = new FakeOperations
        {
            WorkerCancellationHandler = (group, receipts) => group == "Live"
                ? liveCancellation.Task
                : Task.FromResult<IReadOnlyList<WorkerObservation>>(receipts.Select(receipt =>
                    new WorkerObservation(receipt.Id, BackendObservationKind.Canceled)).ToArray())
        };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, LiveWorkerQueue, HeavyWorkerQueue]), operations,
            new RecordingStateStore(), _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        var address = new JobAddress(1, 1, 1);
        await runtime.RequestRunAsync(address, -1, ResourceVector.None, true, LiveAndHeavy(2, 2, liveLimit: 2));
        await WaitForGroupsAsync(runtime, 2, 2);

        await runtime.ResizeWorkerGroupAsync(address, "Live", 1);
        await WaitUntilAsync(() => operations.WorkerCancellationGroups.Contains("Live"));
        await runtime.ResizeWorkerGroupAsync(address, "Heavy", 1);

        await WaitUntilAsync(() => runtime.Attempts.Single().WorkerGroups[1].Workers
            .Count(worker => worker.Phase == WorkerPhase.Ended) == 1);
        Assert.Equal(["Live", "Heavy"], operations.WorkerCancellationGroups);
        Assert.Single(runtime.Attempts.Single().WorkerGroups[0].Workers,
            worker => worker.Phase == WorkerPhase.Cancelling);
        liveCancellation.SetResult([]);
    }

    [Fact]
    public async Task GroupsOnDifferentSchedulersAreListedApartEvenWithEqualReceiptIds()
    {
        var operations = new FakeOperations
        {
            WorkerStartHandler = (_, _) => Task.FromResult(new BackendStartResult(new BackendReceipt("100"), true))
        };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, LiveWorkerQueue, HeavyWorkerQueue]), operations,
            new RecordingStateStore(), _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(new JobAddress(1, 1, 1), -1, ResourceVector.None, true,
            LiveAndHeavy(1, 1, liveLimit: 1));
        await WaitForGroupsAsync(runtime, 1, 1);
        operations.WorkerListingHandler = (configuration, receipts) => receipts.Select(receipt =>
            new WorkerObservation(receipt.Id, configuration == LiveWorkerQueue.BackendConfiguration
                ? BackendObservationKind.Succeeded
                : BackendObservationKind.Running)).ToArray();

        await runtime.TickAsync();

        await WaitUntilAsync(() => runtime.Attempts.Single().WorkerGroups[0].Workers
            .All(worker => worker.Phase == WorkerPhase.Ended));
        Assert.Equal(["scheduler-a", "scheduler-b"],
            operations.WorkerListings.Select(listing => listing.BackendConfiguration).Order());
        Assert.All(operations.WorkerListings, listing => Assert.Equal("100", Assert.Single(listing.Receipts).Id));
        Assert.Equal(WorkerPhase.Running, Assert.Single(runtime.Attempts.Single().WorkerGroups[1].Workers).Phase);
    }

    [Fact]
    public async Task GroupsOnOneSchedulerShareItsListing()
    {
        var operations = new FakeOperations
        {
            WorkerListingHandler = (_, receipts) => receipts.Select(receipt =>
                new WorkerObservation(receipt.Id, BackendObservationKind.Running)).ToArray()
        };
        var heavyQueue = HeavyWorkerQueue with { BackendConfiguration = LiveWorkerQueue.BackendConfiguration };
        await using var runtime = new ExecutionRuntime(
            new ExecutionCoordinator([LocalQueue, LiveWorkerQueue, heavyQueue]), operations,
            new RecordingStateStore(), _ => Task.CompletedTask);
        await runtime.InitializeAsync();
        await runtime.RequestRunAsync(new JobAddress(1, 1, 1), -1, ResourceVector.None, true,
            LiveAndHeavy(1, 1, liveLimit: 1));
        await WaitForGroupsAsync(runtime, 1, 1);

        await runtime.TickAsync();

        var listing = Assert.Single(operations.WorkerListings);
        Assert.Equal("scheduler-a", listing.BackendConfiguration);
        Assert.Equal(2, listing.Receipts.Count);
        await WaitUntilAsync(() => runtime.Attempts.Single().WorkerGroups
            .All(group => group.Workers.Single().Phase == WorkerPhase.Running));
    }

    private static readonly ExecutionQueuePolicy LiveWorkerQueue =
        new(2, ExecutionBackendKind.ExternalScheduler, BackendConfiguration: "scheduler-a");
    private static readonly ExecutionQueuePolicy HeavyWorkerQueue =
        new(3, ExecutionBackendKind.ExternalScheduler, BackendConfiguration: "scheduler-b");

    private static WorkerGroupRequest[] LiveAndHeavy(int live, int heavy, int liveLimit) =>
    [
        new("Live", LiveWorkerQueue.QueueId, live, MinimumSize: 1, liveLimit, liveLimit / Math.Max(1, live)),
        new("Heavy", HeavyWorkerQueue.QueueId, heavy, MinimumSize: 0, 2 * heavy, SubmissionsPerWorker: 2)
    ];

    private static Task WaitForGroupsAsync(ExecutionRuntime runtime, params int[] counts) => WaitUntilAsync(() =>
        runtime.Attempts.Single().Phase == ExecutionPhase.Running &&
        runtime.Attempts.Single().WorkerGroups
            .Select(group => group.Workers.Count(worker => worker.Receipt != null))
            .SequenceEqual(counts));

    private static Task WaitForPoolAsync(ExecutionRuntime runtime, int count) => WaitUntilAsync(() =>
        runtime.Attempts.Single().Phase == ExecutionPhase.Running &&
        runtime.Attempts.Single().WorkerGroups.Single().Workers.Count(worker => worker.Receipt != null) == count);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class RecordingStateStore : IExecutionStateStore
    {
        private readonly ConcurrentQueue<string> _events;

        public RecordingStateStore(ConcurrentQueue<string> events = null)
        {
            _events = events;
        }

        public bool FailNextSave { get; set; }
        public int SaveCalls { get; private set; }
        public ExecutionCoordinatorSnapshot Snapshot { get; private set; }

        public Task<ExecutionCoordinatorSnapshot> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Snapshot);

        public Task SaveAsync(
            ExecutionCoordinatorSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            SaveCalls++;
            _events?.Enqueue("save");
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("disk full");
            }

            Snapshot = snapshot;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeOperations : IExecutionOperations
    {
        private readonly ConcurrentQueue<string> _events;
        private readonly TaskCompletionSource _preparation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _maintenance =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeOperations(ConcurrentQueue<string> events = null)
        {
            _events = events;
        }

        public bool HoldPreparation { get; set; }
        public Action? OnPrepare { get; init; }
        public int PrepareCalls { get; private set; }
        public int StartCalls { get; private set; }
        public int ActivateCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public int ShutdownCalls { get; private set; }
        public int FinalizeCalls { get; private set; }
        public bool HoldMaintenance { get; set; }
        public Action OnStart { get; init; }
        public Exception? ActivationException { get; init; }
        public Func<ExecutionAttemptSnapshot, Task<BackendStartResult>>? StartHandler { get; init; }
        public BackendStartResult StartResult { get; init; }
        public Func<ExecutionAttemptSnapshot, bool> DependenciesReadyHandler { get; init; }
        public ConcurrentQueue<JobAddress> PreparedJobs { get; } = new();
        public ConcurrentQueue<Guid> WorkerStarts { get; } = new();
        public ConcurrentQueue<string> WorkerStartGroups { get; } = new();
        public Func<string, Guid, Task<BackendStartResult>>? WorkerStartHandler { get; init; }
        public ConcurrentQueue<IReadOnlyList<BackendReceipt>> WorkerCancellations { get; } = new();
        public ConcurrentQueue<string> WorkerCancellationGroups { get; } = new();
        public Func<string, IReadOnlyList<BackendReceipt>, Task<IReadOnlyList<WorkerObservation>>>?
            WorkerCancellationHandler { get; init; }
        public ConcurrentQueue<(string BackendConfiguration, IReadOnlyList<BackendReceipt> Receipts)> WorkerListings { get; } = new();
        public Func<string, IReadOnlyList<BackendReceipt>, IReadOnlyList<WorkerObservation>>?
            WorkerListingHandler { get; set; }
        public TaskCompletionSource MaintenanceStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BackendObservation ObserveResult { get; set; } =
            new(BackendObservationKind.Running);
        public BackendObservation CancelResult { get; init; } =
            new(BackendObservationKind.Canceled);

        public bool DependenciesReady(ExecutionAttemptSnapshot attempt) =>
            DependenciesReadyHandler?.Invoke(attempt) ?? true;

        public async Task PrepareAsync(
            ExecutionAttemptSnapshot attempt,
            CancellationToken cancellationToken)
        {
            PrepareCalls++;
            PreparedJobs.Enqueue(attempt.Job);
            _events?.Enqueue("prepare");
            OnPrepare?.Invoke();
            if (HoldPreparation)
                await _preparation.Task.WaitAsync(cancellationToken);
        }

        public void ReleasePreparation() => _preparation.TrySetResult();

        public Task<BackendStartResult> StartAsync(
            ExecutionAttemptSnapshot attempt,
            IReadOnlyList<int> gpuIndices,
            CancellationToken cancellationToken)
        {
            StartCalls++;
            OnStart?.Invoke();
            return StartHandler?.Invoke(attempt) ?? Task.FromResult(StartResult ?? new BackendStartResult(
                new BackendReceipt(attempt.Id.ToString()), true));
        }

        public Task<BackendObservation> ObserveAsync(
            ExecutionAttemptSnapshot attempt,
            CancellationToken cancellationToken) =>
            Task.FromResult(ObserveResult);

        public Task ActivateAsync(
            ExecutionAttemptSnapshot attempt,
            CancellationToken cancellationToken)
        {
            ActivateCalls++;
            if (ActivationException != null)
                throw ActivationException;
            return Task.CompletedTask;
        }

        public Task<BackendObservation> CancelAsync(
            ExecutionAttemptSnapshot attempt,
            BackendReceipt receipt,
            CancellationToken cancellationToken)
        {
            CancelCalls++;
            return Task.FromResult(CancelResult);
        }

        public Task FinalizeAsync(
            ExecutionAttemptSnapshot attempt,
            ExecutionOutcome outcome,
            CancellationToken cancellationToken)
        {
            FinalizeCalls++;
            return Task.CompletedTask;
        }

        public Task<BackendStartResult> StartWorkerAsync(
            ExecutionAttemptSnapshot attempt,
            WorkerGroupSnapshot group,
            Guid operationId,
            CancellationToken cancellationToken)
        {
            WorkerStartGroups.Enqueue(group.Name);
            WorkerStarts.Enqueue(operationId);
            return WorkerStartHandler?.Invoke(group.Name, operationId) ?? Task.FromResult(new BackendStartResult(
                new BackendReceipt(operationId.ToString()), false));
        }

        public Task<IReadOnlyList<WorkerObservation>> ObserveWorkersAsync(
            ExecutionAttemptSnapshot attempt,
            string backendConfiguration,
            IReadOnlyList<BackendReceipt> receipts,
            CancellationToken cancellationToken)
        {
            WorkerListings.Enqueue((backendConfiguration, receipts));
            return Task.FromResult(WorkerListingHandler?.Invoke(backendConfiguration, receipts) ?? []);
        }

        public Task<IReadOnlyList<WorkerObservation>> CancelWorkersAsync(
            ExecutionAttemptSnapshot attempt,
            WorkerGroupSnapshot group,
            IReadOnlyList<BackendReceipt> receipts,
            CancellationToken cancellationToken)
        {
            WorkerCancellationGroups.Enqueue(group.Name);
            WorkerCancellations.Enqueue(receipts);
            return WorkerCancellationHandler?.Invoke(group.Name, receipts) ?? Task.FromResult<IReadOnlyList<WorkerObservation>>(
                receipts.Select(receipt => new WorkerObservation(
                    receipt.Id, BackendObservationKind.Canceled)).ToArray());
        }

        public async Task TrackProgressAsync(
            ExecutionAttemptSnapshot attempt,
            CancellationToken cancellationToken)
        {
            MaintenanceStarted.TrySetResult();
            if (HoldMaintenance)
                await _maintenance.Task.WaitAsync(cancellationToken);
        }

        public void ReleaseMaintenance() => _maintenance.TrySetResult();

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            ShutdownCalls++;
            return Task.CompletedTask;
        }
    }
}
