using Refund.Jobs.Refinement.InitialModel.BeamInit3D;
using Refund.Jobs.Refinement.Refinement3D.BeamRefine3D;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.DataModel.ReadOnly;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;

namespace Refund.Jobs.Refinement.Classes3D.BeamClass3D;
public partial class BeamClass3DExpandedView
{
    [Inject] private ExpandedJobViewService _expandedViewService { get; set; }
    [Inject] private INotificationService _toastService { get; set; }
    [Inject] private DataManager _dataManager { get; set; }
    [Inject] private RelaySession _session { get; set; }
    private ReadOnlyBeamParticleJob _job;
    private int NClasses => _job switch { ReadOnlyBeamClass3D c => c.NClasses, ReadOnlyBeamInit3D i => i.NClasses, _ => 0 };
    private int Iteration => _expandedViewService.CurrentVisIteration;
    private bool HasFsc => _job is ReadOnlyBeamClass3D;
    private bool CanExport => _job is ReadOnlyBeamClass3D || _job is ReadOnlyBeamInit3D i && i.HasParticleAssignment(Iteration);
    private bool ShowSampling => HasFsc || CanExport;
    private string ExportTitle => IterationCleaned ? "This iteration's files were removed to save space"
        : _job is ReadOnlyBeamInit3D i && i.IsFinalUpdate(Iteration) && !i.HasParticleAssignment(Iteration)
            ? "Class selection needs a run with Assign particles" : null;
    private string VisMap3d(int iteration, int c) => _job switch { ReadOnlyBeamClass3D j => j.VisMap3d(iteration, c), ReadOnlyBeamInit3D i => i.VisMap3d(iteration, c), _ => null };
    private string VisFilteredSlices(int iteration, int c) => _job switch { ReadOnlyBeamClass3D j => j.VisFilteredSlices(iteration, c), ReadOnlyBeamInit3D i => i.VisFilteredSlices(iteration, c), _ => null };
    private string VisFsc(int iteration, int c) => _job switch { ReadOnlyBeamClass3D j => j.VisFsc(iteration, c), ReadOnlyBeamInit3D i => null, _ => null };
    private string VisAngularDistribution(int iteration, int c) => _job switch { ReadOnlyBeamClass3D j => j.VisAngularDistribution(iteration, c), ReadOnlyBeamInit3D i => i.VisAngularDistribution(iteration, c), _ => null };
    private string VisFourierSampling(int iteration, int c) => _job switch { ReadOnlyBeamClass3D j => j.VisFourierSampling(iteration, c), ReadOnlyBeamInit3D i => i.VisFourierSampling(iteration, c), _ => null };
    private string VisClassStats(int iteration) => _job switch { ReadOnlyBeamClass3D c => c.VisClassStats(iteration), ReadOnlyBeamInit3D i => i.VisClassStats(iteration), _ => null };
    private Class3DModel[] _class3DModels;
    private readonly HashSet<int> _selectedClasses = new();
    protected override async Task InitializeViewAsync()
    {
        // Subscribe to events from the expanded view service
        _expandedViewService.OnJobChanged += HandleJobChanged;
        _expandedViewService.OnJobUpdated += HandleJobUpdated;
        _expandedViewService.OnIterationChanged += HandleIterationChanged;

        // Load initial job data
        await HandleJobChanged(_expandedViewService.CurrentJob);
    }
    private async Task HandleJobChanged(ReadOnlyJob job)
    {
        // Check if this is a Class3D job
        if (job is ReadOnlyBeamClass3D or ReadOnlyBeamInit3D)
        {
            _job = (ReadOnlyBeamParticleJob)job;
            _selectedClasses.Clear();
            UpdateData();
        }
        else
        {
            _job = null;
        }

        await InvokeAsync(StateHasChanged);
    }
    private async Task HandleJobUpdated()
    {
        UpdateData();
        await InvokeAsync(StateHasChanged);
    }
    private async Task HandleIterationChanged(int iteration)
    {
        _selectedClasses.Clear();
        UpdateData();
        await InvokeAsync(StateHasChanged);
    }
    private void UpdateData()
    {
        if (_job == null)
            return;

        try
        {
            // Load class statistics from the JSON file if it exists
            if (File.Exists(VisClassStats(_expandedViewService.CurrentVisIteration)))
            {
                _class3DModels = JsonSerializer.Deserialize<Class3DModel[]>(
                    File.ReadAllText(VisClassStats(_expandedViewService.CurrentVisIteration)));
            }
            else
            {
                _class3DModels = null;
            }
        }
        catch (IOException) { _class3DModels = null; }
        catch (JsonException) { _class3DModels = null; }
    }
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

    private async Task ExportClasses()
    {
        try
        {
            if (_job == null || !CanExport)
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
    public async ValueTask DisposeAsync()
    {
        _expandedViewService.OnJobChanged -= HandleJobChanged;
        _expandedViewService.OnJobUpdated -= HandleJobUpdated;
        _expandedViewService.OnIterationChanged -= HandleIterationChanged;
    }
}
