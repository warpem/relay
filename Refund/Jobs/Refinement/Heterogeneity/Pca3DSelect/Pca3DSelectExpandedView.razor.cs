using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services;
using Refund.Utils;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

/// <summary>
/// What a finished export made: its gates with the explorer's and Relay's counts, the output counts, and the first
/// gates' reference maps. Read-only; the selection is edited in the pca3d job's explorer.
/// </summary>
public partial class Pca3DSelectExpandedView
{
    private const int MaxViewers = 8;
    private static readonly Regex HexColor = new("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);

    [Inject] private ExpandedJobViewService ExpandedViewService { get; set; }

    private ReadOnlyPca3DSelect _job;
    private Pca3DSelectionReport _report;
    // The report file's length and write time when it was read, so unchanged reports are not read again.
    private (string Path, long Length, long Ticks)? _reportKey;
    private bool _disposed;

    protected override async Task InitializeViewAsync()
    {
        ExpandedViewService.OnJobChanged += HandleJobChanged;
        ExpandedViewService.OnJobUpdated += HandleJobUpdated;
        await HandleJobChanged(ExpandedViewService.CurrentJob);
    }

    private Task HandleJobChanged(ReadOnlyJob job) => InvokeAsync(() =>
    {
        if (_disposed) return;
        _job = job as ReadOnlyPca3DSelect;
        ReadReport();
        StateHasChanged();
    });

    private Task HandleJobUpdated() => InvokeAsync(() =>
    {
        if (_disposed) return;
        ReadReport();
        StateHasChanged();
    });

    private void ReadReport()
    {
        if (_job == null)
        {
            _report = null;
            _reportKey = null;
            return;
        }
        try
        {
            var info = new FileInfo(_job.ReportPath);
            if (!info.Exists)
            {
                _report = null;
                _reportKey = null;
                return;
            }
            var key = (info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
            if (key == _reportKey) return;
            _report = JsonSerializer.Deserialize<Pca3DSelectionReport>(File.ReadAllText(info.FullName));
            _reportKey = key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _report = null;
            _reportKey = null;
        }
    }

    private static string Count(long? value) => value?.ToString("N0", CultureInfo.InvariantCulture) ?? "–";

    /// <summary>Queued, running or settling: the outputs are on their way.</summary>
    internal static bool IsUnderway(JobStatus status) => status is JobStatus.Waiting or JobStatus.Staging or JobStatus.Running
        or JobStatus.Finalizing or JobStatus.Aborting or JobStatus.Clearing;

    /// <summary>Why a settled, unfinished export shows no outputs (Failed has a message of its own).</summary>
    internal static string StatusText(JobStatus status) => status switch
    {
        JobStatus.Building => "Not queued yet.",
        JobStatus.Aborted => "Stopped before it finished.",
        JobStatus.Interrupted => "Interrupted by a Relay restart.",
        _ => $"Export {status.ToString().ToLowerInvariant()}; its log says more.",
    };

    private static string SafeColor(string color) => color != null && HexColor.IsMatch(color) ? color : "transparent";

    /// <summary>The export's pose mode and what it wrote, for exports with symmetry.</summary>
    internal static string ModeText(Pca3DSelectionReport report)
    {
        string group = string.IsNullOrEmpty(report.Group) ? $"{report.Sites} sites" : report.Group;
        return report.Poses == Pca3DSelect.PosesRepose
            ? $"{group} · re-posed copies, one row per matching site · {Count(report.ReposedRows)} re-posed rows · " +
              $"images repeat up to {report.Sites}×: refine without symmetry and do not deduplicate"
            : $"{group} · original poses, one row per particle · references are group averages";
    }

    /// <summary>
    /// An axis as the explorer names it: "PC1" (one site), "s2PC1" (site 2), "ΣPC1" (site sum) or "Σ±PC2" (signed by
    /// the generator's character).
    /// </summary>
    internal static string AxisLabel(int axis, int sites, int generators, IReadOnlyList<int> characters)
    {
        if (sites <= 1 || generators < 1) return $"PC{axis + 1}";
        int D = sites * generators;
        if (axis < D) return $"s{axis / generators + 1}PC{axis % generators + 1}";
        int k = axis - D;
        bool signed = characters is { } chi && chi.Count == D && Enumerable.Range(0, sites).Any(g => chi[k * sites + g] != 1);
        return $"{(signed ? "Σ±" : "Σ")}PC{k + 1}";
    }

    private static string Describe(Pca3DGate gate, Pca3DSelectionReport report)
    {
        if (gate == null) return "";
        string Axis(int index) => AxisLabel(index, report?.Sites ?? 1, report?.Generators ?? 0, report?.Characters);
        string text = gate.Shape switch
        {
            Pca3DGateShape.Rect => $"Rectangle, {Axis(gate.AxisX)} × {Axis(gate.AxisY ?? 0)}",
            Pca3DGateShape.Polygon => $"Lasso, {Axis(gate.AxisX)} × {Axis(gate.AxisY ?? 0)}",
            Pca3DGateShape.Slab => $"Slab, {Axis(gate.AxisX)}",
            _ => "",
        };
        return gate.Invert ? "Not: " + text : text;
    }

    public void Dispose()
    {
        _disposed = true;
        ExpandedViewService.OnJobChanged -= HandleJobChanged;
        ExpandedViewService.OnJobUpdated -= HandleJobUpdated;
    }
}
