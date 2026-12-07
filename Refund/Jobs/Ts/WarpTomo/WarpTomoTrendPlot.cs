using System.Globalization;
using System.Text;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// One track of the Overview's trends as server-drawn SVG: its points in order (a gap where there is no value), a y range
/// from 0 to a round maximum, and the dots as one path per colour of zero-length round-capped segments, so thousands of
/// tilts cost one element per colour. A failed point is a full-height red mark, never a dot, and a point done with a
/// warning but without a value one in the warning colour.
/// </summary>
public sealed class WarpTomoTrendPlot
{
    public WarpTomoTrendPlot(WarpTomoTrack track, WarpTomoOverviewText.Metric metric, bool series, string empty)
    {
        Track = track; Metric = metric; Empty = empty;
        Reading = WarpTomoOverviewText.Reading(track, metric, series);
        ReadingTitle = WarpTomoOverviewText.ReadingTitle(track);
        double max = metric.Floor;
        foreach (var p in track.Points) if (p.Value is { } v && double.IsFinite(v)) max = Math.Max(max, v);
        Maximum = NiceCeiling(max);
        var paths = new Dictionary<string, StringBuilder>();
        var failed = new List<int>(); var warned = new List<int>();
        for (int i = 0; i < track.Points.Count; i++)
        {
            var p = track.Points[i];
            if (p.Mark == WarpTomoPointMark.Failed) { failed.Add(i); continue; }
            if (p.Mark == WarpTomoPointMark.WarnedNoValue) { warned.Add(i); continue; }
            if (p.Value is not { } value) continue;
            string color = WarpTomoOverviewText.Color(p.Mark);
            if (!paths.TryGetValue(color, out var sb)) paths[color] = sb = new StringBuilder();
            sb.Append('M').Append(F(i + 0.5)).Append(' ').Append(F(Y(value))).Append("h0");
        }
        // Current dots are drawn last, over the stale ones beside them.
        Paths = paths.OrderBy(kv => kv.Key == WarpTomoOverviewText.CurrentColor).Select(kv => (kv.Key, kv.Value.ToString())).ToArray();
        Failed = failed; WarnedNoValue = warned;
        HasValues = paths.Count > 0;
    }

    public WarpTomoTrack Track { get; }
    public WarpTomoOverviewText.Metric Metric { get; }
    public string Reading { get; }
    public string ReadingTitle { get; }
    /// <summary>Shown over the plot while it has no dot and no failure.</summary>
    public string Empty { get; }
    public double Maximum { get; }
    public bool HasValues { get; }
    public IReadOnlyList<(string Color, string Path)> Paths { get; }
    public IReadOnlyList<int> Failed { get; }
    public IReadOnlyList<int> WarnedNoValue { get; }

    /// <summary>The y in viewBox units (0..100), with 8 % padding above and below the gridded range.</summary>
    public double Y(double value) => 92 - Math.Clamp(value / Maximum, 0, 1) * 84;
    public string AxisLabel(double fraction)
    {
        double v = Maximum * fraction;
        return v >= 100 ? v.ToString("N0", CultureInfo.InvariantCulture) : v >= 10 ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.#", CultureInfo.InvariantCulture);
    }
    public static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>1, 2 or 5 × 10ⁿ at or above the value, so the midline is a round number too.</summary>
    internal static double NiceCeiling(double value)
    {
        if (value <= 0) return 1;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (double step in new[] { 1, 2, 5, 10 })
            if (value <= step * magnitude * (1 + 1e-9)) return step * magnitude;
        return 10 * magnitude;
    }
}

/// <summary>A stretch of x slots shared by every track that opens one series (its point, or its run of tilts); series 0 opens none.</summary>
public sealed record WarpTomoTrendColumn(int Start, int End, int Series, string Title);
