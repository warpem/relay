using System.Reflection;
using System.Runtime.CompilerServices;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobExecution;
using Refund.JobQueues;
using Refund.Jobs.Common.Notes.Note;
using Refund.Jobs.Fs.Warp;
using Refund.Services.Core.Repositories;
using Fixture = Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.JobExecution;

[Collection("JobRegistry")]
public class WorkerGroupPreparationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task EveryGroupGetsItsOwnScriptAndIsSubmittedOnItsOwnQueue()
    {
        await using var f = await Fixture.Create(execute: true);
        string submissions = Path.Combine(f.Root, "submissions");
        var live = await f.Manager.CreateClusterQueue(RecordingQueue("Live queue", Path.Combine(submissions, "live")));
        var heavy = await f.Manager.CreateClusterQueue(RecordingQueue("Heavy queue", Path.Combine(submissions, "heavy")));
        var job = Add(f, TwoGroups(live.Id, 2, heavy.Id, 1));

        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        var attempt = Assert.Single(f.Manager.ExecutionAttempts);
        Assert.Equal(
            new[] { ("Live", live.Id, 2, 1, 200, 100), ("Heavy", heavy.Id, 1, 0, 3, 3) },
            attempt.WorkerGroups.Select(group => (group.Name, group.QueueId, group.DesiredCount, group.MinimumSize,
                group.SubmissionLimit, group.SubmissionsPerWorker)));

        await Until(() => Lines(Path.Combine(submissions, "live")).Length == 2 && Lines(Path.Combine(submissions, "heavy")).Length == 1);
        string liveScript = Path.Combine(job.DirectoryPath, "worker_submit.sh");
        string heavyScript = Path.Combine(job.DirectoryPath, "worker_submit.heavy.sh");
        Assert.Equal(new[] { liveScript, liveScript }, Lines(Path.Combine(submissions, "live")));
        Assert.Equal(new[] { heavyScript }, Lines(Path.Combine(submissions, "heavy")));
        // Both queues answered 101 first; each group keeps its own. Live's two starts run concurrently.
        await Until(() => ReceivedReceipts(f) == 3);
        Assert.Equal(new[] { ("Live", "101"), ("Live", "102"), ("Heavy", "101") },
            Receipts(f.Manager.ExecutionAttempts.Single()).OrderBy(item => item.Group == "Heavy").ThenBy(item => item.Receipt));

        string attemptId = attempt.Id.ToString("D");
        string logs = Path.Combine(job.DirectoryPath, "worker_logs");
        Assert.Equal(
            $"#job={job.Id}-worker cores=3 out={Path.Combine(logs, "%j.out")} attempt={attemptId}\nrun live\n",
            File.ReadAllText(liveScript));
        Assert.Equal(
            $"#job={job.Id}-heavy-worker cores=5 out={Path.Combine(logs, "heavy", "%j.out")} attempt={attemptId}\n#gpu\nrun heavy\n",
            File.ReadAllText(heavyScript));
        Assert.True(Directory.Exists(Path.Combine(logs, "heavy")));
    }

    [Fact]
    public async Task AJobWithOneWorkerPoolKeepsTheSinglePoolNames()
    {
        await using var f = await Fixture.Create(execute: true);
        string record = Path.Combine(f.Root, "submissions");
        var queue = await f.Manager.CreateClusterQueue(RecordingQueue("Pool queue", record));
        var job = Add(f, new PooledNote(WorkerGroupDefinition.SinglePool(
            true, queue.Id, 2, [], () => "run workers", logs => Values(logs, 3))));

        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        var attempt = Assert.Single(f.Manager.ExecutionAttempts);
        var group = Assert.Single(attempt.WorkerGroups);
        Assert.Equal((WorkerGroupDefinition.SinglePoolName, queue.Id, 2, 1, 200, 100),
            (group.Name, group.QueueId, group.DesiredCount, group.MinimumSize, group.SubmissionLimit, group.SubmissionsPerWorker));

        await Until(() => Lines(record).Length == 2);
        string script = Path.Combine(job.DirectoryPath, "worker_submit.sh");
        Assert.Equal(new[] { script, script }, Lines(record));
        Assert.Equal(
            $"#job={job.Id}-worker cores=3 out={Path.Combine(job.DirectoryPath, "worker_logs", "%j.out")} " +
            $"attempt={attempt.Id:D}\nrun workers\n",
            File.ReadAllText(script));
        Assert.Equal(new[] { script }, Directory.GetFiles(job.DirectoryPath, "worker_submit*"));
    }

    [Fact]
    public async Task EveryGroupsQueueIsCheckedAndOnlyLaterGroupsAreNamed()
    {
        await using var f = await Fixture.Create();
        var managed = await f.Manager.CreateClusterQueue(new ClusterQueue
        {
            Alias = "Test host", SchedulerType = ClusterScheduler.Managed, SubmissionScriptTemplate = "{{ command }}"
        });
        var local = Queues(f).FindQueue(f.Manager.LocalQueue.Id);

        async Task<string> Refusal(PooledNote job)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Queues(f).QueueJobAsync(Add(f, job), local));
            Assert.Empty(f.Manager.ExecutionAttempts);
            return error.Message;
        }

        Assert.Equal("Worker queue 999 does not exist.", await Refusal(TwoGroups(999, 1, f.Queue.Id, 1)));
        Assert.Equal("Worker pools require an external scheduler queue.", await Refusal(TwoGroups(managed.Id, 1, f.Queue.Id, 1)));
        Assert.Equal("Worker queue 999 of worker group Heavy does not exist.", await Refusal(TwoGroups(f.Queue.Id, 1, 999, 1)));
        Assert.Equal("Worker group Heavy requires an external scheduler queue.", await Refusal(TwoGroups(f.Queue.Id, 1, managed.Id, 1)));
    }

    [Fact]
    public async Task ASinglePoolQueuedWithoutWorkersSubmitsOnceResized()
    {
        await using var f = await Fixture.Create(execute: true);
        string record = Path.Combine(f.Root, "submissions");
        var queue = await f.Manager.CreateClusterQueue(RecordingQueue("Pool queue", record));
        var job = Add(f, new PooledNote(WorkerGroupDefinition.SinglePool(
            true, queue.Id, 0, [], () => "run workers", logs => Values(logs, 3))));

        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        var group = Assert.Single(Assert.Single(f.Manager.ExecutionAttempts).WorkerGroups);
        Assert.Equal((0, 0, 100), (group.DesiredCount, group.SubmissionLimit, group.SubmissionsPerWorker));
        await Until(() => f.Manager.ExecutionAttempts.Single().WorkerGroups.Single().Prepared);

        await Queues(f).ResizeWorkerGroupAsync(job, WorkerGroupDefinition.SinglePoolName, 1);

        await Until(() => Lines(record).Length == 1);
        Assert.Equal(new[] { Path.Combine(job.DirectoryPath, "worker_submit.sh") }, Lines(record));
        Assert.Equal(100, f.Manager.ExecutionAttempts.Single().WorkerGroups.Single().SubmissionLimit);
    }

    [Fact]
    public async Task ResizingAJobsPoolNamesTheGroupWhenItHasSeveral()
    {
        await using var f = await Fixture.Create(execute: true);
        string submissions = Path.Combine(f.Root, "submissions");
        var live = await f.Manager.CreateClusterQueue(RecordingQueue("Live queue", Path.Combine(submissions, "live")));
        var heavy = await f.Manager.CreateClusterQueue(RecordingQueue("Heavy queue", Path.Combine(submissions, "heavy")));
        var job = Add(f, TwoGroups(live.Id, 2, heavy.Id, 0));
        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        await Until(() => f.Manager.ExecutionAttempts.Single().Phase == ExecutionPhase.Running &&
                          Lines(Path.Combine(submissions, "live")).Length == 2);
        var readOnly = job.AsReadOnly();

        Assert.Equal("This job has several worker groups; name one of Live, Heavy.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, readOnly, 3))).Message);
        Assert.Equal("Worker pool size must be at least 1.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, readOnly, 0, "Live"))).Message);
        Assert.Equal("This job has no worker group named Denoiser.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, readOnly, 1, "Denoiser"))).Message);

        // Group names are unique ignoring case; the stored name keeps its casing.
        await f.Manager.ResizeJobPool(f.User, readOnly, 1, "heavy");

        await Until(() => Lines(Path.Combine(submissions, "heavy")).Length == 1);
        Assert.Equal(new[] { ("Live", 2), ("Heavy", 1) },
            f.Manager.ExecutionAttempts.Single().WorkerGroups.Select(group => (group.Name, group.DesiredCount)));
        await Until(() => job.PoolGroups.Length == 2 && job.PoolGroups[1].Desired == 1);
        Assert.Equal(new[] { ("Live", 2, 1), ("Heavy", 1, 0) },
            readOnly.PoolGroups.Select(group => (group.Name, group.Desired, group.MinimumSize)));
        Assert.Equal(3, readOnly.PoolDesiredSize);
        await f.Manager.ResizeJobPool(f.User, readOnly, 0, "Heavy");
        Assert.Equal(0, f.Manager.ExecutionAttempts.Single().WorkerGroups[1].DesiredCount);
    }

    [Fact]
    public async Task ResizingAJobsOnlyPoolNeedsNoGroupName()
    {
        await using var f = await Fixture.Create(execute: true);
        string record = Path.Combine(f.Root, "submissions");
        var queue = await f.Manager.CreateClusterQueue(RecordingQueue("Pool queue", record));
        var job = Add(f, new PooledNote(WorkerGroupDefinition.SinglePool(
            true, queue.Id, 1, [], () => "run workers", logs => Values(logs, 3))));
        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        await Until(() => f.Manager.ExecutionAttempts.Single().Phase == ExecutionPhase.Running && Lines(record).Length == 1);

        await f.Manager.ResizeJobPool(f.User, job.AsReadOnly(), 2);

        await Until(() => Lines(record).Length == 2);
        Assert.Equal(2, Assert.Single(f.Manager.ExecutionAttempts.Single().WorkerGroups).DesiredCount);
        Assert.Equal("Worker pool size must be at least 1.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, job.AsReadOnly(), 0))).Message);
        await Until(() => job.PoolGroups.Length == 1 && job.PoolGroups[0].Desired == 2);
        Assert.Equal(WorkerGroupDefinition.SinglePoolName, job.PoolGroups[0].Name);
    }

    [Fact]
    public async Task ARunningJobWithoutWorkerGroupsHasNoPoolToResize()
    {
        await using var f = await Fixture.Create(execute: true);
        var job = Add(f, new PooledNote());
        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        await Until(() => f.Manager.ExecutionAttempts.Single().Phase == ExecutionPhase.Running);

        Assert.Equal("This job does not have a worker pool.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, job.AsReadOnly(), 2))).Message);
        Assert.Equal("Worker pool size must be at least 1.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ResizeJobPool(f.User, job.AsReadOnly(), 0))).Message);
    }

    [Fact]
    public async Task AGroupTheJobNoLongerDefinesFailsPreparationAndSubmitsNothing()
    {
        await using var f = await Fixture.Create(execute: true);
        string submissions = Path.Combine(f.Root, "submissions");
        var live = await f.Manager.CreateClusterQueue(RecordingQueue("Live queue", Path.Combine(submissions, "live")));
        var heavy = await f.Manager.CreateClusterQueue(RecordingQueue("Heavy queue", Path.Combine(submissions, "heavy")));
        var job = Add(f, TwoGroups(live.Id, 1, heavy.Id, 1));
        job.Ready = false;

        await Queues(f).QueueJobAsync(job, Queues(f).FindQueue(f.Manager.LocalQueue.Id));
        Assert.Equal(ExecutionPhase.WaitingForDependencies, Assert.Single(f.Manager.ExecutionAttempts).Phase);
        job.Groups = job.Groups.Take(1).ToArray();
        job.Ready = true;

        await Until(() => job.Status == JobStatus.Failed);
        Assert.Contains($"Job {job.Id} does not define the worker group Heavy.", File.ReadAllText(job.ErrorFilePath));
        Assert.Empty(Lines(Path.Combine(submissions, "live")));
        Assert.Empty(Lines(Path.Combine(submissions, "heavy")));
    }

    [Fact]
    public async Task AfterARestartALaterGroupsReplacementSubmitsItsOwnScriptOnItsOwnQueue()
    {
        string root = Path.Combine(Path.GetTempPath(), "worker-groups-" + Guid.NewGuid().ToString("N"));
        string submissions = Path.Combine(root, "submissions");
        var manager = Configured(RecordingQueue("Manager queue", Path.Combine(submissions, "manager")), 1);
        var live = Configured(RecordingQueue("Live queue", Path.Combine(submissions, "live")), 2);
        var heavy = Configured(RecordingQueue("Heavy queue", Path.Combine(submissions, "heavy")), 3);
        ExecutionQueuePolicy[] policies = [Policy(manager), Policy(live), Policy(heavy)];
        var job = TwoGroups(live.Id, 2, heavy.Id, 1);
        job.Id = 7;
        job.Space = new Space { RootDirectory = Path.Combine(root, "space") };
        var operations = new RelayExecutionOperations(_ => job, (updated, change) => { change(updated); return Task.CompletedTask; });
        try
        {
            var coordinator = new ExecutionCoordinator(policies);
            var attempt = coordinator.RequestRun(new JobAddress(1, 1, job.Id), manager.Id, ResourceVector.None, true,
                job.Groups.Select(Request).ToArray());
            await operations.PrepareAsync(attempt.CreateSnapshot(), CancellationToken.None);
            coordinator.PreparationCompleted(attempt.Id);
            coordinator.PlanEffects();
            coordinator.StartCompleted(attempt.Id, new BackendReceipt("manager"), isRunning: true);
            foreach (var start in coordinator.PlanEffects().OfType<StartWorker>())
                await Execute(coordinator, operations, start);
            Assert.Equal(new[] { ("Live", "101"), ("Live", "102"), ("Heavy", "101") }, Receipts(attempt.CreateSnapshot()));

            var store = new JsonExecutionStateStore(Path.Combine(root, "execution-state.json"));
            await store.SaveAsync(coordinator.CreateSnapshot(), CancellationToken.None);
            var restored = new ExecutionCoordinator(policies);
            restored.Restore(await store.LoadAsync(CancellationToken.None));
            restored.Recover();
            restored.ObserveWorkers(attempt.Id, "Heavy",
                [new WorkerObservation("101", BackendObservationKind.Failed, Preempted: true)]);

            var replacement = Assert.Single(restored.PlanEffects().OfType<StartWorker>());
            Assert.Equal("Heavy", replacement.Group);
            await Execute(restored, operations, replacement);

            string liveScript = Path.Combine(job.DirectoryPath, "worker_submit.sh");
            string heavyScript = Path.Combine(job.DirectoryPath, "worker_submit.heavy.sh");
            Assert.Equal(new[] { liveScript, liveScript }, Lines(Path.Combine(submissions, "live")));
            Assert.Equal(new[] { heavyScript, heavyScript }, Lines(Path.Combine(submissions, "heavy")));
            var groups = restored.Attempts.Single().CreateSnapshot().WorkerGroups;
            Assert.Equal(new[] { ("101", WorkerPhase.Running), ("102", WorkerPhase.Running) },
                groups[0].Workers.Select(worker => (worker.Receipt.Id, worker.Phase)));
            Assert.Equal(new[] { ("101", WorkerPhase.Ended), ("102", WorkerPhase.Running) },
                groups[1].Workers.Select(worker => (worker.Receipt.Id, worker.Phase)));
        }
        finally
        {
            await operations.ShutdownAsync(CancellationToken.None);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AWarpToolsJobsWorkersCarryItsSchedulerJobName()
    {
        string root = Path.Combine(Path.GetTempPath(), "worker-groups-" + Guid.NewGuid().ToString("N"));
        var queue = Configured(RecordingQueue("Pool queue", Path.Combine(root, "submissions")), 2);
        var job = new WarpJob { Id = 3, Space = new Space { Id = 2, RootDirectory = root, Project = new Project { Id = 1 } } };
        job.PoolQueueId = queue.Id;
        var operations = new RelayExecutionOperations(_ => job, (updated, change) => { change(updated); return Task.CompletedTask; });
        try
        {
            var coordinator = new ExecutionCoordinator(
                [new ExecutionQueuePolicy(-1, ExecutionBackendKind.Local), Policy(queue)]);
            var attempt = coordinator.RequestRun(new JobAddress(1, 2, job.Id), -1, ResourceVector.None, true,
                [Request(SinglePool.Definition(job))]);

            await operations.PrepareAsync(attempt.CreateSnapshot(), CancellationToken.None);

            string script = File.ReadAllText(Path.Combine(job.DirectoryPath, "worker_submit.sh"));
            Assert.StartsWith($"#job={job.Id}-worker cores=", script);
            Assert.Contains($"attempt={attempt.Id:D}\n#gpu\n", script);
            Assert.Contains("WarpWorker2 --queue-dir", script);
        }
        finally
        {
            await operations.ShutdownAsync(CancellationToken.None);
            Directory.Delete(root, true);
        }
    }

    // A queue that records each submitted script path and answers with Slurm job ids 101, 102, ..., so two such
    // queues hand out the same ids.
    private static ClusterQueue RecordingQueue(string alias, string record) => new()
    {
        Alias = alias,
        QueueType = JobQueueType.GPU,
        SchedulerType = ClusterScheduler.Slurm,
        SubmissionScriptTemplate = "#job={{ job_id }} cores={{ n_cores }} out={{ std_out }} attempt={{ attempt_id }}\n" +
                                   "{{ gpu }}#gpu\n{{ /gpu }}{{ command }}\n",
        SubmitJobTemplate = $"mkdir -p '{Path.GetDirectoryName(record)}' && printf '%s\\n' '{{{{ script_path_abs }}}}' >> '{record}' && " +
                            $"printf 'Submitted batch job %s' $(( 100 + $(wc -l < '{record}') ))",
        StatusJobTemplate = "printf RUNNING",
        AbortJobTemplate = "true"
    };

    private static ClusterQueue Configured(ClusterQueue queue, int id)
    {
        queue.Id = id;
        return queue;
    }

    private static ExecutionQueuePolicy Policy(ClusterQueue queue) =>
        new(queue.Id, ExecutionBackendKind.ExternalScheduler, BackendConfiguration: queue.ToJson().ToJsonString());

    // The request QueueRepository builds for a group.
    private static WorkerGroupRequest Request(WorkerGroupDefinition group) => new(group.Name, group.QueueId, group.Size,
        group.MinimumSize, group.Size * group.SubmissionsPerWorker, group.SubmissionsPerWorker);

    // Runs one worker start through the operations and reports its outcome, as the runtime does.
    private static async Task Execute(ExecutionCoordinator coordinator, RelayExecutionOperations operations, StartWorker start)
    {
        var attempt = coordinator.Attempts.Single(candidate => candidate.Id == start.AttemptId).CreateSnapshot();
        var group = attempt.WorkerGroups.Single(candidate => candidate.Name == start.Group);
        var result = await operations.StartWorkerAsync(attempt, group, start.OperationId, CancellationToken.None);
        coordinator.WorkerStarted(attempt.Id, group.Name, start.OperationId, result.Receipt, isRunning: true);
    }

    private static (string Group, string Receipt)[] Receipts(ExecutionAttemptSnapshot attempt) =>
        attempt.WorkerGroups.SelectMany(group => group.Workers.Select(worker => (group.Name, worker.Receipt!.Id))).ToArray();

    private static int ReceivedReceipts(Fixture f) => f.Manager.ExecutionAttempts
        .Sum(attempt => attempt.WorkerGroups.Sum(group => group.Workers.Count(worker => worker.Receipt != null)));

    private static string[] Lines(string path) => File.Exists(path) ? File.ReadAllLines(path) : [];

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The worker groups were not submitted.");
            await Task.Delay(50);
        }
    }

    private static QueueRepository Queues(Fixture f) => Fixture.Field<QueueRepository>(f.Manager, "_queueRepository");

    private static int _nextId = 990;

    // Adds the test-only job to the facade's space, with a read-only wrapper, as no production job type is registered.
    private static PooledNote Add(Fixture f, PooledNote job)
    {
        job.Id = Interlocked.Increment(ref _nextId);
        job.UpdatedBy = f.Job.Mutable.UpdatedBy;
        f.Job.Mutable.Space.AddJob(job, null);
        var wrappers = (ConditionalWeakTable<Job, ReadOnlyJob>)typeof(Job)
            .GetField("ReadOnlyCache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        wrappers.Add(job, new TestReadOnlyJob(job));
        return job;
    }

    private sealed class TestReadOnlyJob(Job job) : ReadOnlyJob(job);

    // Live keeps at least one worker; Heavy may be resized to none.
    private static PooledNote TwoGroups(int liveQueue, int liveSize, int heavyQueue, int heavySize) => new(
        new WorkerGroupDefinition("Live", liveQueue, liveSize, 1, 100, [], () => "run live", logs => Values(logs, 3)),
        new WorkerGroupDefinition("Heavy", heavyQueue, heavySize, 0, 3, ["gpu"], () => "run heavy", logs => Values(logs, 5)));

    private static Dictionary<string, string> Values(string logs, int cores) =>
        new() { ["n_cores"] = cores.ToString(), ["std_out"] = Path.Combine(logs, "%j.out") };

    // A local job whose run lasts until it is canceled. Ready holds it back from preparation.
    private sealed class PooledNote(params WorkerGroupDefinition[] groups) : Note, IPooledJob, ILocalJob
    {
        public WorkerGroupDefinition[] Groups { get; set; } = groups;
        public bool Ready { get; set; } = true;
        public IReadOnlyList<WorkerGroupDefinition> WorkerGroups => Groups;
        public override bool IsReadyToStage() => Ready && base.IsReadyToStage();

        public int PoolWorkersAlive { get; set; }
        public int PoolWorkersRunning { get; set; }
        public int PoolWorkersSubmitted { get; set; }

        void ILocalJob.RunLocal(CancellationToken token) => token.WaitHandle.WaitOne();
    }
}
