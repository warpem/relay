using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.JobQueues;
using Serilog;

namespace Refund.JobExecution;

public sealed class RelayExecutionOperations : IExecutionOperations
{
    private readonly Func<JobAddress, Job> _findJob;
    private readonly Func<Job, Action<Job>, Task> _updateJob;
    private readonly Func<Job, CancellationToken, Task> _runLocal;
    private readonly ManagedExecutionHost _managed = new();
    private readonly ConcurrentDictionary<Guid, LocalExecution> _local = new();
    private readonly object _localGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ILogger _logger = Log.ForContext<RelayExecutionOperations>();

    public RelayExecutionOperations(
        Func<JobAddress, Job> findJob,
        Func<Job, Action<Job>, Task> updateJob,
        Func<Job, CancellationToken, Task> runLocal = null)
    {
        _findJob = findJob;
        _updateJob = updateJob;
        _runLocal = runLocal;
    }

    public bool DependenciesReady(ExecutionAttemptSnapshot attempt) =>
        FindJob(attempt).IsReadyToStage();

    public async Task PrepareAsync(
        ExecutionAttemptSnapshot attempt,
        CancellationToken cancellationToken)
    {
        var job = FindJob(attempt);
        try
        {
            if (attempt.Purpose == ExecutionPurpose.Run)
                await _updateJob(job, updatedJob => updatedJob.OutputItemCounts = new());

            if (attempt.BackendKind == ExecutionBackendKind.Local)
                await PrepareLocalAsync(job, cancellationToken);
            else
            {
                var queue = Queue(attempt.BackendConfiguration);
                queue.ValidateSubmissionConfiguration();
                await queue.PrepareAndWriteScript(job, attempt.Id, cancellationToken: cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            foreach (var group in attempt.WorkerGroups)
                PrepareWorkerGroup(attempt, group, job);
        }
        catch (Exception exception)
        {
            await job.WriteToErrorLog($"Job preparation failed:\n{exception}");
            throw;
        }
    }

    public async Task<BackendStartResult> StartAsync(
        ExecutionAttemptSnapshot attempt,
        IReadOnlyList<int> gpuIndices,
        CancellationToken cancellationToken)
    {
        var job = FindJob(attempt);
        return attempt.BackendKind switch
        {
            ExecutionBackendKind.Local => StartLocal(attempt, job),
            ExecutionBackendKind.Managed => await _managed.StartAsync(
                attempt,
                SubmissionScriptPath(job),
                job.RunDirectory,
                job.PathStdOut,
                job.PathStdErr,
                gpuIndices,
                cancellationToken),
            ExecutionBackendKind.ExternalScheduler => await StartExternalAsync(attempt, job),
            _ => throw new ArgumentOutOfRangeException(nameof(attempt.BackendKind))
        };
    }

    public Task ActivateAsync(
        ExecutionAttemptSnapshot attempt,
        CancellationToken cancellationToken) =>
        attempt.BackendKind == ExecutionBackendKind.Managed
            ? _managed.ActivateAsync(attempt, cancellationToken)
            : throw new InvalidOperationException(
                $"The {attempt.BackendKind} backend does not require activation.");

    public async Task<BackendObservation> ObserveAsync(
        ExecutionAttemptSnapshot attempt,
        CancellationToken cancellationToken)
    {
        return attempt.BackendKind switch
        {
            ExecutionBackendKind.Local => ObserveLocal(attempt),
            ExecutionBackendKind.Managed => _managed.Observe(attempt),
            ExecutionBackendKind.ExternalScheduler =>
                await Queue(attempt.BackendConfiguration).ObserveReceipt(
                    attempt.Receipt.Id, SubmittedBy(attempt)),
            _ => throw new ArgumentOutOfRangeException(nameof(attempt.BackendKind))
        };
    }

    public async Task<BackendObservation> CancelAsync(
        ExecutionAttemptSnapshot attempt,
        BackendReceipt receipt,
        CancellationToken cancellationToken)
    {
        switch (attempt.BackendKind)
        {
            case ExecutionBackendKind.Local:
                return await CancelLocalAsync(attempt, cancellationToken);
            case ExecutionBackendKind.Managed:
                return await _managed.CancelAsync(attempt, cancellationToken);
            case ExecutionBackendKind.ExternalScheduler:
                await Queue(attempt.BackendConfiguration).CancelReceipt(receipt.Id, SubmittedBy(attempt));
                return new BackendObservation(
                    BackendObservationKind.Indeterminate,
                    "The scheduler accepted the cancellation request.");
            default:
                throw new ArgumentOutOfRangeException(nameof(attempt.BackendKind));
        }
    }

    public async Task FinalizeAsync(
        ExecutionAttemptSnapshot attempt,
        ExecutionOutcome outcome,
        CancellationToken cancellationToken)
    {
        var job = FindJob(attempt);
        // Progress collection skips logs whose length and write time look unchanged; the run's
        // last collection reads them in full, because shared-filesystem metadata can lag.
        job.ForceFullLogCollection();
        // Always capture the final stderr, including for jobs whose progress-log
        // override does not call the base collector or fails before producing results.
        if (job.CollectStandardErrorLog(force: true) is { } errors)
            await _updateJob(job, _ => errors());
        if (attempt.Purpose == ExecutionPurpose.FinalizeOnly)
        {
            await job.WriteToLifecycleLog("Finalizing job");
            job.FinalizeRun((updatedJob, action) =>
                _updateJob(updatedJob, action).GetAwaiter().GetResult());
            await RenderClassPreviewsAsync(job, cancellationToken);
            await SaveOutputItemCountsAsync(job, cancellationToken);
            await job.WriteToLifecycleLog("Job finalization finished");
            return;
        }

        if (job.TrackProgressLogs() is { } logs)
            await _updateJob(job, _ => logs());
        if (outcome == ExecutionOutcome.Succeeded)
            await job.AwaitFinalOutputsAsync(cancellationToken);
        while (job.TrackProgressResults() is { } results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _updateJob(job, _ => results());
        }

        if (outcome == ExecutionOutcome.Succeeded)
        {
            await RenderClassPreviewsAsync(job, cancellationToken);
            await SaveOutputItemCountsAsync(job, cancellationToken);
        }

        await job.WriteToLifecycleLog(outcome switch
        {
            ExecutionOutcome.Succeeded => "Job completed",
            ExecutionOutcome.Canceled => "Job canceled",
            ExecutionOutcome.Interrupted => "Job interrupted",
            _ => "Job failed"
        });
    }

    // Miniatures only help class selection; a rendering failure must not fail the run.
    private static async Task RenderClassPreviewsAsync(Job job, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => job.RenderClassPreviews(cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.ForContext<RelayExecutionOperations>().Warning(exception,
                "Could not render class previews for job {JobId}", job.Id);
            await job.WriteToLifecycleLog($"Class previews could not be rendered: {exception.Message}");
        }
    }

    private async Task SaveOutputItemCountsAsync(Job job, CancellationToken cancellationToken)
    {
        // Parsing can scan very large STAR files; keep that work outside the repository update lock.
        var counts = job.CountOutputItems(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await _updateJob(job, updatedJob => updatedJob.OutputItemCounts = counts);
    }

    public async Task<BackendStartResult> StartWorkerAsync(
        ExecutionAttemptSnapshot attempt,
        WorkerGroupSnapshot group,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var job = FindJob(attempt);
        var queue = Queue(group.BackendConfiguration);
        string script = WorkerFiles.For(job, attempt, group.Name).Script;
        string receipt;
        try
        {
            receipt = await queue.SubmitScript(script, username: job.SubmittedByUsername);
        }
        catch (ClusterCommandNotStartedException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IndeterminateBackendStartException(
                "The worker submission may have reached the scheduler, but no receipt was obtained.",
                exception);
        }
        await WriteSubmissionLogAsync(
            job,
            $"Worker submitted with scheduler ID {receipt}");
        return new BackendStartResult(new BackendReceipt(receipt), false);
    }

    public async Task<IReadOnlyList<WorkerObservation>> ObserveWorkersAsync(
        ExecutionAttemptSnapshot attempt,
        string backendConfiguration,
        IReadOnlyList<BackendReceipt> receipts,
        CancellationToken cancellationToken)
    {
        var queue = Queue(backendConfiguration);
        var observed = await queue.ObserveReceipts(
            receipts.Select(receipt => receipt.Id), SubmittedBy(attempt));
        var observations = new List<WorkerObservation>(receipts.Count);

        foreach (var receipt in receipts)
        {
            var observation = observed[receipt.Id];
            observations.Add(new WorkerObservation(
                receipt.Id, observation.Kind, observation.Detail, observation.Preempted));
        }

        return observations;
    }

    public async Task<IReadOnlyList<WorkerObservation>> CancelWorkersAsync(
        ExecutionAttemptSnapshot attempt,
        WorkerGroupSnapshot group,
        IReadOnlyList<BackendReceipt> receipts,
        CancellationToken cancellationToken)
    {
        var queue = Queue(group.BackendConfiguration);
        await queue.CancelReceipts(
            receipts.Select(receipt => receipt.Id), SubmittedBy(attempt));
        return receipts.Select(receipt => new WorkerObservation(
            receipt.Id,
            BackendObservationKind.Indeterminate,
            "The scheduler accepted the worker cancellation request.")).ToArray();
    }

    public async Task TrackProgressAsync(
        ExecutionAttemptSnapshot attempt,
        CancellationToken cancellationToken)
    {
        var job = FindJob(attempt);
        if (job.TrackProgressLogs() is { } logs)
            await _updateJob(job, _ => logs());
        if (job.TrackProgressResults() is { } results)
            await _updateJob(job, _ => results());
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        LocalExecution[] localExecutions;
        lock (_localGate)
        {
            _shutdown.Cancel();
            localExecutions = _local.Values.ToArray();
        }

        await _managed.ShutdownAsync(cancellationToken);
        var localTasks = localExecutions.Select(execution => execution.Task).ToArray();
        try
        {
            await Task.WhenAll(localTasks)
                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch
        {
        }
    }

    private static async Task PrepareLocalAsync(Job job, CancellationToken cancellationToken)
    {
        if (job.IsResumable)
            job.EnsureWorkingDirectory();
        else
            job.ResetWorkingDirectory();
        Directory.CreateDirectory(job.RelayResultsDirectoryPath);
        await job.WriteToLifecycleLog("Preparation started");
        cancellationToken.ThrowIfCancellationRequested();
        job.Stage(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private BackendStartResult StartLocal(ExecutionAttemptSnapshot attempt, Job job)
    {
        if (job is not ILocalJob localJob)
            throw new InvalidOperationException($"Job {job.Id} does not support local execution.");

        lock (_localGate)
        {
            if (_shutdown.IsCancellationRequested)
                throw new InvalidOperationException("Local execution is shutting down.");

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var task = Task.Run(async () =>
            {
                try
                {
                    if (_runLocal != null)
                        await _runLocal(job, cancellation.Token);
                    else
                        localJob.RunLocal(cancellation.Token);
                }
                catch (Exception exception)
                {
                    await job.WriteToErrorLog(exception.ToString());
                    throw;
                }
            }, CancellationToken.None);
            if (!_local.TryAdd(attempt.Id, new LocalExecution(task, cancellation)))
            {
                cancellation.Cancel();
                cancellation.Dispose();
                throw new InvalidOperationException(
                    $"Attempt {attempt.Id} already has a local execution.");
            }

            return new BackendStartResult(new BackendReceipt(attempt.Id.ToString()), true);
        }
    }

    private BackendObservation ObserveLocal(ExecutionAttemptSnapshot attempt)
    {
        if (!_local.TryGetValue(attempt.Id, out var execution))
            return new BackendObservation(
                BackendObservationKind.Indeterminate,
                "The local task is not owned by this Relay process.");
        if (!execution.Task.IsCompleted)
            return new BackendObservation(BackendObservationKind.Running);

        _local.TryRemove(attempt.Id, out _);
        execution.Cancellation.Dispose();
        if (execution.Task.IsCanceled)
            return new BackendObservation(BackendObservationKind.Canceled);
        if (execution.Task.Exception != null)
            return new BackendObservation(
                BackendObservationKind.Failed,
                execution.Task.Exception.GetBaseException().Message);
        return new BackendObservation(BackendObservationKind.Succeeded);
    }

    private async Task<BackendObservation> CancelLocalAsync(
        ExecutionAttemptSnapshot attempt,
        CancellationToken cancellationToken)
    {
        if (!_local.TryGetValue(attempt.Id, out var execution))
            return new BackendObservation(
                BackendObservationKind.Indeterminate,
                "The local task is not owned by this Relay process.");

        execution.Cancellation.Cancel();
        if (!execution.Task.IsCompleted)
            return new BackendObservation(
                BackendObservationKind.Indeterminate,
                "Cancellation was requested; the local task is still exiting.");

        return ObserveLocal(attempt);
    }

    private async Task<BackendStartResult> StartExternalAsync(
        ExecutionAttemptSnapshot attempt,
        Job job)
    {
        string rawOutput = null;
        var queue = Queue(attempt.BackendConfiguration);
        string receipt;
        try
        {
            receipt = await queue.SubmitScript(
                SubmissionScriptPath(job), output => rawOutput = output, job.SubmittedByUsername);
        }
        catch (ClusterCommandNotStartedException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IndeterminateBackendStartException(
                "The submission may have reached the scheduler, but no receipt was obtained.",
                exception);
        }
        if (!string.IsNullOrWhiteSpace(rawOutput))
            await WriteSubmissionLogAsync(job, rawOutput);
        await WriteSubmissionLogAsync(job, $"Scheduler receipt: {receipt}");
        return new BackendStartResult(new BackendReceipt(receipt), false);
    }

    private async Task WriteSubmissionLogAsync(Job job, string message)
    {
        try
        {
            await job.WriteToLifecycleLog(message);
        }
        catch (Exception exception)
        {
            _logger.Warning(
                exception,
                "Could not record scheduler submission for job {JobId}",
                job.Id);
        }
    }

    private static void PrepareWorkerGroup(ExecutionAttemptSnapshot attempt, WorkerGroupSnapshot group, Job job)
    {
        var definition = (job as IPooledJob)?.WorkerGroups.FirstOrDefault(candidate => candidate.Name == group.Name)
            ?? throw new InvalidOperationException($"Job {job.Id} does not define the worker group {group.Name}.");

        var queue = Queue(group.BackendConfiguration);
        queue.ValidateSubmissionConfiguration();
        var files = WorkerFiles.For(job, attempt, group.Name);
        Directory.CreateDirectory(files.Logs);
        var resourceValues = definition.GetResourceValues(files.Logs);
        resourceValues["job_id"] = files.SchedulerJobName;
        resourceValues["attempt_id"] = attempt.Id.ToString("D");
        queue.BuildWorkerScript(
            definition.ComposeCommand(),
            resourceValues,
            definition.RequiredModules,
            files.Script);
    }

    private Job FindJob(ExecutionAttemptSnapshot attempt) =>
        _findJob(attempt.Job)
        ?? throw new InvalidOperationException(
            $"Job {attempt.Job.ProjectId}/{attempt.Job.SpaceId}/{attempt.Job.JobId} no longer exists.");

    /// <summary>The submitting user, needed to expand {{username}} in the send command for status and cancel calls.</summary>
    private string SubmittedBy(ExecutionAttemptSnapshot attempt) =>
        _findJob(attempt.Job)?.SubmittedByUsername ?? string.Empty;

    private static ClusterQueue Queue(string configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration))
            throw new InvalidOperationException("The attempt has no queue configuration snapshot.");

        var node = JsonNode.Parse(configuration)
                   ?? throw new InvalidDataException("The queue configuration snapshot is invalid JSON.");
        var queue = new ClusterQueue();
        queue.ReadFromJson(node);
        return queue;
    }

    private static string SubmissionScriptPath(Job job) =>
        Path.Combine(job.DirectoryPath, "submit.sh");

    // Where a worker group's script and scheduler logs live, and the name its scheduler jobs carry. The first group
    // keeps the names of a job with one worker pool; every further group's names include its name in lower case
    // (names are unique ignoring case and limited to letters, digits, '-' and '_').
    private sealed record WorkerFiles(string Script, string Logs, string SchedulerJobName)
    {
        public static WorkerFiles For(Job job, ExecutionAttemptSnapshot attempt, string group)
        {
            int index = Array.FindIndex(attempt.WorkerGroups, candidate => candidate.Name == group);
            if (index < 0)
                throw new InvalidOperationException($"Attempt {attempt.Id} has no worker group {group}.");

            string logs = Path.Combine(job.DirectoryPath, "worker_logs");
            if (index == 0)
                return new WorkerFiles(Path.Combine(job.DirectoryPath, "worker_submit.sh"), logs, $"{job.Id}-worker");

            string name = group.ToLowerInvariant();
            return new WorkerFiles(
                Path.Combine(job.DirectoryPath, $"worker_submit.{name}.sh"),
                Path.Combine(logs, name),
                $"{job.Id}-{name}-worker");
        }
    }

    /// <summary>
    /// True for the file name of a worker group's script in a job's directory: worker_submit.sh, or
    /// worker_submit.&lt;group&gt;.sh for any group after the first.
    /// </summary>
    public static bool IsWorkerScript(ReadOnlySpan<char> fileName)
    {
        const string prefix = "worker_submit", suffix = ".sh";
        if (!fileName.StartsWith(prefix) || !fileName.EndsWith(suffix) || fileName.Length < prefix.Length + suffix.Length)
            return false;

        var middle = fileName[prefix.Length..^suffix.Length];
        if (middle.IsEmpty)
            return true;
        if (middle[0] != '.' || middle.Length == 1)
            return false;
        foreach (char c in middle[1..])
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
        return true;
    }

    private sealed record LocalExecution(Task Task, CancellationTokenSource Cancellation);
}
