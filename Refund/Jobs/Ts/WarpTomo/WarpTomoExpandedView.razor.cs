using Refund.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

public partial class WarpTomoExpandedView
{
    private static readonly string[] ViewIds = ["Setup", "Overview", "Series", "Gallery", "Picking", "Exports"];
    protected override IReadOnlyList<string> Views => ViewIds;
    protected override string ViewStorageName => "warp-tomo";
    protected override string DefaultView => Session.EverStarted ? "Overview" : "Setup";
    private static string ViewLabel(string view) => view == "Picking" ? "Inspect picking" : view;
    private bool _busy, _pickingPopover;
    private readonly string _pickingAnchor = $"picking-{Guid.NewGuid():N}";
    private string _actionError;
    private WarpTomoSeriesTab.ViewState _seriesState = new();
    private readonly WarpTomoSetupTab.ViewState _setupState = new();
    private readonly WarpTomoPickingTab.ViewState _pickingState = new();
    private readonly WarpTomoExportsTab.ViewState _exportsState = new();
    private WarpTomoGalleryTab.ViewState _galleryState = new();
    private WarpTomoSeriesDetail.SeriesCommands _commands;

    // Also what disables Start, so the button and its tooltip agree.
    private string StartBlockedReason => ExecutionActive ? null : Job.PoolQueueId < 0 ? "Configure a GPU worker queue first"
        : Session.Setup.Start is { Enabled: false } gate ? (gate.Reason is { Length: > 0 } reason ? reason : "Start needs a setting first") : null;
    private bool HasWorkerQueues => DataManager.GetWarpWorkerQueues().Count > 0;
    private IEnumerable<SelectOption<string>> QueueOptions
    {
        get
        {
            var queues = DataManager.GetWarpWorkerQueues();
            return queues.Count == 0
                ? [new SelectOption<string> { Value = "-1", Text = "No GPU queues configured" }]
                : queues.Select(q => new SelectOption<string> { Value = q.Id.ToString(), Text = string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias });
        }
    }

    private bool InputLate => Session.Running && InputReference is { } t && DateTime.UtcNow - t > TimeSpan.FromMinutes(5);
    private DateTime? InputReference => Session.LastInputAt > Session.StartedAt ? Session.LastInputAt : Session.StartedAt ?? Session.LastInputAt;

    private static string SeriesLine(WarpTomoSessionSummary s)
    {
        var parts = new List<string>();
        // Held series need the user: they come first, so the line's width cap never cuts them.
        if (s.Held > 0) parts.Add($"{s.Held:N0} held");
        // Growing counts the series waiting for missing movies too.
        if (s.Growing > 0) parts.Add($"{s.Growing:N0} growing" + (s.AwaitingMovies > 0 ? $" ({s.AwaitingMovies:N0} waiting for movies)" : ""));
        if (parts.Count == 0 && s.Series > 0) parts.Add("none growing");
        return parts.Count == 0 ? " " : string.Join(" · ", parts);
    }

    internal static string DenoiserLine(WarpTomoDenoiserStatus d) => !d.Enabled ? " "
        : d.Problem is { Length: > 0 } ? "training failed"
        : d.Training ? $"training v{d.Version + 1} · {d.TrainingPercent}%"
        : d.NextTrainingAt is { } next ? $"{(d.Version == 0 ? "first" : "next")} at {next:N0} tomograms" : " ";

    private bool ParticleAttention => Session.Settings.TemplateMatching.Enabled && (Session.ParticleExport.WaitingForBounds || Session.Template.Template == null);
    internal static string ParticleLine(WarpTomoSession session, WarpTomoPickingStatus picking)
    {
        if (!session.Settings.TemplateMatching.Enabled) return "template matching off";
        if (session.Template.Template == null) return "no template";
        if (picking.Applied is { } applied) return applied.MinScore is { } min ? $"score ≥ {min:0.##}" : "within the score bounds";
        // Kept bounds wait for the scores they were set on; without any, the first scores await the user's bounds.
        return picking.Kept != null || picking.Tomograms > 0 ? "waiting for score bounds" : "no scores yet";
    }

    /// <summary>Why Inspect picking cannot open, or null when it can.</summary>
    internal static string PickingGate(WarpTomoSession session, WarpTomoPickingStatus picking) => !session.Settings.TemplateMatching.Enabled ? "Template matching is off."
        : session.Template.Template == null ? "No template: set one in Setup › Template matching."
        : picking.Tomograms > 0 ? null
        : picking.ExcludedTomograms > 0 ? "Every series with template-matching scores is excluded."
        : "No template-matching scores yet.";

    internal static string CheckpointText(WarpTomoCheckpointStatus c) => c is { Phase: WarpTomoCheckpointPhase.Settled, HandednessStale: false, AxisDegrees: { } axis }
        ? $"{axis:0.0}° · {WarpTomoSetupModel.HandednessText(c.Flipped)}" : WarpTomoSetupModel.PhaseText(c);
    private static string CheckpointTone(WarpTomoCheckpointStatus c) => c.Phase switch
    {
        WarpTomoCheckpointPhase.Failed => "danger",
        WarpTomoCheckpointPhase.NeedsInput => "warning",
        WarpTomoCheckpointPhase.Settled when !c.HandednessStale => "settled",
        _ => "collecting"
    };
    /// <summary>The Denoiser lane's target: the running group's, else the lane's.</summary>
    private int DenoiserWorkers => (ExecutionActive ? Job.PoolGroups.FirstOrDefault(g => g.Name == WarpTomoSession.Denoiser)?.Desired : null)
        ?? Job.WorkerLanes.FirstOrDefault(l => l.Name == WarpTomoSession.Denoiser)?.Workers ?? 1;
    private static string Tone(WarpTomoBannerTone tone) => tone switch { WarpTomoBannerTone.Danger => "danger", WarpTomoBannerTone.Warning => "warning", _ => "info" };
    private Task BannerAction(WarpTomoBanner banner) => banner.Action switch
    {
        WarpTomoBannerAction.RetryHandedness => Run(() => DataManager.RetryWarpTomoDefocusHandedness(RelaySession.User, Job)),
        WarpTomoBannerAction.RetryTraining => Run(async () =>
        {
            if (!await DataManager.RetryWarpTomoDenoiserTraining(RelaySession.User, Job)) _actionError = "The denoiser training is no longer failed.";
        }),
        WarpTomoBannerAction.ReviewCheckpoint => OpenSetup(WarpTomoSetupPage.Checkpoint),
        WarpTomoBannerAction.DenoisingSettings => OpenSetup(WarpTomoSetupPage.Denoising),
        WarpTomoBannerAction.ShowFailed => ShowFailures("failed"),
        // Drafts the values before the change on the first setting's page; the changes bar in Setup applies them.
        WarpTomoBannerAction.RevertSetting => Run(async () =>
        {
            var patches = banner.Revert.Select(c => new WarpTomoDraftPatch(c.Setting, WarpTomoSettingPaths.FromJson(c.Setting, c.Before))).ToArray();
            await DataManager.UpdateLiveSession<WarpTomoSession, int>(RelaySession.User, Job, s => s.EditDraft(patches));
            await OpenSetup(WarpTomoSetupCatalog.PageOf(banner.Revert[0].Setting));
        }),
        _ => Task.CompletedTask
    };
    private static string CheckpointTitle(WarpTomoCheckpointStatus c) => "Tilt axis & defocus handedness" + (c.Problem is { Length: > 0 } problem ? $": {problem}" : "");

    private static string TiltMovies(int n) => $"{n:N0} tilt {(n == 1 ? "movie" : "movies")}";
    private static string FailedLine(WarpTomoSessionSummary s)
    {
        var failed = s.FailedSeries;
        var parts = new List<string>();
        if (failed.Count == 1) parts.Add($"series {failed[0].Number} · {WarpTomoText.Name(failed[0].Step)}");
        else if (failed.Count > 1) parts.AddRange(failed.GroupBy(f => f.Step).OrderBy(g => WarpTomoSession.Steps.ToList().FindIndex(step => step.Key == g.Key))
            .Select(g => $"{WarpTomoText.Name(g.Key)} {g.Count():N0}"));
        // The link names the tilt movies when they are the only failures.
        if (s.Failed > 0 && failed.Count > 0) parts.Add(TiltMovies(s.Failed));
        return parts.Count == 0 ? " " : string.Join(" · ", parts);
    }
    private static string FailedTitle(WarpTomoSessionSummary s) => string.Join("; ", s.FailedSeries.Select(f => $"{f.Number} {f.Series}: {WarpTomoText.Name(f.Step)}")
        .Concat(s.Failed > 0 ? [$"{s.Failed:N0} tilt movies failed Motion & CTF"] : []));

    /// <summary>
    /// The job's lanes: those the applied settings give work (with <paramref name="withDraft"/>, Setup's, also those the
    /// draft does), and any whose worker group still wants or has workers, so it can be scaled to its minimum.
    /// </summary>
    private IEnumerable<WarpTomoLaneControl.LaneView> Lanes(IReadOnlyDictionary<string, (int Waiting, int Running)> laneTasks, bool withDraft = false)
    {
        var draft = withDraft ? Session.Setup.Draft : null;
        foreach (var lane in Job.WorkerLanes)
        {
            var group = ExecutionActive ? Job.PoolGroups.FirstOrDefault(g => g.Name == lane.Name) : null;
            bool idle = group == null || group.Desired + group.Running + group.Pending + group.Unknown + group.Stopping == 0;
            if (idle && !WarpTomoSession.LaneHasWork(Session.Settings, lane.Name) && !(draft != null && WarpTomoSession.LaneHasWork(draft, lane.Name))) continue;
            var shape = $"{QueueName(lane.QueueId)} · {lane.ProcessesPerWorker} {(lane.ProcessesPerWorker == 1 ? "process" : "processes")} per GPU · {lane.MemoryPerProcessGb} GB per process"
                + (lane.GpuMemoryGb > 0 ? $" · {lane.GpuMemoryGb} GB GPU memory" : "");
            (int Waiting, int Running)? tasks = Session.Running ? laneTasks.GetValueOrDefault(lane.Name) : null;
            yield return new(lane.Name, group?.Desired ?? lane.Workers, lane.MinimumWorkers, group?.Running, group != null ? GroupDetail(group) : "not running",
                tasks, WarpTomoSession.LaneRuns(Session.Settings, lane.Name), shape, group != null && group.Running < group.Desired && tasks?.Waiting > 0,
                group != null ? group.Pending + group.Unknown : 0, group?.Stopping ?? 0);
        }
    }
    private string QueueName(int id) => DataManager.GetWarpWorkerQueues().FirstOrDefault(q => q.Id == id) is { } q
        ? string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias : "no queue";
    private static string GroupDetail(WorkerGroupStatus g)
    {
        var parts = new List<string> { $"{g.Running:N0} running of {g.Desired:N0}" };
        if (g.Pending > 0) parts.Add($"{g.Pending:N0} pending");
        if (g.Stopping > 0) parts.Add($"{g.Stopping:N0} stopping");
        if (g.Unknown > 0) parts.Add($"{g.Unknown:N0} awaiting retry");
        parts.Add($"{g.Submitted:N0} submitted");
        return string.Join(" · ", parts);
    }

    protected override ILiveSessionLease<WarpTomoSession> AcquireSession(ReadOnlyWarpTomoJob job) => DataManager.WarpTomoSessions.Acquire(job.Identity, job.Settings);
    protected override bool IsCurrent(WarpTomoSession session) => DataManager.WarpTomoSessions.IsCurrent(session);
    protected override void SessionLeased(bool opening)
    {
        if (!opening) { _seriesState = new(); _galleryState = new(); }
        var user = RelaySession.User;
        _commands = new(
            Rate: (s, rating) => DataManager.RateWarpTomoSeries(user, Job, s.Name, rating),
            Exclude: (s, excluded) => DataManager.ExcludeWarpTomoSeries(user, Job, s.Name, excluded),
            Complete: (s, choice) => DataManager.SetWarpTomoCompletionOverride(user, Job, s.Name, choice),
            RedoFrom: (s, stage) => DataManager.RedoWarpTomoSeriesFrom(user, Job, s.Name, stage),
            RetryStage: s => DataManager.RetryWarpTomoSeriesStage(user, Job, s.Name),
            RetryMiss: s => DataManager.RetryWarpTomoMissAlignment(user, Job, s.Name),
            RetryExport: s => DataManager.RetryWarpTomoExport(user, Job, s.Name),
            RedoImpact: (s, stage) => Session.RedoImpact(s.Name, stage),
            EditTilts: (s, draft) => DataManager.EditWarpTomoTilts(user, Job, s.Name, draft.Version, draft.Deselected.ToArray(), draft.TrimDegrees),
            EditImpact: (s, draft) => Session.EditImpact(s.Name, draft.Deselected, draft.TrimDegrees));
    }
    protected override IEnumerable<(string Key, string Value)> LocationState() => CurrentView switch
    {
        "Setup" => [("page", _setupState.Page.ToString())],
        "Series" => [("series", _seriesState.Selected?.ToString()), ("tab", _seriesState.Selected != null ? _seriesState.Detail : null),
            ("filter", _seriesState.Filter), ("stage", _seriesState.Stage)],
        "Picking" => [("series", _pickingState.Series)],
        _ => []
    };
    // A tab's navigation (another page, series or sub-tab) redraws the view, which writes it into the URL.
    private static void Navigated() { }
    protected override void RestoreLocation(IReadOnlyDictionary<string, string> query)
    {
        string Get(string key) => query.GetValueOrDefault(key) is { Length: > 0 } value ? value : null;
        switch (CurrentView)
        {
            case "Setup":
                _setupState.Page = Enum.TryParse(Get("page"), out WarpTomoSetupPage page) && Enum.IsDefined(page) ? page : WarpTomoSetupPage.Summary;
                break;
            case "Series":
                _seriesState.Selected = int.TryParse(Get("series"), out int number) ? number : null;
                _seriesState.Detail = Get("tab");
                _seriesState.Filter = Get("filter");
                _seriesState.Stage = Get("stage");
                break;
            case "Picking":
                _pickingState.Series = Get("series");
                break;
        }
    }
    protected override void SessionChanged() { if (PickingGate(Session, Session.Picking) == null) _pickingPopover = false; }

    // A disabled tab never opens: its click toggles the popover with the reason.
    private Task OpenView(string view, bool disabled)
    {
        if (disabled) { _pickingPopover = !_pickingPopover; return Task.CompletedTask; }
        _pickingPopover = false;
        return ChangeView(view);
    }
    private Task ShowFailures(string filter) { _seriesState.Filter = filter; _seriesState.Query = ""; return ChangeView("Series"); }
    private Task OpenStep((string Step, string Filter) open) { _seriesState.Stage = open.Step; _seriesState.Filter = open.Filter; _seriesState.Query = ""; return ChangeView("Series"); }
    private Task OpenSeries(int number) { _seriesState.Selected = number; return ChangeView("Series"); }
    private Task OpenSetup(WarpTomoSetupPage page) { _setupState.Page = page; return ChangeView("Setup"); }

    /// <summary>Runs a command, one at a time, showing its error under the tabs.</summary>
    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true; _actionError = null;
        try { await action(); }
        catch (Exception ex) { _actionError = ex.Message; }
        finally { _busy = false; StateHasChanged(); }
    }
    private Task ToggleProcessing() => ExecutionActive ? Run(() => DataManager.StopLiveSession(RelaySession.User, Job)) : StartProcessing();
    /// <summary>Starts processing; a session without tilts starts with the draft of the version shown, which is applied first.</summary>
    private Task StartProcessing() => StartProcessing(Session.Setup.DraftVersion);
    private Task StartProcessing(int draftVersion) => Run(async () =>
    {
        if (Session.Setup is { Draft: not null, Start.AppliesDraft: true }) await WarpTomoSetupTab.ApplyDraft(DataManager, RelaySession.User, Job, draftVersion);
        await DataManager.StartLiveSession(RelaySession.User, Job);
    });
    /// <summary>Keeps the Live lane's queue on the job; it changes only while processing is stopped.</summary>
    private Task SetQueue(string id) => Run(() =>
    {
        var live = Job.WorkerLanes[0];
        return DataManager.ConfigureLiveSessionWorkers(RelaySession.User, Job, int.Parse(id), live.Workers, live.ProcessesPerWorker, live.MemoryPerProcessGb, live.Name, live.GpuMemoryGb);
    });
    private Task Resize(string lane, int size) => Run(() => DataManager.ResizeLiveSession(RelaySession.User, Job, size, lane));
}
