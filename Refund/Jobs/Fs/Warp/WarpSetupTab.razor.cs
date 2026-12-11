using System.Globalization;
using Microsoft.AspNetCore.Components;
using Refund.Components.FileBrowser;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.UIFields;
using Refund.Utils;
using static Refund.Jobs.Fs.Warp.WarpSetupModel;

namespace Refund.Jobs.Fs.Warp;

/// <summary>
/// The movie session's Setup: a rail of pages in pipeline order, the page's settings as the draft has them, and the
/// changes bar. Edits go to the session's draft, also while processing runs; Apply, Revert and Start go through DataManager.
/// </summary>
public partial class WarpSetupTab
{
    /// <summary>What the tab shows, kept by the expanded view across tab switches.</summary>
    public sealed class ViewState
    {
        public WarpSetupPage Page = WarpSetupPage.Summary;
        public bool Advanced;
    }

    [Inject] private DataManager DataManager { get; set; }
    [Inject] private RelaySession RelaySession { get; set; }

    [Parameter, EditorRequired] public WarpSession Session { get; set; }
    [Parameter, EditorRequired] public ReadOnlyWarpJob Job { get; set; }
    [Parameter, EditorRequired] public ViewState State { get; set; }
    [Parameter] public bool ExecutionActive { get; set; }
    [Parameter] public bool Busy { get; set; }
    /// <summary>Runs a command, one at a time, showing its error under the tabs.</summary>
    [Parameter, EditorRequired] public Func<Func<Task>, Task> Run { get; set; }
    /// <summary>What keeps processing from starting; null while it can.</summary>
    [Parameter] public string StartBlocked { get; set; }
    /// <summary>Starts processing, applying the draft of the given version first where the start gate says so.</summary>
    [Parameter, EditorRequired] public Func<int, Task> Start { get; set; }
    /// <summary>The GPU workers, as the header's control shows them.</summary>
    [Parameter, EditorRequired] public LaneControl.LaneView Worker { get; set; }
    [Parameter, EditorRequired] public Func<int, Task> Resize { get; set; }
    [Parameter] public EventCallback<string> OpenView { get; set; }
    /// <summary>Runs after the user opens another page, so the view keeps it in the URL.</summary>
    [Parameter] public EventCallback Navigated { get; set; }

    private readonly SemaphoreSlim _edits = new(1, 1);
    private string _editError;
    // One description per setting, so a field's view keeps its buffered value across renders.
    private readonly Dictionary<string, UiFieldBase> _descriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<int, IReadOnlyList<WarpInputCheck>> _checks = [];
    private readonly HashSet<int> _checking = [];
    private string _selectedPreset, _presetName = "", _presetMessage;
    private bool _saveAs, _deletePending, _redoPending;

    private ReadOnlyUser User => RelaySession.User;
    private IEnumerable<string> PresetNames => Session.CalibrationPresets.Select(p => p.Name);

    protected override void OnParametersSet() => _selectedPreset ??= Session.Settings.Preset is { Length: > 0 } preset ? preset : null;

    /// <summary>
    /// Sets settings of the draft, each on its own: another viewer's edits of other settings stay. Edits run one at a time
    /// in the order they were made; the session measures the references and projects the impact off the render thread.
    /// </summary>
    private Task Edit(string setting, object value) => EditDraft(Patches(setting, value));
    private async Task EditDraft(params DraftPatch[] patches)
    {
        await _edits.WaitAsync();
        try
        {
            _editError = null;
            await DataManager.UpdateLiveSession<WarpSession, int>(User, Job, s => s.EditDraft(patches));
        }
        catch (Exception ex) { _editError = ex.Message; }
        finally { _edits.Release(); }
        await InvokeAsync(StateHasChanged);
    }
    /// <summary>A setting's patch; turning rescaling on starts from half the box when the last rescaled box would not be smaller.</summary>
    private DraftPatch[] Patches(string setting, object value)
    {
        var editing = Session.Setup.Draft ?? Session.Settings;
        if (setting == nameof(WarpSettings.RescaleParticles) && value is true && editing.RescaledBox >= editing.Box)
            return [new(setting, value), new(nameof(WarpSettings.RescaledBox), Math.Max(2, editing.Box / 4 * 2))];
        return [new(setting, value)];
    }
    private Task RevertSetting(string setting) => EditDraft(DraftPatch.Revert(setting));
    /// <summary>Keeps the draft's value of a conflicting setting over the one applied meanwhile.</summary>
    private Task KeepMine(string setting) => Edit(setting, SettingPaths<WarpSettings>.Get(Session.Setup.Draft ?? Session.Settings, setting));
    private Task RevertAll() => Run(() => DataManager.UpdateLiveSession<WarpSession, int>(User, Job, s => s.RevertDraft()));

    /// <summary>Applies the draft of the version the user was shown; a draft changed since is refused with what changed.</summary>
    internal static async Task ApplyDraft(DataManager dataManager, ReadOnlyUser user, ReadOnlyWarpJob job, int version)
    {
        try { await dataManager.ApplyWarpDraft(user, job, version); }
        catch (DraftChangedException changed) { throw new InvalidOperationException(DraftChangedText(changed), changed); }
    }
    /// <summary>The bar's action: Start without a draft, or with one the start gate starts with; Apply otherwise.</summary>
    private Task Act(int version) => Session.Setup is { Draft: null } or { Start.AppliesDraft: true } && !ExecutionActive ? Start(version)
        : Run(() => ApplyDraft(DataManager, User, Job, version));

    private Task Open(WarpSetupPage page) { State.Page = page; _redoPending = _saveAs = _deletePending = false; return Navigated.InvokeAsync(); }

    private UiFieldBase Description(WarpSetupField f)
    {
        if (!_descriptions.TryGetValue(f.Setting, out var description)) _descriptions[f.Setting] = description = NewDescription(f);
        return description;
    }
    private static UiFieldBase NewDescription(WarpSetupField f) => f.Control switch
    {
        WarpSetupControl.Decimal => new UiDecimal(f.Setting, f.FullLabel, f.Min, f.Max, f.Step, f.Unit, f.Help) { DecimalsFromStep = true },
        WarpSetupControl.Int => new UiInt(f.Setting, f.FullLabel, (int)f.Min, (int)f.Max, Math.Max(1, (int)f.Step), f.Unit, f.Help),
        WarpSetupControl.File => new UiPath(f.Setting, f.FullLabel, SelectionMode.SingleFile, helpText: f.Help) { Placeholder = f.Placeholder.Length > 0 ? f.Placeholder : "Use button to browse" },
        _ => new UiString(f.Setting, f.FullLabel, f.Help)
    };
    private Dictionary<string, object> FieldParameters(WarpSetupField f, WarpSettings editing) => new()
    {
        ["FieldDescription"] = Description(f),
        ["Value"] = SettingPaths<WarpSettings>.Get(editing, f.Setting),
        ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => Edit(f.Setting, v))
    };

    /// <summary>The page's settings by group, in the catalog's order; the stage's own switch is shown in the header.</summary>
    private static IEnumerable<IGrouping<string, WarpSetupField>> Groups(WarpSetupPage page) =>
        WarpSetupCatalog.On(page).Where(f => f.Group.Length > 0 && f.Control != WarpSetupControl.Elsewhere).GroupBy(f => f.Group);
    /// <summary>Whether a field shows: advanced ones while advanced settings show, or while they are changed or have an issue.</summary>
    private bool Visible(WarpSetupField f, WarpSettings editing, ISet<string> changed, IReadOnlyDictionary<string, SettingIssue> issues) =>
        f.ShownFor(editing) && (!f.Advanced || State.Advanced || changed.Contains(f.Setting) || issues.ContainsKey(f.Setting));

    private static string IssueClass(SettingIssue issue) => issue?.Kind switch
    {
        SettingIssueKind.Error => "issue-error",
        SettingIssueKind.NeedsInput => "issue-needs",
        SettingIssueKind.Note => "issue-note",
        _ => null
    };

    /// <summary>
    /// What the page's stages are doing now, as the movies show them: how many are done (with the median of the current
    /// results), running, waiting for a worker, waiting, outdated and failed; for Input, the movies found.
    /// </summary>
    private string Now(WarpSetupPage page)
    {
        if (page == WarpSetupPage.Input)
        {
            int movies = Session.Movies.Count;
            return movies == 0 ? null : $"{Count(movies, "movie")} found" + (Session.LastInputAt is { } last ? $" · last {SessionText.Age(last)}" : "");
        }
        var stages = Stages(page);
        if (stages.Count == 0 || Session.Movies.Count == 0) return null;
        var summary = Session.StageSummaries.First(s => s.Stage == stages[^1]);
        if (Off(Session.Settings, page)) return null;
        var parts = new List<string> { $"{summary.Done:N0} done" + (MedianText(summary) is { } median ? $" ({median})" : "") };
        foreach (var status in new[] { StageStatus.Running, StageStatus.Queued, StageStatus.Waiting, StageStatus.Outdated, StageStatus.Failed })
            if (summary[status] is > 0 and var n) parts.Add($"{n:N0} {StatusWord(status)}");
        return string.Join(" · ", parts);
    }
    /// <summary>A stage's median over its current results, in its unit.</summary>
    public static string MedianText(WarpStageSummary s) => s.Median is not { } m ? null : s.Stage switch
    {
        "motion" => $"median {m:0.00} Å/frame",
        "ctf" => $"median {m:0.0} Å",
        "junk" => $"median {m:0.#}% junk",
        "pick" => $"median {m:N0} picks",
        "extract" => $"median {m:N0} particles",
        _ => null
    };
    public static string StatusWord(StageStatus status) => status switch
    {
        StageStatus.Queued => "waiting for a worker",
        StageStatus.Waiting => "waiting",
        StageStatus.DoneWithWarning => "done",
        _ => status.ToString().ToLowerInvariant()
    };

    // Folders: each row edits its folder in the draft's list; numbers are given once and never reused.
    private static string FolderName(WarpInputFolder f, bool single) => single ? "the movie folder" : $"folder {f.Number}";
    private Task EditFolder(int number, Func<WarpInputFolder, WarpInputFolder> change)
    {
        var folders = (Session.Setup.Draft ?? Session.Settings).Folders;
        return Edit(nameof(WarpSettings.Folders), new ValueList<WarpInputFolder>([.. folders.Select(f => f.Number == number ? change(f) : f)]));
    }
    /// <summary>A new folder, numbered after every folder the session has had, with the last one's pattern.</summary>
    private Task AddFolder(WarpSettings editing)
    {
        int number = editing.Folders.Concat(Session.Settings.Folders).Select(f => f.Number).Append(Session.Movies.Select(m => m.Folder).DefaultIfEmpty().Max()).Max() + 1;
        var last = editing.Folders.LastOrDefault() ?? new();
        return Edit(nameof(WarpSettings.Folders), new ValueList<WarpInputFolder>([.. editing.Folders, new() { Number = number, Pattern = last.Pattern, Subfolders = last.Subfolders }]));
    }
    /// <summary>A folder with movies is removed, so its movies keep their results and references; one without is deleted.</summary>
    private Task RemoveFolder(int number, int movies)
    {
        _checks.Remove(number);
        if (movies > 0) return EditFolder(number, f => f with { Removed = true });
        var folders = (Session.Setup.Draft ?? Session.Settings).Folders;
        return Edit(nameof(WarpSettings.Folders), new ValueList<WarpInputFolder>([.. folders.Where(f => f.Number != number)]));
    }
    private Task ExcludeFolder(int number)
    {
        var indices = Session.Movies.Where(m => m.Folder == number).Select(m => m.Index).ToArray();
        return Run(() => DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.SetDisposition(indices, WarpDisposition.Exclude)));
    }
    private async Task CheckFolder(WarpSettings editing, int number)
    {
        _checking.Add(number);
        try { _checks[number] = await Session.CheckInputAsync(editing, number); }
        catch (Exception ex) { _checks[number] = [new("Folder", false, ex.Message)]; }
        finally { _checking.Remove(number); }
    }
    // A folder field's description, by folder and field, so its view keeps its buffered value across renders.
    private Dictionary<string, object> FolderParameters(WarpInputFolder folder, string field)
    {
        string key = $"Folders[{folder.Number}].{field}";
        if (!_descriptions.TryGetValue(key, out var description))
            _descriptions[key] = description = field switch
            {
                nameof(WarpInputFolder.Path) => new UiPath(key, "Movie folder", SelectionMode.SingleFolder) { Placeholder = "Use button to browse" },
                nameof(WarpInputFolder.GainPath) => new UiPath(key, "Gain reference", SelectionMode.SingleFile) { Placeholder = "Use button to browse" },
                nameof(WarpInputFolder.EpuMetadataPath) => new UiPath(key, "EPU metadata folder", SelectionMode.SingleFolder) { Placeholder = "Beside the movies" },
                _ => new UiString(key, "File pattern", "The movies' file name pattern, e.g. *.eer or FoilHole_*.tiff.")
            };
        return new()
        {
            ["FieldDescription"] = description,
            ["Value"] = typeof(WarpInputFolder).GetProperty(field)!.GetValue(folder),
            ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => EditFolder(folder.Number, f => field switch
            {
                nameof(WarpInputFolder.Path) => f with { Path = (string)v ?? "" },
                nameof(WarpInputFolder.GainPath) => f with { GainPath = (string)v ?? "" },
                nameof(WarpInputFolder.EpuMetadataPath) => f with { EpuMetadataPath = (string)v ?? "" },
                _ => f with { Pattern = ((string)v ?? "").Trim() }
            })),
            ["IsDisabled"] = folder.Removed
        };
    }

    // Presets: loading one puts its microscope settings in the draft.
    private async Task LoadPreset(WarpSettings editing)
    {
        try
        {
            var loaded = Session.LoadCalibrationPreset(_selectedPreset, editing) with { Preset = _selectedPreset };
            var patches = SettingPaths<WarpSettings>.Changes(editing, loaded).Select(c => new DraftPatch(c.Setting, SettingPaths<WarpSettings>.Get(loaded, c.Setting))).ToArray();
            if (patches.Length > 0) await EditDraft(patches);
            _presetMessage = patches.Length == 0 ? $"{_selectedPreset} matches these settings." : $"Loaded {_selectedPreset}.";
        }
        catch (Exception ex) { _presetMessage = ex.Message; }
    }
    private async Task SavePreset(WarpSettings editing)
    {
        try
        {
            string name = _presetName.Trim();
            await DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.SaveCalibrationPreset(name, editing));
            _selectedPreset = name; _saveAs = false; _presetMessage = $"Saved {name}.";
            if (editing.Preset != name) await Edit(nameof(WarpSettings.Preset), name);
        }
        catch (Exception ex) { _presetMessage = ex.Message; }
    }
    private async Task UpdatePreset(WarpSettings editing)
    {
        try { await DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.SaveCalibrationPreset(_selectedPreset, editing, true)); _presetMessage = $"Updated {_selectedPreset}."; }
        catch (Exception ex) { _presetMessage = ex.Message; }
    }
    private async Task DeletePreset()
    {
        try
        {
            string name = _selectedPreset;
            await DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.DeleteCalibrationPreset(name));
            _presetMessage = $"Deleted {name}; the settings stay as they are."; _selectedPreset = PresetNames.FirstOrDefault(); _deletePending = false;
        }
        catch (Exception ex) { _presetMessage = ex.Message; }
    }

    // The denoiser's model.
    private string NextModel => Session.Model > 0 ? "next model" : "first model";
    private string TrainingTitle => !Session.Settings.Denoise ? "Denoising is off."
        : Session.Training ? (Session.TrainingProgress is { } progress ? $"Training: {progress.Percent}%, epoch {progress.Epoch} of {progress.Epochs}." : "Training.")
        : Session.HasModel ? $"Model v{Session.Model} ready."
        : $"Collecting training data: {Math.Min(Session.TrainingMoviesReady, Session.Settings.TrainAfter):N0} of {Session.Settings.TrainAfter:N0} movies.";
    private string TrainingDetail => !Session.Settings.Denoise ? "Picking reads the averages."
        : Session.Training ? (Session.HasModel ? $"Model v{Session.Model} denoises new movies until it finishes." : $"Movie processing pauses so the {NextModel} has the GPU.")
        : Session.HasModel ? "It denoises new movies."
        : Session.Settings.PretrainedDenoiser ? $"The {NextModel} is fine-tuned from the pretrained model."
        : string.IsNullOrWhiteSpace(Session.Settings.DenoiserStart) ? $"The {NextModel} is trained from scratch, which needs far more training than one sample gives."
        : $"The {NextModel} is fine-tuned from {Path.GetFileName(Session.Settings.DenoiserStart)}.";
    // Also what disables Train, so the button and its tooltip agree.
    private string TrainBlocked => !Session.Settings.Denoise ? "Denoising is off" : !Session.Running ? "Start processing to train" : Session.Training ? "Training is in progress"
        : Session.TrainingMoviesReady < Session.Settings.TrainAfter ? $"Needs training data from {Session.Settings.TrainAfter:N0} movies; {Session.TrainingMoviesReady:N0} so far" : null;
    private Task Train() => Run(() => DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.Train()));
    private Task RedoDenoising() => Run(async () => { await DataManager.UpdateLiveSession<WarpSession>(User, Job, s => s.RedoDenoising()); _redoPending = false; });

    // The worker queue: chosen, and the workers' resources set, while processing is stopped.
    private static readonly UiQueue QueueField = new("Cluster queue") { IncludeLocal = false, WarpWorkerQueuesOnly = true };
    private string QueueName(int id) => DataManager.GetWarpWorkerQueues().FirstOrDefault(q => q.Id == id) is { } q
        ? string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias : "no queue";
    private Dictionary<string, object> QueueParameters()
    {
        var lane = Job.WorkerLanes[0];
        return new()
        {
            ["FieldDescription"] = QueueField,
            ["Value"] = Job.PoolQueueId,
            // "Select a queue" chooses nothing.
            ["ValueChanged"] = EventCallback.Factory.Create<object>(this, v => (int)v < 0 ? Task.CompletedTask : Configure((int)v, lane.ProcessesPerWorker, lane.MemoryPerProcessGb)),
            ["IsDisabled"] = Busy || ExecutionActive
        };
    }
    private Task Configure(int queue, int processes, int memoryGb)
    {
        var lane = Job.WorkerLanes[0];
        if (queue < 0) return Run(() => Task.FromException(new InvalidOperationException(NoQueue)));
        return Run(() => DataManager.ConfigureLiveSessionWorkers(User, Job, queue, lane.Workers, processes, memoryGb));
    }

    private static string When(DateTime utc) => utc.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
}
