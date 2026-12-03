using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Serilog;

namespace Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;

/// <summary>
/// Hosts the browser-side explorer of a pca3d run. Once the run has finished, it registers the result files with the
/// file API and hands their URLs and the model's metadata to the collocated module in one interop call; the browser
/// then fetches and explores them without involving the server. Job updates only trigger another call when the
/// results themselves changed (a finished run, a rerun or a clear), not on every update of the running job.
/// </summary>
/// <remarks>
/// The explorer calls back only to export: <see cref="ExportSelection"/> creates and queues a <c>Pca3DSelect</c> job.
/// The view tells the explorer about this job's exports (its children on the Model output) after showing it and
/// whenever one is created, updated or deleted, sending the list only when it changed.
/// </remarks>
public partial class BeamPca3DExpandedView
{
    private const string ModulePath = "./_content/Refund/Jobs/Refinement/Heterogeneity/BeamPca3D/BeamPca3DExpandedView.razor.js";
    private static readonly JsonSerializerOptions ExportsJson = new(JsonSerializerDefaults.Web);

    [Inject] private ExpandedJobViewService ExpandedViewService { get; set; }
    [Inject] private FileService FileService { get; set; }
    [Inject] private IJSRuntime Js { get; set; }
    [Inject] private DataManager DataManager { get; set; }
    [Inject] private RelaySession Session { get; set; }

    private ReadOnlyBeamPca3D _job;
    private ElementReference _host;
    // One import, shared by every render that needs the module while it loads; reset when it fails.
    private Task<IJSObjectReference> _moduleTask;
    // Handed to the explorer so it can export; created on the first show, disposed after the module's dispose.
    private DotNetObjectReference<BeamPca3DExpandedView> _dotNetRef;
    private bool _disposed;

    private const int MaxWarnings = 3;

    // What the data was built from: the job, whether it has results, which run wrote them, and their format.
    private (int JobId, bool HasResults, long ResultStamp, string Format)? _dataKey;
    private Pca3DExplorerData _data;
    // Results collected before Relay read their layout are read again once before they are shown.
    private (int JobId, long ResultStamp)? _readAgain;
    private bool _reading;
    private bool _showAllWarnings;
    // The data last handed to JavaScript, or being handed; a failure is retried only for new data.
    private Pca3DExplorerData _shown;
    // Why the explorer could not be loaded or shown, or null.
    private string _error;

    // Whether JavaScript shows an explorer of the current data, so it can take exports.
    private bool _explorerShown;
    // The exports last sent to the shown explorer, as JSON; null to send them again.
    private string _sentExports;
    private readonly List<GroupEventSubscription> _subscriptions = new();

    protected override async Task InitializeViewAsync()
    {
        ExpandedViewService.OnJobChanged += HandleJobChanged;
        ExpandedViewService.OnJobUpdated += HandleJobUpdated;
        await HandleJobChanged(ExpandedViewService.CurrentJob);
    }

    // Service events can arrive off the renderer's thread; state changes stay on it.
    private Task HandleJobChanged(ReadOnlyJob job) => InvokeAsync(() =>
    {
        if (_disposed) return;
        _job = job as ReadOnlyBeamPca3D;
        Subscribe(_job);
        RefreshData();
        StateHasChanged();
    });

    private Task HandleJobUpdated() => InvokeAsync(() =>
    {
        if (!_disposed && RefreshData()) StateHasChanged();
    });

    /// <summary>Listens for jobs and edges of the job's space, whose changes can create, update or remove exports.</summary>
    private void Subscribe(ReadOnlyBeamPca3D job)
    {
        _subscriptions.UnsubscribeAndClear();
        if (job?.Space?.Project == null) return;
        int projectId = job.Space.Project.Id, spaceId = job.Space.Id;
        string jobs = GroupName.Job(projectId, spaceId, null), edges = GroupName.Edge(projectId, spaceId, null);
        _subscriptions.Add(DataManager.JobCreated.Add(jobs, _ => InvokeAsync(RefreshExportsAsync)));
        _subscriptions.Add(DataManager.JobUpdated.Add(jobs, _ => InvokeAsync(RefreshExportsAsync)));
        _subscriptions.Add(DataManager.JobDeleted.Add(jobs, _ => InvokeAsync(RefreshExportsAsync)));
        _subscriptions.Add(DataManager.EdgeCreated.Add(edges, _ => InvokeAsync(RefreshExportsAsync)));
        _subscriptions.Add(DataManager.EdgeDeleted.Add(edges, _ => InvokeAsync(RefreshExportsAsync)));
    }

    /// <summary>Rebuilds the explorer's data when the results changed. True if they did.</summary>
    private bool RefreshData()
    {
        var job = _job;
        (int, bool, long, string)? key = job == null ? null : (job.Id, job.HasResults, job.ResultStamp, job.ResultFormat);
        if (key == _dataKey) return false;
        _dataKey = key;
        _showAllWarnings = false;
        // Results collected before Relay read their latent layout: read summary.json again first, so the explorer and
        // the export see the same layout. The job update that records it rebuilds the data.
        if (job is { HasResults: true, NeedsResultsRead: true } && _readAgain != (job.Id, job.ResultStamp) && Session.User is { } user)
        {
            _readAgain = (job.Id, job.ResultStamp);
            _reading = true;
            _data = null;
            _ = ReadAgainAsync(user, job);
            return true;
        }
        _reading = false;
        _data = job == null ? null : Pca3DExplorerData.For(job, FileService.GetUrl);
        return true;
    }

    private async Task ReadAgainAsync(ReadOnlyUser user, ReadOnlyBeamPca3D job)
    {
        try
        {
            await DataManager.ReadPca3DResultsAgain(user, job);
        }
        catch (Exception ex)
        {
            // Shown as they are; the explorer reports missing files itself.
            Log.ForContext<BeamPca3DExpandedView>().Warning(ex, "Could not read the results of job {JobId} again", job.Id);
        }
        // Read once per set of results (_readAgain), so this shows the data whatever the read did, unless the job
        // update that recorded it has shown it already.
        await InvokeAsync(() =>
        {
            if (_disposed || _job?.Id != job.Id || !_reading) return;
            _dataKey = null;
            RefreshData();
            StateHasChanged();
        });
    }

    /// <summary>Why there is nothing to explore yet: Beam writes every result when the run ends.</summary>
    internal static string NoResultsText(JobStatus status) => status switch
    {
        JobStatus.Failed or JobStatus.Aborted or JobStatus.Interrupted => $"No results: the run {status.ToString().ToLowerInvariant()}.",
        JobStatus.Finished => "No results were found.",
        _ => "Results appear when the run finishes.",
    };

    /// <summary>
    /// The run line above the explorer: "4,000 of 4,000 particles embedded · C2: 3 components at 2 sites (6
    /// coordinates) · band 3m 15s · Noise2Noise 12m 18s · combined 46 s · validation 10 s · density 3m 37s · total
    /// 20m 06s". Parts the results do not know are left out.
    /// </summary>
    internal static string RunLine(ReadOnlyBeamPca3D job)
    {
        if (job == null) return "";
        var parts = new List<string>();
        string N0(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        if (job.EmbeddedParticles > 0)
            parts.Add(job.ValidEmbeddings >= 0
                ? $"{N0(job.ValidEmbeddings)} of {N0(job.EmbeddedParticles)} particles embedded"
                : $"{N0(job.EmbeddedParticles)} particles embedded");
        int K = job.ResultGenerators, G = job.LatentSites;
        string components = $"{N0(K)} component{(K == 1 ? "" : "s")}";
        string group = job.ResultSymmetry ?? "C1";
        if (job.ResultFormat == "closure" && G > 1)
            parts.Add($"{group}: {components} at {N0(G)} sites ({N0((long)G * K)} coordinates)");
        else if (job.ResultFormat == "copies" && job.SymmetryOperators > 1)
            parts.Add($"{group}: {components}, a row per symmetry copy (older Beam)");
        else if (job.ResultFormat != null)
            parts.Add($"{group}: {components}");
        var timings = job.Timings ?? [];
        string[] names = ["band", "Noise2Noise", "combined", "validation", "writing", "density", "total"];
        for (int i = 0; i < names.Length && i < timings.Length; i++)
            if (timings[i] is { } seconds && double.IsFinite(seconds) && seconds >= 0 && !(names[i] == "writing" && seconds < 1))
                parts.Add($"{names[i]} {Duration(seconds)}");
        return string.Join(" · ", parts);
    }

    /// <summary>"46 s", "3m 15s", "1h 02m 03s".</summary>
    internal static string Duration(double seconds)
    {
        long total = (long)Math.Round(seconds);
        if (total < 60) return $"{total.ToString(CultureInfo.InvariantCulture)} s";
        long hours = total / 3600, minutes = total / 60 % 60, rest = total % 60;
        return hours > 0
            ? $"{hours.ToString(CultureInfo.InvariantCulture)}h {minutes:00}m {rest:00}s"
            : $"{minutes.ToString(CultureInfo.InvariantCulture)}m {rest:00}s";
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try { await ShowAsync(); }
        catch (JSDisconnectedException) { }
        catch (JSException ex) when (!_disposed)
        {
            // Shown in the view instead of replacing it with the error boundary's generic message.
            _error = ex.Message;
            StateHasChanged();
        }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (OperationCanceledException) when (_disposed) { }
    }

    private async Task ShowAsync()
    {
        // The host exists once the view has rendered the job.
        if (_disposed || IsInitializing || _job == null) return;
        var data = _data;
        if (ReferenceEquals(data, _shown)) return;
        _shown = data;
        _explorerShown = false;
        _sentExports = null;
        if (_moduleTask == null)
        {
            // Nothing was shown yet, so there is nothing to clear.
            if (data == null) return;
            _moduleTask = Js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
        }
        IJSObjectReference module;
        try { module = await _moduleTask; }
        catch (JSException)
        {
            _moduleTask = null;
            throw;
        }
        // DisposeAsync disposes the module; newer data has a render of its own on the way.
        if (_disposed || !ReferenceEquals(data, _data)) return;
        _dotNetRef ??= DotNetObjectReference.Create(this);
        await module.InvokeVoidAsync("show", _host, data, _dotNetRef);
        if (_error != null)
        {
            _error = null;
            StateHasChanged();
        }
        if (data != null && ReferenceEquals(data, _data) && !_disposed)
        {
            _explorerShown = true;
            await RefreshExportsAsync();
        }
    }

    /// <summary>Sends the job's exports to the shown explorer when they changed. Reads no files.</summary>
    private async Task RefreshExportsAsync()
    {
        if (_disposed || !_explorerShown || _job == null || _moduleTask == null) return;
        var exports = Pca3DExportSummary.ListFor(_job);
        string json = JsonSerializer.Serialize(exports, ExportsJson);
        if (json == _sentExports) return;
        _sentExports = json;
        try
        {
            var module = await _moduleTask;
            if (_disposed || !_explorerShown) return;
            await module.InvokeVoidAsync("setExports", _host, exports);
        }
        catch (JSDisconnectedException) { }
        catch (JSException ex) when (!_disposed)
        {
            // Sent again on the next change.
            _sentExports = null;
            Log.ForContext<BeamPca3DExpandedView>().Warning(ex, "Could not send the exports of job {JobId} to the explorer", _job?.Id);
        }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (OperationCanceledException) when (_disposed) { }
    }

    /// <summary>
    /// The explorer's export: creates and queues the export job for the selection it froze. Never throws to the
    /// browser; a refusal comes back as <see cref="Pca3DExportReply.Error"/>.
    /// </summary>
    [JSInvokable]
    public async Task<Pca3DExportReply> ExportSelection(Pca3DExportRequest request)
    {
        var job = _job;
        try
        {
            if (_disposed || job is not { HasResults: true })
                return Pca3DExportReply.Failed("This job has no finished results to export from.");
            var user = Session.User;
            if (user == null)
                return Pca3DExportReply.Failed("Sign in to export a selection.");
            var created = await DataManager.ExportPca3DSelection(user, job, request, Session.View);
            return new Pca3DExportReply { Ok = true, JobId = created.Id, JobName = created.QualifiedName };
        }
        catch (Exception ex)
        {
            if (ex is not InvalidOperationException)
                Log.ForContext<BeamPca3DExpandedView>().Error(ex, "Could not export a selection of job {JobId}", job?.Id);
            return Pca3DExportReply.Failed(ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        ExpandedViewService.OnJobChanged -= HandleJobChanged;
        ExpandedViewService.OnJobUpdated -= HandleJobUpdated;
        _subscriptions.UnsubscribeAndClear();
        var moduleTask = _moduleTask;
        try
        {
            if (moduleTask == null) return;
            var module = await moduleTask;
            await module.InvokeVoidAsync("dispose", _host);
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (OperationCanceledException) { }
        finally
        {
            // After the module's dispose, so the explorer cannot call back into a disposed reference.
            _dotNetRef?.Dispose();
            _dotNetRef = null;
        }
    }
}
