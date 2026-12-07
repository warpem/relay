using System.Globalization;
using Microsoft.AspNetCore.Components;
using Refund.Components.FileBrowser;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.LiveSession;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Services.WarpTomo;
using Refund.UIFields;
using static Refund.Jobs.Ts.WarpTomo.WarpTomoSetupModel;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// Setup: a rail of pages in pipeline order, the page's settings as the draft has them, and the changes bar. Edits go to
/// the session's draft; Apply, Revert and Start go through DataManager.
/// </summary>
public partial class WarpTomoSetupTab
{
    /// <summary>What the tab shows, kept by the expanded view across tab switches.</summary>
    public sealed class ViewState
    {
        public WarpTomoSetupPage Page = WarpTomoSetupPage.Summary;
        public bool Advanced;
    }

    [Inject] private DataManager DataManager { get; set; }
    [Inject] private RelaySession RelaySession { get; set; }

    [Parameter, EditorRequired] public WarpTomoSession Session { get; set; }
    [Parameter, EditorRequired] public ReadOnlyWarpTomoJob Job { get; set; }
    [Parameter, EditorRequired] public ViewState State { get; set; }
    [Parameter] public bool ExecutionActive { get; set; }
    [Parameter] public bool Busy { get; set; }
    /// <summary>Runs a command, one at a time, showing its error under the tabs.</summary>
    [Parameter, EditorRequired] public Func<Func<Task>, Task> Run { get; set; }
    /// <summary>What keeps processing from starting; null while it can.</summary>
    [Parameter] public string StartBlocked { get; set; }
    /// <summary>Starts processing, applying the draft of the given version first where the start gate says so.</summary>
    [Parameter, EditorRequired] public Func<int, Task> Start { get; set; }
    /// <summary>The queues (lanes) the applied settings or the draft give work, and any that still has a worker group.</summary>
    [Parameter] public IReadOnlyList<WarpTomoLaneControl.LaneView> Lanes { get; set; } = [];
    [Parameter] public Func<string, int, Task> Resize { get; set; }
    [Parameter] public Func<int, string> QueueName { get; set; }
    [Parameter] public EventCallback<string> OpenView { get; set; }
    /// <summary>Runs after the user opens another page, so the view keeps it in the URL.</summary>
    [Parameter] public EventCallback Navigated { get; set; }

    private readonly SemaphoreSlim _edits = new(1, 1);
    private string _editError;
    private bool _changingTemplate;
    /// <summary>What re-estimating does, projected as the checkpoint page's confirm opens; null while it is closed.</summary>
    private readonly WarpTomoReestimateOffer _reestimate = new();
    // One description per setting, so a field's view keeps its buffered value across renders.
    private readonly Dictionary<string, UiFieldBase> _descriptions = new(StringComparer.Ordinal);

    private ReadOnlyUser User => RelaySession.User;

    /// <summary>
    /// Sets settings of the draft, each on its own: another viewer's edits of other settings stay. Edits run one at a time
    /// in the order they were made; the session measures the references and projects the impact off the render thread.
    /// </summary>
    private Task Edit(string setting, object value) => EditDraft(new WarpTomoDraftPatch(setting, value));
    private async Task EditDraft(params WarpTomoDraftPatch[] patches)
    {
        await _edits.WaitAsync();
        try
        {
            _editError = null;
            await DataManager.UpdateLiveSession<WarpTomoSession, int>(User, Job, s => s.EditDraft(patches));
        }
        catch (Exception ex) { _editError = ex.Message; }
        finally { _edits.Release(); }
        await InvokeAsync(StateHasChanged);
    }
    private Task RevertSetting(string setting) => EditDraft(WarpTomoDraftPatch.Revert(setting));
    /// <summary>Keeps the draft's value of a conflicting setting over the one applied meanwhile.</summary>
    private Task KeepMine(string setting) => Edit(setting, WarpTomoSettingPaths.Get(Session.Setup.Draft ?? Session.Settings, setting));
    private Task RevertAll() => Run(() => DataManager.UpdateLiveSession<WarpTomoSession, int>(User, Job, s => s.RevertDraft()));

    /// <summary>Applies the draft of the version the user was shown; a draft changed since is refused with what changed.</summary>
    private Task Apply(int version, bool reestimate) => Run(() => ApplyDraft(DataManager, User, Job, version, reestimate));
    internal static async Task ApplyDraft(DataManager dataManager, ReadOnlyUser user, ReadOnlyWarpTomoJob job, int version, bool reestimate = false)
    {
        try { await dataManager.ApplyWarpTomoDraft(user, job, version, reestimate); }
        catch (WarpTomoDraftChangedException changed) { throw new InvalidOperationException(DraftChangedText(changed), changed); }
    }
    private Task Act((SetupAction Action, int Version) act) => act.Action.Kind switch
    {
        ActionKind.Apply => Apply(act.Version, false),
        _ => Start(act.Version)
    };
    private Task<WarpTomoImpact> DraftReestimateImpact() => Task.Run(() => Session.ReestimateImpact(withDraft: true));
    private Task Reestimate() => Run(() => _reestimate.Confirm(DataManager, User, Job, Session));
    private Task RetryHandedness() => Run(() => DataManager.RetryWarpTomoDefocusHandedness(User, Job));
    /// <summary>Puts the settled estimates in the draft as known values, so later sessions start without estimating.</summary>
    private Task UseEstimates(WarpTomoCheckpointStatus c) => EditDraft(
        new("Checkpoint.TiltAxis", WarpTomoAxisSource.Known),
        new("Checkpoint.KnownAxisDegrees", (decimal?)Math.Round((decimal)c.AxisDegrees!.Value, 2)),
        new("Checkpoint.DefocusHandedness", c.Flipped == true ? WarpTomoHandedness.Flipped : WarpTomoHandedness.NotFlipped));

    private Task Open(WarpTomoSetupPage page) { State.Page = page; _changingTemplate = false; _reestimate.Close(); return Navigated.InvokeAsync(); }

    private UiFieldBase Description(WarpTomoSetupField f)
    {
        if (!_descriptions.TryGetValue(f.Setting, out var description)) _descriptions[f.Setting] = description = NewDescription(f);
        return description;
    }
    private static UiFieldBase NewDescription(WarpTomoSetupField f) => f.Control switch
    {
        WarpTomoSetupControl.Decimal => new UiDecimal(f.Setting, f.FullLabel, f.Min, f.Max, f.Step, f.Unit, f.Help) { DecimalsFromStep = true },
        WarpTomoSetupControl.OptionalDecimal => new UiDecimalNullable(f.Setting, f.FullLabel, f.Min, f.Max, f.Step, f.Unit, f.Help) { Placeholder = Placeholder(f), DecimalsFromStep = true },
        WarpTomoSetupControl.Int => new UiInt(f.Setting, f.FullLabel, (int)f.Min, (int)f.Max, Math.Max(1, (int)f.Step), f.Unit, f.Help),
        WarpTomoSetupControl.OptionalInt => new UiIntNullable(f.Setting, f.FullLabel, (int)f.Min, (int)f.Max, Math.Max(1, (int)f.Step), f.Unit, f.Help) { Placeholder = Placeholder(f) },
        WarpTomoSetupControl.Folder => new UiPath(f.Setting, f.FullLabel, SelectionMode.SingleFolder, helpText: f.Help) { Placeholder = Placeholder(f) },
        WarpTomoSetupControl.File => new UiPath(f.Setting, f.FullLabel, SelectionMode.SingleFile, helpText: f.Help) { Placeholder = Placeholder(f) },
        WarpTomoSetupControl.Choice => new UiEnum(f.Setting, f.FullLabel, Nullable.GetUnderlyingType(WarpTomoSettingPaths.TypeOf(f.Setting)) ?? WarpTomoSettingPaths.TypeOf(f.Setting), f.Help),
        WarpTomoSetupControl.Symmetry => new UiSymmetry(f.Setting, f.FullLabel, f.Help),
        WarpTomoSetupControl.Healpix => new UiHealpix(f.Setting, f.FullLabel, f.Help) { MaxOrder = WarpTomoSession.MaxHealpixOrder },
        _ => new UiString(f.Setting, f.FullLabel, f.Help)
    };
    /// <summary>A choice whose longest option outgrows the control column: its select spans the row, under its label.</summary>
    private bool LongChoices(WarpTomoSetupField f) =>
        Description(f) is UiEnum e && e.EnumType.GetEnumNames().Max(n => e.GetOptionLabel(n).Length) > LongChoiceLabel;
    private const int LongChoiceLabel = 17;
    private static string Placeholder(WarpTomoSetupField f) => f.Placeholder.Length > 0 ? f.Placeholder : f.Control is WarpTomoSetupControl.Folder or WarpTomoSetupControl.File ? "Use button to browse" : "None";

    /// <summary>A setting's value as its field edits it: a list is comma-separated text.</summary>
    private static object ViewValue(WarpTomoSetupField f, object value) => f.Control == WarpTomoSetupControl.List ? string.Join(", ", (string[])value ?? []) : value;
    private static object SettingValue(WarpTomoSetupField f, object value) => f.Control == WarpTomoSetupControl.List
        ? ((string)value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        : value;

    private Dictionary<string, object> FieldParameters(WarpTomoSetupField f, WarpTomoSettings editing) => new()
    {
        ["FieldDescription"] = Description(f),
        ["Value"] = ViewValue(f, WarpTomoSettingPaths.Get(editing, f.Setting)),
        ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => Edit(f.Setting, SettingValue(f, v)))
    };

    /// <summary>The page's settings by group, in the catalog's order; the stage's own switch is shown in the header.</summary>
    private static IEnumerable<IGrouping<string, WarpTomoSetupField>> Groups(WarpTomoSetupPage page) =>
        WarpTomoSetupCatalog.On(page).Where(f => f.Group.Length > 0 && f.Control != WarpTomoSetupControl.Template).GroupBy(f => f.Group);
    private static WarpTomoSetupField StageSwitch(WarpTomoSetupPage page) => WarpTomoSetupCatalog.On(page).FirstOrDefault(f => f.Group.Length == 0);

    /// <summary>Whether a field shows: advanced ones while advanced settings show, or while they are changed or have an issue.</summary>
    private bool Visible(WarpTomoSetupField f, WarpTomoSettings editing, ISet<string> changed, IReadOnlyDictionary<string, WarpTomoSettingIssue> issues) =>
        f.ShownFor(editing) && (!f.Advanced || State.Advanced || changed.Contains(f.Setting) || issues.ContainsKey(f.Setting));

    private static string IssueClass(WarpTomoSettingIssue issue) => issue?.Kind switch
    {
        WarpTomoIssueKind.Error => "issue-error",
        WarpTomoIssueKind.NeedsInput => "issue-needs",
        WarpTomoIssueKind.Note => "issue-note",
        _ => null
    };
    private static string NodeClass(RailEntry e) => e.Issue?.Kind switch
    {
        WarpTomoIssueKind.Error => "error",
        WarpTomoIssueKind.NeedsInput => "needs",
        _ => e.Off ? "off" : "plain"
    };

    /// <summary>The stage's results this page decides, as the series show them now.</summary>
    private string StepNow(WarpTomoSetupPage page, WarpTomoSessionSummary summary)
    {
        string step = Describe(page).Step;
        if (step.Length == 0 || step == "tilts") return page == WarpTomoSetupPage.MotionAndCtf && summary.Tilts > 0 ? $"{summary.Tilts:N0} tilt movies · {summary.Running:N0} running · {summary.Pending:N0} waiting" : null;
        var counts = Session.Series.Select(r => r.Steps.GetValueOrDefault(step, WarpTomoStageStatus.Off)).Where(s => s != WarpTomoStageStatus.Off)
            .GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        if (counts.Count == 0) return null;
        int done = counts.GetValueOrDefault(WarpTomoStageStatus.Done) + counts.GetValueOrDefault(WarpTomoStageStatus.DoneWithWarning);
        var parts = new List<string> { $"{done:N0} done" };
        foreach (var status in new[] { WarpTomoStageStatus.Running, WarpTomoStageStatus.Queued, WarpTomoStageStatus.Waiting, WarpTomoStageStatus.Held, WarpTomoStageStatus.Outdated, WarpTomoStageStatus.Failed })
            if (counts.GetValueOrDefault(status) is > 0 and var n) parts.Add($"{n:N0} {WarpTomoText.Label(status)}");
        return string.Join(" · ", parts);
    }

    /// <summary>A job output the template can come from: a finished job's map list in this space.</summary>
    private sealed record TemplateOutput(int JobId, string Port, int Index, string Name);
    private IEnumerable<TemplateOutput> TemplateOutputs()
    {
        var jobs = Job.Space?.Jobs;
        if (jobs == null) yield break;
        foreach (var job in jobs.Where(j => j.Id != Job.Id && j.Status == JobStatus.Finished))
        foreach (var (name, port) in job.PortsOut)
            if (port.ResourceType == typeof(MapList))
                for (int i = 0; i < (port.ItemCount ?? 0); i++)
                    yield return new(job.Id, name, i, WarpTomoSession.TemplateJobOutputName(job.Id, name, i) + (string.IsNullOrWhiteSpace(job.Alias) ? "" : $" · {job.Alias}"));
    }
    private static string OutputKey(int? job, string port, int index) => job is { } id ? $"{id}|{port}|{index}" : "";
    private Task SetTemplateOutput(string key)
    {
        var parts = key.Split('|');
        if (parts.Length != 3) return Task.CompletedTask;
        return EditDraft(new("TemplateMatching.TemplateJobId", (int?)int.Parse(parts[0])), new("TemplateMatching.TemplatePort", parts[1]),
            new("TemplateMatching.TemplateMapIndex", int.Parse(parts[2])));
    }

    /// <summary>The settings the template card edits.</summary>
    private static readonly string[] TemplateSettings = WarpTomoSetupCatalog.Fields.Where(f => f.Control == WarpTomoSetupControl.Template).Select(f => f.Setting).ToArray();
    private static readonly UiEmdbEntry EmdbField = new("TemplateMatching.EmdbEntry", "EMDB entry");
    private static readonly UiPath TemplateFileField = new("TemplateMatching.TemplatePath", "Map file", SelectionMode.SingleFile, ["*.mrc", "*.map"]);
    private Dictionary<string, object> TemplateParameters(UiFieldBase field, object value, string setting) => new()
    {
        ["FieldDescription"] = field,
        ["Value"] = value,
        ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => Edit(setting, v)),
        ["IsDisabled"] = false
    };

    // The Live queue's cluster queue, and the Heavy and Denoiser queues', where "Same as Live" leaves the queue on Live's.
    private static readonly UiQueue LiveQueueField = new("Cluster queue") { IncludeLocal = false, WarpWorkerQueuesOnly = true };
    private static readonly UiQueue LaneQueueField = new("Cluster queue") { LocalText = "Same as Live", WarpWorkerQueuesOnly = true };
    private LiveSessionLane LaneSetup(string lane) => Job.WorkerLanes.First(l => l.Name == lane);
    /// <summary>The cluster queue a lane is set to: the Live lane's own, a later lane's own or null for the Live lane's.</summary>
    private int? OwnQueue(string lane) => lane == WarpTomoSession.Live ? Job.PoolQueueId
        : (lane == WarpTomoSession.Heavy ? Job.Lanes.Heavy : Job.Lanes.Denoiser).QueueId;
    /// <summary>Keeps a lane's worker setup on the job at once; it changes only while processing is stopped.</summary>
    private Task ConfigureLane(string lane, int? queue, int gpuMemoryGb, int processes, int memoryGb) =>
        Run(() => DataManager.ConfigureLiveSessionWorkers(User, Job, queue, LaneSetup(lane).Workers, processes, memoryGb, lane, gpuMemoryGb));
    private Task ConfigureLane(string lane, Func<LiveSessionLane, (int? Queue, int GpuMemoryGb, int Processes, int MemoryGb)> change)
    {
        var (queue, gpu, processes, memory) = change(LaneSetup(lane));
        return ConfigureLane(lane, queue, gpu, processes, memory);
    }
    private Dictionary<string, object> QueueParameters(string lane) => new()
    {
        ["FieldDescription"] = lane == WarpTomoSession.Live ? LiveQueueField : LaneQueueField,
        ["Value"] = OwnQueue(lane) ?? -1,
        // The Live queue's "Select a queue" chooses nothing; a later queue's "Same as Live" follows the Live queue's.
        ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => (int)v < 0 && lane == WarpTomoSession.Live ? Task.CompletedTask
            : ConfigureLane(lane, l => ((int)v < 0 ? (int?)null : (int)v, l.GpuMemoryGb, l.ProcessesPerWorker, l.MemoryPerProcessGb))),
        ["IsDisabled"] = Busy || ExecutionActive
    };

    private static string When(DateTime utc) => WarpTomoText.Local(utc).ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
}
