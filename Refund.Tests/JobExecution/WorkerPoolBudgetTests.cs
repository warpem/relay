using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.JobExecution;
using Refund.Services.Core.Repositories;
using ClassificationJob = Refund.Jobs.Refinement.Classes3D.Class3D.Class3D;

namespace Refund.Tests.JobExecution;

// Long-lived pools (a Warp session runs for days) replace workers that end; replacements must neither spend the
// submission budget in a tight loop nor let the pool silently decay once it is spent.
[Collection("JobRegistry")]
public class WorkerPoolBudgetTests
{
    private static readonly ExecutionQueuePolicy Queue = new(1, ExecutionBackendKind.ExternalScheduler);

    [Fact]
    public void FailingSubmissionsBackOffInsteadOfSpendingTheBudgetInSeconds()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 1, 100);
        for (int i = 0; i < 50; i++)
        {
            foreach (var start in starts)
                coordinator.WorkerStartFailed(attempt.Id, start.OperationId, "sbatch: invalid partition");
            starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        }

        // The first failure is retried at once, the second waits 15 s.
        Assert.Equal(2, attempt.WorkerGroup.TotalSubmissions);
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());

        // The backoff survives a restart.
        var restored = Restore(coordinator, clock);
        var copy = Assert.Single(restored.Attempts);
        Assert.Empty(restored.PlanEffects().OfType<StartWorker>());
        clock.Advance(TimeSpan.FromSeconds(1));
        var probe = Assert.Single(restored.PlanEffects().OfType<StartWorker>());
        Assert.Equal(3, copy.WorkerGroup.TotalSubmissions);

        restored.WorkerStartFailed(copy.Id, probe.OperationId, "sbatch: invalid partition");
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(restored.PlanEffects().OfType<StartWorker>());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(restored.PlanEffects().OfType<StartWorker>());
        Assert.Contains("ended soon after starting 3 times in a row", copy.HealthDetail);
    }

    [Fact]
    public void EarlyEndsDelayReplacementsUntilAWorkerKeepsRunning()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 2, 100);
        Run(coordinator, attempt, starts);
        var healthy = starts[0];

        // A single early end (a preemption, say) is replaced at once.
        var current = starts[1];
        clock.Advance(TimeSpan.FromMinutes(1));
        End(coordinator, attempt, current);
        current = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        Run(coordinator, attempt, [current]);

        // Then the gaps grow, and the warning names the loop.
        foreach (var wait in new[] { 15, 30, 60 })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            End(coordinator, attempt, current);
            clock.Advance(TimeSpan.FromSeconds(wait - 1));
            Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());
            clock.Advance(TimeSpan.FromSeconds(1));
            current = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
            Run(coordinator, attempt, [current]);
        }
        Assert.Equal(ExecutionHealth.Indeterminate, attempt.Health);
        Assert.Contains("ended soon after starting 4 times in a row", attempt.HealthDetail);

        // Nine minutes is still early, and the old worker running all along proves nothing about new submissions.
        clock.Advance(TimeSpan.FromMinutes(9));
        End(coordinator, attempt, current);
        Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());
        clock.Advance(TimeSpan.FromMinutes(2));
        current = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        Run(coordinator, attempt, [current]);

        // A worker submitted since then that runs ten minutes does: replacements are immediate again.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(coordinator.PlanEffects());
        Assert.Equal(ExecutionHealth.Healthy, attempt.Health);
        Assert.Null(attempt.HealthDetail);
        End(coordinator, attempt, healthy, BackendObservationKind.Canceled);
        var replacement = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        Run(coordinator, attempt, [replacement]);
        clock.Advance(TimeSpan.FromMinutes(1));
        End(coordinator, attempt, replacement);
        Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
    }

    [Fact]
    public void PreemptedWorkersAreReplacedAtOnceWithoutSpendingTheBudget()
    {
        // A busy preemptible partition takes young workers back again and again; that is no reason to slow the pool.
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 2, 4);
        Run(coordinator, attempt, starts);
        var current = starts[1];
        for (int preemption = 0; preemption < 10; preemption++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            End(coordinator, attempt, current, preempted: true);
            current = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
            Run(coordinator, attempt, [current]);
        }
        Assert.Equal(0, attempt.WorkerGroup.QuickEnds);
        Assert.Equal(2, attempt.WorkerGroup.RemainingSubmissions);
        Assert.Equal(ExecutionHealth.Healthy, attempt.Health);

        // Other early ends still back off: the first is replaced at once, the second waits.
        clock.Advance(TimeSpan.FromMinutes(1));
        End(coordinator, attempt, current);
        current = Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        Run(coordinator, attempt, [current]);
        clock.Advance(TimeSpan.FromMinutes(1));
        End(coordinator, attempt, current);
        Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
    }

    [Fact]
    public void WorkersThatRanAWhileGiveTheirSubmissionBack()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 1, 1);
        for (int turnover = 0; turnover < 3; turnover++)
        {
            Run(coordinator, attempt, starts);
            clock.Advance(TimeSpan.FromHours(8));
            End(coordinator, attempt, starts[0], BackendObservationKind.Canceled); // time limit
            starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
            Assert.Single(starts);
        }

        Assert.Equal(4, attempt.WorkerGroup.TotalSubmissions);
        Assert.Equal(1, attempt.WorkerGroup.AliveCount);
        Assert.Equal(ExecutionHealth.Healthy, attempt.Health);
    }

    [Fact]
    public void AnExhaustedBudgetIsReportedOnTheJobUntilRaisingTheTargetRenewsIt()
    {
        JobRegistry.EnsurePopulated();
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 2, 6);
        while (starts.Length > 0)
        {
            foreach (var start in starts)
                coordinator.WorkerStartFailed(attempt.Id, start.OperationId, "sbatch failed");
            clock.Advance(TimeSpan.FromHours(1));
            starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
        }

        Assert.Equal(6, attempt.WorkerGroup.TotalSubmissions);
        Assert.Equal(ExecutionHealth.Indeterminate, attempt.Health);
        Assert.Contains("no worker submissions are left", attempt.HealthDetail);
        Assert.Contains("0 of 2 workers remain", attempt.HealthDetail);
        var job = new ClassificationJob { UseWorkerPool = true, NWorkers = 2 };
        QueueRepository.ApplyProjection(job, attempt.CreateSnapshot());
        Assert.Equal(attempt.HealthDetail, job.ExecutionWarning);

        // Shrinking and growing back gives nothing; growing past the peak brings that worker's share.
        coordinator.ResizeWorkerGroup(attempt.Id, 1);
        coordinator.PlanEffects();
        Assert.Contains("0 of 1 workers remain", attempt.HealthDetail);
        Assert.Throws<InvalidOperationException>(() => coordinator.ResizeWorkerGroup(attempt.Id, 2));
        coordinator.ResizeWorkerGroup(attempt.Id, 3);
        Assert.Equal(9, attempt.WorkerGroup.SubmissionLimit);

        // Replacements resume, still one at a time while none has kept running.
        Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        QueueRepository.ApplyProjection(job, attempt.CreateSnapshot());
        Assert.DoesNotContain("no worker submissions are left", job.ExecutionWarning);
        // The first two failures ended both workers at once each time: two incidents, then two single probes.
        Assert.Contains("ended soon after starting 4 times in a row", job.ExecutionWarning);
    }

    [Fact]
    public void ResizingAboveThePeakRaisesTheLimitButShrinkingAndGrowingBackDoesNot()
    {
        var (coordinator, attempt, _) = Setup(new Clock(), 1, 100);

        coordinator.ResizeWorkerGroup(attempt.Id, 8);
        Assert.Equal(800, attempt.WorkerGroup.SubmissionLimit);
        coordinator.ResizeWorkerGroup(attempt.Id, 2);
        coordinator.ResizeWorkerGroup(attempt.Id, 8);
        Assert.Equal(800, attempt.WorkerGroup.SubmissionLimit);
        coordinator.ResizeWorkerGroup(attempt.Id, 9);
        Assert.Equal(900, attempt.WorkerGroup.SubmissionLimit);
    }

    [Fact]
    public void SnapshotsFromBeforeRaisingTakeTheirCurrentTargetAsThePeak()
    {
        var clock = new Clock();
        // What an older version saved after a pool started with one worker (budget 100) was resized to eight.
        var (coordinator, attempt, starts) = Setup(clock, 8, 100);
        Run(coordinator, attempt, starts);
        var json = JsonNode.Parse(JsonSerializer.Serialize(coordinator.CreateSnapshot()))!;
        var group = json["Attempts"]![0]!["WorkerGroup"]!.AsObject();
        foreach (var name in new[] { "PeakDesiredCount", "RenewedSubmissions", "QuickEnds", "LastQuickEnd", "StartAfter",
                     "QuickEndSubmission" })
            group.Remove(name);
        foreach (var worker in group["Workers"]!.AsArray())
        {
            worker!.AsObject().Remove("RunningSince");
            worker.AsObject().Remove("Submission");
        }

        var restored = Restore(json.Deserialize<ExecutionCoordinatorSnapshot>()!, clock);
        var copy = Assert.Single(restored.Attempts);
        Assert.Empty(restored.PlanEffects());
        restored.ResizeWorkerGroup(copy.Id, 9);
        Assert.Equal(112, copy.WorkerGroup.SubmissionLimit);

        // A worker running before the upgrade is timed from its first observation afterwards.
        var oldWorker = copy.WorkerGroup.Workers[0].Receipt.Id;
        restored.ObserveWorkers(copy.Id, [new WorkerObservation(oldWorker, BackendObservationKind.Running)]);
        clock.Advance(TimeSpan.FromMinutes(10));
        restored.ObserveWorkers(copy.Id, [new WorkerObservation(oldWorker, BackendObservationKind.Succeeded)]);
        Assert.Equal(2, restored.PlanEffects().OfType<StartWorker>().Count());

        // Workers saved without their submission ordinal that end early together are one incident.
        restored.ObserveWorkers(copy.Id, copy.WorkerGroup.Workers.Skip(1).Take(2).Select(worker =>
            new WorkerObservation(worker.Receipt.Id, BackendObservationKind.Failed)).ToArray());
        Assert.Equal(1, copy.WorkerGroup.QuickEnds);
    }

    [Fact]
    public void ThePoolWarningNeitherHidesTheManagersHealthNorOutlivesTheRun()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 1, 1);
        coordinator.WorkerStartFailed(attempt.Id, starts[0].OperationId, "sbatch failed");
        coordinator.PlanEffects();
        Assert.Contains("no worker submissions are left", attempt.HealthDetail);

        coordinator.Observe(attempt.Id, new BackendObservation(BackendObservationKind.Unreachable, "scheduler down"));
        coordinator.PlanEffects();
        Assert.Equal("scheduler down", attempt.HealthDetail);
        coordinator.Observe(attempt.Id, new BackendObservation(BackendObservationKind.Running));
        coordinator.PlanEffects();
        Assert.Contains("no worker submissions are left", attempt.HealthDetail);

        coordinator.Observe(attempt.Id, new BackendObservation(BackendObservationKind.Failed, "manager exit 1"));
        var finalize = Assert.Single(coordinator.PlanEffects().OfType<FinalizeExecution>());
        coordinator.FinalizationCompleted(finalize.AttemptId);
        Assert.Equal(ExecutionPhase.Failed, attempt.Phase);
        Assert.Equal("manager exit 1", attempt.History.Last().Detail);
        Assert.Equal(ExecutionHealth.Healthy, attempt.Health);
    }

    [Fact]
    public void WorkersThePoolStopsItselfAreNotFailures()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 3, 4);
        Run(coordinator, attempt, starts);
        coordinator.ResizeWorkerGroup(attempt.Id, 1);
        var cancel = Assert.Single(coordinator.PlanEffects().OfType<CancelWorkers>());
        coordinator.WorkerCancellationCompleted(attempt.Id, cancel.Receipts
            .Select(receipt => new WorkerObservation(receipt.Id, BackendObservationKind.Indeterminate)).ToArray());
        coordinator.ObserveWorkers(attempt.Id, cancel.Receipts
            .Select(receipt => new WorkerObservation(receipt.Id, BackendObservationKind.Canceled)).ToArray());

        // Their submissions stay spent, but they start no backoff: the next early end is replaced at once.
        Assert.Empty(coordinator.PlanEffects());
        clock.Advance(TimeSpan.FromMinutes(1));
        End(coordinator, attempt, starts[0]);
        Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
        Assert.Equal(ExecutionHealth.Healthy, attempt.Health);
    }

    [Fact]
    public void SubmissionsWithoutAReceiptBackOffToo()
    {
        // sbatch exiting non-zero, a timeout or an unparseable reply leaves the submission indeterminate, not failed.
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 1, 100);
        var submittedAt = new List<DateTimeOffset> { clock.GetUtcNow() };
        bool warned = false;
        int unwarned = 0;
        for (var end = clock.GetUtcNow() + TimeSpan.FromHours(3); clock.GetUtcNow() < end; clock.Advance(TimeSpan.FromSeconds(1)))
        {
            foreach (var start in starts)
                coordinator.WorkerStartIndeterminate(attempt.Id, start.OperationId, "sbatch exited with code 1");
            starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
            Assert.True(starts.Length <= 1);
            submittedAt.AddRange(starts.Select(_ => clock.GetUtcNow()));
            bool warning = attempt.HealthDetail?.Contains("ended soon after starting") == true;
            warned |= warning;
            // The warning stays while a probe is in flight, rather than flickering with each submission.
            if (warned && !warning)
                unwarned++;
        }

        // Each retired submission is an early end: one replacement at a time, ever further apart, with a warning.
        var gaps = submittedAt.Zip(submittedAt.Skip(1), (a, b) => b - a).ToArray();
        Assert.True(gaps[^1] > gaps[2] && gaps[2] > gaps[0], string.Join(", ", gaps));
        Assert.InRange(attempt.WorkerGroup.TotalSubmissions, 2, 14);
        Assert.True(warned);
        Assert.Equal(0, unwarned);
    }

    [Fact]
    public void OneIncidentEndingManyWorkersCountsOnce()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 8, 800);
        Run(coordinator, attempt, starts);
        clock.Advance(TimeSpan.FromMinutes(5));

        // One incident (a node drain, say) ends the whole pool in one batch: it is replaced at once, as one early end.
        coordinator.ObserveWorkers(attempt.Id, starts.Select(start =>
            new WorkerObservation(start.OperationId.ToString(), BackendObservationKind.Canceled)).ToArray());
        var replacements = coordinator.PlanEffects().OfType<StartWorker>()
            .Concat(coordinator.PlanEffects().OfType<StartWorker>()).DistinctBy(start => start.OperationId).ToList();
        Assert.Equal(8, replacements.Count);
        Assert.Equal(1, attempt.WorkerGroup.QuickEnds);
        Run(coordinator, attempt, replacements);

        // If the replacements die as well, that is the second early end, and probes go one at a time.
        clock.Advance(TimeSpan.FromMinutes(1));
        coordinator.ObserveWorkers(attempt.Id, replacements.Select(start =>
            new WorkerObservation(start.OperationId.ToString(), BackendObservationKind.Failed)).ToArray());
        Assert.Equal(2, attempt.WorkerGroup.QuickEnds);
        Assert.Empty(coordinator.PlanEffects().OfType<StartWorker>());
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Single(coordinator.PlanEffects().OfType<StartWorker>());
    }

    [Fact]
    public void EndedWorkersDoNotAccumulateInTheSnapshot()
    {
        var clock = new Clock();
        var (coordinator, attempt, starts) = Setup(clock, 1, 1);
        for (int turnover = 0; turnover < 200; turnover++)
        {
            Run(coordinator, attempt, starts);
            clock.Advance(TimeSpan.FromHours(1));
            End(coordinator, attempt, starts[0], BackendObservationKind.Canceled);
            starts = coordinator.PlanEffects().OfType<StartWorker>().ToArray();
            Assert.Single(starts);
        }

        Assert.Equal(201, attempt.WorkerGroup.TotalSubmissions);
        Assert.InRange(attempt.WorkerGroup.Workers.Count, 2, 40);
        var copy = Assert.Single(Restore(coordinator, clock).Attempts);
        Assert.Equal(201, copy.WorkerGroup.TotalSubmissions);
        Assert.Equal(1, copy.WorkerGroup.AliveCount);
    }

    private static void Run(ExecutionCoordinator coordinator, ExecutionAttempt attempt, IEnumerable<StartWorker> starts)
    {
        foreach (var start in starts)
            coordinator.WorkerStarted(attempt.Id, start.OperationId, new BackendReceipt(start.OperationId.ToString()), true);
    }

    private static void End(ExecutionCoordinator coordinator, ExecutionAttempt attempt, StartWorker start,
        BackendObservationKind kind = BackendObservationKind.Failed, bool preempted = false) =>
        coordinator.ObserveWorkers(attempt.Id, [new WorkerObservation(start.OperationId.ToString(), kind, null, preempted)]);

    private static ExecutionCoordinator Restore(ExecutionCoordinator coordinator, Clock clock) => Restore(
        JsonSerializer.Deserialize<ExecutionCoordinatorSnapshot>(JsonSerializer.Serialize(coordinator.CreateSnapshot()))!, clock);

    private static ExecutionCoordinator Restore(ExecutionCoordinatorSnapshot snapshot, Clock clock)
    {
        var restored = new ExecutionCoordinator([Queue], clock);
        restored.Restore(snapshot);
        restored.Recover();
        return restored;
    }

    private static (ExecutionCoordinator Coordinator, ExecutionAttempt Attempt, StartWorker[] Starts)
        Setup(Clock clock, int desired, int limit)
    {
        var coordinator = new ExecutionCoordinator([Queue], clock);
        var attempt = coordinator.RequestRun(new JobAddress(1, 1, 1), 1, ResourceVector.None, true,
            new WorkerGroupRequest(1, desired, limit));
        coordinator.PreparationCompleted(attempt.Id);
        coordinator.PlanEffects();
        coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), true);
        var starts = new List<StartWorker>();
        while (starts.Count < desired)
            starts.AddRange(coordinator.PlanEffects().OfType<StartWorker>()
                .Where(start => starts.All(known => known.OperationId != start.OperationId)));
        return (coordinator, attempt, starts.ToArray());
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-08T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
