using Refund.DataModel;
using Refund.JobExecution;
using Refund.Mcp;
using Refund.Services.Core.Repositories;
using ClassificationJob = Refund.Jobs.Refinement.Classes3D.Class3D.Class3D;

namespace Refund.Tests.JobExecution;

[Collection("JobRegistry")]
public sealed class ActivePoolProjectionTests
{
    [Fact]
    public void ResizingProjectsTheActiveTargetAndStoppingWorkersWithoutChangingRunParameters()
    {
        JobRegistry.EnsurePopulated();
        var coordinator = new ExecutionCoordinator([
            new ExecutionQueuePolicy(4, ExecutionBackendKind.ExternalScheduler)
        ]);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, 1), 4,
            ResourceVector.None, true, SinglePool.Request(4, 3, 300));
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), true);
        var starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        for (int i = 0; i < starts.Length; i++)
            coordinator.WorkerStarted(attempt.Id, "Workers", starts[i].OperationId,
                new BackendReceipt($"worker-{i}"), isRunning: i != 1);
        var job = new ClassificationJob { UseWorkerPool = true, NWorkers = 3 };
        QueueRepository.ApplyProjection(job, attempt.CreateSnapshot());

        coordinator.ResizeWorkerGroup(attempt.Id, "Workers", 2);
        var cancel = Assert.Single(coordinator.PlanEffects().OfType<CancelWorkers>());
        Assert.Equal("worker-2", Assert.Single(cancel.Receipts).Id);
        Assert.True(QueueRepository.ApplyProjection(job, attempt.CreateSnapshot()));
        Assert.False(QueueRepository.ApplyProjection(job, attempt.CreateSnapshot()));

        var dto = RelayMcpProjections.ToDetailDto(job.AsReadOnly());
        Assert.Equal(new JobPoolDto(2, 1, 1, 1, 3, true), dto.Pool);
        Assert.Equal(3, job.NWorkers);
        Assert.Equal(300, attempt.WorkerGroups.Single().SubmissionLimit);
        Assert.Single(job.Events, item => item.Type == EventType.RunningStarted);
    }

    [Fact]
    public void UnconfirmedSubmissionsArePoolStatusRatherThanExecutionWarnings()
    {
        JobRegistry.EnsurePopulated();
        var coordinator = new ExecutionCoordinator([
            new ExecutionQueuePolicy(4, ExecutionBackendKind.ExternalScheduler)
        ]);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, 1), 4,
            ResourceVector.None, true, SinglePool.Request(4, 3, 300));
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), true);
        var starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        coordinator.WorkerStarted(attempt.Id, "Workers", starts[0].OperationId, new BackendReceipt("worker"), true);
        coordinator.WorkerStarted(attempt.Id, "Workers", starts[2].OperationId, new BackendReceipt("pending"), false);
        var job = new ClassificationJob { UseWorkerPool = true, NWorkers = 3 };
        QueueRepository.ApplyProjection(job, attempt.CreateSnapshot());

        coordinator.WorkerStartIndeterminate(attempt.Id, "Workers", starts[1].OperationId, "submission timed out");
        Assert.True(QueueRepository.ApplyProjection(job, attempt.CreateSnapshot()));
        Assert.False(QueueRepository.ApplyProjection(job, attempt.CreateSnapshot()));

        Assert.Null(job.ExecutionWarning);
        Assert.Equal(new JobPoolDto(3, 1, 1, 0, 3, true, Unknown: 1),
            RelayMcpProjections.ToDetailDto(job.AsReadOnly()).Pool);
        Assert.Empty(coordinator.PlanEffects()); // Unconfirmed workers still count against the target.
        job.ClearProperties();
        Assert.Equal(0, job.PoolWorkersUnknown);
    }

    [Theory]
    [InlineData(ExecutionPhase.Stopping, true)]
    [InlineData(ExecutionPhase.Finalizing, true)]
    [InlineData(ExecutionPhase.Succeeded, false)]
    [InlineData(ExecutionPhase.Interrupted, false)]
    public void ResizeIsUnavailableAfterRunningAndTerminalProjectionClearsTheTarget(
        ExecutionPhase phase, bool hasPool)
    {
        JobRegistry.EnsurePopulated();
        var coordinator = new ExecutionCoordinator([
            new ExecutionQueuePolicy(4, ExecutionBackendKind.ExternalScheduler)
        ]);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, 1), 4,
            ResourceVector.None, true, SinglePool.Request(4, 2, 200));
        var job = new ClassificationJob { UseWorkerPool = true, NWorkers = 4, PoolDesiredSize = 3 };

        QueueRepository.ApplyProjection(job, attempt.CreateSnapshot() with { Phase = phase });

        var pool = RelayMcpProjections.ToDetailDto(job.AsReadOnly()).Pool;
        Assert.Equal(hasPool, pool != null);
        Assert.False(pool?.CanResize ?? false);
        Assert.Equal(hasPool ? 2 : (int?)null, job.PoolDesiredSize);
        Assert.Equal(4, job.NWorkers);

        job.PoolWorkersStopping = 1;
        job.ClearProperties();
        Assert.Null(job.PoolDesiredSize);
        Assert.Equal(0, job.PoolWorkersStopping);
        Assert.Equal(4, job.NWorkers);
    }

    [Fact]
    public void AJobShowsTheSumOfItsWorkerGroups()
    {
        JobRegistry.EnsurePopulated();
        var coordinator = new ExecutionCoordinator([
            new ExecutionQueuePolicy(4, ExecutionBackendKind.ExternalScheduler),
            new ExecutionQueuePolicy(5, ExecutionBackendKind.ExternalScheduler)
        ]);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, 1), 4, ResourceVector.None, true,
        [
            new WorkerGroupRequest("Live", 4, 2, MinimumSize: 1, 200, 100),
            new WorkerGroupRequest("Heavy", 5, 3, MinimumSize: 0, 300, 100)
        ]);
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), true);
        var starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        foreach (var (start, index) in starts.Select((start, index) => (start, index)))
            coordinator.WorkerStarted(attempt.Id, start.Group, start.OperationId,
                new BackendReceipt($"worker-{index}"), isRunning: start.Group == "Heavy");
        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 2);
        coordinator.PlanEffects();
        var job = new ClassificationJob { UseWorkerPool = true, NWorkers = 2 };

        Assert.True(QueueRepository.ApplyProjection(job, attempt.CreateSnapshot()));

        Assert.Equal(4, job.PoolDesiredSize);
        Assert.Equal(1, job.PoolWorkersStopping);
        Assert.Equal(5, job.PoolWorkersAlive);
        Assert.Equal(2, job.PoolWorkersRunning);
        Assert.Equal(5, job.PoolWorkersSubmitted);
    }
}
