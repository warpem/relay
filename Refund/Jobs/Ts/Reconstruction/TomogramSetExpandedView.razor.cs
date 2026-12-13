using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.Components.SingleAxisScatter;
using Refund.Components.ThumbnailPanel;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Ts.Selection.SelectTomograms;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Utils;
using Warp;
using Color = System.Drawing.Color;
using ProcessingStatus = Refund.Components.ThumbnailPanel.ProcessingStatus;
using WarpHelper = Warp.Tools.Helper;

namespace Refund.Jobs.Ts.Reconstruction;

/// <summary>
/// Expanded view shared by jobs that produce a set of tomograms: per-tomogram statistics,
/// a detail tab with per-tilt plots and the volume, and deselection of tomograms that can
/// be exported as a tomogram selection job.
/// </summary>
public abstract partial class TomogramSetExpandedView : IAsyncDisposable
{
    #region Dependencies

    [Inject] private RelaySession Session { get; set; }
    [Inject] private DataManager DataManager { get; set; }
    [Inject] private ExpandedJobViewService ExpandedViewService { get; set; }
    [Inject] private ScatterHighlightService HighlightService { get; set; }
    [Inject] private INotificationService ToastService { get; set; }
    [Inject] private ILoggerFactory LoggerFactory { get; set; }

    private ILogger _logger;
    private ILogger Logger => _logger ??= LoggerFactory.CreateLogger(GetType());

    #endregion

    #region Job-specific behavior

    /// <summary>The job on display, or null if the current job isn't of the view's type.</summary>
    protected ReadOnlyJob Job { get; private set; }

    /// <summary>Whether this view displays the given job.</summary>
    protected abstract bool Accepts(ReadOnlyJob job);

    /// <summary>Name of the output port carrying the tomogram set.</summary>
    protected abstract string OutputPortName { get; }

    /// <summary>Path to the processed_items.json listing the job's own tomograms.</summary>
    protected abstract string ProcessedItemsJson { get; }

    /// <summary>Names of the tomograms the user has deselected in the job on display.</summary>
    protected abstract IEnumerable<string> DeselectedTomograms { get; }

    /// <summary>Path to the volume shown for an item of the tomogram set.</summary>
    protected abstract string ToVolumePath(TomogramSet tomogramSet, string itemPath);

    /// <summary>Which of the two tomogram viewers displays the volumes.</summary>
    protected virtual bool UseJsViewer => true;

    #endregion

    #region UI Components

    private ThumbnailPanel _thumbnailPanel;
    private FluentTabs _tabs;

    private const string OverviewTabId = "tab-overview";
    private const string DetailsTabId = "tab-tomogram-details";

    #endregion

    #region Tomogram data

    private TomogramSet _tomogramSet;
    private MicrographSet _micrographs;

    private List<WarpTools.MiniJsonTsItem> _items = [];
    private List<ThumbnailData> _allThumbnails = [];
    private HashSet<string> _deselected = [];
    private int _deselectedShown;
    private bool _isExporting;

    private List<ScatterPoint> _pointsNTilts = [];
    private List<List<ScatterPoint>> _pointsTiltRange = [];
    private List<List<ScatterPoint>> _pointsShift = [];
    private List<List<ScatterPoint>> _pointsDefocus = [];
    private List<ScatterPoint> _pointsCtfRes = [];
    private List<ScatterPoint> _pointsThickness = [];
    private List<ScatterPoint> _pointsInclination = [];

    #endregion

    #region Selected tomogram

    private ThumbnailData _selectedThumbnail;
    private WarpTools.MiniJsonTsItem _selectedItem;
    private string _selectedName;
    private string _selectedVolumePath;
    private List<(string Label, string Value)> _selectedSummary = [];

    private List<ScatterPoint> _pointsTiltAngle = [];
    private List<ScatterPoint> _pointsTiltExposure = [];
    private List<ScatterPoint> _pointsTiltDefocus = [];
    private List<List<ScatterPoint>> _pointsTiltShift = [];

    #endregion

    #region Lifecycle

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

    #endregion

    #region Job event handlers

    private async Task HandleJobChanged(ReadOnlyJob job)
    {
        _items = [];
        _allThumbnails = [];
        _deselected = [];
        _deselectedShown = 0;
        ClearSelection();

        if (job != null && Accepts(job))
        {
            Job = job;
            _tomogramSet = Job.PortsOut[OutputPortName].GetResource(0) as TomogramSet;
            _micrographs = _tomogramSet?.TiltSeriesSet?.DataSet?.Micrographs;

            await LoadData();
        }
        else
        {
            Job = null;
            _tomogramSet = null;
            _micrographs = null;
        }

        await InvokeAsync(StateHasChanged);
    }

    private async Task HandleJobUpdated()
    {
        await LoadData();
        await InvokeAsync(StateHasChanged);
    }

    #endregion

    #region Data loading

    /// <summary>
    /// Reads the job's tomograms. A job that only lists names, as denoising does, gets the
    /// tilt-series statistics of each tomogram from the list of the tomogram set it works on.
    /// </summary>
    private async Task<List<WarpTools.MiniJsonTsItem>> LoadItems()
    {
        var items = await ReadItems(ProcessedItemsJson);

        string sourceJson = _tomogramSet.ProcessedItemsJson;
        if (items.Any(i => i.TiltMoviePaths == null) &&
            !string.IsNullOrEmpty(sourceJson) &&
            Path.GetFullPath(sourceJson) != Path.GetFullPath(ProcessedItemsJson))
        {
            var detailed = new Dictionary<string, WarpTools.MiniJsonTsItem>();
            foreach (var item in await ReadItems(sourceJson))
                detailed.TryAdd(WarpHelper.PathToName(item.Path), item);

            items = items.Select(i => i.TiltMoviePaths == null &&
                                      detailed.TryGetValue(WarpHelper.PathToName(i.Path), out var d) ? d : i)
                         .ToList();
        }

        return items;
    }

    private static async Task<List<WarpTools.MiniJsonTsItem>> ReadItems(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return [];

        var items = JsonSerializer.Deserialize<List<WarpTools.MiniJsonTsItem>>(await File.ReadAllTextAsync(path));
        return items?.Where(i => !string.IsNullOrEmpty(i?.Path)).ToList() ?? [];
    }

    private async Task LoadData()
    {
        if (Job == null || _tomogramSet == null)
            return;

        try
        {
            var items = await LoadItems();
            var deselected = DeselectedTomograms.ToHashSet();

            var thumbnails = new List<ThumbnailData>(items.Count);
            var pointsNTilts = new List<ScatterPoint>();
            var pointsMinTilt = new List<ScatterPoint>();
            var pointsMaxTilt = new List<ScatterPoint>();
            var pointsShiftX = new List<ScatterPoint>();
            var pointsShiftY = new List<ScatterPoint>();
            var pointsMinDefocus = new List<ScatterPoint>();
            var pointsMeanDefocus = new List<ScatterPoint>();
            var pointsMaxDefocus = new List<ScatterPoint>();
            var pointsCtfRes = new List<ScatterPoint>();
            var pointsThickness = new List<ScatterPoint>();
            var pointsInclination = new List<ScatterPoint>();

            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                string name = WarpHelper.PathToName(item.Path);

                thumbnails.Add(new ThumbnailData
                {
                    Index = i,
                    ImagePath = _tomogramSet.ToTomogramThumbnailPath?.Invoke(item.Path) ?? "",
                    DisplayName = name,
                    Status = ProcessingStatus.Processed,
                    Check = !deselected.Contains(name)
                });

                if (item.TiltMoviePaths != null)
                    pointsNTilts.Add(new ScatterPoint(item.TiltMoviePaths.Length, Color.YellowGreen, item));

                // Points in a collection share an X position by index, so each list gets every item
                pointsMinTilt.Add(new ScatterPoint(item.MinTilt, Color.IndianRed, item));
                pointsMaxTilt.Add(new ScatterPoint(item.MaxTilt, Color.RoyalBlue, item));
                pointsShiftX.Add(new ScatterPoint(item.MaxShiftX, Color.IndianRed, item));
                pointsShiftY.Add(new ScatterPoint(item.MaxShiftY, Color.RoyalBlue, item));
                pointsMinDefocus.Add(new ScatterPoint(item.MinDefocus, Color.IndianRed, item));
                pointsMeanDefocus.Add(new ScatterPoint(item.MeanDefocus, Color.YellowGreen, item));
                pointsMaxDefocus.Add(new ScatterPoint(item.MaxDefocus, Color.RoyalBlue, item));

                if (item.CtfResolution.HasValue)
                    pointsCtfRes.Add(new ScatterPoint(item.CtfResolution, Color.YellowGreen, item));
                if (item.CtfSpecimenThicknessAngstrom.HasValue)
                    pointsThickness.Add(new ScatterPoint(item.CtfSpecimenThicknessAngstrom, Color.YellowGreen, item));
                if (item.CtfInclination.HasValue)
                    pointsInclination.Add(new ScatterPoint(item.CtfInclination, Color.YellowGreen, item));
            }

            _items = items;
            _allThumbnails = thumbnails;
            _deselected = deselected;
            _deselectedShown = thumbnails.Count(t => t.Check == false);

            _pointsNTilts = pointsNTilts;
            _pointsTiltRange = Collection(pointsMinTilt, pointsMaxTilt);
            _pointsShift = Collection(pointsShiftX, pointsShiftY);
            _pointsDefocus = Collection(pointsMinDefocus, pointsMeanDefocus, pointsMaxDefocus);
            _pointsCtfRes = pointsCtfRes;
            _pointsThickness = pointsThickness;
            _pointsInclination = pointsInclination;

            // The lists were rebuilt, so point the selection at the new instances for the same tomogram
            if (_selectedName != null)
            {
                int index = items.FindIndex(i => WarpHelper.PathToName(i.Path) == _selectedName);
                if (index >= 0)
                {
                    _selectedItem = items[index];
                    _selectedThumbnail = thumbnails[index];
                }
                else
                    ClearSelection();
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading tomogram data for job {JobId}", Job?.Id);
            _ = ToastService.ShowErrorToastAsync($"Error loading tomogram data: {ex.Message}");
        }
    }

    /// <summary>A plot of several series, or nothing to plot if no series has a value.</summary>
    private static List<List<ScatterPoint>> Collection(params List<ScatterPoint>[] series) =>
        series.Any(s => s.Any(p => p.Value.HasValue)) ? series.ToList() : [];

    #endregion

    #region Tomogram selection

    private async Task SelectedThumbnailChanged(ThumbnailData data)
    {
        // Thumbnails compare by image path, which need not be unique, so go by the item's own index
        int index = data?.Index ?? -1;
        if (index < 0 || index >= _allThumbnails.Count || !ReferenceEquals(_allThumbnails[index], data))
            return;

        await SelectTomogram(index, false);
    }

    private async Task HandlePointClicked(ScatterPoint point)
    {
        int index = point.Metadata is WarpTools.MiniJsonTsItem item ? _items.IndexOf(item) : -1;
        if (index < 0)
            return;

        await SelectTomogram(index, true);
    }

    private async Task SelectTomogram(int index, bool scrollToItem)
    {
        if (index < 0 || index >= _items.Count)
            return;

        var item = _items[index];

        _selectedItem = item;
        _selectedThumbnail = _allThumbnails[index];
        _selectedName = WarpHelper.PathToName(item.Path);
        _selectedVolumePath = ToVolumePath(_tomogramSet, item.Path);
        _selectedSummary = Summarize(item);

        await LoadTiltPlots(item);

        // Another tomogram may have been picked while the tilt series was being read
        if (!ReferenceEquals(_selectedItem, item))
            return;

        await InvokeAsync(StateHasChanged);

        await HighlightService.SetHighlight(this, -1, null);
        if (_tabs != null)
            await _tabs.SelectTabAsync(DetailsTabId);
        if (scrollToItem && _thumbnailPanel != null)
            await _thumbnailPanel.SetSelectedThumbnailAsync(_selectedThumbnail);
    }

    private void ClearSelection()
    {
        _selectedThumbnail = null;
        _selectedItem = null;
        _selectedName = null;
        _selectedVolumePath = null;
        _selectedSummary = [];
        _pointsTiltAngle = [];
        _pointsTiltExposure = [];
        _pointsTiltDefocus = [];
        _pointsTiltShift = [];
    }

    private List<(string, string)> Summarize(WarpTools.MiniJsonTsItem item)
    {
        var inv = CultureInfo.InvariantCulture;
        var rows = new List<(string, string)>();

        if (item.TiltMoviePaths != null)
            rows.Add(("Tilts", item.TiltMoviePaths.Length.ToString(inv)));
        if (item.MinTilt.HasValue && item.MaxTilt.HasValue)
            rows.Add(("Tilt range", $"{item.MinTilt.Value.ToString("F1", inv)}° to {item.MaxTilt.Value.ToString("F1", inv)}°"));
        if (item.MeanAxis.HasValue)
            rows.Add(("Tilt axis", $"{item.MeanAxis.Value.ToString("F1", inv)}°"));
        if (_tomogramSet.PixelSize > 0)
            rows.Add(("Pixel size", $"{_tomogramSet.PixelSize.ToString("0.###", inv)} Å"));
        if (item.MeanDefocus.HasValue)
            rows.Add(("Defocus", $"{item.MeanDefocus.Value.ToString("F3", inv)} µm"));
        if (item.CtfResolution.HasValue)
            rows.Add(("CTF fit resolution", $"{item.CtfResolution.Value.ToString("F1", inv)} Å"));
        if (item.CtfSpecimenThicknessAngstrom.HasValue)
            rows.Add(("Estimated thickness", $"{item.CtfSpecimenThicknessAngstrom.Value.ToString("F0", inv)} Å"));
        if (item.CtfInclination.HasValue)
            rows.Add(("Inclination", $"{item.CtfInclination.Value.ToString("F1", inv)}°"));
        if (item.ParticleCount.HasValue)
            rows.Add(("Particles", item.ParticleCount.Value.ToString(inv)));

        return rows;
    }

    /// <summary>
    /// Per-tilt plots come from the tilt-series metadata the tomogram was reconstructed from.
    /// They are left empty if it can't be read; the tomogram itself is still shown.
    /// </summary>
    private async Task LoadTiltPlots(WarpTools.MiniJsonTsItem item)
    {
        var angle = new List<ScatterPoint>();
        var exposure = new List<ScatterPoint>();
        var defocus = new List<ScatterPoint>();
        var shiftX = new List<ScatterPoint>();
        var shiftY = new List<ScatterPoint>();

        try
        {
            string directory = _tomogramSet.LatestMetadataDirectory;
            if (!string.IsNullOrEmpty(directory) &&
                File.Exists(Path.Combine(directory, WarpHelper.PathToName(item.Path) + ".xml")))
            {
                TiltSeries ts = await Task.Run(() => new TiltSeries(Path.Combine(directory, item.Path)));
                float[] defoci = item.MeanDefocus.HasValue ? ts.GridCTFDefocus?.Values : null;

                for (int t = 0; t < ts.NTilts; t++)
                {
                    if (t < ts.UseTilt.Length && !ts.UseTilt[t])
                        continue;

                    angle.Add(new ScatterPoint(ts.Angles[t], Color.YellowGreen));
                    exposure.Add(new ScatterPoint(t < ts.Dose.Length ? ts.Dose[t] : null, Color.YellowGreen));
                    shiftX.Add(new ScatterPoint(t < ts.TiltAxisOffsetX.Length ? ts.TiltAxisOffsetX[t] : null, Color.IndianRed));
                    shiftY.Add(new ScatterPoint(t < ts.TiltAxisOffsetY.Length ? ts.TiltAxisOffsetY[t] : null, Color.RoyalBlue));

                    if (defoci is { Length: > 0 })
                        defocus.Add(new ScatterPoint(defoci[Math.Min(defoci.Length - 1, t)], Color.YellowGreen));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Couldn't read tilt-series metadata of {Tomogram} for job {JobId}", item.Path, Job?.Id);
            angle = [];
            exposure = [];
            defocus = [];
            shiftX = [];
            shiftY = [];
        }

        // Another tomogram may have been picked while this one was being read
        if (!ReferenceEquals(_selectedItem, item))
            return;

        _pointsTiltAngle = angle;
        _pointsTiltExposure = exposure;
        _pointsTiltDefocus = defocus;
        _pointsTiltShift = [shiftX, shiftY];
    }

    #endregion

    #region Deselection

    private async Task ThumbnailCheckChanged(ThumbnailData data)
    {
        if (data?.Check == null || Job == null || data.Index < 0 || data.Index >= _items.Count)
            return;

        string name = WarpHelper.PathToName(_items[data.Index].Path);
        bool isSelected = data.Check.Value;

        await UpdateDeselected(set =>
        {
            if (isSelected)
                set.Remove(name);
            else
                set.Add(name);
        });
    }

    private Task ClearDeselections() => UpdateDeselected(set => set.Clear());

    private async Task UpdateDeselected(Action<HashSet<string>> update)
    {
        try
        {
            await DataManager.UpdateJob(Session.User, Job,
                                        originalJob => update(((ITomogramSelection)originalJob).DeselectedTomograms));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error changing the tomogram selection of job {JobId}", Job?.Id);
            _ = ToastService.ShowErrorToastAsync($"Couldn't change the selection: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates a tomogram selection job from the current deselections, connected to this job's
    /// tomograms, and runs it right away: the selection was already made here.
    /// </summary>
    private async Task ExportSelection()
    {
        if (Job == null || _isExporting)
            return;

        _isExporting = true;
        try
        {
            var view = Session.View ?? Job.Space.Views.FirstOrDefault(v => v.Jobs.Contains(Job));
            if (view == null)
                throw new Exception("No suitable view found for new job");

            var known = _items.Select(i => WarpHelper.PathToName(i.Path)).ToHashSet();
            var template = new SelectTomograms
            {
                DeselectedTomograms = _deselected.Where(known.Contains).ToHashSet(),
                IsInteractiveFinished = true
            };

            var createdJob = await DataManager.CreateJob(Session.User, view, template.TypeGuid, template);
            if (createdJob == null)
                throw new Exception("Failed to create the selection job");

            await DataManager.CreateEdge(Job.Space,
                                         Job.PortsOut[OutputPortName],
                                         createdJob.PortsIn[SelectTomograms.PortInTomogramSet]);

            await DataManager.QueueLocalJob(Session.User, createdJob);

            _ = ToastService.ShowSuccessToastAsync($"Exported tomogram selection from {Job.QualifiedName}");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error exporting the tomogram selection of job {JobId}", Job?.Id);
            _ = ToastService.ShowErrorToastAsync($"Couldn't export the selection: {ex.Message}");
        }
        finally
        {
            _isExporting = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    #endregion
}
