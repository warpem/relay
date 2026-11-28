using System.Reflection;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobQueues;
using Refund.Jobs.Fs.Warp;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;

namespace Refund.Tests.JobExecution;

/// <summary>Relay's job facade in a temporary folder, with one Warp session job and a GPU scheduler queue for its workers.</summary>
internal sealed class WarpFacade : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "warp-facade-" + Guid.NewGuid().ToString("N"));
    public DataManager Manager { get; private set; } = null!;
    public ReadOnlyUser User { get; private set; } = null!;
    public ReadOnlyWarpJob Job { get; private set; } = null!;
    public ReadOnlyView View { get; private set; } = null!;
    public ReadOnlyJobQueue Queue { get; private set; } = null!;

    /// <param name="execute">Keep the execution daemon, so queued local jobs (exports) run; otherwise nothing queued runs.</param>
    public static async Task<WarpFacade> Create(bool execute = false)
    {
        JobRegistry.EnsurePopulated();
        var f = new WarpFacade();
        Directory.CreateDirectory(f.Root);
        f.Manager = new(new RelayConfiguration { UsersPath = Path.Combine(f.Root, "users.json"), ProjectsPath = Path.Combine(f.Root, "projects.json"), QueuesPath = Path.Combine(f.Root, "queues.json") });
        var queues = Field<QueueRepository>(f.Manager, "_queueRepository");
        if (!execute)
        {
            Field<CancellationTokenSource>(queues, "_daemonCancellation").Cancel();
            try { await Field<Task>(queues, "_daemonTask"); } catch (OperationCanceledException) { }
        }
        f.User = await f.Manager.CreateUser(new User { Name = "Owner" });
        var project = await f.Manager.CreateProject(f.User);
        var space = await f.Manager.CreateSpace(f.User, project, new Space { RootDirectory = Path.Combine(f.Root, "space") });
        f.View = await f.Manager.CreateView(f.User, space);
        f.Job = (ReadOnlyWarpJob)await f.Manager.CreateJob(f.User, f.View, WarpJob.GuidString);
        f.Queue = await f.Manager.CreateClusterQueue(SchedulerQueue());
        return f;
    }

    /// <summary>An external scheduler queue whose commands all fail, so nothing is ever submitted.</summary>
    public static ClusterQueue SchedulerQueue(string alias = "Test GPU", JobQueueType type = JobQueueType.GPU, ClusterScheduler scheduler = ClusterScheduler.Slurm) => new()
    {
        Alias = alias, QueueType = type, SchedulerType = scheduler,
        SubmissionScriptTemplate = "{{ command }}", SubmitJobTemplate = "exit 99", StatusJobTemplate = "exit 99", AbortJobTemplate = "exit 99"
    };

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Manager.WarpSessions.Dispose();
        }
        finally
        {
            Field<DataRepository>(Manager, "_dataRepository").Dispose();
            Field<UserRepository>(Manager, "_userRepository").Dispose();
            Directory.Delete(Root, true);
        }
    }

    /// <summary>An instance field of <paramref name="target"/>'s type or a base type, public or not.</summary>
    public static T Field<T>(object target, string name) => (T)FieldInfo(target, name).GetValue(target)!;
    public static void SetField(object target, string name, object? value) => FieldInfo(target, name).SetValue(target, value);
    private static FieldInfo FieldInfo(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly) is { } field) return field;
        throw new MissingFieldException(target.GetType().Name, name);
    }
}
