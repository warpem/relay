using System.Globalization;
using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>Wording and colours of the Overview: trend metrics and points, lanes' queues, the timeline's runs.</summary>
public static class WarpTomoOverviewText
{
    /// <summary>A series metric as its track names it: label, unit, the axis' least maximum, and the value's format.</summary>
    public sealed record Metric(string Key, string Label, string Unit, double Floor, string Format, string Suffix);

    public static readonly IReadOnlyList<Metric> SeriesMetrics =
    [
        new("residual", "Alignment residual", "nm", 4, "0.0", " nm"),
        new("miss", "MissAlignment correction", "Å, median per series", 10, "0.0", " Å"),
        new("ctf", "TS CTF fit", "Å", 20, "0.0", " Å"),
        new("defocus", "Defocus", "µm", 5, "0.00", " µm"),
        new("particles", "Particles", "per tomogram", 100, "N0", ""),
        new("rating", "Rating", "stars", 5, "0.0", " ★"),
    ];
    public static readonly Metric Motion = new("motion", "Motion", "Å", 5, "0.0", " Å");
    public static readonly Metric TiltCtf = new("ctf", "CTF fit", "Å", 20, "0.0", " Å");

    public const string CurrentColor = "#a0d598", WarnedColor = "#dca477", StaleColor = "#f6d282", ExcludedColor = "#bae8fd";
    public static string Color(WarpTomoPointMark mark) => mark switch
    {
        WarpTomoPointMark.Warned => WarnedColor,
        WarpTomoPointMark.Stale => StaleColor,
        WarpTomoPointMark.Excluded => ExcludedColor,
        _ => CurrentColor
    };

    public static string Value(double value, Metric metric) => value.ToString(metric.Format, CultureInfo.InvariantCulture) + metric.Suffix;

    /// <summary>A point in its own words, why it is not counted where it is not: "1.4 nm (outdated, not counted)", "failed".</summary>
    public static string Point(WarpTomoTrendPoint p, Metric metric) => p.Mark switch
    {
        WarpTomoPointMark.Failed => "failed",
        WarpTomoPointMark.WarnedNoValue => "done with warning, no value",
        WarpTomoPointMark.None => p.Status == StageStatus.Off ? "off" : "no result",
        WarpTomoPointMark.Stale => $"{Value(p.Value!.Value, metric)} ({WarpTomoText.Label(p.Status)}, not counted)",
        WarpTomoPointMark.Excluded => $"{Value(p.Value!.Value, metric)} (excluded, not counted)",
        WarpTomoPointMark.Warned => $"{Value(p.Value!.Value, metric)} (done with warning)",
        _ => Value(p.Value!.Value, metric)
    };

    /// <summary>"median 1.2 nm · #12 1.4 nm": the median of the current results and the newest one.</summary>
    public static string Reading(WarpTomoTrack track, Metric metric, bool series) => track.Median is { } median
        ? $"median {Value(median, metric)}" + (series && track.Latest is { } i ? $" · {track.Points[i].Label.Split(' ')[0]} {Value(track.Points[i].Value!.Value, metric)}" : "")
        : track.Stale > 0 ? "no current results" : null;

    /// <summary>What the reading counts and what it leaves out.</summary>
    public static string ReadingTitle(WarpTomoTrack track)
    {
        var left = new List<string>();
        if (track.Failed > 0) left.Add($"{track.Failed:N0} failed");
        if (track.WarnedNoValue > 0) left.Add($"{track.WarnedNoValue:N0} done with warning, no value");
        if (track.Stale > 0) left.Add($"{track.Stale:N0} outdated or kept");
        if (track.Excluded > 0) left.Add($"{track.Excluded:N0} excluded");
        string counted = track.Counted > 0 ? $"Median of {track.Counted:N0} current {(track.Counted == 1 ? "result" : "results")}" : "No current results";
        return left.Count == 0 ? counted : $"{counted}; not counted: {string.Join(", ", left)}";
    }

    public static string Pace(WarpTomoLaneLoad load) => load.Behind == 0 ? "keeping up" : $"behind by {load.Behind:N0} series";

    /// <summary>"3 h 05 min", "12 min", "40 s".</summary>
    public static string Span(TimeSpan t) => t < TimeSpan.Zero ? "0 s" : t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s"
        : t.TotalHours < 1 ? $"{t.TotalMinutes:0} min" : t.TotalDays < 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : $"{(int)t.TotalDays} d {t.Hours} h";

    public static string LaneClass(string lane) => lane.Length == 0 ? "session" : lane.ToLowerInvariant();

    /// <summary>How a run ended, as its tooltip says it.</summary>
    public static string Outcome(WarpTomoTimelineSegment s) => s.Outcome switch
    {
        WarpTomoRunOutcome.Open => s.StartedAt == null ? "queued" : "running",
        WarpTomoRunOutcome.Done => s.Current ? "done" : "replaced since",
        WarpTomoRunOutcome.Failed => "failed",
        WarpTomoRunOutcome.Discarded => "left out: its inputs changed",
        _ => "interrupted by the stop"
    };

    /// <summary>A run's stages by their step names: "Stack → Alignment".</summary>
    public static string Stages(IReadOnlyList<string> stages) => string.Join(" → ", stages.Select(WarpTomoSession.StageName).Distinct());
}
