using System.Globalization;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.Warp;

namespace Refund.Jobs.Fs.Warp;

/// <summary>
/// What the movie session's Setup shows, from its published Setup and settings: the rail's entries, the changes bar's lines
/// and actions, and each page's key values. The rules themselves are the session's (validation, impact, start gate); this
/// only puts their results into words.
/// </summary>
public static class WarpSetupModel
{
    public static string Title(WarpSetupPage page) => page switch
    {
        WarpSetupPage.Microscope => "Microscope & camera",
        WarpSetupPage.Ctf => "CTF",
        WarpSetupPage.Picking => "Picking & extraction",
        WarpSetupPage.Workers => "Queue & workers",
        WarpSetupPage.History => "Applied changes",
        _ => page.ToString()
    };
    /// <summary>The session stages whose results a page decides.</summary>
    public static IReadOnlyList<string> Stages(WarpSetupPage page) => page switch
    {
        WarpSetupPage.Motion => ["motion"],
        WarpSetupPage.Junk => ["junk"],
        WarpSetupPage.Ctf => ["ctf"],
        WarpSetupPage.Denoising => ["denoise"],
        WarpSetupPage.Picking => ["pick", "extract"],
        _ => []
    };
    public static string StageName(string stage) => stage switch
    {
        "motion" => "Motion",
        "junk" => "Junk detection",
        "ctf" => "CTF",
        "denoise" => "Denoising",
        "pick" => "Picking",
        "extract" => "Extraction",
        _ => stage
    };
    public static readonly WarpSetupPage[] Pages = Enum.GetValues<WarpSetupPage>();
    /// <summary>Pages of the pipeline, drawn on the rail's line.</summary>
    public static bool OnTrack(WarpSetupPage page) => page is not (WarpSetupPage.Summary or WarpSetupPage.Workers or WarpSetupPage.History);
    /// <summary>Whether the stage a page decides is left out by the settings; the page shows its settings all the same.</summary>
    public static bool Off(WarpSettings s, WarpSetupPage page) => page switch
    {
        WarpSetupPage.Junk => !s.DetectJunk,
        WarpSetupPage.Denoising => !s.Denoise,
        WarpSetupPage.Picking => !s.PickingEnabled,
        _ => false
    };

    /// <summary>What keeps a session without a worker queue from starting.</summary>
    public const string NoQueue = "Select a queue in Queue & workers.";
    private static int Rank(SettingIssueKind kind) => kind switch { SettingIssueKind.Error => 0, SettingIssueKind.NeedsInput => 1, _ => 2 };

    /// <summary>
    /// The rail's entries for the settings being edited (<paramref name="s"/>: the draft, or the applied ones without one);
    /// <paramref name="queue"/> is whether a worker queue is chosen, the Queue &amp; workers page's own issue.
    /// </summary>
    public static IReadOnlyList<SetupRailEntry<WarpSetupPage>> Rail(WarpSettings s, WarpSetupStatus setup, Func<WarpSetupPage, string> summary, bool queue)
    {
        var changed = setup.Impact.Changes.GroupBy(c => WarpSetupCatalog.PageOf(c.Setting)).ToDictionary(g => g.Key, g => g.Count());
        var issues = setup.Issues.GroupBy(i => WarpSetupCatalog.PageOf(i.Setting)).ToDictionary(g => g.Key, g => g.OrderBy(i => Rank(i.Kind)).First());
        if (!queue) issues[WarpSetupPage.Workers] = new("Queue", SettingIssueKind.NeedsInput, NoQueue);
        var redo = setup.Impact.Redo.ToDictionary(r => r.Stage, r => r.Movies);
        return Pages.Select(page =>
        {
            int movies = Stages(page).Select(stage => redo.GetValueOrDefault(stage)).DefaultIfEmpty().Max();
            return new SetupRailEntry<WarpSetupPage>(page, Title(page), summary(page), changed.GetValueOrDefault(page), issues.GetValueOrDefault(page), Off(s, page),
                movies, movies > 0 ? $"Apply redoes {Count(movies, "movie")}" : null, OnTrack(page), page == WarpSetupPage.Workers);
        }).ToArray();
    }

    /// <summary>A setting as a message names it: "CTF · High-resolution limit".</summary>
    public static string SettingName(string setting) =>
        $"{Title(WarpSetupCatalog.PageOf(setting))} · {WarpSetupCatalog.Field(setting)?.Label ?? setting}";

    /// <summary>A changed setting as the bar lists it; a change of the folders is told folder by folder.</summary>
    public static SetupChangeLine Item(SettingChange change)
    {
        var field = WarpSetupCatalog.Field(change.Setting);
        if (change.Setting == "Folders") return new(change.Setting, SettingName(change.Setting), null, FoldersChange(change.Before, change.After));
        return new(change.Setting, SettingName(change.Setting), WarpSetupCatalog.Format(field, SettingJson.Text(change.Before)), WarpSetupCatalog.Format(field, SettingJson.Text(change.After)));
    }
    /// <summary>"folder 2 added (…/grid2 · *.eer); folder 1 gain reference gain_a.mrc → gain_b.mrc".</summary>
    public static string FoldersChange(string beforeJson, string afterJson)
    {
        var before = WarpSetupCatalog.Folders(beforeJson).ToDictionary(f => f.Number); var after = WarpSetupCatalog.Folders(afterJson);
        bool single = before.Count <= 1 && after.Count == 1;
        string Name(int n) => single ? "the movie folder" : $"folder {n}";
        var parts = new List<string>();
        foreach (var f in after)
        {
            if (!before.TryGetValue(f.Number, out var b)) { parts.Add($"{Name(f.Number)} added ({Join(Leaf(f.Path), f.Pattern)})"); continue; }
            if (f.Removed != b.Removed) { parts.Add(f.Removed ? $"{Name(f.Number)} removed" : $"{Name(f.Number)} watched again"); continue; }
            var changes = new List<string>();
            if (f.Path != b.Path) changes.Add($"{Leaf(b.Path, "none")} → {Leaf(f.Path, "none")}");
            if (f.Pattern != b.Pattern) changes.Add($"pattern {b.Pattern} → {f.Pattern}");
            if (f.Subfolders != b.Subfolders) changes.Add(f.Subfolders ? "with subfolders" : "without subfolders");
            if (f.GainPath != b.GainPath) changes.Add($"gain reference {Leaf(b.GainPath, "none")} → {Leaf(f.GainPath, "none")}");
            if (f.EpuMetadataPath != b.EpuMetadataPath) changes.Add($"EPU metadata {Leaf(b.EpuMetadataPath, "beside the movies")} → {Leaf(f.EpuMetadataPath, "beside the movies")}");
            if (changes.Count > 0) parts.Add($"{Name(f.Number)} {string.Join(", ", changes)}");
        }
        foreach (int gone in before.Keys.Where(n => after.All(f => f.Number != n))) parts.Add($"{Name(gone)} deleted");
        return parts.Count == 0 ? "unchanged" : string.Join("; ", parts);
    }

    /// <summary>The changes the bar lists, at most <paramref name="shown"/>, and the rest counted per page in pipeline order: "+ 3 more: CTF 2 · Picking & extraction 1".</summary>
    public static (IReadOnlyList<SetupChangeLine> Shown, string More) ChangeLines(IReadOnlyList<SettingChange> changes, int shown = 4)
    {
        var rest = changes.Skip(shown).ToArray();
        string more = rest.Length == 0 ? "" : $"+ {rest.Length} more: " + string.Join(" · ", rest.GroupBy(c => WarpSetupCatalog.PageOf(c.Setting)).OrderBy(g => g.Key)
            .Select(g => $"{Title(g.Key)} {g.Count()}"));
        return (changes.Take(shown).Select(Item).ToArray(), more);
    }

    public static string Count(int n, string one, string many = null) => $"{n:N0} {(n == 1 ? one : many ?? one + "s")}";
    private static string Capitalized(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// What applying does, one consequence per line: the movies whose results are replaced, from their first redone stage;
    /// the stages turned on, with the movies they run for; the folders looked in anew; the denoiser; the tasks left out.
    /// </summary>
    public static IReadOnlyList<string> ImpactLines(WarpImpact impact, int folders)
    {
        var parts = new List<string>();
        if (impact.RedoneMovies > 0) parts.Add($"redoes {Count(impact.RedoneMovies, "movie")} from {StageName(impact.Redo[0].Stage)}");
        foreach (var start in impact.Starts) parts.Add($"runs {StageName(start.Stage)} for {Count(start.Movies, "movie")}");
        foreach (int folder in impact.Listed) parts.Add($"looks for movies in {(folders <= 1 ? "the movie folder" : $"folder {folder}")} anew");
        if (impact.RetrainsDenoiser) parts.Add("the denoiser trains anew");
        if (impact.DiscardedTasks > 0) parts.Add($"discards {Count(impact.DiscardedTasks, "task")} in flight");
        if (parts.Count == 0) parts.Add("redoes nothing");
        return parts.Select(Capitalized).ToArray();
    }
    /// <summary>The Apply button of an Apply the session asks about first (<see cref="WarpImpact.AsksFirst"/>); "Apply" otherwise.</summary>
    public static string ApplyLabel(WarpImpact impact) => impact.RetrainsDenoiser ? "Apply and retrain"
        : impact.RedoneMovies > 0 ? $"Apply and redo {Count(impact.RedoneMovies, "movie")}" : "Apply";
    /// <summary>What applying does: <see cref="ImpactLines"/>, and the details, the movies each stage redoes or starts for, the denoiser and the tasks.</summary>
    public static SetupImpactView ImpactView(WarpImpact impact, int folders)
    {
        var tables = new List<SetupImpactTable>();
        if (impact.Redo.Count > 0) tables.Add(new(["Redoes", "Movies"], impact.Redo.Select(r => (IReadOnlyList<string>)[StageName(r.Stage), r.Movies.ToString("N0")]).ToArray()));
        if (impact.Starts.Count > 0) tables.Add(new(["Starts", "Movies"], impact.Starts.Select(r => (IReadOnlyList<string>)[StageName(r.Stage), r.Movies.ToString("N0")]).ToArray()));
        var facts = new List<KeyValuePair<string, string>>();
        if (impact.RetrainsDenoiser) facts.Add(new("Denoiser", "trains anew; until then, denoising and what follows it wait"));
        if (impact.DiscardedTasks > 0) facts.Add(new("Tasks", $"{impact.DiscardedTasks:N0} in flight: waiting ones are taken back, running ones finish and are redone"));
        return new(ImpactLines(impact, folders), tables, facts);
    }

    /// <summary>A conflict as the bar shows it: the draft's value and the applied one, formatted, who applied it and at what time.</summary>
    public static SetupConflictLine Conflict(DraftConflict c)
    {
        var field = WarpSetupCatalog.Field(c.Setting);
        string Value(string json) => c.Setting == "Folders" ? Count(WarpSetupCatalog.Folders(json).Count, "folder") : WarpSetupCatalog.Format(field, json);
        return new(c.Setting, SettingName(c.Setting), Value(c.Mine), Value(c.Applied), c.By, $"at {c.At.ToLocalTime():HH:mm}");
    }
    /// <summary>Why Apply was refused: the draft changed since the impact the user saw.</summary>
    public static string DraftChangedText(DraftChangedException changed)
    {
        var parts = new List<string>();
        if (changed.Settings.Count > 0) parts.Add(string.Join(", ", changed.Settings.Select(SettingName)) + (changed.Settings.Count == 1 ? " was" : " were") + " edited");
        if (changed.AppliedBy != null) parts.Add(changed.AppliedBy.Length > 0 ? $"{changed.AppliedBy} applied settings" : "settings were applied");
        return $"Not applied: {(parts.Count == 0 ? "the changes were edited" : string.Join(" and ", parts))} meanwhile. Review what applying does now and apply again.";
    }

    /// <summary>
    /// The changes bar. With a draft: Apply (or "Apply and start" for a session the start gate lets start with it),
    /// refused while it has conflicts or is invalid; an Apply that redoes results or drops the denoiser asks first. Without
    /// one, while stopped: Start. <paramref name="startBlocked"/> is what keeps processing from starting; null while it can.
    /// </summary>
    public static SetupBarView Bar(WarpSetupStatus setup, int folders, bool executionActive, string startBlocked)
    {
        var last = setup.History.LastOrDefault();
        if (setup.Draft == null)
            return new(false, setup.DraftVersion, [], 0, "", [], "", "", SetupImpactView.None, [], executionActive ? null : new(setup.Start.Label, startBlocked), false, null,
                last?.At, last?.By, setup.History.Count > 0);
        var impact = setup.Impact;
        var (items, more) = ChangeLines(impact.Changes);
        string refused = setup.Conflicts.Count > 0 ? (setup.Conflicts.Count == 1 ? "1 conflict blocks Apply" : $"{setup.Conflicts.Count:N0} conflicts block Apply")
            : setup.DraftProblem is { Length: > 0 } problem ? problem : null;
        bool start = !executionActive && setup.Start.AppliesDraft;
        var primary = start ? new SetupBarAction(setup.Start.Label, refused ?? startBlocked) : new SetupBarAction(ApplyLabel(impact), refused);
        return new(true, setup.DraftVersion, items, impact.Changes.Count, more, setup.Conflicts.Select(Conflict).ToArray(), setup.DraftProblem, "",
            ImpactView(impact, folders), [], primary, impact.AsksFirst, null, last?.At, last?.By, setup.History.Count > 0);
    }

    private static string N(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
    private static string Join(params string[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));
    /// <summary>A path by its last part: ".../grid2"; <paramref name="none"/> for no path.</summary>
    public static string Leaf(string path, string none = "")
    {
        if (string.IsNullOrWhiteSpace(path)) return none;
        string name = Path.GetFileName(path.TrimEnd('/', '\\'));
        return name.Length == 0 ? path : $".../{name}";
    }

    /// <summary>What a page's key values show in the rail, beside the settings.</summary>
    /// <param name="queue">The worker queue's name, or null with none chosen.</param>
    public sealed record SummaryContext(string Queue, int Workers, IReadOnlyList<WarpAppliedChange> History, DateTime Now);

    /// <summary>A page's key values in one line, for the rail; "" for Summary.</summary>
    public static string Summary(WarpSetupPage page, WarpSettings s, SummaryContext context)
    {
        switch (page)
        {
            case WarpSetupPage.Input:
                var watched = s.Folders.Where(f => !f.Removed).ToArray();
                return watched.Length switch
                {
                    0 => "no movie folder",
                    1 => watched[0].Path.Length == 0 ? "no movie folder" : Join(Leaf(watched[0].Path), watched[0].Pattern, s.CorrectGain ? "gain on" : null),
                    _ => Join(Count(watched.Length, "folder"), s.CorrectGain ? "gain on" : null)
                };
            case WarpSetupPage.Microscope:
                return Join(s.Preset, $"{N(s.Pixel)} Å/px" + (s.TargetPixelSize > s.Pixel ? $" → {N(s.TargetPixelSize)}" : ""), $"{s.Voltage} kV", $"{N(s.TotalDose)} e⁻/Å²");
            case WarpSetupPage.Motion:
                return Join(s.MotionGridAuto ? "automatic grid" : $"grid {s.MotionGrid} × {s.MotionGridY} × {s.MotionGridZ}", $"{N(s.MotionMin)}–{N(s.MotionMax)} Å");
            case WarpSetupPage.Junk:
                return s.DetectJunk ? "on" : "off";
            case WarpSetupPage.Ctf:
                return Join($"{N(s.CtfMin)}–{N(s.CtfMax)} Å", $"{N(s.DefocusMin)}–{N(s.DefocusMax)} µm", s.FitPhase ? "phase plate" : null);
            case WarpSetupPage.Denoising:
                return !s.Denoise ? "off" : Join(s.PretrainedDenoiser ? "pretrained" : Leaf(s.DenoiserStart, "from scratch"), $"trains on {Count(s.TrainCount, "movie")}");
            case WarpSetupPage.Picking:
                return !s.PickingEnabled ? "off" : Join(WarpSessionText.PickingTemplate(s),
                    $"box {s.Box} px" + (s.RescaleParticles ? $" → {s.RescaledBox}" : ""));
            case WarpSetupPage.Workers:
                return context.Queue == null ? "no queue" : Join(context.Queue, Count(context.Workers, "worker"));
            case WarpSetupPage.History:
                return context.History.Count == 0 ? "none yet" : Join(Count(context.History.Count, "change"), $"latest {SessionText.Age(context.Now - context.History[^1].At)}");
            default:
                return "";
        }
    }
}
