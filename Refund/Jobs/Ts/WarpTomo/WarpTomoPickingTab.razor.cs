using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Refund.Components.ThumbnailPanel;
using Refund.Components.TomogramViewer;
using Refund.DataModel.ReadOnly;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Services.WarpTomo;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Refund.Jobs.Ts.WarpTomo;

public partial class WarpTomoPickingTab
{
    /// <summary>The tab's state across tab switches: the tomogram shown, and whether its denoised tomogram is.</summary>
    public sealed class ViewState
    {
        public string Series { get; set; }
        public bool Denoised { get; set; } = true;
    }

    [Inject] private DataManager DataManager { get; set; }
    [Inject] private RelaySession RelaySession { get; set; }
    [Parameter, EditorRequired] public WarpTomoSession Session { get; set; }
    [Parameter, EditorRequired] public ReadOnlyWarpTomoJob Job { get; set; }
    [Parameter, EditorRequired] public ViewState State { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter, EditorRequired] public Func<Func<Task>, Task> Run { get; set; }
    [Parameter] public EventCallback<WarpTomoSetupPage> OpenSetup { get; set; }
    /// <summary>Runs after the user opens another tomogram, so the view keeps it in the URL.</summary>
    [Parameter] public EventCallback Navigated { get; set; }

    private readonly Icon _unlocked = new Icons.Filled.Size20.LockOpen();
    private readonly Icon _locked = new Icons.Regular.Size20.LockClosed();
    private List<ThumbnailData> _thumbnails = [];
    private string _thumbnailKey;
    private WarpTomoTomogramPicks _inspect;
    private List<ParticleSpecies> _species;
    private string _path, _viewerError, _read;
    private WarpTomoSession _session;
    // Remakes the tomogram's histograms, so a handle dragged where the session takes it back shows where it is.
    private int _generation;
    /// <summary>The draft's version as last shown: Apply applies that one.</summary>
    private int _shownVersion;

    private string ExportLine => WarpTomoSetupModel.Summary(WarpTomoSetupPage.ParticleExport, Session.Settings,
        new(Session.Checkpoint, Session.Template, [], [], DateTime.UtcNow));

    /// <summary>The tomogram shown: the one chosen while it has scores, else the latest series with scores.</summary>
    private WarpTomoTomogramPicking Shown(WarpTomoPickingStatus p) =>
        p.TomogramRows.FirstOrDefault(r => r.Series == State.Series) ?? p.TomogramRows.LastOrDefault();

    protected override Task OnParametersSetAsync()
    {
        // A session leased anew has read no picks yet.
        if (!ReferenceEquals(Session, _session)) { _session = Session; Session.RequestPicks(); }
        UpdateThumbnails(Session.Picking);
        return Load();
    }

    /// <summary>Reads the tomogram shown, its picks and its volume, unless they are those shown already.</summary>
    private async Task Load()
    {
        var p = Session.Picking;
        var row = Shown(p);
        if (row == null) { (_inspect, _species, _path, _viewerError, _read) = (null, null, null, null, null); return; }
        var series = Session.Series.FirstOrDefault(s => s.Name == row.Series);
        string path = series == null ? null : WarpTomoSeriesDetailModel.ShownTomogram(series, State.Denoised), name = row.Series;
        decimal diameter = Session.Settings.TemplateMatching.DiameterAngstrom;
        string template = Session.Template.Template?.Path is { Length: > 0 } t ? t : null;
        string key = $"{name}:{row.MatchKey}:{path}:{row.Picks}:{row.WithinDraft}:{p.DraftVersion}:{p.Score.Maximum}:{p.Depth.Maximum}:{p.Depth.Counts.Length}:{p.Amplitude.Maximum}:{diameter}:{template}";
        if (key == _read) return;
        _read = key;
        var (inspect, species, error) = await Task.Run<(WarpTomoTomogramPicks, List<ParticleSpecies>, string)>(() =>
        {
            var picks = Session.InspectTomogram(name);
            if (picks?.Kept == null || path == null) return (picks, null, null);
            var (volume, unreadable) = WarpTomoSeriesDetailModel.ReadVolume(Session, path);
            if (volume == null) return (picks, null, unreadable);
            List<ParticleSpecies> shown = [WarpTomoSeriesDetailModel.Species(picks.Kept, volume, diameter, template)];
            if (picks.Gained.X.Length > 0)
            {
                var gained = WarpTomoSeriesDetailModel.Species(picks.Gained, volume, diameter, template);
                gained.Name = "Newly kept"; gained.Color = "#00b7c3";
                shown.Add(gained);
            }
            return (picks, shown, null);
        });
        if (_read != key) return;
        (_inspect, _species, _path, _viewerError) = (inspect, species, path, error);
    }

    private void UpdateThumbnails(WarpTomoPickingStatus p)
    {
        string key = string.Join("|", p.TomogramRows.Select(r => $"{r.Series}:{r.Thumbnail}:{WarpTomoPickingModel.StripCount(r, p)}:{WarpTomoPickingModel.StripNote(r)}:{r.Export}:{r.Excluded}"));
        if (key == _thumbnailKey) return;
        _thumbnailKey = key;
        _thumbnails = p.TomogramRows.Select(r => new ThumbnailData
        {
            Index = r.Number - 1, ImagePath = r.Thumbnail, DisplayName = r.Series, Status = WarpTomoPickingModel.StripStatus(r),
            Label1 = WarpTomoPickingModel.StripCount(r, p), Label2 = WarpTomoPickingModel.StripNote(r)
        }).ToList();
    }

    private async Task SelectThumbnail(ThumbnailData t)
    {
        if (t == null) return;
        State.Series = t.DisplayName;
        await Navigated.InvokeAsync();
        await Load();
    }
    private Task SetDenoised(bool denoised)
    {
        State.Denoised = denoised;
        return Load();
    }

    private static decimal[] Decimals(int[] counts) => counts.Select(c => (decimal)c).ToArray();
    private static string Range(WarpTomoPickMetric m, double? min, double? max) => (min, max) switch
    {
        ({ } lo, { } hi) => $"{WarpTomoPickingModel.Number(lo)}–{WarpTomoPickingModel.Number(hi)}",
        ({ } lo, null) => $"≥ {WarpTomoPickingModel.Number(lo)}",
        (null, { } hi) => $"≤ {WarpTomoPickingModel.Number(hi)}",
        _ => "all"
    };

    private Task SetRange(WarpTomoPickMetric metric, (decimal Start, decimal End) range, double maximum)
    {
        var current = Session.Picking.Draft.Range(metric);
        var (min, max) = WarpTomoPickingModel.Limits(range.Start, range.End, maximum, current);
        if (current == (min, max)) return Task.CompletedTask;
        return Run(() => DataManager.SetWarpTomoScoreRange(RelaySession.User, Job, metric, min, max));
    }
    /// <summary>A tomogram's own bound is a minimum score: its upper handle stays the session's.</summary>
    private Task SetOwn(WarpTomoTomogramPicking row, (decimal Start, decimal End) range, double maximum, double? shownMinimum)
    {
        var draft = Session.Picking.Draft;
        if (WarpTomoPickingModel.Limits(range.Start, range.End, maximum, (shownMinimum, draft.MaxScore)).Max != draft.MaxScore) _generation++;
        // Its own minimum moved to the axis' start is 0, not the session's.
        double own = range.Start == WarpTomoPickingModel.Handle(shownMinimum, maximum, false) && shownMinimum is { } shown ? shown : (double)range.Start;
        if (own == row.OwnMinimum) return Task.CompletedTask;
        return Run(() => DataManager.SetWarpTomoTomogramMinimumScore(RelaySession.User, Job, row.Series, own));
    }
    /// <summary>Unlocked, the tomogram takes the session's minimum score as its own; locked, it follows the session's again.</summary>
    private Task ToggleOwn(WarpTomoTomogramPicking row) => row == null ? Task.CompletedTask
        : Run(() => DataManager.SetWarpTomoTomogramMinimumScore(RelaySession.User, Job, row.Series, row.OwnMinimum == null ? Session.Picking.Draft.MinScore ?? 0 : null));
    private Task Revert() => Run(() => DataManager.RevertWarpTomoScoreBounds(RelaySession.User, Job));
    private Task Apply()
    {
        int version = _shownVersion;
        return Run(() => DataManager.ApplyWarpTomoScoreBounds(RelaySession.User, Job, version));
    }
}
