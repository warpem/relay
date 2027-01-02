using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Utils;

namespace Relay.Screens.Main.View;

/// <summary>
/// Previews the jobs (or factory definition) that markup would create in the current view, with the connections it
/// has to leave out, and creates them on confirmation.
/// </summary>
public partial class JobMarkupDialog : ComponentBase
{
    [Inject] private RelaySession Session { get; set; }
    [Inject] private DataManager DataManager { get; set; }
    [CascadingParameter] public IDialogInstance Dialog { get; set; }
    [Parameter] public JobMarkupDialogParameters Content { get; set; }

    private string _text = "";
    private string _readError;
    private JobGraphMarkup _markup;
    private JobGraphPastePlan _plan;
    private DiagramLayout _layout;
    private IReadOnlyDictionary<int, ReadOnlyJob> _previewJobs;
    private string _createError;
    private bool _creating;
    private int _version;

    private IEnumerable<string> Errors =>
        (_plan?.Errors ?? []).Concat(_createError != null ? [_createError] : []);

    private bool CanCreate => _plan?.CanCreate == true && !_creating;

    private string CreateLabel => _plan?.Definition != null ? "Create definition"
        : _plan?.Jobs.Count is int n and > 1 ? $"Create {n} jobs" : "Create job";

    protected override async Task OnInitializedAsync()
    {
        if (!string.IsNullOrWhiteSpace(Content?.Text))
            await ReadAsync(Content.Text);
    }

    private Task HandleInput(ChangeEventArgs args) => ReadAsync(args.Value?.ToString() ?? "");

    private async Task ReadAsync(string text)
    {
        int version = ++_version;
        _text = text;
        _readError = null;
        _createError = null;
        if (string.IsNullOrWhiteSpace(text))
            return;

        JobGraphMarkup markup;
        try
        {
            markup = JobGraphMarkup.Parse(text);
        }
        catch (Exception exc)
        {
            _readError = exc is FormatException ? exc.Message : $"Couldn't read the markup: {exc.Message}";
            return;
        }

        _markup = markup;
        _layout = null;
        var plan = await DataManager.PlanJobMarkupPaste(Session.Space, markup);
        var jobs = plan.Jobs.Select(j => j.AsReadOnly()).ToList();
        var layout = await Task.Run(() =>
            DiagramLayoutComputer.ComputeLayoutForBlueprints(jobs, plan.InternalEdges, plan.ExternalEdges, null));
        if (version != _version)
            return;

        _plan = plan;
        _previewJobs = jobs.ToDictionary(j => j.Id);
        _layout = layout;
    }

    private string ExternalName(int jobId) => Session.Space?.FindJob(jobId)?.QualifiedName;

    private void UseDifferentMarkup()
    {
        _version++;
        _markup = null;
        _plan = null;
        _layout = null;
        _text = "";
        _createError = null;
    }

    private async Task CreateAsync()
    {
        if (!CanCreate)
            return;
        _creating = true;
        try
        {
            if (_markup.Definition != null)
            {
                var definition = await DataManager.CreateFactoryDefinitionFromMarkup(Session.User, Session.Space, _markup);
                await Dialog.CloseAsync(new JobMarkupDialogResult { Definition = definition });
            }
            else
            {
                var (jobs, _) = await DataManager.CreateJobsFromMarkup(Session.User, Session.View, _markup, Session.Folder);
                await Dialog.CloseAsync(new JobMarkupDialogResult { Jobs = jobs });
            }
        }
        catch (Exception exc)
        {
            _createError = _markup.Definition != null
                ? $"Couldn't create the definition: {exc.Message}"
                : $"Couldn't create the jobs: {exc.Message}";
        }
        finally
        {
            _creating = false;
        }
    }

    private Task CancelAsync() => Dialog.CancelAsync();

    public static async Task<JobMarkupDialogResult> ShowAsync(IDialogService dialogService, string text)
    {
        var options = new DialogOptions
        {
            Modal = true,
            Width = "min(960px, calc(100vw - 32px))",
            Parameters = new Dictionary<string, object> { [nameof(Content)] = new JobMarkupDialogParameters { Text = text } }
        };
        options.Header.Title = "From markup";
        options.Header.CloseAction.Visible = true;
        options.Header.CloseAction.OnClickAsync = dialog => dialog.CancelAsync();
        var result = await dialogService.ShowDialogAsync<JobMarkupDialog>(options);
        return result.Cancelled ? null : result.Value as JobMarkupDialogResult;
    }
}

public class JobMarkupDialogParameters
{
    /// <summary>Markup to preview on opening, or empty to ask for it.</summary>
    public string Text { get; init; }
}

public class JobMarkupDialogResult
{
    public IReadOnlyList<ReadOnlyJob> Jobs { get; init; } = [];

    /// <summary>The definition created from definition markup.</summary>
    public ReadOnlyFactoryDefinition Definition { get; init; }
}
