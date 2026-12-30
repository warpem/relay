using System.Text.Json;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobExecution;
using Refund.JobQueues;
using Refund.JobResources;
using Refund.Jobs.Common.Notes.Note;
using Refund.Jobs.Fs.Warp;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Tools;
using static Refund.Tests.JobExecution.WarpFacade;
using Fixture = Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.JobExecution;

[Collection("JobRegistry")]
public sealed class WarpLifecycleTests
{
    [Fact]
    public void WarpSessionDoesNotStarveExportsOnASingleSlotLocalQueue()
    {
        var local = new LocalQueue();
        var warpResources = QueueRepository.RequestFor(new WarpJob(), local);
        var exportResources = QueueRepository.RequestFor(new WarpParticlesExportJob(), local);
        Assert.Equal(ResourceVector.None, warpResources);
        Assert.Equal(new ResourceVector(1, 0, 0), exportResources);
        Assert.Equal(exportResources, QueueRepository.RequestFor(new Note(), local));
        Assert.Throws<InvalidOperationException>(() => QueueRepository.RequestFor(new InvalidSlotJob(), local));
        var coordinator = new ExecutionCoordinator([new ExecutionQueuePolicy(-1, ExecutionBackendKind.Local, new ResourceVector(1, 0, 0))]);
        var warpRun = coordinator.RequestRun(new(1, 1, 1), -1, warpResources, true);
        coordinator.PreparationCompleted(warpRun.Id);
        Assert.Contains(coordinator.PlanEffects(), effect => effect is StartExecution { AttemptId: var id } && id == warpRun.Id);
        coordinator.StartCompleted(warpRun.Id, new BackendReceipt("warp"), isRunning: true);
        var export = coordinator.RequestRun(new(1, 1, 2), -1, exportResources, true);
        coordinator.PreparationCompleted(export.Id);
        Assert.Contains(coordinator.PlanEffects(), effect => effect is StartExecution { AttemptId: var id } && id == export.Id);
        coordinator.StartCompleted(export.Id, new BackendReceipt("export"), isRunning: true);
        var ordinary = coordinator.RequestRun(new(1, 1, 3), -1, exportResources, true);
        coordinator.PreparationCompleted(ordinary.Id);
        Assert.DoesNotContain(coordinator.PlanEffects(), effect => effect is StartExecution { AttemptId: var id } && id == ordinary.Id);
    }

    [Fact]
    public async Task ResumePreservesResultsButDiscardsPreviousAttemptTasks()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-resume-" + Guid.NewGuid());
        var space = new Space { Id = 2, RootDirectory = root, Project = new Project { Id = 1 } };
        var job = new WarpJob { Id = 3, Space = space };
        Directory.CreateDirectory(job.Identity.QueueDirectory);
        File.WriteAllText(Path.Combine(job.DirectoryPath, "warp-mini.json"), "saved state");
        File.WriteAllText(Path.Combine(job.Identity.QueueDirectory, "stale-task.json"), "old work");
        Assert.NotNull(job.PortsIn);
        var restored = new WarpJob { Space = space };
        restored.ReadFromJson(job.ToJson());
        Assert.NotNull(restored.PortsIn);
        var operations = Operations(restored);
        try
        {
            await operations.PrepareAsync(Attempt(), CancellationToken.None);
            Assert.Equal("saved state", File.ReadAllText(Path.Combine(job.DirectoryPath, "warp-mini.json")));
            Assert.Empty(Directory.EnumerateFiles(job.Identity.QueueDirectory));
            Assert.True(restored.ControlsOwnExecution);
        }
        finally { await operations.ShutdownAsync(CancellationToken.None); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OrdinaryLocalPreparationStillResetsItsDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "relay-normal-" + Guid.NewGuid());
        var job = new Note { Id = 3, Space = new Space { RootDirectory = root } };
        Directory.CreateDirectory(job.DirectoryPath);
        string stale = Path.Combine(job.DirectoryPath, "old.result");
        File.WriteAllText(stale, "old result");
        var operations = Operations(job);
        try { await operations.PrepareAsync(Attempt(), CancellationToken.None); Assert.False(File.Exists(stale)); }
        finally { await operations.ShutdownAsync(CancellationToken.None); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchedulerQueueingIsRefusedAndKeepsTheSession(bool managed)
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 1, 1, 8);
        var queue = managed ? await f.Manager.CreateClusterQueue(new ClusterQueue { Alias = "Test host", SchedulerType = ClusterScheduler.Managed, SubmissionScriptTemplate = "{{ command }}" }) : f.Queue;
        string marker = Path.Combine(f.Job.DirectoryPath, "marker.txt");
        File.WriteAllText(marker, "session result");
        var error = await Record.ExceptionAsync(() => f.Manager.QueueClusterJob(f.User, f.Job, queue));
        await UntilPrepared(f);
        Assert.True(File.Exists(marker), "Preparing the session for the scheduler deleted its directory.");
        Assert.True(File.Exists(Path.Combine(f.Job.DirectoryPath, "warp-mini.json")));
        Assert.Contains("Queue it locally", Assert.IsType<InvalidOperationException>(error).Message);
        // Nor below DataManager: every way of queuing goes through QueueRepository, so a future caller cannot skip the rule.
        var queues = Field<QueueRepository>(f.Manager, "_queueRepository");
        await Assert.ThrowsAsync<InvalidOperationException>(() => queues.QueueJobAsync(f.Job.Mutable, queues.FindQueue(queue.Id)));
        Assert.Empty(f.Manager.ExecutionAttempts);
        Assert.Equal(JobStatus.Building, f.Job.Status);
    }

    [Fact]
    public async Task LocalOnlyJobIsRefusedByClusterQueues()
    {
        // A cluster queue used to accept it, submit an empty script and mark the job Finished without its output.
        await using var f = await Fixture.Create();
        var template = new Refund.Jobs.M.CreatePopulation.CreatePopulation { PopulationName = "p", Status = JobStatus.Building };
        var job = await f.Manager.CreateJob(f.User, f.View, template.TypeGuid, template);
        var error = await Record.ExceptionAsync(() => f.Manager.QueueClusterJob(f.User, job, f.Queue));
        Assert.Contains("Queue it locally", Assert.IsType<InvalidOperationException>(error).Message);
        Assert.Empty(f.Manager.ExecutionAttempts);
        Assert.Equal(JobStatus.Building, job.Status);
    }

    [Fact]
    public async Task LocalQueueingStartsTheSessionAsStartProcessingDoes()
    {
        // MCP's queue_job without a queue id. The generic path skipped the session's checks and could not resume a pause.
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var cpu = await f.Manager.CreateClusterQueue(SchedulerQueue("Test CPU", JobQueueType.CPU));
        await f.Manager.UpdateJobParameters(f.User, f.Job, job => ((WarpJob)job).PoolQueueId = cpu.Id); // configure_job can name any queue
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.QueueLocalJob(f.User, f.Job));
        Assert.Empty(f.Manager.ExecutionAttempts);
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 3, 1, 8);
        await f.Manager.UpdateJob(f.User, f.Job, job => job.Status = JobStatus.Aborted); // Paused
        await f.Manager.QueueLocalJob(f.User, f.Job);
        var attempt = Assert.Single(f.Manager.ExecutionAttempts);
        Assert.Equal((f.Manager.LocalQueue.Id, f.Queue.Id, 3), (attempt.QueueId, attempt.WorkerGroups.Single().QueueId, attempt.WorkerGroups.Single().DesiredCount));
        Assert.NotEqual(JobStatus.Aborted, f.Job.Status);
        await f.Manager.StopLiveSession(f.User, f.Job);
    }

    [Fact]
    public async Task RefusedResumeLeavesTheSessionPaused()
    {
        // configure_job ignores field minimums, so queue_job is where a bad worker setup is found.
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 1, 1, 8);
        await f.Manager.UpdateJob(f.User, f.Job, job => job.Status = JobStatus.Aborted); // Paused
        await f.Manager.UpdateJobParameters(f.User, f.Job, job => ((WarpJob)job).PerDevice = 0);
        await Assert.ThrowsAnyAsync<Exception>(() => f.Manager.QueueLocalJob(f.User, f.Job));
        Assert.Equal(JobStatus.Aborted, f.Job.Status);
        await f.Manager.UpdateJobParameters(f.User, f.Job, job => { ((WarpJob)job).PerDevice = 1; ((WarpJob)job).NGpus = 0; });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.QueueLocalJob(f.User, f.Job));
        Assert.Equal("At least one GPU worker is required.", error.Message);
        Assert.Equal(JobStatus.Aborted, f.Job.Status);
        Assert.Empty(f.Manager.ExecutionAttempts);
    }

    [Fact]
    public async Task LocalQueueingUsesTheWorkerSetupCommittedBeforeIt()
    {
        // A worker change committed while queue_job waits for the lock is used, not overwritten with what it read before.
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 3, 1, 8);
        var commands = Field<SemaphoreSlim>(f.Manager, "_globalLock");
        await commands.WaitAsync();
        Task queued;
        try
        {
            queued = f.Manager.QueueLocalJob(f.User, f.Job);
            ((WarpJob)f.Job.Mutable).NGpus = 5; // what ConfigureLiveSessionWorkers or ResizeLiveSession would commit, holding the lock
        }
        finally { commands.Release(); }
        await queued;
        Assert.Equal(5, Assert.Single(f.Manager.ExecutionAttempts).WorkerGroups.Single().DesiredCount);
        Assert.Equal(5, f.Job.NGpus);
        await f.Manager.StopLiveSession(f.User, f.Job);
    }

    [Fact]
    public async Task FactoryRunStartsASessionOnlyLocallyAndQueuesNothingIfItIsRefused()
    {
        await using var f = await Fixture.Create();
        var (instance, session, note) = await FactorySession(f);
        string checkpoint = Path.Combine(session.DirectoryPath, "warp-mini.json");
        void NothingQueued()
        {
            Assert.Empty(f.Manager.ExecutionAttempts);
            Assert.Equal((JobStatus.Building, JobStatus.Building), (session.Status, note.Status));
            Assert.Empty(instance.GetEvents(EventType.WaitingStarted));
        }

        // A new sub-job's worker queue was never set (the UI picks one, a factory run does not).
        Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => f.Manager.RunFactoryInstance(f.User, instance, new())));
        NothingQueued();
        // A CPU worker queue is refused as Start processing refuses it.
        var cpu = await f.Manager.CreateClusterQueue(SchedulerQueue("Test CPU", JobQueueType.CPU));
        await f.Manager.UpdateJobParameters(f.User, session, job => ((WarpJob)job).PoolQueueId = cpu.Id);
        Assert.IsType<InvalidOperationException>(await Record.ExceptionAsync(() => f.Manager.RunFactoryInstance(f.User, instance, new())));
        NothingQueued();
        // A scheduler queue for the session itself is refused, and its directory survives.
        await f.Manager.ConfigureLiveSessionWorkers(f.User, session, f.Queue.Id, 1, 1, 8);
        var error = await Record.ExceptionAsync(() => f.Manager.RunFactoryInstance(f.User, instance, new() { [session.Id] = f.Queue.Id }));
        await UntilPrepared(f);
        Assert.True(File.Exists(checkpoint), "Preparing the session for the scheduler deleted its directory.");
        Assert.IsType<InvalidOperationException>(error);
        NothingQueued();
        // Run locally, both start, the session on the workers it is configured for.
        await f.Manager.RunFactoryInstance(f.User, instance, new());
        Assert.Equal(2, f.Manager.ExecutionAttempts.Count(a => a.QueueId == f.Manager.LocalQueue.Id));
        Assert.Equal(f.Queue.Id, Assert.Single(f.Manager.ExecutionAttempts, a => a.WorkerGroups.Length > 0).WorkerGroups.Single().QueueId);
        Assert.Single(instance.GetEvents(EventType.WaitingStarted));
        await f.Manager.StopLiveSession(f.User, session);
    }

    /// <summary>A factory instance of a Warp session, set up on the fixture's folder, and with <paramref name="note"/> a note.</summary>
    private static async Task<(ReadOnlyFactoryInstance Instance, ReadOnlyWarpJob Session, ReadOnlyNote? Note)> FactorySession(Fixture f, bool note = true)
    {
        var definition = await f.Manager.CreateFactoryDefinition(f.User, f.Job.Space);
        await f.Manager.UpdateFactoryDefinition(f.User, f.Job.Space, definition, d => { d.SubJobs.Add(new WarpJob { Id = 1 }); if (note) d.SubJobs.Add(new Note { Id = 2 }); });
        var instance = await f.Manager.CreateFactoryInstance(f.User, f.View, definition.Id);
        var session = Assert.Single(instance.SubJobs.OfType<ReadOnlyWarpJob>());
        await f.Manager.ApplyWarpSettings(f.User, session, new WarpSettings().In(path: f.Root));
        return (instance, session, note ? Assert.Single(instance.SubJobs.OfType<ReadOnlyNote>()) : null);
    }

    [Theory]
    [InlineData(JobStatus.Aborted)]
    [InlineData(JobStatus.Interrupted)]
    [InlineData(JobStatus.Failed)]
    public async Task ClearFailedKeepsResumableSessions(JobStatus stopped)
    {
        // Paused, or stopped by an error: Start processing resumes the session from its results either way.
        await using var f = await Fixture.Create();
        var (instance, session, note) = await FactorySession(f);
        string checkpoint = Path.Combine(session.DirectoryPath, "warp-mini.json");
        await f.Manager.UpdateJob(f.User, session, job => job.Status = stopped);
        await f.Manager.UpdateJob(f.User, note, job => job.Status = stopped);
        Assert.False(DataManager.IsClearedAsFailed(session));
        Assert.True(DataManager.IsClearedAsFailed(note));
        await f.Manager.ClearFailedFactoryInstance(f.User, instance);
        Assert.Equal((stopped, JobStatus.Building), (session.Status, note.Status));
        Assert.True(File.Exists(checkpoint), "Clear failed deleted the session's results.");
    }

    [Fact]
    public async Task InjectedAsyncLocalRunnerIsOwnedAndCanceledByExecution()
    {
        string root = Path.Combine(Path.GetTempPath(), "relay-warp-runner-" + Guid.NewGuid());
        var job = new WarpJob { Id = 3, Space = new Space { RootDirectory = root, Project = new Project() } };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new RelayExecutionOperations(_ => job, (j, action) => { action(j); return Task.CompletedTask; },
            async (_, token) => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); } finally { exited.SetResult(); } });
        try
        {
            await operations.StartAsync(Attempt(), [], CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BackendObservationKind.Running, (await operations.ObserveAsync(Attempt(), CancellationToken.None)).Kind);
            await operations.ShutdownAsync(CancellationToken.None);
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await operations.ShutdownAsync(CancellationToken.None); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OwnedSessionAppliesSettingsAndRejectsDuplicateStartWithoutDiscardingState()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var checkpoint = Path.Combine(f.Job.DirectoryPath, "warp-mini.json");
        await f.Manager.StartLiveSession(f.User, f.Job, f.Queue.Id, 2);
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings { Pixel = 2, TargetPixelSize = 2 }.In(path: f.Root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.StartLiveSession(f.User, f.Job, f.Queue.Id, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 2, 1, 8));
        var activeSession = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ClearJob(f.User, f.Job));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.DeleteJob(f.User, f.Job));
        Assert.Same(activeSession, f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings));
        Assert.Equal(2m, f.Job.Settings.Pixel);Assert.Equal(2m, activeSession.Settings.Pixel);
        Assert.True(File.Exists(checkpoint));
        await f.Manager.StopLiveSession(f.User, f.Job);
        Assert.True(File.Exists(checkpoint));
    }

    [Theory]
    [InlineData(UserRole.Viewer)]
    [InlineData(UserRole.User)]
    public async Task ReadOnlyAndUnrelatedUsersCannotMutateWarpSessions(UserRole role)
    {
        await using var f = await Fixture.Create();
        var other = await f.Manager.CreateUser(new User { Name = "Other", Role = role });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.StartLiveSession(other, f.Job, f.Queue.Id, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.StopLiveSession(other, f.Job));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.ResizeLiveSession(other, f.Job, 2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.ApplyWarpSettings(other, f.Job, new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.UpdateLiveSession(other, f.Job, (WarpSession session) => session.Train()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.ExportWarpJob(other, f.Job, false));
        // Nor through the generic job commands (the card menu, MCP's abort_job, clear_job, delete_job, resize_job_pool).
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        string checkpoint = Path.Combine(f.Job.DirectoryPath, "warp-mini.json");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.ClearJob(other, f.Job));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.DeleteJob(other, f.Job));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.UpdateJobParameters(other, f.Job, job => ((WarpJob)job).NGpus = 9));
        Assert.True(File.Exists(checkpoint));
        Assert.Equal(JobStatus.Building, f.Job.Status);
        Assert.NotEqual(9, f.Job.NGpus);
        Assert.NotNull(Field<DataRepository>(f.Manager, "_dataRepository").FindJob(f.Job.Space.Project.Id, f.Job.Space.Id, f.Job.Id));
        await f.Manager.StartLiveSession(f.User, f.Job, f.Queue.Id, 2);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.AbortJob(other, f.Job));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.ResizeJobPool(other, f.Job, 1));
        Assert.Equal(2, Assert.Single(f.Manager.ExecutionAttempts).WorkerGroups.Single().DesiredCount);
        await f.Manager.StopLiveSession(f.User, f.Job);
    }

    [Fact]
    public async Task AViewOpeningDuringAClearCannotKeepTheOldCatalog()
    {
        // Clear took the session out before the job read as Clearing, and saving it takes a while: a view that opened
        // meanwhile loaded the old checkpoint again, and kept it as the cleared job's session.
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        AddExportableMovie(f, session, 0);
        session.Apply(session.Settings);
        var gate = Field<SemaphoreSlim>(Field<SessionStateFile>(session, "_stateFile"), "_gate"); gate.Wait();
        Task clear;
        try
        {
            clear = Task.Run(() => f.Manager.ClearJob(f.User, f.Job));
            for (int i = 0; i < 500 && f.Manager.WarpSessions.IsCurrent(session); i++) await Task.Delay(10);
            Assert.False(f.Manager.WarpSessions.IsCurrent(session));
            // What the Warp view does when it opens or hears of an update.
            if (f.Job.Status is not (JobStatus.Clearing or JobStatus.Deleted))
                try { f.Manager.WarpSessions.Acquire(f.Job.Identity, f.Job.Settings).Dispose(); } catch (InvalidOperationException) { }
        }
        finally { gate.Release(); }
        await clear;
        Assert.Equal(JobStatus.Building, f.Job.Status);
        Assert.Empty(f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings).Movies);
    }

    // Clearing or deleting a session first saves its state file, which can take minutes for a large one, then deletes its
    // folder: the job shows each phase while it lasts, and the deletion counts its files.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingASessionShowsSavingCountingThenDeleting(bool delete)
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        AddExportableMovie(f, session, 0);
        string results = Path.Combine(f.Job.DirectoryPath, "results");
        Directory.CreateDirectory(results);
        for (int i = 0; i < 300; i++) File.WriteAllText(Path.Combine(results, $"{i}.txt"), "x");
        // Handlers read the job as it is when they run, so a step can show up more than once or not at all.
        var steps = new List<RemovalStep>();
        var subscription = f.Manager.JobRemovalProgress.Add(GroupName.SpecificJob(f.Job), args =>
        {
            if (args.Object.Removal is { } step) lock (steps) steps.Add(step);
            return Task.CompletedTask;
        });
        var gate = Field<SemaphoreSlim>(Field<SessionStateFile>(session, "_stateFile"), "_gate"); gate.Wait();
        Task removing;
        RemovalProgress progress;
        try
        {
            removing = Task.Run(() => delete ? f.Manager.DeleteJob(f.User, f.Job) : f.Manager.ClearJob(f.User, f.Job));
            WaitUntil(() => { lock (steps) return steps.Count > 0; }, "the saving phase was published");
            lock (steps) Assert.Equal(new RemovalStep(RemovalProgress.SavingSessionState, 0, null), steps[0]);
            progress = f.Job.Mutable.RemovalProgress;
            Assert.NotNull(progress);
            // The session cannot load again while it is removed.
            Assert.Throws<InvalidOperationException>(() => f.Manager.WarpSessions.Acquire(f.Job.Identity, f.Job.Settings));
        }
        finally { gate.Release(); }
        await removing;
        subscription.Unsubscribe();

        var last = progress.Current;
        Assert.Equal(RemovalProgress.DeletingFiles, last.Phase);
        Assert.True(last.Total >= 300, $"counted {last.Total}");
        Assert.Equal(last.Total, last.Done);
        Assert.Null(f.Job.Removal);
        string[] order = [RemovalProgress.SavingSessionState, RemovalProgress.CountingFiles, RemovalProgress.DeletingFiles];
        lock (steps)
        {
            var phases = steps.Select(step => Array.IndexOf(order, step.Phase)).ToList();
            Assert.DoesNotContain(-1, phases);
            Assert.Equal(phases.Order(), phases);
        }
        if (delete) Assert.False(Directory.Exists(f.Job.DirectoryPath));
        else
        {
            Assert.Equal(JobStatus.Building, f.Job.Status);
            Assert.False(Directory.Exists(results));
        }
    }

    [Fact]
    public async Task ADeletedSessionIsGoneBeforeItsDeletionIsPublished()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        AddExportableMovie(f, f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings), 0);
        var published = new TaskCompletionSource<JobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = f.Manager.JobDeleted.Add(GroupName.SpecificJob(f.Job), args =>
        {
            published.TrySetResult(args.Object.Status);
            return Task.CompletedTask;
        });

        await f.Manager.DeleteJob(f.User, f.Job);
        var status = await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        subscription.Unsubscribe();

        // Views handling the deletion see the job as deleted, so a live session's view leases nothing for it.
        Assert.Equal(JobStatus.Deleted, status);
        Assert.Null(f.Job.Removal);
        Assert.DoesNotContain(f.Manager.WarpSessions.LoadedSessions, loaded => loaded.Key == f.Job.Identity.Key);
        Assert.False(Directory.Exists(f.Job.DirectoryPath));
    }

    [Fact]
    public async Task ANewJobNeverAdoptsADeletedSessionsFolder()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        AddExportableMovie(f, f.Manager.WarpSessions.GetOrCreate(f.Job.Identity), 0);
        f.Manager.WarpSessions.Remove(f.Job.Identity); // saves the checkpoint and its summary
        string folder = f.Job.DirectoryPath;
        var files = new[] { "warp-mini.json", WarpSession.SummaryFile }.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(folder, name)));
        int deleted = f.Job.Id;
        await f.Manager.DeleteJob(f.User, f.Job);
        // The deletion has not reached the session's files yet (it takes minutes for a large one), or Relay stopped during it.
        Directory.CreateDirectory(folder);
        foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(folder, name), bytes);
        var next = (ReadOnlyWarpJob)await f.Manager.CreateJob(f.User, f.View, WarpJob.GuidString);
        Assert.NotEqual(deleted, next.Id);
        Assert.Null(f.Manager.WarpSessions.GetSummary(next.Identity));
        using var lease = f.Manager.WarpSessions.Acquire(next.Identity, next.Settings);
        Assert.Empty(lease.Session.Movies);
        Assert.Equal("", lease.Session.Settings.Folders[0].Path);
    }

    [Fact]
    public async Task ASpaceFolderCannotBeAttachedTwice()
    {
        // Saves are batched, so the first space's space.relay may not exist yet when the second is created there.
        await using var f = await Fixture.Create();
        var project = await f.Manager.CreateProject(f.User);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.CreateSpace(f.User, project, new Space { RootDirectory = f.Job.Space.RootDirectory + Path.DirectorySeparatorChar }));
        if (!OperatingSystem.IsWindows())
        {
            // Nor through a link, created or reconnected.
            f.Manager.FlushChanges();
            string link = Path.Combine(f.Root, "alias");
            Directory.CreateSymbolicLink(link, f.Job.Space.RootDirectory);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.CreateSpace(f.User, project, new Space { RootDirectory = link }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ReconnectSpace(f.User, project, Path.Combine(link, "space.relay")));
        }
        Assert.Empty(f.Manager.Projects.Single(p => p.Id == project.Id).Spaces);
        await f.Manager.CreateSpace(f.User, project, new Space { RootDirectory = Path.Combine(f.Root, "other") });
    }

    [Theory]
    [InlineData(UserRole.Viewer)]
    [InlineData(UserRole.User)]
    public async Task ReadOnlyAndUnrelatedUsersCannotRunOrDeleteAFactorysWarpSession(UserRole role)
    {
        await using var f = await Fixture.Create();
        var other = await f.Manager.CreateUser(new User { Name = "Other", Role = role });
        var (instance, session, _) = await FactorySession(f, note: false);
        await f.Manager.ConfigureLiveSessionWorkers(f.User, session, f.Queue.Id, 1, 1, 8);
        string checkpoint = Path.Combine(session.DirectoryPath, "warp-mini.json");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.RunFactoryInstance(other, instance, new()));
        Assert.Empty(f.Manager.ExecutionAttempts);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Manager.DeleteFactoryInstance(other, f.Job.Space, instance));
        Assert.NotNull(Field<DataRepository>(f.Manager, "_dataRepository").FindJob(session.Space.Project.Id, session.Space.Id, session.Id));
        Assert.True(File.Exists(checkpoint));
        // The owner still can.
        await f.Manager.RunFactoryInstance(f.User, instance, new());
        Assert.Single(f.Manager.ExecutionAttempts);
        await f.Manager.StopLiveSession(f.User, session);
    }

    [Fact]
    public async Task ClearingKeepsSettingsAndFilterThresholdsButNotResults()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings { Pixel = 2, TargetPixelSize = 2, ParticleBounds = new(.3, .9, 0, null) }.In(path: f.Root));
        await f.Manager.UpdateLiveSession(f.User, f.Job, (WarpSession s) => { s.FilterMetric("ctf-max", 3.5); s.FilterMetric("ctf-signal-min", 7); s.FilterMetric("astigmatism", 2); });
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        Field<List<WarpMovie>>(session, "_movies").Add(new WarpMovie { Index = 0, Id = "movie", Name = "movie.mrc", InputPath = Path.Combine(f.Root, "movie.mrc") });
        session.SetDisposition([0], WarpDisposition.Exclude);
        await f.Manager.ClearJob(f.User, f.Job);
        var cleared = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        Assert.NotSame(session, cleared);
        Assert.Empty(cleared.Movies);
        Assert.Equal((3.5, 7.0, 2.0), (cleared.MaxCtf, cleared.MinCtfSignal, cleared.MaxAstigmatismSigma));
        Assert.Equal((2m, f.Root), (cleared.Settings.Pixel, cleared.Settings.Folders[0].Path));
        Assert.Equal(new WarpParticleBounds(.3, .9, 0, null), cleared.Settings.ParticleBounds);
        // A second clear keeps them too, now from the checkpoint the cleared session saved.
        await f.Manager.ClearJob(f.User, f.Job);
        Assert.Equal(3.5, f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings).MaxCtf);
    }

    [Fact]
    public async Task StoppedPoolConfigurationPersistsWithoutStartingWorkers()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 3, 2, 12);
        await f.Manager.ResizeLiveSession(f.User, f.Job, 5);
        Assert.Equal(5, f.Job.NGpus);
        Assert.Equal(2, f.Job.PerDevice);
        Assert.Equal(f.Queue.Id, f.Job.PoolQueueId);
        Assert.Equal(JobStatus.Building, f.Job.Status);
    }

    [Fact]
    public async Task ExportWithNothingToExportCreatesNoJob()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportWarpJob(f.User, f.Job, true));
        Assert.Equal(WarpSession.NothingToExport(true), error.Message);
        Assert.DoesNotContain(f.Job.Space.Jobs, j => j is ReadOnlyWarpExportJob);
        Assert.False(f.Manager.WarpSessions.GetOrCreate(f.Job.Identity).Exporting);
        await f.Manager.ClearJob(f.User, f.Job);
    }

    // Session commands wait for the session's own lock, which processing can hold for a while: every other command used
    // to wait for them too, holding DataManager's lock all the while.
    [Fact]
    public async Task ASessionUpdateRunsOutsideTheCommandLock()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        bool otherFinished = await f.Manager.UpdateLiveSession(f.User, f.Job, (WarpSession _) => f.Manager.CreateView(f.User, f.Job.Space).Wait(TimeSpan.FromSeconds(5)));
        Assert.True(otherFinished, "A command waited for a session update to finish.");
    }

    [Fact]
    public async Task AnExportCountsWhatItWouldTakeOutsideTheCommandLock()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        Task export;
        using (HoldSessionLock(session, out var release))
        {
            export = f.Manager.ExportWarpJob(f.User, f.Job, false);
            // Its lease is taken under the lock; the count then waits for the session.
            WaitUntil(() => Leases(f.Manager.WarpSessions) == 1, "the export took its lease");
            Assert.True(f.Manager.CreateView(f.User, f.Job.Space).Wait(TimeSpan.FromSeconds(5)), "A command waited for an export's count.");
            Assert.False(export.IsCompleted);
        }
        Assert.Equal(WarpSession.NothingToExport(false), (await Assert.ThrowsAsync<InvalidOperationException>(() => export)).Message);
        Assert.DoesNotContain(f.Job.Space.Jobs, j => j is ReadOnlyWarpExportJob);
        Assert.Equal(0, Leases(f.Manager.WarpSessions));
    }

    [Fact]
    public async Task ApplyingSettingsSavesTheSessionAfterTheCommandLock()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        var saving = Field<SemaphoreSlim>(Field<SessionStateFile>(session, "_stateFile"), "_gate");
        await saving.WaitAsync();
        Task applying;
        try
        {
            applying = f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings { Pixel = 2, TargetPixelSize = 2 }.In(path: f.Root));
            WaitUntil(() => session.Settings.Pixel == 2, "the settings were applied");
            Assert.True(f.Manager.CreateView(f.User, f.Job.Space).Wait(TimeSpan.FromSeconds(5)), "A command waited for a checkpoint to be written.");
            Assert.False(applying.IsCompleted, "The checkpoint was not written before the command returned.");
        }
        finally { saving.Release(); }
        await applying;
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Job.DirectoryPath, "warp-mini.json")));
        Assert.Equal(2m, saved.RootElement.GetProperty("Settings").GetProperty("Pixel").GetDecimal());
        Assert.Equal(2m, f.Job.Settings.Pixel);
        Assert.Equal(0, Leases(f.Manager.WarpSessions));
    }

    [Fact]
    public async Task AStartWhoseSaveFailsAfterTheLockStillReportsTheQueuedJob()
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        // A save failing in a way the checkpoint does not catch itself: the job is queued by then, so the start succeeded.
        var stateFile = Field<SessionStateFile>(session, "_stateFile");
        var saving = Field<SemaphoreSlim>(stateFile, "_gate");
        var broken = new SemaphoreSlim(1, 1);
        broken.Dispose();
        int queued = 0;
        var subscription = f.Manager.JobQueued.Add(GroupName.Job(null, null, null), _ => { Interlocked.Increment(ref queued); return Task.CompletedTask; });
        SetField(stateFile, "_gate", broken);
        try { await f.Manager.StartLiveSession(f.User, f.Job, f.Queue.Id, 2); }
        finally { SetField(stateFile, "_gate", saving); }
        // Notifications reach observers on their own queue.
        WaitUntil(() => Volatile.Read(ref queued) == 1, "the start was announced");
        subscription.Unsubscribe();
        await f.Manager.StopLiveSession(f.User, f.Job);
    }

    [Fact]
    public async Task TheTaskWindowFollowsThePoolsLiveSize()
    {
        await using var f = await Fixture.Create(execute: true);
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        await f.Manager.ConfigureLiveSessionWorkers(f.User, f.Job, f.Queue.Id, 3, 2, 8);
        await f.Manager.StartLiveSession(f.User, f.Job, f.Queue.Id, 3);
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity, f.Job.Settings);
        WaitUntil(() => session.WorkerProcesses?.Invoke() == 6, "the run counts 3 GPUs of 2 processes");
        await f.Manager.ResizeLiveSession(f.User, f.Job, 5);
        WaitUntil(() => session.WorkerProcesses?.Invoke() == 10, "the run follows the resize");
        await f.Manager.StopLiveSession(f.User, f.Job);
    }

    /// <summary>Holds the session's lock on another thread until disposed, as a long processing pass would.</summary>
    private static IDisposable HoldSessionLock(WarpSession session, out ManualResetEventSlim release)
    {
        var sync = Field<object>(session, "_sync");
        var held = new ManualResetEventSlim(); var done = release = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (sync) { held.Set(); done.Wait(); } }) { IsBackground = true };
        holder.Start(); held.Wait();
        return new Releaser(() => { done.Set(); holder.Join(); });
    }
    private sealed class Releaser(Action release) : IDisposable { public void Dispose() => release(); }
    // Not LoadedSessions, which waits for the session's lock the tests hold.
    private static int Leases(LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> manager) =>
        Field<System.Collections.IDictionary>(manager, "_sessions").Values.Cast<object>().Sum(e => Field<int>(e, "Leases"));
    private static void WaitUntil(Func<bool> condition, string what)
    {
        for (int i = 0; i < 1000 && !condition(); i++) Thread.Sleep(10);
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task ExportJobWritesTheSessionAsItIsWhenItRuns()
    {
        await using var f = await Fixture.Create(execute: true);
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var session = f.Manager.WarpSessions.GetOrCreate(f.Job.Identity);
        var first = AddExportableMovie(f, session, 0);
        var exported = await f.Manager.ExportWarpJob(f.User, f.Job, false);
        var job = (WarpExportJob)await UntilSettled(f, exported);
        Assert.True(job.Status == JobStatus.Finished, Log(job));
        Assert.Equal(1, job.Manifest.MovieCount);
        // The job saves what it wrote relative to the space, and its STAR names files the same way.
        Assert.False(Path.IsPathRooted(job.Manifest.StarPath));
        var written = job.Manifest.ResolvedIn(job.Space.RootDirectory);
        Assert.Equal(job.StarPath, written.StarPath);
        Assert.Equal(session.Settings.OutputPath, written.ProcessingDirectory);
        Assert.Equal(job.Space.GetRelativePath(first.AveragePath), Assert.Single(new Star(job.StarPath, "micrographs").GetColumn("rlnMicrographName")));
        Assert.Equal(job.Space.GetRelativePath(Path.Combine(session.Settings.OutputPath, "input", Path.GetFileName(first.ProcessingPath))), Assert.Single(File.ReadAllLines(written.InputListPath)));
        Assert.Equal(1, new Star(job.StarPath, "micrographs").RowCount);
        Assert.Contains("Exported from Warp session J" + f.Job.Id, File.ReadAllText(job.LifecycleFilePath));
        DateTime firstRun = job.Manifest.Created;

        // The session moves on; clearing the export removes its links, never what they point to, and a new run
        // writes the selection as it is then.
        var second = AddExportableMovie(f, session, 1);
        await f.Manager.ClearJob(f.User, job.AsReadOnly());
        Assert.Null(job.Manifest);
        Assert.False(File.Exists(job.StarPath));
        Assert.True(File.Exists(first.AveragePath)); Assert.True(File.Exists(first.InputPath));
        await f.Manager.QueueLocalJob(f.User, job.AsReadOnly());
        job = (WarpExportJob)await UntilSettled(f, exported);
        Assert.Equal(JobStatus.Finished, job.Status);
        Assert.Equal(2, job.Manifest.MovieCount);
        Assert.Equal(2, new Star(job.StarPath, "micrographs").RowCount);
        Assert.True(job.Manifest.Created > firstRun);
        Assert.True(File.Exists(second.AveragePath));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("job")]
    [InlineData("space")]
    [InlineData("project")]
    public async Task DestructiveActionsWaitForPendingExports(string operation)
    {
        await using var f = await Fixture.Create(execute: true);
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        AddExportableMovie(f, f.Manager.WarpSessions.GetOrCreate(f.Job.Identity), 0);
        var job = await UntilSettled(f, await f.Manager.ExportWarpJob(f.User, f.Job, false));
        Assert.True(job.Status == JobStatus.Finished, Log(job));
        job.Status = JobStatus.Waiting; // As if queued again: it would read the session's files.
        try
        {
            Func<Task> action = operation switch
            {
                "clear" => () => f.Manager.ClearJob(f.User, f.Job),
                "job" => () => f.Manager.DeleteJob(f.User, f.Job),
                "space" => () => f.Manager.DeleteSpace(f.User, f.Job.Space),
                _ => () => f.Manager.DeleteProject(f.Job.Space.Project)
            };
            await Assert.ThrowsAsync<InvalidOperationException>(action);
            Assert.True(File.Exists(Path.Combine(f.Job.DirectoryPath, "warp-mini.json")));
        }
        finally { job.Status = JobStatus.Finished; }
        await f.Manager.ClearJob(f.User, f.Job);
    }

    private static string Log(Job job) => string.Join("\n", new[] { job.ErrorFilePath, job.LifecycleFilePath }.Where(File.Exists).Select(File.ReadAllText));

    private static WarpMovie AddExportableMovie(Fixture f, WarpSession session, int index)
    {
        string name = $"source{index}.mrc", input = Path.Combine(f.Root, name);
        File.WriteAllText(input, "input");
        string processing = Path.Combine(session.Settings.OutputPath, name); Directory.CreateDirectory(session.Settings.OutputPath);
        var metadata = new Movie(processing, f.Root, []) { OptionsMovement = new(), OptionsCTF = new() { Dimensions = new float3(128, 128, 4) }, CTFResolutionEstimate = 3, GridCTFDefocus = new(new int3(1), [1.5f]) };
        metadata.SaveMeta(); Directory.CreateDirectory(metadata.AverageDir); File.WriteAllText(metadata.AveragePath, "average");
        var row = new WarpMovie { Index = index, Id = $"source{index}", Name = name, InputPath = input, ProcessingPath = processing, MetadataPath = metadata.XMLPath, AveragePath = metadata.AveragePath,
            Ctf = 3, Motion = 1, Done = WarpStage.Motion | WarpStage.Ctf, Completed = new(WarpTestSettings.StageKeysOf(session)) };
        Field<List<WarpMovie>>(session, "_movies").Add(row); session.SetDisposition([index], WarpDisposition.Auto);
        return row;
    }

    private static async Task<Job> UntilSettled(Fixture f, ReadOnlyJob job)
    {
        var repository = Field<DataRepository>(f.Manager, "_dataRepository");
        for (int i = 0; i < 2000; i++)
        {
            var current = repository.FindJob(job.Space.Project.Id, job.Space.Id, job.Id);
            if (current.Status is JobStatus.Finished or JobStatus.Failed or JobStatus.Aborted or JobStatus.Interrupted
                && !Field<QueueRepository>(f.Manager, "_queueRepository").HasExecutionAttempt(current)) return current;
            await Task.Delay(10);
        }
        throw new TimeoutException("The export job did not finish within twenty seconds.");
    }

    [Theory]
    [InlineData("job")]
    [InlineData("space")]
    [InlineData("project")]
    public async Task DeletingContainersEvictsTheirStoppedSession(string scope)
    {
        await using var f = await Fixture.Create();
        await f.Manager.ApplyWarpSettings(f.User, f.Job, new WarpSettings().In(path: f.Root));
        var sessions = (System.Collections.ICollection)Field<object>(f.Manager.WarpSessions, "_sessions");
        Assert.Equal(1, sessions.Count);
        switch (scope)
        {
            case "job": await f.Manager.DeleteJob(f.User, f.Job); break;
            case "space": await f.Manager.DeleteSpace(f.User, f.Job.Space); break;
            default: await f.Manager.DeleteProject(f.Job.Space.Project); break;
        }
        Assert.Equal(0, sessions.Count);
    }

    [Fact]
    public void ExportJobsPublishWhatTheirRunWroteAsStandardResources()
    {
        JobRegistry.EnsurePopulated();
        string root = Path.Combine(Path.GetTempPath(), "warp-export-" + Guid.NewGuid());
        var job = new WarpParticlesExportJob { Id = 3, Space = new Space { RootDirectory = root }, SourceWarpJobId = 1 };
        Directory.CreateDirectory(job.DirectoryPath);
        try
        {
            Assert.Empty(job.PortsIn); // No input edge: the Warp session need not finish for its export to run.
            Assert.False(job.IsResumable);
            Assert.Null(job.PortsOut["Particles"].GetResourceDescription()); // Nothing until it has run.
            Assert.Throws<InvalidOperationException>(() => job.RunLocal(CancellationToken.None));
            File.WriteAllText(job.StarPath, "data_particles\n\nloop_\n_rlnImageName #1\n000001@/data/particles.mrcs\n");
            File.WriteAllText(job.ProcessedItemsJson, "[{\"Path\":\"movie.eer\",\"Resolution\":3.1}]");
            string list = Path.Combine(root, "movies.txt");
            var manifest = new WarpExportManifest(job.StarPath, true, 1, 1, new(), root, DateTime.UtcNow, job.ProcessedItemsJson, true, root, Path.Combine(root, "input"),
                new(), list, new(false, 1, 0), "*.eer", "", false);
            job.Summarize(manifest);
            job.Manifest = manifest.RelativeTo(root);
            Assert.Equal(Path.GetRelativePath(root, job.ProcessedItemsJson), job.Manifest.ProcessedItemsJson);
            Assert.Equal("input", job.Manifest.DataDirectory);
            var particles = Assert.IsType<ParticleSet>(job.PortsOut["Particles"].GetResourceDescription());
            Assert.Equal(job.StarPath, particles.ParticlesSingleStarPath);
            Assert.True(particles.HasData); Assert.True(particles.HasCtf);
            Assert.Equal(1L, particles.ItemCount);
            // Its outputs resolve what it saved against the space, wherever the space is now.
            Assert.Equal(job.ProcessedItemsJson, particles.PickedInMicrographs.ProcessedItemsJson);
            Assert.Equal(Path.Combine(root, "input"), particles.PickedInMicrographs.DataSetFs.DataDirectory);
            var restored = new WarpParticlesExportJob(); restored.ReadFromJson(job.ToJson());
            Assert.Equal(job.Manifest, restored.Manifest);
            Assert.Equal(1, restored.SourceWarpJobId);
            // Without positions or a readable average the card has numbers and no samples; the log still describes the export.
            var card = JsonSerializer.Deserialize<WarpExportCard>(File.ReadAllText(job.CardPath))!;
            Assert.Empty(card.Samples); Assert.Equal(3.1, card.MedianResolution);
            Assert.Contains("Exported from Warp session J1", File.ReadAllText(job.LifecycleFilePath));
            // Clearing forgets what the run wrote, so a cleared export shows nothing stale.
            job.ClearProperties();
            Assert.Null(job.Manifest);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class InvalidSlotJob : Note { public override int LocalQueueSlotCount => -1; }

    private static RelayExecutionOperations Operations(Job job) => new(_ => job, (j, action) => { action(j); return Task.CompletedTask; });
    private static readonly Guid AttemptId = Guid.NewGuid();
    private static ExecutionAttemptSnapshot Attempt()
    {
        var c = new ExecutionCoordinator([new ExecutionQueuePolicy(1, ExecutionBackendKind.Local)]);
        return c.RequestRun(new JobAddress(1, 2, 3), 1, ResourceVector.None, true).CreateSnapshot() with { Id = AttemptId };
    }
    /// <summary>Waits for attempts being prepared (in the background, as admission dispatches them) to finish preparing.</summary>
    private static async Task UntilPrepared(Fixture f)
    {
        for (int i = 0; i < 500 && f.Manager.ExecutionAttempts.Any(a => a.Phase == ExecutionPhase.Preparing); i++) await Task.Delay(10);
    }
}
