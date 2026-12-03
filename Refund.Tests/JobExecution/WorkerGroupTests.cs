using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.JobExecution;

namespace Refund.Tests.JobExecution;

// An attempt can run several named worker groups, each on its own queue with its own target, minimum and budget.
public class WorkerGroupTests
{
    private static readonly ExecutionQueuePolicy ManagerQueue =
        new(-1, ExecutionBackendKind.Local, new ResourceVector(4, 32, 2));
    private static readonly ExecutionQueuePolicy LiveQueue =
        new(2, ExecutionBackendKind.ExternalScheduler, BackendConfiguration: "scheduler-a");
    private static readonly ExecutionQueuePolicy HeavyQueue =
        new(3, ExecutionBackendKind.ExternalScheduler, BackendConfiguration: "scheduler-b");

    private static WorkerGroupRequest Live(int desiredCount, int submissionLimit) =>
        new("Live", LiveQueue.QueueId, desiredCount, MinimumSize: 1, submissionLimit,
            submissionLimit / Math.Max(1, desiredCount));

    private static WorkerGroupRequest Heavy(int desiredCount, int submissionLimit, int minimumSize = 0,
        int submissionsPerWorker = 2) =>
        new("Heavy", HeavyQueue.QueueId, desiredCount, minimumSize, submissionLimit, submissionsPerWorker);

    [Fact]
    public void EachGroupSubmitsToItsOwnQueueUpToItsOwnTarget()
    {
        var (coordinator, attempt) = StartManager(Live(2, 4), Heavy(1, 2));

        var starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();

        Assert.Equal(2, starts.Count(start => start.Group == "Live"));
        Assert.Equal(1, starts.Count(start => start.Group == "Heavy"));
        var groups = attempt.CreateSnapshot().WorkerGroups;
        Assert.Equal(["Live", "Heavy"], groups.Select(group => group.Name));
        Assert.Equal([2, 3], groups.Select(group => group.QueueId));
        Assert.Equal(["scheduler-a", "scheduler-b"], groups.Select(group => group.BackendConfiguration));
        Assert.Equal([1, 0], groups.Select(group => group.MinimumSize));
        Assert.Equal([2, 1], groups.Select(group => group.TotalSubmissions));
    }

    [Fact]
    public void AGroupCreatedAtZeroSubmitsOnceRaised()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(0, 0, submissionsPerWorker: 3));
        var heavy = attempt.WorkerGroups[1];

        Assert.Equal("Live", Assert.Single(coordinator.PlanEffects().OfType<StartWorker>()).Group);
        Assert.Empty(heavy.Workers);
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");

        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 2);

        Assert.Equal(6, heavy.SubmissionLimit);
        Assert.Equal(2, heavy.PeakDesiredCount);
        var starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        Assert.Equal(2, starts.Length);
        Assert.All(starts, start => Assert.Equal("Heavy", start.Group));
        Assert.Equal(1, attempt.WorkerGroups[0].TotalSubmissions);

        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 0);
        Assert.Equal(0, heavy.DesiredCount);
    }

    [Fact]
    public void ResizeUsesTheGroupsOwnMinimum()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(2, 4, minimumSize: 2));

        var heavyError = Assert.Throws<InvalidOperationException>(() =>
            coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 1));
        var liveError = Assert.Throws<InvalidOperationException>(() =>
            coordinator.ResizeWorkerGroup(attempt.Id, "Live", 0));
        var unknownError = Assert.Throws<InvalidOperationException>(() =>
            coordinator.ResizeWorkerGroup(attempt.Id, "Denoiser", 1));

        Assert.Equal("Worker pool size must be at least 2.", heavyError.Message);
        Assert.Equal("Worker pool size must be at least 1.", liveError.Message);
        Assert.Equal("This job has no worker group named Denoiser.", unknownError.Message);
        // A target below one is reported before anything about the attempt or group.
        Assert.Equal("Worker pool size must be at least 1.", Assert.Throws<InvalidOperationException>(() =>
            coordinator.ResizeWorkerGroup(attempt.Id, "Denoiser", 0)).Message);
        Assert.Equal("Worker pool size must be at least 1.", Assert.Throws<InvalidOperationException>(() =>
            coordinator.ResizeWorkerGroup(Guid.NewGuid(), "Live", 0)).Message);
        Assert.Equal([1, 2], attempt.WorkerGroups.Select(group => group.DesiredCount));
    }

    [Fact]
    public void RequestsNeedUniqueNamesSchedulerQueuesAndAtLeastOneFirstGroupWorker()
    {
        var coordinator = new ExecutionCoordinator([ManagerQueue, LiveQueue, HeavyQueue]);

        Assert.Contains("first worker group", Assert.Throws<InvalidOperationException>(() =>
            coordinator.RequestRun(Job(1), -1, ResourceVector.None, true, [Heavy(1, 2), Live(1, 1)])).Message);
        Assert.Contains("differ beyond letter case", Assert.Throws<InvalidOperationException>(() =>
            coordinator.RequestRun(Job(1), -1, ResourceVector.None, true, [Live(1, 1), Live(2, 2)])).Message);
        Assert.Contains("differ beyond letter case", Assert.Throws<InvalidOperationException>(() =>
            coordinator.RequestRun(Job(1), -1, ResourceVector.None, true,
                [Live(1, 1), Heavy(1, 2) with { Name = "live" }])).Message);
        Assert.Contains("external scheduler", Assert.Throws<InvalidOperationException>(() =>
            coordinator.RequestRun(Job(1), -1, ResourceVector.None, true,
                [Live(1, 1), Heavy(1, 2) with { QueueId = ManagerQueue.QueueId }])).Message);
        Assert.Empty(coordinator.Attempts);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Live lane")]
    [InlineData("heavy/2")]
    [InlineData("Heavy.sh")]
    [InlineData("Dénoiser")]
    public void GroupNamesAreSafeInFileAndSchedulerJobNames(string? name)
    {
        var coordinator = new ExecutionCoordinator([ManagerQueue, LiveQueue, HeavyQueue]);

        var error = Assert.Throws<InvalidOperationException>(() => coordinator.RequestRun(Job(1), -1,
            ResourceVector.None, true, [Live(1, 1), Heavy(1, 2) with { Name = name }]));

        Assert.Equal("Worker group names must be non-empty and contain only letters, digits, '-' and '_'.",
            error.Message);
        Assert.Empty(coordinator.Attempts);
        coordinator.RequestRun(Job(1), -1, ResourceVector.None, true,
            [Live(1, 1) with { Name = "Live_2" }, Heavy(1, 2) with { Name = "heavy-gpu" }]);
    }

    [Fact]
    public void ShrinkingGroupsCancelsEachGroupsWorkersInItsOwnBatch()
    {
        var (coordinator, attempt) = StartManager(Live(2, 4), Heavy(2, 4));
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");

        coordinator.ResizeWorkerGroup(attempt.Id, "Live", 1);
        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 1);
        var cancels = coordinator.PlanEffects().OfType<CancelWorkers>().ToArray();

        Assert.Equal(["Live", "Heavy"], cancels.Select(cancel => cancel.Group));
        Assert.All(cancels, cancel => Assert.StartsWith(cancel.Group, Assert.Single(cancel.Receipts).Id));

        var heavyCancel = cancels.Single(cancel => cancel.Group == "Heavy");
        coordinator.WorkerCancellationCompleted(attempt.Id, "Heavy", heavyCancel.Receipts
            .Select(receipt => new WorkerObservation(receipt.Id, BackendObservationKind.Indeterminate)).ToArray());

        Assert.Equal("Live", Assert.Single(coordinator.PlanEffects().OfType<CancelWorkers>()).Group);
        Assert.Single(attempt.WorkerGroups[1].Workers, worker => worker.Phase == WorkerPhase.Stopping);
    }

    [Fact]
    public void FinalizationWaitsForEveryGroupToDrain()
    {
        var (coordinator, attempt) = StartManager(Live(1, 2), Heavy(1, 2));
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");

        coordinator.Observe(attempt.Id, new BackendObservation(BackendObservationKind.Succeeded));
        var completion = coordinator.PlanEffects();
        Assert.Equal(["Live", "Heavy"], completion.OfType<CancelWorkers>().Select(cancel => cancel.Group));
        Assert.DoesNotContain(completion, effect => effect is FinalizeExecution);

        coordinator.ObserveWorkers(attempt.Id, "Live",
            [new WorkerObservation("Live-0", BackendObservationKind.Canceled)]);
        Assert.DoesNotContain(coordinator.PlanEffects(), effect => effect is FinalizeExecution);

        coordinator.ObserveWorkers(attempt.Id, "Heavy",
            [new WorkerObservation("Heavy-0", BackendObservationKind.Canceled)]);
        var finalization = Assert.Single(coordinator.PlanEffects().OfType<FinalizeExecution>());
        Assert.Equal(ExecutionOutcome.Succeeded, finalization.Outcome);
    }

    [Fact]
    public void RestartDrainsALaterGroupWhoseWorkersAreStillAlive()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(1, 2));
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");
        coordinator.ObserveWorkers(attempt.Id, "Live",
            [new WorkerObservation("Live-0", BackendObservationKind.Failed)]);
        Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());
        Assert.Equal(0, attempt.WorkerGroups[0].AliveCount);

        coordinator.InterruptOwnerBoundAttempts();

        Assert.Equal(ExecutionPhase.Finalizing, attempt.Phase);
        var effects = coordinator.PlanEffects();
        Assert.Equal("Heavy-0", Assert.Single(Assert.Single(effects.OfType<CancelWorkers>()).Receipts).Id);
        Assert.DoesNotContain(effects, effect => effect is FinalizeExecution);

        coordinator.ObserveWorkers(attempt.Id, "Heavy",
            [new WorkerObservation("Heavy-0", BackendObservationKind.Canceled)]);
        Assert.Equal(ExecutionOutcome.Interrupted,
            Assert.Single(coordinator.PlanEffects().OfType<FinalizeExecution>()).Outcome);
    }

    [Fact]
    public void EqualReceiptIdsFromDifferentSchedulersStayInTheirGroup()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(1, 2));
        ReportStarted(coordinator, attempt, (_, _) => "100");

        coordinator.ObserveWorkers(attempt.Id, "Live",
            [new WorkerObservation("100", BackendObservationKind.Succeeded)]);

        Assert.Equal(WorkerPhase.Ended, Assert.Single(attempt.WorkerGroups[0].Workers).Phase);
        Assert.Equal(WorkerPhase.Running, Assert.Single(attempt.WorkerGroups[1].Workers).Phase);

        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 0);
        coordinator.PlanEffects();
        coordinator.WorkerCancellationCompleted(attempt.Id, "Heavy",
            [new WorkerObservation("100", BackendObservationKind.Indeterminate)]);

        Assert.Equal(WorkerPhase.Stopping, Assert.Single(attempt.WorkerGroups[1].Workers).Phase);
        Assert.Equal(WorkerPhase.Ended, Assert.Single(attempt.WorkerGroups[0].Workers).Phase);
    }

    [Fact]
    public void WarningsOfSeveralGroupsEachNameTheirGroup()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(1, 1));
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");
        coordinator.ObserveWorkers(attempt.Id, "Live",
            [new WorkerObservation("Live-0", BackendObservationKind.Failed)]);
        coordinator.ObserveWorkers(attempt.Id, "Heavy",
            [new WorkerObservation("Heavy-0", BackendObservationKind.Failed)]);

        coordinator.PlanEffects();

        Assert.Equal(ExecutionHealth.Indeterminate, attempt.Health);
        Assert.StartsWith("Worker pool: Live: no worker submissions are left (1 made;", attempt.HealthDetail);
        Assert.Contains(" Heavy: no worker submissions are left (1 made;", attempt.HealthDetail);
        Assert.Contains("0 of 1 workers remain", attempt.HealthDetail);

        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 2);
        Assert.Equal(2, coordinator.PlanEffects().OfType<StartWorker>().Count(start => start.Group == "Heavy"));

        Assert.StartsWith("Worker pool: Live: no worker submissions are left", attempt.HealthDetail);
        Assert.DoesNotContain("Heavy", attempt.HealthDetail);
    }

    [Fact]
    public void OneGroupsWarningDoesNotNameTheGroup()
    {
        var coordinator = new ExecutionCoordinator([ManagerQueue, LiveQueue]);
        var attempt = coordinator.RequestRun(Job(1), -1, ResourceVector.None, true,
            SinglePool.Request(LiveQueue.QueueId, desiredCount: 1, submissionLimit: 1));
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), isRunning: true);
        ReportStarted(coordinator, attempt, (_, _) => "worker");
        coordinator.ObserveWorkers(attempt.Id, WorkerGroupDefinition.SinglePoolName,
            [new WorkerObservation("worker", BackendObservationKind.Failed)]);

        coordinator.PlanEffects();

        Assert.StartsWith("Worker pool: no worker submissions are left (1 made;", attempt.HealthDetail);
    }

    [Fact]
    public async Task SavedStateKeepsEveryGroup()
    {
        var (coordinator, attempt) = StartManager(Live(1, 1), Heavy(0, 0, submissionsPerWorker: 3));
        coordinator.ResizeWorkerGroup(attempt.Id, "Heavy", 1);
        ReportStarted(coordinator, attempt, (group, index) => $"{group}-{index}");
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "execution-state.json");
        try
        {
            await new JsonExecutionStateStore(path).SaveAsync(coordinator.CreateSnapshot(), CancellationToken.None);
            var loaded = await new JsonExecutionStateStore(path).LoadAsync(CancellationToken.None);
            var restored = new ExecutionCoordinator([ManagerQueue, LiveQueue, HeavyQueue]);
            restored.Restore(loaded);

            Assert.Equal(JsonSerializer.Serialize(coordinator.CreateSnapshot()),
                JsonSerializer.Serialize(restored.CreateSnapshot()));
            var heavy = Assert.Single(restored.Attempts).WorkerGroups[1];
            Assert.Equal(("Heavy", 3, "scheduler-b", 0, 3), (heavy.Name, heavy.QueueId, heavy.BackendConfiguration,
                heavy.MinimumSize, heavy.SubmissionsPerWorker));
            Assert.Equal(2, JsonNode.Parse(await File.ReadAllTextAsync(path))!["Version"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    // A version 1 execution state file: a single-pool job with a local manager (resized from four workers to two, with
    // one worker running and one being stopped), a single-pool job whose manager runs on a scheduler (saved before
    // the peak target was recorded), and a queued job without workers.
    private const string Version1Document = """
        {
          "Version": 1,
          "Coordinator": {
            "NextSequence": 7,
            "Attempts": [
              {
                "Id": "6f1c2a3e-0b4d-4c5e-9f60-718293a4b5c6",
                "Job": { "ProjectId": 1, "SpaceId": 2, "JobId": 3 },
                "QueueId": -1,
                "BackendKind": 0,
                "BackendConfiguration": null,
                "WorkerBackendConfiguration": "{\"Id\":2,\"SubmitJobTemplate\":\"sbatch\"}",
                "Purpose": 0,
                "ResourceRequest": { "Cores": 1, "MemoryGb": 4, "Gpus": 0, "IsValid": true },
                "Phase": 5,
                "Health": 0,
                "HealthDetail": null,
                "EnqueueSequence": 5,
                "HasAllocation": true,
                "GpuIndices": [],
                "Receipt": { "Id": "manager" },
                "PendingOutcome": null,
                "WorkerGroup": {
                  "QueueId": 2,
                  "DesiredCount": 2,
                  "SubmissionLimit": 400,
                  "TotalSubmissions": 4,
                  "Prepared": true,
                  "Workers": [
                    {
                      "OperationId": "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
                      "Phase": 2,
                      "Receipt": { "Id": "5001" },
                      "RetryAfter": null,
                      "RunningSince": "2026-10-08T00:00:00+00:00",
                      "Submission": 3
                    },
                    {
                      "OperationId": "1b2c3d4e-5f6a-4b7c-9d8e-0f1a2b3c4d5e",
                      "Phase": 6,
                      "Receipt": { "Id": "5002" },
                      "RetryAfter": null,
                      "RunningSince": "2026-10-08T00:00:00+00:00",
                      "Submission": 4
                    }
                  ],
                  "PeakDesiredCount": 4,
                  "RenewedSubmissions": 1,
                  "QuickEnds": 0,
                  "LastQuickEnd": null,
                  "StartAfter": null,
                  "QuickEndSubmission": 0
                },
                "CreatedAt": "2026-10-07T23:00:00+00:00",
                "History": [
                  { "Phase": 1, "Timestamp": "2026-10-07T23:00:00+00:00", "Detail": null },
                  { "Phase": 5, "Timestamp": "2026-10-07T23:01:00+00:00", "Detail": null }
                ]
              },
              {
                "Id": "8c3d4e5f-2a6b-4c7d-9e8f-1a2b3c4d5e6f",
                "Job": { "ProjectId": 1, "SpaceId": 2, "JobId": 5 },
                "QueueId": 5,
                "BackendKind": 2,
                "BackendConfiguration": "{\"Id\":5,\"SubmitJobTemplate\":\"sbatch\"}",
                "WorkerBackendConfiguration": "{\"Id\":2,\"SubmitJobTemplate\":\"sbatch\"}",
                "Purpose": 0,
                "ResourceRequest": { "Cores": 1, "MemoryGb": 4, "Gpus": 0, "IsValid": true },
                "Phase": 5,
                "Health": 0,
                "HealthDetail": null,
                "EnqueueSequence": 6,
                "HasAllocation": true,
                "GpuIndices": [],
                "Receipt": { "Id": "7001" },
                "PendingOutcome": null,
                "WorkerGroup": {
                  "QueueId": 2,
                  "DesiredCount": 2,
                  "SubmissionLimit": 6,
                  "TotalSubmissions": 2,
                  "Prepared": true,
                  "Workers": [
                    {
                      "OperationId": "2c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f",
                      "Phase": 2,
                      "Receipt": { "Id": "6001" },
                      "RetryAfter": null
                    }
                  ]
                },
                "CreatedAt": "2026-10-07T23:01:00+00:00",
                "History": [
                  { "Phase": 1, "Timestamp": "2026-10-07T23:01:00+00:00", "Detail": null },
                  { "Phase": 5, "Timestamp": "2026-10-07T23:01:30+00:00", "Detail": null }
                ]
              },
              {
                "Id": "7a2b3c4d-1e5f-4a6b-8c7d-8e9f0a1b2c3d",
                "Job": { "ProjectId": 1, "SpaceId": 2, "JobId": 4 },
                "QueueId": -1,
                "BackendKind": 0,
                "BackendConfiguration": null,
                "WorkerBackendConfiguration": null,
                "Purpose": 0,
                "ResourceRequest": { "Cores": 1, "MemoryGb": 4, "Gpus": 0, "IsValid": true },
                "Phase": 2,
                "Health": 0,
                "HealthDetail": null,
                "EnqueueSequence": 7,
                "HasAllocation": false,
                "GpuIndices": null,
                "Receipt": null,
                "PendingOutcome": null,
                "WorkerGroup": null,
                "CreatedAt": "2026-10-07T23:02:00+00:00",
                "History": [
                  { "Phase": 1, "Timestamp": "2026-10-07T23:02:00+00:00", "Detail": null },
                  { "Phase": 2, "Timestamp": "2026-10-07T23:02:01+00:00", "Detail": null }
                ]
              }
            ]
          }
        }
        """;

    [Fact]
    public async Task Version1StateLoadsAsTheSinglePoolGroupAndRecoversLikeIt()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "execution-state.json");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(path, Version1Document);
            var store = new JsonExecutionStateStore(path);

            var loaded = await store.LoadAsync(CancellationToken.None);

            var local = Assert.Single(loaded.Attempts[0].WorkerGroups);
            Assert.Equal(WorkerGroupDefinition.SinglePoolName, local.Name);
            Assert.Equal(2, local.QueueId);
            Assert.Equal("{\"Id\":2,\"SubmitJobTemplate\":\"sbatch\"}", local.BackendConfiguration);
            Assert.Equal(1, local.MinimumSize);
            Assert.Equal(100, local.SubmissionsPerWorker); // 400 submissions for a peak of four workers.
            Assert.Equal((2, 400, 4, 4, 1), (local.DesiredCount, local.SubmissionLimit, local.TotalSubmissions,
                local.PeakDesiredCount, local.RenewedSubmissions));
            Assert.Equal([WorkerPhase.Running, WorkerPhase.Stopping], local.Workers.Select(worker => worker.Phase));
            var scheduled = Assert.Single(loaded.Attempts[1].WorkerGroups);
            Assert.Equal((WorkerGroupDefinition.SinglePoolName, 1, 3), (scheduled.Name, scheduled.MinimumSize,
                scheduled.SubmissionsPerWorker)); // Without a recorded peak, the current target of two stands in.
            Assert.Empty(loaded.Attempts[2].WorkerGroups);

            var coordinator = new ExecutionCoordinator([ManagerQueue]);
            coordinator.Restore(loaded);
            coordinator.Recover();

            // A restart ends the local manager's attempt, but only after its workers have stopped.
            var interrupted = coordinator.Attempts.Single(attempt => attempt.Id == loaded.Attempts[0].Id);
            Assert.Equal(ExecutionPhase.Finalizing, interrupted.Phase);
            var effects = coordinator.PlanEffects();
            var cancel = Assert.Single(effects.OfType<CancelWorkers>());
            Assert.Equal((interrupted.Id, WorkerGroupDefinition.SinglePoolName), (cancel.AttemptId, cancel.Group));
            Assert.Equal("5001", Assert.Single(cancel.Receipts).Id);
            Assert.DoesNotContain(effects, effect => effect is FinalizeExecution);
            coordinator.ObserveWorkers(interrupted.Id, WorkerGroupDefinition.SinglePoolName,
            [
                new WorkerObservation("5001", BackendObservationKind.Canceled),
                new WorkerObservation("5002", BackendObservationKind.Canceled)
            ]);
            var finalization = Assert.Single(coordinator.PlanEffects().OfType<FinalizeExecution>());
            Assert.Equal((interrupted.Id, ExecutionOutcome.Interrupted), (finalization.AttemptId, finalization.Outcome));

            // The scheduler-managed attempt keeps running, and its pool grows by the translated share.
            var running = coordinator.Attempts.Single(attempt => attempt.Id == loaded.Attempts[1].Id);
            Assert.Equal(ExecutionPhase.Running, running.Phase);
            coordinator.ResizeWorkerGroup(running.Id, WorkerGroupDefinition.SinglePoolName, 3);
            Assert.Equal(9, running.WorkerGroups[0].SubmissionLimit);

            await store.SaveAsync(coordinator.CreateSnapshot(), CancellationToken.None);
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            Assert.Equal(2, saved["Version"]!.GetValue<int>());
            Assert.All(saved["Coordinator"]!["Attempts"]!.AsArray(), item =>
            {
                Assert.Null(item!["WorkerGroup"]);
                Assert.Null(item["WorkerBackendConfiguration"]);
            });
            var reloaded = await new JsonExecutionStateStore(path).LoadAsync(CancellationToken.None);
            Assert.Equal(3, Assert.Single(reloaded.Attempts.Single(item => item.Id == running.Id).WorkerGroups)
                .DesiredCount);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static JobAddress Job(int id) => new(1, 1, id);

    private static (ExecutionCoordinator Coordinator, ExecutionAttempt Attempt) StartManager(
        params WorkerGroupRequest[] groups)
    {
        var coordinator = new ExecutionCoordinator([ManagerQueue, LiveQueue, HeavyQueue]);
        var attempt = coordinator.RequestRun(Job(1), -1, ResourceVector.None, true, groups);
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), isRunning: true);
        return (coordinator, attempt);
    }

    // Reports every pending worker submission as accepted and running, numbering receipts within each group.
    private static void ReportStarted(ExecutionCoordinator coordinator, ExecutionAttempt attempt,
        Func<string, int, string> receipt)
    {
        foreach (var group in coordinator.PlanEffects().OfType<StartWorker>().GroupBy(start => start.Group))
        {
            int index = 0;
            foreach (var start in group)
                coordinator.WorkerStarted(attempt.Id, group.Key, start.OperationId,
                    new BackendReceipt(receipt(group.Key, index++)), isRunning: true);
        }
    }
}
