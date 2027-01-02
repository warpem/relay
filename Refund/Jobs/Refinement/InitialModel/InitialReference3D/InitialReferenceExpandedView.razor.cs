using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;

namespace Refund.Jobs.Refinement.InitialModel.InitialReference3D;

/// <summary>
/// Component for the expanded view of a Class3D job.
/// Displays class volumes, statistics, and provides selection functionality
/// for exporting selected classes to a new job.
/// </summary>
/// <remarks>
/// This component is referenced directly in the Class3D job type definition through the
/// ExpandedViewType property:
/// 
/// ```csharp
/// public override Type ExpandedViewType => typeof(Class3DExpandedView);
/// ```
/// 
/// When a Class3D job is selected in the UI, the ExpandedJobViewService uses this type
/// information to instantiate the appropriate expanded view component. This architecture
/// allows for specialized visualization components for each job type while maintaining
/// a consistent interface through the ExpandedJobViewService.
/// 
/// The component integrates with multiple services:
/// - ExpandedJobViewService for state management and iteration control
/// - DataManager for creating downstream selection jobs
/// - RelaySession for user context and view access
/// 
/// It plays a central role in the heterogeneity analysis workflow by enabling visual selection
/// of promising 3D classes for further refinement.
/// </remarks>
public partial class InitialReferenceExpandedView
{
    /// <summary>
    /// Service for managing expanded job view state
    /// </summary>
    [Inject] private ExpandedJobViewService _expandedViewService { get; set; }
    
    /// <summary>
    /// Service for displaying toast notifications
    /// </summary>
    [Inject] private INotificationService _toastService { get; set; }
    
    /// <summary>
    /// Central data management service
    /// </summary>
    [Inject] private DataManager _dataManager { get; set; }
    
    /// <summary>
    /// Current session information
    /// </summary>
    [Inject] private RelaySession _session { get; set; }
    
    /// <summary>
    /// The Class3D job currently being viewed
    /// </summary>
    private ReadOnlyInitialReference _job;
    
    /// <summary>
    /// Whether the mask visualization is checked/visible
    /// </summary>
    private bool _isMaskChecked;
    
    /// <summary>
    /// Array of models containing statistics for each class
    /// </summary>
    private Class3DModel[] _class3DModels;
    
    /// <summary>
    /// Set of currently selected class indices (0-based)
    /// </summary>
    private readonly HashSet<int> _selectedClasses = new();

    /// <summary>
    /// Initializes the component and sets up event handlers
    /// </summary>
    protected override async Task InitializeViewAsync()
    {
        // Subscribe to events from the expanded view service
        _expandedViewService.OnJobChanged += HandleJobChanged;
        _expandedViewService.OnJobUpdated += HandleJobUpdated;
        _expandedViewService.OnIterationChanged += HandleIterationChanged;
        
        // Load initial job data
        await HandleJobChanged(_expandedViewService.CurrentJob);
    }

    /// <summary>
    /// Handles changes to the currently displayed job
    /// </summary>
    /// <param name="job">The new job being displayed</param>
    private async Task HandleJobChanged(ReadOnlyJob job)
    {
        // Check if this is a Class3D job
        if (job is ReadOnlyInitialReference initialReference)
        {
            _job = initialReference;
            _selectedClasses.Clear();
            UpdateData();
        }
        else
        {
            _job = null;
        }
        
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Handles updates to the current job's data
    /// </summary>
    private async Task HandleJobUpdated()
    {
        UpdateData();
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Handles changes to the displayed iteration
    /// </summary>
    /// <param name="iteration">The new iteration number</param>
    private async Task HandleIterationChanged(int iteration)
    {
        _selectedClasses.Clear();
        UpdateData();
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Updates the class statistics data from the current iteration's results
    /// </summary>
    private void UpdateData()
    {
        if (_job == null)
            return;

        try
        {
            // Load class statistics from the JSON file if it exists
            if (File.Exists(_job.VisClassStats(_expandedViewService.CurrentVisIteration)))
            {
                _class3DModels = JsonSerializer.Deserialize<Class3DModel[]>(
                    File.ReadAllText(_job.VisClassStats(_expandedViewService.CurrentVisIteration)));
            }
            else
            {
                _class3DModels = null;
            }
        }
        catch { }
    }

    /// <summary>
    /// Toggles selection state of a class
    /// </summary>
    /// <param name="selectedClass">The 0-based index of the class to toggle</param>
    private void SetSelected(int selectedClass)
    {
        // Toggle the class in the selected set
        if (!_selectedClasses.Add(selectedClass))
        {
            _selectedClasses.Remove(selectedClass);
        }
        
        StateHasChanged();
    }

    /// <summary>Whether cleaning removed this iteration's files, so a selection from it would have nothing to read.</summary>
    private bool IterationCleaned => _job is { HasBeenCleaned: true } && !_job.HasResultFilesForIteration(_expandedViewService.CurrentVisIteration);

    /// <summary>
    /// Creates a 3D class selection job from the selected classes of the shown iteration.
    /// </summary>
    private async Task ExportClasses()
    {
        try
        {
            if (_job == null)
                return;

            await _dataManager.CreateClass3DSelection(_session.User, _job,
                                                      // 0-based UI indices to 1-based RELION class numbers
                                                      _selectedClasses.Select(i => i + 1).ToArray(),
                                                      _expandedViewService.CurrentVisIteration, _session.View);

            // Show success notification and clear selections
            _ = _toastService.ShowSuccessToastAsync($"Created selection from {_job.QualifiedName}");
            _selectedClasses.Clear();
            StateHasChanged();
        }
        catch(Exception ex)
        {
            _ = _toastService.ShowErrorToastAsync($"Failed to create selection: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Unsubscribes from events when the component is disposed
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _expandedViewService.OnJobChanged -= HandleJobChanged;
        _expandedViewService.OnJobUpdated -= HandleJobUpdated;
        _expandedViewService.OnIterationChanged -= HandleIterationChanged;
    }
}