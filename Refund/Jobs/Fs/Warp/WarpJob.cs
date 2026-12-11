using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Refund.Services.Core.DataManager;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Fs.Warp;

/// <summary>A durable preprocessing session of movies.</summary>
[GenerateReadOnly]
public class WarpJob : LiveSessionJob
{
    public const string GuidString = "3ed171b9-d182-47d8-a381-e922a5ec4bf3";
    public override string TypeGuid => GuidString;
    public override string TypeCategory => "On-the-fly.Warp";
    public override string TypeName => "Warp";
    public override string TypeNameShort => "Warp";
    public override string TypeDescription => "On-the-fly motion correction, CTF estimation, denoising and particle picking";
    // Wide enough for the movie status pie beside the session figures (WarpCardContent).
    public override int2 CardSquareCount { get; set; } = new(4, 1);
    public override Type CardViewType => typeof(WarpCardContent);
    public override Type ExpandedViewType => typeof(WarpExpandedView);

    [RelayProperty]
    public WarpSettings Settings { get; set; } = new();

    /// <summary>
    /// Clearing removes the session's results but keeps its filter thresholds, which are configuration like
    /// <see cref="Settings"/>. The session was disposed (and its state file saved) before this runs.
    /// </summary>
    public override void Clear(RemovalProgress progress)
    {
        var filters = WarpSession.ReadSavedFilters(DirectoryPath);
        base.Clear(progress);
        if (filters != null) WarpSession.KeepFilters(DirectoryPath, filters);
    }

    public WarpJob()
    {
        PortsIn = new(new Dictionary<string, PortIn>());
        PortsOut = new(new Dictionary<string, PortOut>());
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (Settings.Folders.Count == 0 || Settings.Folders.Any(f => !f.Removed && string.IsNullOrWhiteSpace(f.Path))) errors[nameof(Settings)] = "Choose the movie folder in Setup.";
        return errors;
    }

    // One lane on the job's own pool fields: its queue folder is tasks, its logs logs.
    protected override IReadOnlyList<LiveSessionLane> DeclareLanes() =>
        [new(WorkerGroupDefinition.SinglePoolName, "", PoolQueueId, NGpus, 1, PerDevice, MemoryPerWorker, WorkerGpuMemoryGb)];
    internal override void ConfigureLane(string lane, int? queueId, int workers, int processesPerWorker, int memoryPerProcessGb, int? gpuMemoryGb)
    {
        if (Lane(lane).GpuMemoryGb is var fixedMemory && gpuMemoryGb is { } memory && memory != fixedMemory)
            throw new ArgumentException($"The workers ask for {fixedMemory} GB of GPU memory.", nameof(gpuMemoryGb));
        PoolQueueId = queueId ?? throw new ArgumentNullException(nameof(queueId)); NGpus = workers;
        PerDevice = processesPerWorker; MemoryPerWorker = memoryPerProcessGb;
    }
    internal override void ResizeLane(string lane, int workers) { Lane(lane); NGpus = workers; }
    internal override void FollowWorkers(ILiveSession session) => ((WarpSession)session).WorkerProcesses = () => WorkerProcesses(null);

    internal override ILiveSessionLease<ILiveSession> AcquireSession(DataManager dataManager) => dataManager.WarpSessions.Acquire(Identity, Settings);
    internal override void ApplySettings(ILiveSession session, string appliedBy) => ((WarpSession)session).Apply(Settings with { OutputPath = DirectoryPath }, save: false, appliedBy: appliedBy);
    internal override void KeepSettings(ILiveSession session) => Settings = ((WarpSession)session).Settings;
    internal override Task RunSessionAsync(DataManager dataManager, ILiveSession session, CancellationToken token) => ((WarpSession)session).RunAsync(Settings, token);
    internal override IDisposable BeginSessionRemoval(DataManager dataManager) => dataManager.WarpSessions.BeginRemoval(Identity);
}
