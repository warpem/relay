using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Services;
using Refund.Utils;
using Refund.Services.Core.DataManager;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Relay.Panels.Right.JobEditor;

/// <summary>
/// A component that displays job input ports with their connections and validation errors.
/// </summary>
/// <remarks>
/// This component handles the display of:
/// - Port circles colored by resource type
/// - Port aliases with connection count vs. requirements
/// - Connected edges with source job information
/// - Delete buttons for edges (hidden in disabled mode)
/// - Validation errors for ports (hidden in disabled mode)
/// - Visual styling based on port active state
/// 
/// Can be used in both editable (JobEditor) and read-only (JobProperties) contexts
/// by setting the IsDisabled property.
/// </remarks>
public partial class JobPortDisplay : ComponentBase, IDisposable
{
    [Inject]
    private DataManager DataManager { get; set; }

    [Inject]
    private INotificationService ToastService { get; set; }

    private readonly Dictionary<string, GroupEventSubscription> _sourceSubscriptions = new();

    /// <summary>
    /// Gets or sets the job whose ports should be displayed.
    /// </summary>
    [Parameter]
    public required ReadOnlyJob Job { get; set; }

    /// <summary>
    /// Gets or sets whether the ports should be displayed in read-only mode.
    /// </summary>
    /// <remarks>
    /// When true, delete buttons are hidden and port errors are not displayed.
    /// </remarks>
    [Parameter]
    public bool IsDisabled { get; set; } = false;

    /// <summary>
    /// Gets or sets a function to get validation error messages for ports.
    /// </summary>
    /// <remarks>
    /// This function is not called when IsDisabled is true.
    /// </remarks>
    [Parameter]
    public required Func<string, List<string>> GetPortErrors { get; set; }

    /// <summary>
    /// Gets or sets the callback that is invoked when an edge should be removed.
    /// </summary>
    [Parameter]
    public EventCallback<ReadOnlyEdge> OnEdgeRemoved { get; set; }

    /// <summary>
    /// Function that returns internal connection descriptions for a port (builder mode).
    /// Each entry is (sourceSubJobId, sourcePortName) from factory internal edges.
    /// When null, only real Edge connections are shown.
    /// </summary>
    [Parameter]
    public Func<string, List<(int sourceJobId, string sourcePortName)>> GetInternalConnections { get; set; }

    [Parameter]
    public Func<int, string, ReadOnlyPortOut> GetInternalSourcePort { get; set; }

    /// <summary>
    /// Whether to show exposure toggle buttons on input ports (builder mode).
    /// </summary>
    [Parameter]
    public bool ShowExposureToggle { get; set; } = false;

    /// <summary>
    /// Function to check if an input port is currently exposed.
    /// </summary>
    [Parameter]
    public Func<ReadOnlyPortIn, bool> IsPortExposed { get; set; }

    /// <summary>
    /// Callback invoked when an input port's exposure is toggled.
    /// </summary>
    [Parameter]
    public EventCallback<(ReadOnlyPortIn port, bool exposed)> OnExposureToggled { get; set; }

    /// <summary>
    /// Function to get the custom name for an exposed input port.
    /// </summary>
    [Parameter]
    public Func<ReadOnlyPortIn, string> GetExposedPortName { get; set; }

    /// <summary>
    /// Callback invoked when an exposed input port's custom name changes.
    /// </summary>
    [Parameter]
    public EventCallback<(ReadOnlyPortIn port, string name)> OnExposedPortNameChanged { get; set; }

    /// <summary>
    /// Callback invoked when an internal connection should be removed (builder mode).
    /// Parameters: (portName, sourceJobId, sourcePortName).
    /// </summary>
    [Parameter]
    public EventCallback<(string portName, int sourceJobId, string sourcePortName)> OnInternalEdgeRemoved { get; set; }

    /// <summary>
    /// Function that returns external connection descriptions for a port (builder mode).
    /// Each entry is (externalJobId, externalPortName) from factory external edges.
    /// When null, external connections are not shown.
    /// </summary>
    [Parameter]
    public Func<string, List<(int externalJobId, string externalPort)>> GetExternalConnections { get; set; }

    [Parameter]
    public Func<int, string, ReadOnlyPortOut> GetExternalSourcePort { get; set; }

    /// <summary>
    /// Callback invoked when an external connection should be removed (builder mode).
    /// Parameters: (portName, externalJobId, externalPort).
    /// </summary>
    [Parameter]
    public EventCallback<(string portName, int externalJobId, string externalPort)> OnExternalEdgeRemoved { get; set; }

    /// <summary>Class selection of an internal connection (builder mode): (portName, sourceJobId, sourcePortName).</summary>
    [Parameter]
    public Func<string, int, string, ClassSelection> GetInternalSelection { get; set; }

    [Parameter]
    public EventCallback<(string portName, int sourceJobId, string sourcePortName, ClassSelection selection)> OnInternalSelectionChanged { get; set; }

    /// <summary>Class selection of an external connection (builder mode): (portName, externalJobId, externalPort).</summary>
    [Parameter]
    public Func<string, int, string, ClassSelection> GetExternalSelection { get; set; }

    [Parameter]
    public EventCallback<(string portName, int externalJobId, string externalPort, ClassSelection selection)> OnExternalSelectionChanged { get; set; }

    /// <summary>
    /// Revalidate the editor when a connected producer changes its resource metadata.
    /// </summary>
    [Parameter]
    public EventCallback OnSourceUpdated { get; set; }

    private Dictionary<string, List<string>> GetResourceErrors(ReadOnlyPortIn port)
    {
        var result = new Dictionary<string, List<string>>();
        if (IsDisabled || !port.IsActive())
            return result;
        var sources = new List<(string Key, ReadOnlyPortOut Port, ClassSelection Selection)>();
        sources.AddRange(port.Edges.Select(e => ($"r:{e.Source.Job.Id}:{e.Source.Name}", e.Source, e.ClassSelection)));
        if (GetInternalConnections != null && GetInternalSourcePort != null)
            sources.AddRange(GetInternalConnections(port.Name).Select(c =>
                ($"i:{c.sourceJobId}:{c.sourcePortName}", GetInternalSourcePort(c.sourceJobId, c.sourcePortName),
                    GetInternalSelection?.Invoke(port.Name, c.sourceJobId, c.sourcePortName))));
        if (GetExternalConnections != null && GetExternalSourcePort != null)
            sources.AddRange(GetExternalConnections(port.Name).Select(c =>
                ($"e:{c.externalJobId}:{c.externalPort}", GetExternalSourcePort(c.externalJobId, c.externalPort),
                    GetExternalSelection?.Invoke(port.Name, c.externalJobId, c.externalPort))));

        void Add(string key, string message)
        {
            if (!result.TryGetValue(key, out var errors)) result[key] = errors = [];
            errors.Add(message);
        }

        foreach (var (key, source, selection) in sources)
            if (source != null && port.ClassSelectionError(source, selection) is { } message)
                Add(key, message);

        if (port.ResourceType != typeof(ParticleSet) || port.MaxItems <= 1)
            return result;
        var descriptions = sources.Select(s => ($"J{s.Port?.Job.Id} → {s.Port?.Alias}", ParticleInputs.GetDescription(s.Port))).ToList();
        foreach (var issue in ParticleInputs.Validate(descriptions))
            Add(sources[issue.SourceIndex].Key, issue.Message);
        return result;
    }

    private async Task HandleEdgeSelectionChanged(ReadOnlyEdge edge, ClassSelection selection)
    {
        try
        {
            await DataManager.UpdateEdgeClassSelection(edge, selection);
        }
        catch (Exception exc)
        {
            _ = ToastService.ShowErrorToastAsync($"Couldn't change the class selection: {exc.Message}");
        }
    }

    private static RenderFragment ResourceErrors(Dictionary<string, List<string>> errors, string key) => builder =>
    {
        if (!errors.TryGetValue(key, out var messages)) return;
        builder.OpenElement(0, "ul");
        builder.AddAttribute(1, "style", "color: var(--error-normal); margin: 0; padding-left: 16px; font-size: 12px;");
        foreach (string message in messages.Distinct())
        {
            builder.OpenElement(2, "li");
            builder.AddContent(3, message);
            builder.CloseElement();
        }
        builder.CloseElement();
    };

    private Icon iconDeleteEdge = new Icons.Filled.Size16.Delete();
    private Icon iconExposedFilled = new Icons.Filled.Size16.ArrowCircleUpRight();
    private Icon iconExposedRegular = new Icons.Regular.Size16.ArrowCircleUpRight();

    protected override void OnParametersSet()
    {
        var sources = Job.PortsIn.Values
            .SelectMany(port => port.Edges.Select(edge => edge.Source.Job))
            .ToList();

        foreach (var port in Job.PortsIn.Values)
        {
            if (GetInternalConnections != null && GetInternalSourcePort != null)
                sources.AddRange(GetInternalConnections(port.Name)
                    .Select(connection => GetInternalSourcePort(connection.sourceJobId, connection.sourcePortName)?.Job));
            if (GetExternalConnections != null && GetExternalSourcePort != null)
                sources.AddRange(GetExternalConnections(port.Name)
                    .Select(connection => GetExternalSourcePort(connection.externalJobId, connection.externalPort)?.Job));
        }

        // A source's class list can follow settings anywhere upstream, e.g. a selection two jobs back
        // that sets the class count of supervised classification.
        var ancestors = new Dictionary<int, ReadOnlyJob>();
        var pending = new Stack<ReadOnlyJob>(sources.Where(source => source?.Space?.Project != null));
        while (pending.TryPop(out var job))
            if (ancestors.TryAdd(job.Id, job))
                foreach (var edge in job.PortsIn.Values.SelectMany(port => port.Edges))
                    pending.Push(edge.Source.Job);

        var groups = ancestors.Values
            .Select(source => GroupName.Job(source.Space.Project.Id, source.Space.Id, source.Id))
            .ToHashSet();

        foreach (var group in _sourceSubscriptions.Keys.Where(group => !groups.Contains(group)).ToList())
        {
            _sourceSubscriptions[group].Unsubscribe();
            _sourceSubscriptions.Remove(group);
        }

        foreach (var group in groups.Where(group => !_sourceSubscriptions.ContainsKey(group)))
            _sourceSubscriptions[group] = DataManager.JobUpdated.Add(group,
                async _ => await InvokeAsync(async () =>
                {
                    await OnSourceUpdated.InvokeAsync();
                    StateHasChanged();
                }));
    }

    public void Dispose()
    {
        foreach (var subscription in _sourceSubscriptions.Values)
            subscription.Unsubscribe();
        _sourceSubscriptions.Clear();
    }

    /// <summary>
    /// Gets a user-friendly text representation of a port's connection requirements.
    /// </summary>
    /// <param name="port">The input port</param>
    /// <returns>A string describing how many connections the port requires</returns>
    private string GetPortRequirementText(ReadOnlyPortIn port)
    {
        if (port.MaxItems == int.MaxValue)
            return $"{port.MinItems}+";
        
        if (port.MinItems == port.MaxItems)
            return port.MinItems.ToString();
        
        return $"{port.MinItems}–{port.MaxItems}";
    }

    /// <summary>
    /// Handles edge removal requests and propagates them to the parent component.
    /// </summary>
    /// <param name="edge">The edge to remove</param>
    private async Task HandleEdgeRemoved(ReadOnlyEdge edge)
    {
        await OnEdgeRemoved.InvokeAsync(edge);
    }
}
