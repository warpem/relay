using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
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
    public override int2 CardSquareCount { get; set; } = new(4, 1);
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

    /// <summary>
    /// The queue modules of the tools the workers run beside Warp: IMOD (Etomo), AreTomo and MissAlignment. Every lane
    /// loads all of them, so an aligner chosen while the session runs finds its tool.
    /// </summary>
    internal static readonly string[] ToolModules = ["imod", "aretomo2", "missalignment"];
    public override string[] SupportedModules => base.SupportedModules.Concat(ToolModules).ToArray();
    public override string[] RequiredModules => base.RequiredModules.Concat(ToolModules).ToArray();

    // Lane names and folders are the session's; the Live lane runs on the job's own pool fields.
    protected override IReadOnlyList<LiveSessionLane> DeclareLanes()
    {
        var (live, heavy, denoiser) = (WarpTomoSession.Lanes[0], WarpTomoSession.Lanes[1], WarpTomoSession.Lanes[2]);
        LiveSessionLane Other((string Name, string Folder) lane, WarpTomoLane l) =>
            new(lane.Name, lane.Folder, l.QueueId ?? PoolQueueId, l.Workers, 0, 1, l.MemoryPerProcessGb, l.GpuMemoryGb);
        return [new(live.Name, live.Folder, PoolQueueId, NGpus, 1, PerDevice, MemoryPerWorker, Lanes.LiveGpuMemoryGb), Other(heavy, Lanes.Heavy), Other(denoiser, Lanes.Denoiser)];
    }
    internal override void ConfigureLane(string lane, int? queueId, int workers, int processesPerWorker, int memoryPerProcessGb, int? gpuMemoryGb)
    {
        string name = Lane(lane).Name;
        if (name == WarpTomoSession.Live)
        {
            PoolQueueId = queueId ?? throw new ArgumentNullException(nameof(queueId), "Live workers need a cluster queue of their own.");
            NGpus = workers; PerDevice = processesPerWorker; MemoryPerWorker = memoryPerProcessGb;
            Lanes = Lanes with { LiveGpuMemoryGb = gpuMemoryGb ?? Lanes.LiveGpuMemoryGb };
            return;
        }
        if (processesPerWorker != 1) throw new ArgumentException($"{name} workers run one process per GPU.", nameof(processesPerWorker));
        WarpTomoLane Configured(WarpTomoLane l) => l with { QueueId = queueId, Workers = workers, MemoryPerProcessGb = memoryPerProcessGb, GpuMemoryGb = gpuMemoryGb ?? l.GpuMemoryGb };
        Lanes = name == WarpTomoSession.Heavy ? Lanes with { Heavy = Configured(Lanes.Heavy) } : Lanes with { Denoiser = Configured(Lanes.Denoiser) };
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

    internal override ILiveSessionLease<ILiveSession> AcquireSession(DataManager dataManager)
    {
        var lease = dataManager.WarpTomoSessions.Acquire(Identity, Settings);
        ((WarpTomoSession)lease.Session).AttemptWorkers = () => dataManager.AttemptWorkerTargets(this);
        return lease;
    }
    internal override void ApplySettings(ILiveSession session, string appliedBy) => ((WarpTomoSession)session).Apply(Settings, save: false, appliedBy: appliedBy);
    internal override void KeepSettings(ILiveSession session) => Settings = ((WarpTomoSession)session).Settings;
    internal override Task RunSessionAsync(DataManager dataManager, ILiveSession session, CancellationToken token)
    {
        var tomo = (WarpTomoSession)session;
        tomo.TemplateOutputs = (jobId, port, index) => TemplateMap(dataManager, jobId, port, index);
        return tomo.RunAsync(tomo.Settings, token);
    }

    /// <summary>
    /// The file of map <paramref name="index"/> on <paramref name="port"/> of job <paramref name="jobId"/> in this space, or
    /// why there is none; read under the model's lock, as the session's processing reads it while the space changes.
    /// </summary>
    internal (string Path, string Problem) TemplateMap(DataManager dataManager, int jobId, string port, int index)
    {
        string name = WarpTomoSession.TemplateJobOutputName(jobId, port, index);
        try
        {
            return dataManager.ReadModel<(string, string)>(() =>
            {
                if (Space?.Jobs.FirstOrDefault(j => j.Id == jobId) is not { } job) return (null, $"The template's job J{jobId} is not in this space.");
                if (job.Status != JobStatus.Finished) return (null, $"The template's job J{jobId} has not finished.");
                if (!job.PortsOut.TryGetValue(port, out var output) || output.GetResource() is not MapList maps) return (null, $"J{jobId} has no map output {port}.");
                if (index < 0 || index >= maps.Maps.Count || !maps.Maps[index].HasAverageVolume) return (null, $"The template {name} is not there.");
                return (maps.Maps[index].AverageVolumePath, null);
            });
        }
        catch (Exception ex)
        {
            return (null, $"The template {name} could not be looked up: {ex.Message}");
        }
    }
    internal override IDisposable BeginSessionRemoval(DataManager dataManager) => dataManager.WarpTomoSessions.BeginRemoval(Identity);
}
