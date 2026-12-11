using Refund.Jobs.LiveSession;
using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// What Setup shows, from the session's published Setup and settings: the rail's entries, the changes bar's lines and
/// actions, and each page's key values. The rules themselves are the session's (validation, impact, start gate); this
/// only puts their results into words.
/// </summary>
public static class WarpTomoSetupModel
{
    /// <summary>A page's title, and the series step whose results it decides ("" for none).</summary>
    public static (string Title, string Step) Describe(WarpTomoSetupPage page) => page switch
    {
        WarpTomoSetupPage.Summary => ("Summary", ""),
        WarpTomoSetupPage.Input => ("Input", ""),
        WarpTomoSetupPage.Microscope => ("Microscope", ""),
        WarpTomoSetupPage.MotionAndCtf => (StepName("tilts"), "tilts"),
        WarpTomoSetupPage.Completion => ("Completion criteria", ""),
        WarpTomoSetupPage.Import => (StepName("import"), "import"),
        WarpTomoSetupPage.Alignment => (StepName("align"), "align"),
        WarpTomoSetupPage.Checkpoint => ("Axis & defocus handedness", ""),
        WarpTomoSetupPage.MissAlignment => (StepName("miss"), "miss"),
        WarpTomoSetupPage.SeriesCtf => (StepName("ctf"), "ctf"),
        WarpTomoSetupPage.Reconstruction => (StepName("reconstruct"), "reconstruct"),
        WarpTomoSetupPage.Denoising => (StepName("denoise"), "denoise"),
        WarpTomoSetupPage.TemplateMatching => (StepName("match"), "match"),
        WarpTomoSetupPage.ParticleExport => (StepName("export"), "export"),
        WarpTomoSetupPage.Lanes => ("Queues & workers", ""),
        WarpTomoSetupPage.History => ("Applied changes", ""),
        _ => (page.ToString(), "")
    };
    public static string Title(WarpTomoSetupPage page) => Describe(page).Title;
    private static string StepName(string key) => WarpTomoSession.Steps.First(s => s.Key == key).Name;
    /// <summary>The step key a redone stage is shown under: a tilt stage is Motion &amp; CTF's, a series stage its step's.</summary>
    public static string StepOf(WarpTomoStageImpact redo) =>
        redo.Tilts ? "tilts" : WarpTomoSession.StepOf(redo.Stage);

    /// <summary>Every page in the rail's order.</summary>
    public static readonly WarpTomoSetupPage[] Pages = Enum.GetValues<WarpTomoSetupPage>();
    public static bool HasSettings(WarpTomoSetupPage page) => page is not (WarpTomoSetupPage.Summary or WarpTomoSetupPage.Lanes or WarpTomoSetupPage.History);

    /// <summary>Whether the stage a page decides is left out by the settings; the page shows its settings all the same.</summary>
    public static bool Off(WarpTomoSettings s, WarpTomoSetupPage page) => page switch
    {
        WarpTomoSetupPage.MissAlignment => WarpTomoSession.StageOff(s, "miss"),
        WarpTomoSetupPage.Denoising => WarpTomoSession.StageOff(s, "denoise"),
        WarpTomoSetupPage.TemplateMatching => WarpTomoSession.StageOff(s, "match"),
        WarpTomoSetupPage.ParticleExport => WarpTomoSession.StageOff(s, "export"),
        _ => false
    };

    private static int Rank(SettingIssueKind kind) => kind switch { SettingIssueKind.Error => 0, SettingIssueKind.NeedsInput => 1, _ => 2 };

    /// <summary>What keeps a session without the Live queue's cluster queue from starting; the other queues default to it.</summary>
    public const string NoLiveQueue = "Select the Live queue's cluster queue in Queues & workers.";
    /// <summary>The Queues &amp; workers page's issue: the Live queue's cluster queue missing.</summary>
    public static SettingIssue LanesIssue(bool liveQueue) => liveQueue ? null : new("Lanes.Live.Queue", SettingIssueKind.NeedsInput, NoLiveQueue);

    /// <summary>
    /// The rail's entries for the settings being edited (<paramref name="s"/>: the draft, or the applied ones without one).
    /// A page's issue is its worst: an error before a missing value before a note; <paramref name="lanes"/> is the Queues
    /// &amp; workers page's, which no setting has. Denoising is a branch, a dead end off Reconstruction; the checkpoint's
    /// page draws <paramref name="checkpoint"/>.
    /// </summary>
    public static IReadOnlyList<SetupRailEntry<WarpTomoSetupPage>> Rail(WarpTomoSettings s, WarpTomoSetupStatus setup, WarpTomoCheckpointStatus checkpoint,
        Func<WarpTomoSetupPage, string> summary, SettingIssue lanes = null)
    {
        var changed = setup.Impact.Changes.GroupBy(c => WarpTomoSetupCatalog.PageOf(c.Setting)).ToDictionary(g => g.Key, g => g.Count());
        var issues = setup.Issues.GroupBy(i => WarpTomoSetupCatalog.PageOf(i.Setting)).ToDictionary(g => g.Key, g => g.OrderBy(i => Rank(i.Kind)).First());
        if (lanes != null) issues[WarpTomoSetupPage.Lanes] = lanes;
        var redo = setup.Impact.Redo.GroupBy(StepOf).ToDictionary(g => g.Key, g => (Count: g.Max(r => r.Count), Tilts: g.First().Tilts));
        var gate = new SetupRailCheckpoint(CheckpointLook(checkpoint), ReestimatesCheckpoint(setup.Impact));
        return Pages.Select(page =>
        {
            var (title, step) = Describe(page);
            var r = redo.GetValueOrDefault(step);
            return new SetupRailEntry<WarpTomoSetupPage>(page, title, summary(page), changed.GetValueOrDefault(page), issues.GetValueOrDefault(page), Off(s, page),
                r.Count, r.Count > 0 ? $"Apply redoes {Results(r.Count, r.Tilts)}" : null, HasSettings(page), page == WarpTomoSetupPage.Lanes,
                Branch: page == WarpTomoSetupPage.Denoising, Checkpoint: page == WarpTomoSetupPage.Checkpoint ? gate : null);
        }).ToArray();
    }
    /// <summary>"40 tilts", "6 series".</summary>
    private static string Results(int n, bool tilts) => tilts ? Count(n, "tilt") : Count(n, "series", "series");

    /// <summary>A setting's label: "High-resolution limit".</summary>
    public static string Label(string setting) => WarpTomoSetupCatalog.Field(setting)?.Label ?? setting;
    /// <summary>A setting's value as its field shows it, from its JSON: "7 Å".</summary>
    private static string Value(string setting, string json) => WarpTomoSetupCatalog.Format(WarpTomoSetupCatalog.Field(setting), SettingJson.Text(json));
    /// <summary>A changed setting as the bar and the applied changes list it: "TS CTF · High-resolution limit 7 Å → 5 Å".</summary>
    public static SetupChangeLine Item(SettingChange change) => new(change.Setting, SettingName(change.Setting), Value(change.Setting, change.Before), Value(change.Setting, change.After));

    /// <summary>
    /// The changes the bar lists, at most <paramref name="shown"/>, each a setting in <paramref name="refused"/> tagged as
    /// needing a stop, and the rest counted per page in pipeline order: "+ 3 more: Import 2 · TS CTF 1".
    /// </summary>
    public static (IReadOnlyList<SetupChangeLine> Shown, string More) ChangeLines(IReadOnlyList<SettingChange> changes, IReadOnlyCollection<string> refused = null, int shown = 4)
    {
        var rest = changes.Skip(shown).ToArray();
        string more = rest.Length == 0 ? "" : $"+ {rest.Length} more: " + string.Join(" · ", rest.GroupBy(c => WarpTomoSetupCatalog.PageOf(c.Setting)).OrderBy(g => g.Key)
            .Select(g => $"{Title(g.Key)} {g.Count()}"));
        return (changes.Take(shown).Select(c => Item(c) with { Tag = refused?.Contains(c.Setting) == true ? "needs a stop" : null }).ToArray(), more);
    }

    /// <summary>
    /// Why the checkpoint's estimates may be out of date, or null while they are not: "Estimated before 1 applied change:
    /// Patch size 500 Å → 700 Å (03:38) · 2 members changed since". Each setting is listed once, from its value the estimates
    /// were made under to its value now, at the time it was last applied on this computer's clock (<paramref name="zone"/>,
    /// when given); at most three are listed.
    /// </summary>
    public static string EstimatedBefore(WarpTomoCheckpointStatus checkpoint, TimeZoneInfo zone = null)
    {
        var changes = checkpoint.SinceEstimate; int members = checkpoint.State.ChangedMembers.Count;
        if (changes.Count == 0 && members == 0) return null;
        var parts = new List<string>();
        if (changes.Count > 0)
        {
            var listed = changes.Take(3).Select(c => NetChangeLine(c, zone));
            parts.Add($"Estimated before {Count(changes.Count, "applied change")}: " + string.Join("; ", listed) + (changes.Count > 3 ? "; …" : ""));
        }
        if (members > 0) parts.Add($"{Count(members, "member")} changed since" + (changes.Count == 0 ? " the estimate" : ""));
        return string.Join(" · ", parts);
    }

    /// <summary>"Patch size 500 Å → 700 Å (03:38)": a setting from its value then to its value now, at the time it was last applied.</summary>
    public static string NetChangeLine(WarpTomoNetChange c, TimeZoneInfo zone = null) =>
        $"{Label(c.Setting)} {Value(c.Setting, c.Before)} → {Value(c.Setting, c.After)}" + (c.LastAppliedAt is { } at ? $" ({WarpTomoText.Clock(at, zone)})" : "");

    public static string Count(int n, string one, string many = null) => $"{n:N0} {(n == 1 ? one : many ?? one + "s")}";

    /// <summary>What the checkpoint effect means for the user, or null for none.</summary>
    public static string CheckpointText(WarpTomoCheckpointEffect effect) => effect switch
    {
        WarpTomoCheckpointEffect.Manual => "the tilt axis and defocus handedness are known: nothing is estimated",
        WarpTomoCheckpointEffect.Restarts => "the tilt axis and defocus handedness are estimated anew; series wait after their stack meanwhile",
        WarpTomoCheckpointEffect.StartsEstimating => "the defocus handedness is estimated; series wait after alignment meanwhile",
        WarpTomoCheckpointEffect.KnownHandedness => "the known defocus handedness redoes the stages after alignment",
        WarpTomoCheckpointEffect.KnownHandednessKept => "the known defocus handedness stays as it is for the changed members: review it",
        WarpTomoCheckpointEffect.HandednessReestimated => "the defocus handedness is estimated again; series wait after alignment meanwhile",
        WarpTomoCheckpointEffect.OffersReestimate => "the checkpoint's estimates are kept, but a member's alignment is redone",
        _ => null
    };

    /// <summary>
    /// What applying does, one consequence per line: the series whose results are replaced (from their first redone step)
    /// and the tilts redone, with their queues; the series only exported anew when nothing else is redone; the stages turned
    /// on, with the series they run for and their queues; the series left waiting or held, the checkpoint, the score
    /// bounds, the denoiser and the tasks left out.
    /// </summary>
    public static IReadOnlyList<string> ImpactLines(WarpTomoImpact impact) => ImpactParts(impact).Select(Capitalized).ToArray();
    /// <summary>What applying does, in one line: <see cref="ImpactLines"/> joined.</summary>
    public static string ImpactSentence(WarpTomoImpact impact) => Capitalized(string.Join(" · ", ImpactParts(impact)));
    private static string Capitalized(string text) => char.ToUpperInvariant(text[0]) + text[1..];
    private static List<string> ImpactParts(WarpTomoImpact impact)
    {
        var parts = new List<string>();
        if (impact.RedoneTilts > 0) parts.Add($"redoes {StepName("tilts")} of {Count(impact.RedoneTilts, "tilt")}");
        var series = impact.Redo.Where(r => !r.Tilts && r.Stage != "export").ToArray();
        if (series.Length > 0)
        {
            var queues = series.Select(r => r.Lane).Where(l => l.Length > 0).Distinct().ToArray();
            parts.Add($"redoes {Count(impact.ReplacedSeries, "series", "series")} from {StepName(StepOf(series[0]))}" + (queues.Length > 0 ? $" on {string.Join(", ", queues)}" : ""));
        }
        else if (impact.ReexportedSeries > 0) parts.Add($"exports {Count(impact.ReexportedSeries, "series", "series")} anew");
        foreach (var start in impact.Starts) parts.Add($"runs {StepName(StepOf(start))} for {Count(start.Count, "series", "series")} on {start.Lane}");
        foreach (string input in impact.Relisted) parts.Add($"looks for {input} in the new location");
        if (impact.WaitingSeries > 0) parts.Add($"{Count(impact.WaitingSeries, "series", "series")} wait for the tomogram size");
        if (impact.HeldSeries > 0) parts.Add($"{Count(impact.HeldSeries, "series", "series")} held at the checkpoint");
        if (CheckpointText(impact.Checkpoint) is { } checkpoint) parts.Add(checkpoint);
        if (impact.KeepsScoreBounds) parts.Add("score bounds kept, not applied: particle export waits until they are applied again in Inspect picking");
        if (impact.RetrainsDenoiser) parts.Add("the denoiser trains anew");
        if (impact.DiscardedTasks > 0) parts.Add($"discards {Count(impact.DiscardedTasks, "running task")}");
        if (parts.Count == 0) parts.Add("redoes nothing");
        return parts;
    }

    /// <summary>
    /// What applying does: <see cref="ImpactLines"/>, and the details, the steps redone and the tasks discarded with their
    /// queues, and the series exported anew besides those redone.
    /// </summary>
    public static SetupImpactView ImpactView(WarpTomoImpact impact)
    {
        var tables = new List<SetupImpactTable>();
        if (impact.Redo.Count > 0)
            tables.Add(new(["Redoes", "Queue", "Results"], impact.Redo.GroupBy(StepOf).OrderBy(g => WarpTomoSession.Steps.ToList().FindIndex(step => step.Key == g.Key))
                .Select(g => (IReadOnlyList<string>)[StepName(g.Key), string.Join(", ", g.Select(r => r.Lane).Where(l => l.Length > 0).Distinct()), Results(g.Max(r => r.Count), g.First().Tilts)])
                .ToArray(), Labels: 2));
        if (impact.Discards.Count > 0)
            tables.Add(new(["Discards", "Queue", "Tasks"], impact.Discards.Select(d => (IReadOnlyList<string>)[d.Task, d.Lane, d.Count.ToString("N0")]).ToArray(), Labels: 2));
        var facts = new List<KeyValuePair<string, string>>();
        if (impact.ReplacedSeries > 0 && impact.ReexportedSeries > 0) facts.Add(new("Exports anew", Count(impact.ReexportedSeries, "series", "series")));
        return new(ImpactLines(impact), tables, facts);
    }

    /// <summary>
    /// The Apply button. One the session asks about first (<see cref="WarpTomoImpact.AsksFirst"/>) names its most
    /// consequential outcome: the checkpoint estimated anew, the defocus handedness alone, the denoiser dropped, the series
    /// or tilts whose results are replaced. "Apply" when it applies at once.
    /// </summary>
    public static string ApplyLabel(WarpTomoImpact impact) => !impact.AsksFirst ? "Apply" : impact.Checkpoint switch
    {
        WarpTomoCheckpointEffect.Restarts => ReestimateBoth,
        WarpTomoCheckpointEffect.StartsEstimating or WarpTomoCheckpointEffect.HandednessReestimated => ReestimateHandedness,
        _ when impact.RetrainsDenoiser => "Apply and retrain",
        _ when impact.ReplacedSeries > 0 => $"Apply and redo {Count(impact.ReplacedSeries, "series", "series")}",
        _ when impact.RedoneTilts > 0 => $"Apply and redo {Count(impact.RedoneTilts, "tilt")}",
        _ => "Apply"
    };
    /// <summary>The checkpoint's Re-estimate confirm button: the defocus handedness alone when the tilt axis is known.</summary>
    public static string ReestimateLabel(WarpTomoImpact impact) =>
        impact.Checkpoint == WarpTomoCheckpointEffect.HandednessReestimated ? "Re-estimate the defocus handedness" : "Re-estimate the axis & handedness";

    /// <summary>A setting as a message names it: "Particle export · Box size".</summary>
    public static string SettingName(string setting) => $"{Title(WarpTomoSetupCatalog.PageOf(setting))} · {Label(setting)}";
    /// <summary>Why Apply was refused: the draft changed since the impact the user saw.</summary>
    public static string DraftChangedText(DraftChangedException changed)
    {
        var parts = new List<string>();
        if (changed.Settings.Count > 0) parts.Add(string.Join(", ", changed.Settings.Select(SettingName)) + (changed.Settings.Count == 1 ? " was" : " were") + " edited");
        if (changed.AppliedBy != null) parts.Add(changed.AppliedBy.Length > 0 ? $"{changed.AppliedBy} applied settings" : "settings were applied");
        return $"Not applied: {(parts.Count == 0 ? "the changes were edited" : string.Join(" and ", parts))} meanwhile. Review what applying does now and apply again.";
    }
    /// <summary>A conflict as the bar and its field show it: the draft's value and the applied one, formatted, who applied it
    /// ("" when unnamed) and at what time.</summary>
    public static SetupConflictLine Conflict(DraftConflict c)
    {
        var field = WarpTomoSetupCatalog.Field(c.Setting);
        return new(c.Setting, SettingName(c.Setting), WarpTomoSetupCatalog.Format(field, c.Mine), WarpTomoSetupCatalog.Format(field, c.Applied),
            c.By, $"at {WarpTomoText.Clock(c.At)}");
    }

    /// <summary>
    /// The changes bar. With a draft: Apply, refused while it has conflicts, is invalid or needs a stop; an Apply the session
    /// asks about first names its outcome (<see cref="ApplyLabel"/>) and confirms. Stopped, the start gate makes it "Apply
    /// and start" for a session without tilts. Beside it, Apply with a re-estimate where the draft's checkpoint effect
    /// offers it. Without a draft, while stopped: Start. A start lists the settings it leaves waiting.
    /// <paramref name="startBlocked"/> is what keeps processing from starting (the gate's reason or no queue); null while it can.
    /// </summary>
    public static SetupBarView Bar(WarpTomoSetupStatus setup, bool executionActive, string startBlocked)
    {
        var last = setup.History.LastOrDefault();
        bool start = Starts(setup, executionActive);
        IReadOnlyList<string> waits = start ? setup.Issues.Where(i => !i.Blocks && i.Kind == SettingIssueKind.NeedsInput).Select(i => i.Message).ToArray() : [];
        if (setup.Draft == null)
            return new(false, setup.DraftVersion, [], 0, "", [], "", "", SetupImpactView.None, waits, start ? new(setup.Start.Label, startBlocked) : null, false, null,
                last?.At, last?.By, setup.History.Count > 0);
        var impact = setup.Impact;
        var (items, more) = ChangeLines(impact.Changes, setup.RefusedSettings);
        string refused = Refused(setup);
        var primary = start ? new SetupBarAction(setup.Start.Label, refused ?? startBlocked) : new SetupBarAction(ApplyLabel(impact), refused);
        return new(true, setup.DraftVersion, items, impact.Changes.Count, more, setup.Conflicts.Select(Conflict).ToArray(), setup.DraftProblem, setup.RunningRefusal,
            ImpactView(impact), waits, primary, impact.AsksFirst, Reestimate(setup, refused), last?.At, last?.By, setup.History.Count > 0);
    }
    /// <summary>Whether the bar's primary action starts processing: while stopped, without a draft or with one the start gate applies first.</summary>
    public static bool Starts(WarpTomoSetupStatus setup, bool executionActive) => !executionActive && (setup.Draft == null || setup.Start.AppliesDraft);
    private static string Refused(WarpTomoSetupStatus setup) =>
        setup.Conflicts.Count > 0 ? (setup.Conflicts.Count == 1 ? "1 conflict blocks Apply" : $"{setup.Conflicts.Count:N0} conflicts block Apply")
        : setup.DraftProblem is { Length: > 0 } problem ? problem : setup.RunningRefusal is { Length: > 0 } refusal ? refusal : null;
    private const string ReestimateBoth = "Apply and re-estimate the axis & handedness", ReestimateHandedness = "Apply and re-estimate the defocus handedness";
    /// <summary>
    /// Apply with a re-estimate, where the draft's checkpoint effect offers it; null otherwise. A restart with the tilt axis
    /// known re-estimates the defocus handedness alone.
    /// </summary>
    private static SetupBarAction Reestimate(WarpTomoSetupStatus setup, string refused) =>
        setup.Impact.Checkpoint != WarpTomoCheckpointEffect.OffersReestimate ? null
        : new(setup.Draft.Checkpoint.TiltAxis == WarpTomoAxisSource.Known ? ReestimateHandedness : ReestimateBoth, refused);

    private static string N(decimal value) => value.ToString("0.####");
    private static string Leaf(string path) => string.IsNullOrWhiteSpace(path) ? "" : Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;

    /// <summary>What a page's key values show in the rail, beside the settings: the checkpoint and template as published, the queues' workers, the applied changes.</summary>
    public sealed record SummaryContext(WarpTomoCheckpointStatus Checkpoint, WarpTomoTemplateStatus Template, IReadOnlyList<(string Lane, int Workers)> Lanes,
        IReadOnlyList<WarpTomoAppliedChange> History, DateTime Now);

    /// <summary>A page's key values in one line, for the rail; "" for Summary.</summary>
    public static string Summary(WarpTomoSetupPage page, WarpTomoSettings s, SummaryContext context)
    {
        string Join(params string[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
        switch (page)
        {
            case WarpTomoSetupPage.Input:
                return s.Input.MovieFolder.Length == 0 ? "no movie folder" : Join($".../{Leaf(s.Input.MovieFolder)}", s.Input.MoviePattern);
            case WarpTomoSetupPage.Microscope:
                var m = s.Microscope;
                return Join(m.PixelSizeAngstrom is { } pixel ? $"{N(pixel)} Å/px" + (m.BinnedPixelSizeAngstrom is { } binned && binned > pixel ? $" → {N(binned)}" : "") : "pixel size not set",
                    $"{N(m.DosePerTiltElectronsPerA2)} e⁻/Å²", m.CorrectGain ? "gain on" : null);
            case WarpTomoSetupPage.MotionAndCtf:
                var mc = s.MotionAndCtf;
                return Join(mc.ManualMotionGrid ? $"grid {mc.MotionGridX} × {mc.MotionGridY} × {mc.MotionGridTime}" : null, $"CTF {N(mc.CtfLowResolutionAngstrom)}–{N(mc.CtfHighResolutionAngstrom)} Å");
            case WarpTomoSetupPage.Completion:
                var c = s.Completion;
                return Join($"≥ {c.MinimumTilts} tilts", c.ExpectedTilts is { } expected ? $"{expected} expected" : null, $"quiet ≥ {N(c.QuietFloorMinutes)} min");
            case WarpTomoSetupPage.Import:
                var i = s.Import;
                return Join(i is { TomogramXPx: { } x, TomogramYPx: { } y, TomogramZPx: { } z } ? $"{x} × {y} × {z} unbinned px" : "tomogram size not set",
                    i.InvertTiltAngles ? "invert" : null, $"≤ {N(i.MaxTiltDegrees)}°");
            case WarpTomoSetupPage.Alignment:
                var a = s.Alignment;
                return Join(WarpTomoSetupCatalog.ChoiceLabel(a.Aligner), a.Aligner == WarpTomoAligner.EtomoPatchTracking ? $"{N(a.PatchSizeAngstrom)} Å" : null, $"{N(a.AlignmentPixelSizeAngstrom)} Å/px");
            case WarpTomoSetupPage.Checkpoint:
                var cp = s.Checkpoint; var status = context.Checkpoint;
                string axis = cp.TiltAxis == WarpTomoAxisSource.Known ? cp.KnownAxisDegrees is { } known ? $"{known:0.##}° known" : "axis not set"
                    : status.AxisDegrees is { } estimated ? $"{estimated:0.##}°" : $"axis from {Count(cp.SeriesForTiltAxis, "series", "series")}"
                        + (s.Alignment.Aligner is WarpTomoAligner.AreTomo2 or WarpTomoAligner.AreTomo3 && cp.AxisSearchPasses > 1 ? $" in {cp.AxisSearchPasses} passes" : "");
                string hand = cp.DefocusHandedness switch
                {
                    WarpTomoHandedness.Flipped => "flipped",
                    WarpTomoHandedness.NotFlipped => "not flipped",
                    _ => status.Flipped switch { true => "flipped", false => "not flipped", _ => $"handedness from {Count(cp.SeriesForHandedness, "series", "series")}" }
                };
                return Join(axis, hand);
            case WarpTomoSetupPage.MissAlignment:
                return s.MissAlignment.Enabled ? $"on · {s.MissAlignment.WarpGridX} × {s.MissAlignment.WarpGridY} warp grid" : "off";
            case WarpTomoSetupPage.SeriesCtf:
                var sc = s.SeriesCtf;
                return Join($"{N(sc.LowResolutionAngstrom)}–{N(sc.HighResolutionAngstrom)} Å", $"{N(sc.DefocusMinMicrometer)}–{N(sc.DefocusMaxMicrometer)} µm");
            case WarpTomoSetupPage.Reconstruction:
                return Join($"{N(s.Reconstruction.PixelSizeAngstrom)} Å/px", WarpTomoSession.ReconstructionVoxels(s) is { } v ? $"{v.X} × {v.Y} × {v.Z}" : null);
            case WarpTomoSetupPage.Denoising:
                var d = s.Denoising;
                return !d.Enabled ? "off" : Join(d.Base == WarpTomoDenoiserBase.ModelFile ? Leaf(d.ModelFile) is { Length: > 0 } model ? model : "no model file" : "pretrained",
                    $"first at {d.FirstTrainingAfterTomograms} tomograms");
            case WarpTomoSetupPage.TemplateMatching:
                var tm = s.TemplateMatching;
                return !tm.Enabled ? "off" : Join(TemplateText(tm, context.Template), WarpTomoSetupCatalog.Format(WarpTomoSetupCatalog.Field("TemplateMatching.SamplingHealpixOrder"), tm.SamplingHealpixOrder.ToString()));
            case WarpTomoSetupPage.ParticleExport:
                if (WarpTomoSession.StageOff(s, "export")) return s.TemplateMatching.Enabled ? "off" : "not run: template matching is off";
                var e = s.ParticleExport; bool tiltSeries = e.ParticleType == WarpTomoParticleType.TiltSeries;
                return Join(tiltSeries ? "tilt series" : "subtomograms", tiltSeries ? WarpTomoSetupCatalog.ChoiceLabel(e.StackFormat) : null, $"{N(e.OutputPixelSizeAngstrom)} Å/px",
                    e.OutputPixelSizeAngstrom > 0 ? $"{WarpTomoSession.ParticleExportSpec(s).BoxPx} px" : null);
            case WarpTomoSetupPage.Lanes:
                return string.Join(" · ", context.Lanes.Select(l => $"{l.Lane} {l.Workers}"));
            case WarpTomoSetupPage.History:
                return context.History.Count == 0 ? "none yet" : Join(Count(context.History.Count, "change"), $"latest {Refund.Jobs.LiveSession.SessionText.Age(context.Now - context.History[^1].At)}");
            default:
                return "";
        }
    }
    /// <summary>The template as the settings name it, with the prepared map's name once it is there.</summary>
    public static string TemplateText(WarpTomoTemplateMatching tm, WarpTomoTemplateStatus status) => tm.TemplateSource switch
    {
        WarpTomoTemplateSource.Emdb when tm.EmdbEntry is { } entry => Refund.Services.Emdb.Name(entry) + (status.Ready && status.Template?.Emdb?.Title is { Length: > 0 } title ? $" {title}" : ""),
        WarpTomoTemplateSource.File when tm.TemplatePath.Length > 0 => Leaf(tm.TemplatePath),
        WarpTomoTemplateSource.JobOutput when tm.TemplateJobId is { } job => WarpTomoSession.TemplateJobOutputName(job, tm.TemplatePort, tm.TemplateMapIndex),
        _ => "no template"
    };
    /// <summary>The score bounds particle export uses, as Setup shows them: applied, kept until they are applied again, or none yet.</summary>
    public static (string Label, string Text, bool Attention) Bounds(WarpTomoPickingStatus picking) =>
        picking.Applied is { } applied ? ("Applied", applied.Text, false)
        : picking.Kept is { } kept ? ("Kept, not applied", kept.Text, true)
        : ("None", "particle export waits until they are applied", true);


    /// <summary>How the rail and the pipeline map draw the checkpoint's phase.</summary>
    public static SetupCheckpointLook CheckpointLook(WarpTomoCheckpointStatus c) => c.Phase switch
    {
        WarpTomoCheckpointPhase.Manual => SetupCheckpointLook.Known,
        WarpTomoCheckpointPhase.Settled when c.HandednessStale => SetupCheckpointLook.Reestimating,
        WarpTomoCheckpointPhase.Settled => SetupCheckpointLook.Settled,
        WarpTomoCheckpointPhase.Failed => SetupCheckpointLook.Failed,
        WarpTomoCheckpointPhase.NeedsInput or WarpTomoCheckpointPhase.Estimating => SetupCheckpointLook.Attention,
        _ => SetupCheckpointLook.Collecting
    };
    /// <summary>
    /// The checkpoint's phase in words, as the header and the checkpoint page show it: while collecting, which estimate its
    /// members are aligned for, the tilt axis' searched alignments first.
    /// </summary>
    public static string PhaseText(WarpTomoCheckpointStatus c) => c.Phase switch
    {
        WarpTomoCheckpointPhase.Manual => "known from the settings",
        WarpTomoCheckpointPhase.Collecting => $"{(c.AxisDegrees != null ? "defocus handedness" : c.AxisPassCount > 1 ? $"tilt axis pass {c.AxisPass} of {c.AxisPassCount}" : "tilt axis")}: {c.Collected:N0} of {c.Needed:N0} aligned",
        WarpTomoCheckpointPhase.Estimating => "estimating",
        WarpTomoCheckpointPhase.Settled when c.HandednessStale => "defocus handedness re-estimating",
        WarpTomoCheckpointPhase.Settled => "settled",
        WarpTomoCheckpointPhase.NeedsInput => "needs a value",
        WarpTomoCheckpointPhase.Failed => "failed",
        _ => c.Phase.ToString().ToLowerInvariant()
    };
    public static string HandednessText(bool? flipped) => flipped switch { true => "flipped", false => "not flipped", _ => "undecided" };
    /// <summary>Re-estimate is offered without a draft, once the checkpoint has members and estimates something.</summary>
    public static bool CanReestimate(WarpTomoSetupStatus setup, WarpTomoCheckpointStatus c) =>
        setup.Draft == null && c.State.Members.Count > 0 && c.Phase != WarpTomoCheckpointPhase.Manual;
    public static bool ReestimatesCheckpoint(WarpTomoImpact impact) => impact.Checkpoint is WarpTomoCheckpointEffect.Restarts or WarpTomoCheckpointEffect.StartsEstimating
        or WarpTomoCheckpointEffect.HandednessReestimated;

}
