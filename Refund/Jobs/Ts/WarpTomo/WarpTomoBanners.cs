using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Jobs.Ts.WarpTomo;

public enum WarpTomoBannerTone { Danger, Warning, Info }

public enum WarpTomoBannerAction { None, RetryHandedness, RevertSetting, ReviewCheckpoint, DenoisingSettings, RetryTraining, RetryFailed, RetryMissAlignment }

/// <summary>
/// A message bar under the tabs: its kind, tone and the step it is about (null for the session as a whole), its title,
/// progress, text, and its action with the setting changes Revert setting drafts back.
/// </summary>
public sealed record WarpTomoBanner(string Kind, WarpTomoBannerTone Tone, string Step, string Title, string Text,
    WarpTomoBannerAction Action = WarpTomoBannerAction.None, string ActionLabel = null)
{
    public (int Value, int Max, string Figure)? Progress { get; init; }
    /// <summary>The values the checkpoint had before it went stale, beside the text.</summary>
    public string Extra { get; init; }
    public IReadOnlyList<SettingChange> Revert { get; init; } = [];
}

/// <summary>
/// The banners under the tabs, in display order: severity first (danger, warning, info), then pipeline order, the session
/// as a whole before any step. They are the session's problems, the tilt axis &amp; defocus handedness checkpoint while it
/// collects, estimates, needs a value, failed or is stale, the denoiser's training, the failed series that are not
/// tried again on their own, and the series MissAlignment failed on.
/// </summary>
public static class WarpTomoBanners
{
    /// <param name="denoiserWorkers">The Denoiser lane's target: the running group's, else the lane's.</param>
    /// <param name="problem">The session's own problem, or why processing failed; null for none.</param>
    /// <param name="executionWarning">The job's execution warning while it runs; null for none.</param>
    public static List<WarpTomoBanner> Of(WarpTomoSession session, int denoiserWorkers, string problem, string executionWarning, TimeZoneInfo zone = null) =>
        Of(session.EverStarted, session.Checkpoint, session.Summary, session.DenoiserStatus, denoiserWorkers, session.Setup.History, session.Series, problem, executionWarning, zone);

    public static List<WarpTomoBanner> Of(bool started, WarpTomoCheckpointStatus checkpoint, WarpTomoSessionSummary summary, WarpTomoDenoiserStatus denoiser, int denoiserWorkers,
        IReadOnlyList<WarpTomoAppliedChange> history, IReadOnlyList<WarpTomoSeries> series, string problem, string executionWarning, TimeZoneInfo zone = null)
    {
        var list = new List<WarpTomoBanner>();
        if (!string.IsNullOrEmpty(problem)) list.Add(new("problem", WarpTomoBannerTone.Danger, null, null, problem));
        if (!string.IsNullOrWhiteSpace(executionWarning)) list.Add(new("execution", WarpTomoBannerTone.Warning, null, null, executionWarning));
        if (started && Checkpoint(checkpoint, summary, history, zone) is { } bar) list.Add(bar);
        if (Denoiser(denoiser, denoiserWorkers) is { } training) list.Add(training);
        if (Failed(summary, series) is { } failed) list.Add(failed);
        if (MissAlignmentFailed(series) is { } miss) list.Add(miss);
        return Sorted(list);
    }

    /// <summary>Severity, then pipeline order with the session as a whole first; equal banners keep their order.</summary>
    public static List<WarpTomoBanner> Sorted(IEnumerable<WarpTomoBanner> banners)
    {
        var steps = WarpTomoSession.Steps.Select(s => s.Key).ToList();
        return banners.Select((b, i) => (b, i)).OrderBy(x => x.b.Tone).ThenBy(x => x.b.Step == null ? -1 : steps.IndexOf(x.b.Step)).ThenBy(x => x.i).Select(x => x.b).ToList();
    }

    private static WarpTomoBanner Checkpoint(WarpTomoCheckpointStatus c, WarpTomoSessionSummary s, IReadOnlyList<WarpTomoAppliedChange> history, TimeZoneInfo zone)
    {
        if (c.Phase == WarpTomoCheckpointPhase.Manual) return null;
        bool gathering = c.Phase is WarpTomoCheckpointPhase.Collecting or WarpTomoCheckpointPhase.Estimating;
        if (!gathering && !c.HandednessStale && c.Phase is not (WarpTomoCheckpointPhase.NeedsInput or WarpTomoCheckpointPhase.Failed)) return null;
        var state = c.State;
        var restart = gathering ? state.Restart : null;
        bool reestimated = restart != null && state.Previous.Count > 0;
        // The applied change or series action that made the estimates stale, as it recorded itself.
        var cause = state.StaleBy is { } staleBy ? history.FirstOrDefault(h => h.At == staleBy) : null;
        var parts = new List<string>();
        if (c.Problem is { Length: > 0 } problem) parts.Add(problem.TrimEnd('.'));
        string title, extra = null;
        var tone = WarpTomoBannerTone.Warning;
        var action = WarpTomoBannerAction.ReviewCheckpoint;
        if (c.Phase == WarpTomoCheckpointPhase.Failed)
        {
            title = "Defocus handedness estimate failed";
            tone = WarpTomoBannerTone.Danger; action = WarpTomoBannerAction.RetryHandedness;
        }
        else if (c.Phase == WarpTomoCheckpointPhase.NeedsInput) title = "Tilt axis & defocus handedness need a value";
        else if (c.HandednessStale)
        {
            title = "Defocus handedness stale";
            if (cause != null) parts.Insert(0, Cause(cause, zone));
            if (c.AxisDegrees is { } axis) parts.Add($"the tilt axis is kept ({axis:0.0}°)");
            if (state.KeptFlipped is { } was) extra = $"The defocus handedness was {WarpTomoSetupModel.HandednessText(was)}.";
        }
        else if (reestimated)
        {
            title = "Re-estimating the tilt axis & defocus handedness";
            int reused = state.Members.Count(state.Previous.Contains);
            parts.Add($"re-estimate at {WarpTomoText.Clock(cause?.At ?? restart.At, zone)}" + (cause is { Impact.Changes.Count: > 0 } ? $" after {Changes(cause.Impact.Changes)}" : "")
                + $": estimated anew from {c.Needed:N0} series" + (reused == 0 ? " other than the earlier members" : $", {reused:N0} of them earlier members"));
            extra = Was(restart);
        }
        else if (restart != null)
        {
            title = "Checkpoint stale";
            if (cause != null) parts.Insert(0, Cause(cause, zone));
            extra = Was(restart);
        }
        else if (c.Phase == WarpTomoCheckpointPhase.Estimating) title = "Estimating the tilt axis and defocus handedness";
        else if (s.Held > 0) title = "Held at the tilt axis & defocus handedness checkpoint";
        else { title = "Collecting series for the tilt axis & defocus handedness checkpoint"; tone = WarpTomoBannerTone.Info; }
        if (s.Held > 0) parts.Add($"{s.Held:N0} series {(s.Held == 1 ? "waits" : "wait")} for the estimates");
        // Only the settings that made the estimates stale go back; a Re-estimate has none.
        var revert = cause is { SeriesAction.Length: 0, Reestimated: false } && (restart != null || c.HandednessStale)
            ? cause.Impact.Changes.Where(ch => cause.CheckpointSettings.Contains(ch.Setting)).ToList() : [];
        if (revert.Count > 0) action = WarpTomoBannerAction.RevertSetting;
        return new WarpTomoBanner("checkpoint", tone, "align", title, Sentence(string.Join("; ", parts)), action, action switch
        {
            WarpTomoBannerAction.RetryHandedness => "Retry defocus handedness",
            WarpTomoBannerAction.RevertSetting => revert.Count == 1 ? "Revert setting" : "Revert settings",
            _ => "Review checkpoint"
        })
        {
            Progress = gathering ? (c.Collected, c.Needed, $"{c.Collected:N0} of {c.Needed:N0} aligned") : null,
            Extra = extra, Revert = revert
        };
    }

    /// <summary>"Was 84.8°, defocus handedness not flipped.": the values the restarted checkpoint had; null without any.</summary>
    private static string Was(WarpTomoCheckpointRestart restart)
    {
        var values = new[]
        {
            restart.AxisDegrees is { } axis ? $"{axis:0.0}°" : null,
            restart.Flipped is { } flipped ? $"defocus handedness {WarpTomoSetupModel.HandednessText(flipped)}" : null
        }.Where(v => v != null).ToList();
        return values.Count == 0 ? null : Sentence("was " + string.Join(", ", values));
    }

    /// <summary>"Setup › Import › Invert tilt angles changed at 14:02": the applied change or series action behind stale estimates.</summary>
    private static string Cause(WarpTomoAppliedChange change, TimeZoneInfo zone) =>
        (change.SeriesAction.Length > 0 ? change.SeriesAction : Changes(StaleChanges(change)) + " changed") + $" at {WarpTomoText.Clock(change.At, zone)}";

    /// <summary>The settings of an applied change that made the estimates stale; all of them when none did alone.</summary>
    private static IReadOnlyList<SettingChange> StaleChanges(WarpTomoAppliedChange change) =>
        change.Impact.Changes.Where(ch => change.CheckpointSettings.Contains(ch.Setting)).ToList() is { Count: > 0 } stale ? stale : change.Impact.Changes;

    private static string Changes(IReadOnlyList<SettingChange> changes)
    {
        if (changes.Count == 0) return "the settings";
        string setting = changes[0].Setting;
        string first = $"Setup › {WarpTomoSetupModel.Title(WarpTomoSetupCatalog.PageOf(setting))} › {WarpTomoSetupModel.Label(setting)}";
        return changes.Count == 1 ? first : $"{first} and {changes.Count - 1:N0} more";
    }

    private static WarpTomoBanner Denoiser(WarpTomoDenoiserStatus d, int workers)
    {
        if (!d.Enabled) return null;
        if (d.Problem is { Length: > 0 } problem)
            return new("denoiser", WarpTomoBannerTone.Danger, "denoise", $"Training denoiser v{d.Version + 1} failed", Sentence(problem.TrimEnd('.')),
                WarpTomoBannerAction.RetryTraining, "Retry training");
        if (!d.Training) return null;
        // Training takes a Denoiser worker: with one, new tomograms wait; with more, the others go on with the current version.
        bool waits = workers <= 1 || d.Version == 0;
        string text = workers <= 1 ? "New tomograms wait for denoising until it finishes" + (d.Version > 0 ? $"; tomograms denoised so far keep v{d.Version}." : ".")
            : d.Version > 0 ? $"v{d.Version} keeps denoising new tomograms on the other {(workers == 2 ? "worker" : $"{workers - 1:N0} workers")} until it finishes."
            : "New tomograms wait for the first version; the other workers stay idle until it finishes.";
        return new("denoiser", waits ? WarpTomoBannerTone.Warning : WarpTomoBannerTone.Info, "denoise", $"Training denoiser v{d.Version + 1}", text,
            WarpTomoBannerAction.DenoisingSettings, "Denoising settings")
        { Progress = (d.TrainingPercent, 100, $"{d.TrainingPercent}%") };
    }

    /// <summary>The failed series that wait for the user: a failure tried again on its own is left out.</summary>
    private static WarpTomoBanner Failed(WarpTomoSessionSummary s, IReadOnlyList<WarpTomoSeries> series)
    {
        var failed = s.FailedSeries.Select(f => (f, Series: series.FirstOrDefault(x => x.Name == f.Series)))
            .Where(x => x.Series == null || !WarpTomoText.RetriesItself(x.Series, x.f.Step)).ToList();
        if (failed.Count == 0) return null;
        var steps = WarpTomoSession.Steps.Select(x => x.Key).ToList();
        // The first few by number; the Series tab's Failed filter lists them all.
        const int Listed = 3;
        string text = string.Join("; ", failed.Take(Listed).Select(x =>
        {
            string error = x.Series != null && WarpTomoText.ErrorLine(WarpTomoText.Failure(x.Series, x.f.Step)) is { Length: > 0 } e ? $", {e}" : "";
            int attempts = x.Series != null ? WarpTomoText.Attempts(x.Series, x.f.Step) : 0;
            return $"#{x.f.Number} {x.f.Series}: {WarpTomoText.Name(x.f.Step)}{error}" + (attempts > 0 ? $" ({WarpTomoSetupModel.Count(attempts, "attempt")})" : "");
        })) + (failed.Count > Listed ? $"; and {failed.Count - Listed:N0} more." : ".");
        return new("failed", WarpTomoBannerTone.Warning, failed.MinBy(x => steps.IndexOf(x.f.Step)).f.Step, $"{failed.Count:N0} series failed", text,
            WarpTomoBannerAction.RetryFailed, failed.Count == 1 ? "Retry" : "Retry all");
    }

    /// <summary>The series MissAlignment failed on, which went on from their alignment, with the commonest error.</summary>
    private static WarpTomoBanner MissAlignmentFailed(IReadOnlyList<WarpTomoSeries> series)
    {
        var failed = series.Where(WarpTomoSession.MissAlignmentFailed).ToList();
        if (failed.Count == 0) return null;
        var errors = failed.GroupBy(s => WarpTomoText.ErrorLine(s.Miss.Error, 240)).OrderByDescending(g => g.Count()).ToList();
        string text = (errors.Count == 1 ? errors[0].Key.TrimEnd('.') : $"{errors[0].Key.TrimEnd('.')} ({errors[0].Count():N0} series), and {WarpTomoSetupModel.Count(errors.Count - 1, "other error")}")
            + (failed.Count == 1 ? "; it went on from its alignment." : "; they went on from their alignment.");
        return new("miss", WarpTomoBannerTone.Warning, "miss", $"{WarpTomoText.Name("miss")} failed on {failed.Count:N0} series", text,
            WarpTomoBannerAction.RetryMissAlignment, failed.Count == 1 ? "Retry" : "Retry all");
    }

    private static string Sentence(string text) => text.Length == 0 ? "" : char.ToUpperInvariant(text[0]) + text[1..] + (text.EndsWith('.') ? "" : ".");
}
