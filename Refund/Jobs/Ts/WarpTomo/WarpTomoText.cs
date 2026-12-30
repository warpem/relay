using System.Globalization;
using System.Text.RegularExpressions;
using Refund.Jobs.LiveSession;
using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// Wording and colours of a Warp Tomo session's series as the header, the Series tab and the job card show them: step
/// statuses, the stage selector, the named filters and the readings' stale notes.
/// </summary>
public static class WarpTomoText
{
    /// <summary>The job card's denoiser figure: off, training, the model version, or when the first model trains.</summary>
    public static string Denoiser(WarpTomoDenoiserStatus d) => !d.Enabled ? "Off"
        : d.Problem is { Length: > 0 } ? "Training failed"
        : d.Training ? $"Training v{d.Version + 1} · {d.TrainingPercent}%"
        : d.HasModel ? $"Model v{d.Version}"
        : d.NextTrainingAt is { } next ? $"First at {next:N0} tomograms" : "No model";

    /// <summary>
    /// The pipeline map's line under Motion &amp; CTF, whose counts are series: the tilt movies with Motion &amp; CTF done of
    /// those found, and the failed ones.
    /// </summary>
    public static string Movies(WarpTomoSessionSummary s) => $"{s.Processed:N0} of {s.Tilts:N0} movies" + (s.Failed > 0 ? $" · {s.Failed:N0} failed" : "");

    /// <summary>The job card's pie: the series by where they are (<see cref="WarpTomoSeriesByState"/>), in pipeline order.</summary>
    public static IReadOnlyList<LiveSessionStatusPie.Slice> StateSlices(WarpTomoSeriesByState s) =>
    [
        new("Growing", s.Growing, "#3a8ee6"), new("Processing", s.Processing, "#dca477"), new("Held", s.Held, "#9aa0a6"),
        new("Done", s.Done, "#a0d598"), new("Excluded", s.Excluded, "#ddd"), new("Failed", s.Failed, "#d94a4a")
    ];

    /// <summary>Lower-case wording for chips and tooltips: "held at the checkpoint", "done with warning".</summary>
    public static string Label(StageStatus status) => status switch
    {
        StageStatus.Off => "off",
        StageStatus.Waiting => "waiting",
        StageStatus.Held => "held at the checkpoint",
        StageStatus.Queued => "queued",
        StageStatus.Running => "running",
        StageStatus.Done => "done",
        StageStatus.DoneWithWarning => "done with warning",
        StageStatus.Outdated => "outdated",
        StageStatus.Failed => "failed",
        StageStatus.Blocked => "waiting · upstream failed",
        _ => status.ToString()
    };

    public static string Name(string step) => WarpTomoSession.Steps.FirstOrDefault(s => s.Key == step)?.Name ?? step;

    public static StageStatus Status(WarpTomoSeries series, string step) => series.Steps.GetValueOrDefault(step, StageStatus.Off);

    /// <summary>One series' step in its own words: an excluded series' export is "excluded".</summary>
    public static string Word(WarpTomoSeries series, string step)
    {
        var status = Status(series, step);
        if (step == "export" && status == StageStatus.Off && series.Excluded) return "excluded";
        if (step == "export" && status == StageStatus.Waiting && series.ExportReason.Length > 0) return series.ExportReason;
        return Label(status);
    }

    /// <summary>The series stage a redo of a step starts from: the step's first stage, or the import.</summary>
    public static string RedoStage(WarpTomoStep step) => step.Stages.Count > 0 ? step.Stages[0] : step.Key;

    /// <summary>A rating needs a tomogram to judge.</summary>
    public static bool CanRate(WarpTomoSeries s) => s.TomogramPath.Length > 0;

    /// <summary>"23/41": the tilts its import used of those in the mdoc; before the import, the mdoc's tilts.</summary>
    public static (int Count, int? Of) Tilts(WarpTomoSeries s) =>
        s.ImportedFingerprint != null && !s.Acquiring ? (s.UsedTilts, s.Tilts.Count) : (s.Tilts.Count, null);

    /// <summary>Why a reading is not current, or null when it is: its step is outdated, held with the old result kept, or made anew.</summary>
    public static string StaleNote(StageStatus status) => status switch
    {
        StageStatus.Held => "kept from before; replaced once the checkpoint settles",
        StageStatus.Outdated => "outdated · replaced once made anew",
        StageStatus.Queued or StageStatus.Running => "from before · replaced once made anew",
        StageStatus.Failed => "from before · the stage failed since",
        StageStatus.Blocked => "from before · an upstream stage failed",
        _ => null
    };

    /// <summary>What a failed step says: the error of the stage, the import, template matching or particle export.</summary>
    public static string Failure(WarpTomoSeries s, string step) => step switch
    {
        "import" => s.Error,
        "match" => s.MatchFailure?.Error,
        "export" => s.ExportFailure?.Error,
        _ => s.StageFailure?.Error
    };

    /// <summary>A failed step's error in one line: its first line without the exception's type, cut at <paramref name="max"/> characters.</summary>
    public static string ErrorLine(string error, int max = 120)
    {
        string line = ExceptionType.Replace((error ?? "").Split('\n', 2)[0].Trim(), "").TrimEnd('.');
        if (line.Length <= max) return line;
        int cut = line.LastIndexOf(' ', max - 1);
        return line[..(cut > max / 2 ? cut : max - 1)].TrimEnd(',', ';', ':', ' ') + "…";
    }
    private static readonly Regex ExceptionType = new(@"^(?:[A-Za-z_]\w*\.)*[A-Za-z_]\w*(?:Exception|Error):\s+", RegexOptions.Compiled);

    /// <summary>The failure of a failed step; null for the import, which keeps only its error.</summary>
    public static WarpTomoStageFailure FailureOf(WarpTomoSeries s, string step) => step switch
    {
        "import" => null,
        "match" => s.MatchFailure,
        "export" => s.ExportFailure,
        _ => s.StageFailure
    };

    /// <summary>A failed step is tried again on its own, as a file-system error is from its retry time.</summary>
    public static bool RetriesItself(WarpTomoSeries s, string step) => FailureOf(s, step)?.RetryAt != null;

    /// <summary>A failed step's attempts so far, as History counts them; 0 before it has run.</summary>
    public static int Attempts(WarpTomoSeries s, string step) => WarpTomoSeriesDetailModel.History(s)
        .FirstOrDefault(r => r.Run.Outcome == WarpTomoRunOutcome.Failed && r.Run.Stages.Any(x => WarpTomoSession.StepOf(x) == step))?.Attempt ?? 0;

    /// <summary>Where a series is: its first step without a current result in pipeline order, or processed; an excluded series says so first.</summary>
    public static (StageStatus Status, string Text) Where(WarpTomoSeries s)
    {
        var (status, text) = Progress(s);
        return (status, s.Excluded ? $"excluded · {text}" : text);
    }
    private static (StageStatus Status, string Text) Progress(WarpTomoSeries s)
    {
        foreach (var step in WarpTomoSession.Steps)
        {
            var status = Status(s, step.Key);
            if (status == StageStatus.Off || StageStatusLook.IsDone(status)) continue;
            if (step.Key == "tilts" && s.Acquiring) return (status, "acquiring");
            return (status, $"{step.Name} {Word(s, step.Key)}");
        }
        return (StageStatus.Done, "processed");
    }

    public sealed record NamedFilter(string Id, string Label, string Title, string Color = null);

    /// <summary>The named filters: a chip shows only when it has series, or is the active filter.</summary>
    public static readonly IReadOnlyList<NamedFilter> NamedFilters =
    [
        new("attention", "Needs attention", "A failed or warned step, or missing movies", "var(--w-warn)"),
        new("growing", "Growing", "Still acquiring, imported and then appended to, or waiting for missing movies", "#3a8ee6"),
        new("held", "Held", "Held at the tilt axis & defocus handedness checkpoint", "#9aa0a6"),
        new("failed", "Failed", "A step failed", "#d94a4a"),
        new("failed-tilts", "Failed tilt movies", "A tilt movie failed Motion & CTF", "#d94a4a"),
        new("unrated", "Unrated", "Reconstructed, no rating yet"),
        new("4stars", "≥ 4★", "Rated 4 or 5 stars"),
        new("excluded", "Excluded", "Left out of particle export and every export job; particles not counted in the session's totals"),
    ];

    public sealed record FilterChip(string Label, string Filter, int Count, string Color = null, string Title = null);

    /// <summary>All, then each named filter that has series or is <paramref name="active"/>, with its count: the Series tab's chips without a stage, and the Gallery's.</summary>
    public static List<FilterChip> NamedChips(IReadOnlyList<WarpTomoSeries> series, string active)
    {
        var list = new List<FilterChip> { new("All", null, series.Count) };
        foreach (var named in NamedFilters)
        {
            int count = series.Count(s => Matches(s, named.Id));
            if (count > 0 || named.Id == active) list.Add(new(named.Label, named.Id, count, named.Color, named.Title));
        }
        return list;
    }

    /// <summary>
    /// A key on a focused rating: 1–5 rate, 0, Delete and Backspace clear; with <paramref name="steps"/>, the arrows step
    /// from <paramref name="current"/>. False for any other key.
    /// </summary>
    public static bool RatingKey(string key, int? current, bool steps, out int? rating)
    {
        rating = key switch
        {
            "1" or "2" or "3" or "4" or "5" => key[0] - '0',
            "ArrowRight" or "ArrowUp" when steps => Math.Min(5, (current ?? 0) + 1),
            "ArrowLeft" or "ArrowDown" when steps => current is > 1 ? current - 1 : null,
            _ => null
        };
        return rating != null || key is "0" or "Delete" or "Backspace" || steps && key is "ArrowLeft" or "ArrowDown";
    }

    /// <summary>A named filter ("held") or a step's status ("stage:align:held").</summary>
    public static bool Matches(WarpTomoSeries s, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        if (filter.StartsWith("stage:", StringComparison.Ordinal))
        {
            var parts = filter.Split(':');
            return parts.Length < 3 || Enum.TryParse<StageStatus>(parts[2], out var status) && Status(s, parts[1]) == status;
        }
        return filter switch
        {
            "attention" => !s.Excluded && (s.Steps.Values.Any(v => v is StageStatus.Failed or StageStatus.DoneWithWarning) || s.AwaitsMovies),
            "growing" => s.Growing,
            "held" => s.HeldAtCheckpoint,
            "failed" => s.FailedStep != null,
            "failed-tilts" => s.TiltMovies.Failed > 0,
            "unrated" => s.Rating == null && CanRate(s),
            "4stars" => s.Rating >= 4,
            "excluded" => s.Excluded,
            _ => true
        };
    }

    /// <summary>"Template matching queued", "Held".</summary>
    public static string FilterLabel(string filter)
    {
        if (string.IsNullOrEmpty(filter)) return null;
        if (filter.StartsWith("stage:", StringComparison.Ordinal))
        {
            var parts = filter.Split(':');
            return parts.Length >= 3 && Enum.TryParse<StageStatus>(parts[2], out var status) ? $"{Name(parts[1])} {Label(status)}" : Name(parts[1]);
        }
        return NamedFilters.FirstOrDefault(f => f.Id == filter)?.Label ?? filter;
    }

    /// <summary>"Sat 19:02" on the acquisition computer's clock, as its mdoc states it: acquisition times span days.</summary>
    public static string Acquired(DateTime? time) => time is { } t ? t.ToString("ddd HH:mm", CultureInfo.InvariantCulture) : "—";

    /// <summary>One of Relay's own times, kept in UTC, on this computer's clock (<paramref name="zone"/>, when given).</summary>
    public static DateTime Local(DateTime utc, TimeZoneInfo zone = null) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local);
    /// <summary>"19:02": one of Relay's times on this computer's clock.</summary>
    public static string Clock(DateTime utc, TimeZoneInfo zone = null) => Local(utc, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
    /// <summary>"Sat 19:02": one of Relay's times on this computer's clock, with its day.</summary>
    public static string Day(DateTime utc, TimeZoneInfo zone = null) => Local(utc, zone).ToString("ddd HH:mm", CultureInfo.InvariantCulture);

    public const string ExcludeEffect = "Leaves it out of particle export and every export job; its particles leave the session's totals. It is still processed.";
    public static string IncludeEffect(WarpTomoSeries s) => s.PicksWithinBounds is { } p
        ? $"Exports it again and counts its {p:N0} particles" : "Exports it again and counts its particles";
}
