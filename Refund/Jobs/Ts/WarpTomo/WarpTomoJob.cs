using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Refund.Services.Core.DataManager;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// A durable tomography session: tilt movies and mdocs are taken in as they are written. Its workers form three lanes:
/// Live (per-tilt Motion &amp; CTF) on the job's own pool fields, Heavy and Denoiser on <see cref="Lanes"/>.
/// </summary>
[GenerateReadOnly]
public class WarpTomoJob : LiveSessionJob
{
    public const string GuidString = "3332608d-08f9-4382-8678-74d9ba74ed64";
    public override string TypeGuid => GuidString;
    public override string TypeCategory => "Tilt-series.Import.Warp Tomo";
    public override string TypeName => "Warp Tomo";
    public override string TypeNameShort => "Warp Tomo";
    public override string TypeDescription => "On-the-fly tilt-series processing from tilt movies to tomograms";
    public override int2 CardSquareCount { get; set; } = new(2, 1);
    public override Type CardViewType => typeof(WarpTomoCardContent);
    public override Type ExpandedViewType => typeof(WarpTomoExpandedView);

    [RelayProperty]
    public WarpTomoSettings Settings { get; set; } = new();
    /// <summary>The Heavy and Denoiser lanes' workers.</summary>
    [RelayProperty]
    public WarpTomoLanes Lanes { get; set; } = new();

    public WarpTomoJob()
    {
        PortsIn = new(new Dictionary<string, PortIn>());
        PortsOut = new(new Dictionary<string, PortOut>());
        NGpus = 2;
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (WarpTomoSession.Validate(Settings) is { } error) errors[nameof(Settings)] = error;
        return errors;
    }

    // Lane names and folders are the session's; the Live lane runs on the job's own pool fields.
    internal override IReadOnlyList<LiveSessionLane> WorkerLanes
    {
        get
        {
            var (live, heavy, denoiser) = (WarpTomoSession.Lanes[0], WarpTomoSession.Lanes[1], WarpTomoSession.Lanes[2]);
            LiveSessionLane Other((string Name, string Folder) lane, WarpTomoLane l) =>
                new(lane.Name, lane.Folder, l.QueueId ?? PoolQueueId, l.Workers, 0, 1, l.MemoryPerProcessGb, l.GpuMemoryGb);
            return [new(live.Name, live.Folder, PoolQueueId, NGpus, 1, PerDevice, MemoryPerWorker, WorkerGpuMemoryGb), Other(heavy, Lanes.Heavy), Other(denoiser, Lanes.Denoiser)];
        }
    }
    internal override void ConfigureLane(string lane, int? queueId, int workers, int processesPerWorker, int memoryPerProcessGb)
    {
        string name = Lane(lane).Name;
        if (name == WarpTomoSession.Live)
        {
            PoolQueueId = queueId ?? throw new ArgumentNullException(nameof(queueId), "The Live lane needs a queue of its own.");
            NGpus = workers; PerDevice = processesPerWorker; MemoryPerWorker = memoryPerProcessGb;
            return;
        }
        if (processesPerWorker != 1) throw new ArgumentException($"{name} workers run one process per GPU.", nameof(processesPerWorker));
        Lanes = name == WarpTomoSession.Heavy
            ? Lanes with { Heavy = Lanes.Heavy with { QueueId = queueId, Workers = workers, MemoryPerProcessGb = memoryPerProcessGb } }
            : Lanes with { Denoiser = Lanes.Denoiser with { QueueId = queueId, Workers = workers, MemoryPerProcessGb = memoryPerProcessGb } };
    }
    internal override void ResizeLane(string lane, int workers)
    {
        string name = Lane(lane).Name;
        if (name == WarpTomoSession.Live) NGpus = workers;
        else if (name == WarpTomoSession.Heavy) Lanes = Lanes with { Heavy = Lanes.Heavy with { Workers = workers } };
        else Lanes = Lanes with { Denoiser = Lanes.Denoiser with { Workers = workers } };
    }
    internal override bool LaneHasWork(LiveSessionLane lane) => WarpTomoSession.LaneHasWork(Settings, lane.Name);
    internal override void FollowWorkers(ILiveSession session) => ((WarpTomoSession)session).WorkerProcesses = WorkerProcesses;

    internal override ILiveSessionLease<ILiveSession> AcquireSession(DataManager dataManager) => dataManager.WarpTomoSessions.Acquire(Identity, Settings);
    internal override void ApplySettings(ILiveSession session) => ((WarpTomoSession)session).Apply(Settings, save: false);
    internal override void KeepSettings(ILiveSession session) => Settings = ((WarpTomoSession)session).Settings;
    internal override Task RunSessionAsync(ILiveSession session, CancellationToken token) => ((WarpTomoSession)session).RunAsync(Settings, token);
    internal override IDisposable BeginSessionRemoval(DataManager dataManager) => dataManager.WarpTomoSessions.BeginRemoval(Identity);
}
