using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.Components.ThumbnailPanel;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Services;
using Refund.Utils;
using ProcessingStatus = Refund.Components.ThumbnailPanel.ProcessingStatus;

namespace Refund.Jobs.Ts.Reconstruction.Denoising;

public partial class DenoisingExpandedView : IAsyncDisposable
{
    [Inject] private ExpandedJobViewService ExpandedViewService { get; set; }
    [Inject] private INotificationService ToastService { get; set; }
    [Inject] private ILogger<DenoisingExpandedView> Logger { get; set; }

    private ThumbnailPanel _tomogramThumbnailPanel;

    private ReadOnlyDenoising _job;
    private TomogramSet _tomogramSet;
    private List<WarpTools.MiniJsonTsItem> _denoisedTomograms = [];
    private List<ThumbnailData> _allTomogramThumbnails = [];
    private ThumbnailData _selectedTomogramThumbnail;
    private string _selectedName;
    private bool _showDenoised = true;

    protected override async Task InitializeViewAsync()
    {
        ExpandedViewService.OnJobChanged += HandleJobChanged;
        ExpandedViewService.OnJobUpdated += HandleJobUpdated;
        await HandleJobChanged(ExpandedViewService.CurrentJob);
    }

    public ValueTask DisposeAsync()
    {
        ExpandedViewService.OnJobChanged -= HandleJobChanged;
        ExpandedViewService.OnJobUpdated -= HandleJobUpdated;
        return ValueTask.CompletedTask;
    }

    private async Task HandleJobChanged(ReadOnlyJob job)
    {
        if (job is ReadOnlyDenoising denoising)
        {
            _job = denoising;
            _denoisedTomograms = [];
            _allTomogramThumbnails = [];
            _selectedTomogramThumbnail = null;
            _selectedName = null;
            await LoadData();
        }
        else
        {
            _job = null;
        }

        await InvokeAsync(StateHasChanged);
    }

    private async Task HandleJobUpdated()
    {
        await LoadData();
        await InvokeAsync(StateHasChanged);
    }

    /// <summary>Lists the tomograms the finished run denoised (the job's processed_items.json).</summary>
    private async Task LoadData()
    {
        if (_job == null)
            return;

        try
        {
            _tomogramSet = _job.PortsOut[Denoising.PortOutTomogramSet].GetResource(0) as TomogramSet;
            if (_tomogramSet == null)
                return;

            _denoisedTomograms = File.Exists(_job.ResProcessedItemsJson)
                ? JsonSerializer.Deserialize<List<WarpTools.MiniJsonTsItem>>(await File.ReadAllTextAsync(_job.ResProcessedItemsJson)) ?? []
                : [];

            _allTomogramThumbnails = _denoisedTomograms.Select((item, i) => new ThumbnailData
            {
                Index = i,
                ImagePath = _tomogramSet.ToTomogramThumbnailPath?.Invoke(item.Path),
                Status = ProcessingStatus.Processed
            }).ToList();

            int selected = _denoisedTomograms.FindIndex(item => item.Path == _selectedName);
            if (_allTomogramThumbnails.Count > 0)
                await SelectTomogram(selected >= 0 ? selected : 0, false);
            else
            {
                _selectedTomogramThumbnail = null;
                _selectedName = null;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading denoised tomograms for job {JobId}", _job?.Id);
            _ = ToastService.ShowErrorToastAsync($"Error loading denoised tomograms: {ex.Message}");
        }
    }

    private async Task SelectedTomogramThumbnailChanged(ThumbnailData data)
    {
        int index = _allTomogramThumbnails.IndexOf(data);
        if (index >= 0)
            await SelectTomogram(index, false);
    }

    private async Task SelectTomogram(int index, bool scrollToItem)
    {
        if (index < 0 || index >= _denoisedTomograms.Count)
            return;

        _selectedTomogramThumbnail = _allTomogramThumbnails[index];
        _selectedName = _denoisedTomograms[index].Path;

        if (scrollToItem && _tomogramThumbnailPanel != null)
            await _tomogramThumbnailPanel.SetSelectedThumbnailAsync(_selectedTomogramThumbnail);

        await InvokeAsync(StateHasChanged);
    }

    private void ShowDenoised(bool denoised) => _showDenoised = denoised;

    /// <summary>Names the tomograms the denoised ones were made from.</summary>
    private string SourceLabel() => _tomogramSet != null && Denoising.DenoisesDeconvolved(_tomogramSet) ? "Deconvolved" : "Input";

    /// <summary>Why no denoised tomograms are listed.</summary>
    private string EmptyMessage() => _job.Status switch
    {
        JobStatus.Building => "Denoised tomograms appear here after the job runs.",
        JobStatus.Failed => "The run failed. Its log shows why.",
        JobStatus.Aborting or JobStatus.Aborted or JobStatus.Interrupted => "The run stopped before it finished.",
        JobStatus.Finished => "This run left no list of denoised tomograms. Rerun the job to view them here.",
        _ => "Denoised tomograms appear here when the run finishes."
    };

    /// <summary>The denoised tomogram, or the one it was made from (deconvolved if the half-tomograms were).</summary>
    private string ShownTomogramPath()
    {
        if (_selectedName == null || _tomogramSet == null)
            return null;

        return _showDenoised
            ? _tomogramSet.ToTomogramDenoisedPath?.Invoke(_selectedName)
            : Denoising.SourceTomogramPath(_tomogramSet, _selectedName);
    }

    private string ProgressLine()
    {
        if (_job == null)
            return null;

        var parts = new List<string>();
        if (_job.TrainingIterationsDone is { } done)
            parts.Add(_job.TrainingIterationsTotal is { } total
                ? $"Training {done:N0}/{total:N0} iterations"
                : $"Training {done:N0} iterations");
        if (_job.Status is JobStatus.Running && _job.NItemsTotal is { } maps)
            parts.Add($"Denoised {_job.NItemsProcessed ?? 0}/{maps}");
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }
}
