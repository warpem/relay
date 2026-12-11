using Microsoft.AspNetCore.Components;
using Refund.Services.LiveSession;
using Refund.DataModel.ReadOnly;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Jobs.LiveSession;
using Refund.Services.WarpTomo;
using static Refund.Jobs.Ts.WarpTomo.WarpTomoSetupModel;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// The Overview's pipeline map: the session's steps in the stage graph's order, the checkpoint between alignment and
/// MissAlignment, template matching fed from the TS CTF and the score bounds before particle export. Each step shows its
/// series by status, its lane and one reading; before the first start, each Setup page's readiness instead.
/// </summary>
public partial class WarpTomoPipelineMap
{
    private enum CellKind { Step, Checkpoint, Bounds, Branch, Pass }

    /// <summary>
    /// A cell of the map: a step (or a diamond) at its column and row, and the Setup pages whose settings decide it. The
    /// top row is the trunk up to denoising; the lower row is template matching under the tomogram and particle export
    /// under denoising, fed from the TS CTF by the branch cell under it.
    /// </summary>
    private sealed record Cell(string Key, CellKind Kind, int Column, int Row, WarpTomoSetupPage[] Pages);

    private static readonly Cell[] Cells =
    [
        new("tilts", CellKind.Step, 1, 1, [WarpTomoSetupPage.Input, WarpTomoSetupPage.Microscope, WarpTomoSetupPage.MotionAndCtf]),
        new("import", CellKind.Step, 2, 1, [WarpTomoSetupPage.Completion, WarpTomoSetupPage.Import]),
        new("align", CellKind.Step, 3, 1, [WarpTomoSetupPage.Alignment]),
        new("checkpoint", CellKind.Checkpoint, 4, 1, [WarpTomoSetupPage.Checkpoint]),
        new("miss", CellKind.Step, 5, 1, [WarpTomoSetupPage.MissAlignment]),
        new("ctf", CellKind.Step, 6, 1, [WarpTomoSetupPage.SeriesCtf]),
        new("reconstruct", CellKind.Step, 7, 1, [WarpTomoSetupPage.Reconstruction]),
        new("pass", CellKind.Pass, 8, 1, []),
        new("denoise", CellKind.Step, 9, 1, [WarpTomoSetupPage.Denoising]),
        new("branch", CellKind.Branch, 6, 2, []),
        new("match", CellKind.Step, 7, 2, [WarpTomoSetupPage.TemplateMatching]),
        new("bounds", CellKind.Bounds, 8, 2, [WarpTomoSetupPage.TemplateMatching]),
        new("export", CellKind.Step, 9, 2, [WarpTomoSetupPage.ParticleExport]),
    ];

    [Inject] private DataManager DataManager { get; set; }
    [Inject] private RelaySession RelaySession { get; set; }

    [Parameter, EditorRequired] public WarpTomoSession Session { get; set; }
    [Parameter, EditorRequired] public ReadOnlyWarpTomoJob Job { get; set; }
    [Parameter, EditorRequired] public WarpTomoOverview Overview { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter, EditorRequired] public Func<Func<Task>, Task> Run { get; set; }
    /// <summary>Opens the Series tab on a step with a filter.</summary>
    [Parameter] public EventCallback<(string Step, string Filter)> OpenSeries { get; set; }
    [Parameter] public EventCallback<WarpTomoSetupPage> OpenSetup { get; set; }
    [Parameter] public EventCallback OpenPicking { get; set; }

    private readonly string _uid = $"map-{Guid.NewGuid():N}"[..12];
    private Cell _open;
    private bool _popover;
    private readonly WarpTomoReestimateOffer _reestimate = new();

    private string AnchorId(Cell cell) => $"{_uid}-{cell.Key}";
    private void Open(Cell cell)
    {
        if (!Overview.EverStarted && cell.Kind == CellKind.Step) { _ = OpenSetup.InvokeAsync(FirstPage(cell)); return; }
        _popover = !(_popover && _open == cell); _open = cell; _reestimate.Close();
    }
    private Task Count(string step, string filter) { _popover = false; return OpenSeries.InvokeAsync((step, filter)); }
    private Task Settings(WarpTomoSetupPage page) { _popover = false; return OpenSetup.InvokeAsync(page); }
    private Task Picking() { _popover = false; return OpenPicking.InvokeAsync(); }

    private Task Reestimate() => Run(() => { _popover = false; return _reestimate.Confirm(DataManager, RelaySession.User, Job, Session); });

    /// <summary>The lane class a cell's top edge is drawn in: the lane its step runs on, the session's own for the import.</summary>
    private string LaneClass(Cell cell) => Overview.Node(cell.Key) is { } node ? "lane-" + WarpTomoOverviewText.LaneClass(node.Lane) : "lane-session";

    private static string StepName(string key) => WarpTomoText.Name(key);

    // ---------- Before the first start ----------

    /// <summary>A cell's readiness, folded over its pages: the first error, then the first missing value, then the draft's changes.</summary>
    private sealed record Readiness(string Look, string Text, IReadOnlyList<SetupRailEntry<WarpTomoSetupPage>> Entries);

    private Readiness ReadinessOf(Cell cell, IReadOnlyDictionary<WarpTomoSetupPage, SetupRailEntry<WarpTomoSetupPage>> rail)
    {
        var entries = cell.Pages.Select(p => rail[p]).ToArray();
        if (cell.Kind == CellKind.Bounds) return new("plain", "set in Inspect picking", entries);
        if (entries.All(e => e.Off)) return new("off", entries[0].Summary.Length > 0 ? entries[0].Summary : "off", entries);
        if (entries.Select(e => e.Issue).Where(i => i != null).OrderBy(i => i.Kind == SettingIssueKind.Error ? 0 : i.Kind == SettingIssueKind.NeedsInput ? 1 : 2).FirstOrDefault() is { } issue
            && issue.Kind is SettingIssueKind.Error or SettingIssueKind.NeedsInput)
            return new(issue.Kind == SettingIssueKind.Error ? "error" : "needs", issue.Message, entries);
        int changed = entries.Sum(e => e.Changed);
        string summary = string.Join(" · ", entries.Select(e => e.Summary).Where(s => s.Length > 0));
        return changed > 0 ? new("draft", $"{WarpTomoSetupModel.Count(changed, "change")} in the draft" + (summary.Length > 0 ? $" · {summary}" : ""), entries) : new("ready", summary.Length > 0 ? summary : "ready", entries);
    }
    private WarpTomoSetupPage FirstPage(Cell cell)
    {
        var setup = Session.Setup;
        var issues = setup.Issues.Where(i => i.Kind is SettingIssueKind.Error or SettingIssueKind.NeedsInput).Select(i => WarpTomoSetupCatalog.PageOf(i.Setting)).ToHashSet();
        return cell.Pages.FirstOrDefault(issues.Contains, cell.Pages[^1]);
    }

    // ---------- Readings ----------

    /// <summary>A step's one reading, from the medians of its current results or its live state; null when it has none.</summary>
    private (string Text, string Title) Reading(string step, WarpTomoSessionSummary summary)
    {
        string Median(string metric)
        {
            var track = Overview.Track(metric);
            var m = WarpTomoOverviewText.SeriesMetrics.FirstOrDefault(x => x.Key == metric);
            return track?.Median is { } v && m != null ? WarpTomoOverviewText.Value(v, m) : null;
        }
        string MedianTitle(string metric) => Overview.Track(metric) is { } track ? WarpTomoOverviewText.ReadingTitle(track) : null;
        switch (step)
        {
            case "tilts":
                var window = Overview.TiltWindows.Count > 0 ? Overview.TiltWindows[0] : null;
                if (window == null || window.Motion.Median == null && window.Ctf.Median == null) return (null, null);
                string text = string.Join(" · ", new[]
                {
                    window.Motion.Median is { } motion ? $"motion {WarpTomoOverviewText.Value(motion, WarpTomoOverviewText.Motion)}" : null,
                    window.Ctf.Median is { } ctf ? $"CTF {WarpTomoOverviewText.Value(ctf, WarpTomoOverviewText.TiltCtf)}" : null
                }.Where(p => p != null));
                return (text, $"Medians of the newest {window.Motion.Points.Count:N0} tilt movies: {WarpTomoOverviewText.ReadingTitle(window.Motion)}");
            case "import":
                return Overview.Track("tilts")?.Median is { } tilts ? ($"{tilts:0} tilts used", "Median tilts per imported series: " + MedianTitle("tilts")) : (null, null);
            case "align":
                return Median("residual") is { } residual ? ($"residual {residual}", MedianTitle("residual")) : (null, null);
            case "miss":
                return Median("miss") is { } miss ? ($"correction {miss}", MedianTitle("miss")) : (null, null);
            case "ctf":
                string fit = Median("ctf"), defocus = Median("defocus");
                return fit == null && defocus == null ? (null, null) : (string.Join(" · ", new[] { fit != null ? $"fit {fit}" : null, defocus }.Where(p => p != null)), MedianTitle("ctf"));
            case "reconstruct":
                return summary.Tomograms > 0 ? ($"{summary.Tomograms:N0} tomograms" + (summary.LastTomogramAt is { } at ? $" · latest {Refund.Jobs.LiveSession.SessionText.Age(at)}" : ""), null) : (null, null);
            case "denoise":
                var d = Session.DenoiserStatus;
                string line = WarpTomoExpandedView.DenoiserLine(d).Trim();
                return (d.Version > 0 ? $"v{d.Version}" + (line.Length > 0 ? $" · {line}" : "") : line.Length > 0 ? line : null, d.Problem is { Length: > 0 } problem ? problem : null);
            case "match":
                string template = TemplateText(Session.Settings.TemplateMatching, Session.Template);
                return (template, Median("particles") is { } picks ? $"Median {picks} particles within the score bounds per tomogram" : null);
            case "export":
                return summary.Particles is { } particles ? ($"{particles:N0} particles", "Picks within the applied score bounds of the series not excluded") : (null, null);
            default:
                return (null, null);
        }
    }
}
