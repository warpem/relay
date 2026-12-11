using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using System.Text.Json.Serialization;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using static Refund.Jobs.Ts.WarpTomo.WarpTomoSetupModel;

namespace Refund.Tests.WarpTomo;

/// <summary>Setup's catalog, its rail and changes bar as Tomo puts them into words, and both as the shared components render them.</summary>
public sealed class WarpTomoSetupModelTests
{
    static readonly WarpTomoSettings Base = new()
    {
        Input = new() { MovieFolder = "/frames", MoviePattern = "*.tif" },
        Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m },
        MotionAndCtf = new() { CtfHighResolutionAngstrom = 5 },
        Import = new() { TomogramXPx = 4000, TomogramYPx = 4000, TomogramZPx = 1500 },
        Denoising = new() { Enabled = false },
        TemplateMatching = new() { Enabled = true, TemplateSource = WarpTomoTemplateSource.Emdb, EmdbEntry = 1234, DiameterAngstrom = 300 }
    };

    static WarpTomoImpact Impact(IReadOnlyList<WarpTomoStageImpact> redo = null, IReadOnlyList<SettingChange> changes = null, IReadOnlyList<WarpTomoDiscard> discards = null,
        int series = 0, int exported = 0, int tilts = 0, WarpTomoCheckpointEffect checkpoint = WarpTomoCheckpointEffect.None, bool keepsBounds = false,
        bool retrains = false, bool asks = false) =>
        new(changes ?? [new("ParticleExport.BoxPx", "240", "256")], redo ?? [], discards ?? [], series, exported, tilts, 0, 0, checkpoint, keepsBounds, retrains, asks);

    static WarpTomoSetupStatus Setup(WarpTomoImpact impact, WarpTomoSettings draft = null, string problem = "", string refusal = "", string startLabel = StartGate.StartProcessing,
        IReadOnlyList<SettingIssue> issues = null, IReadOnlyList<DraftConflict> conflicts = null, IReadOnlyList<string> refused = null) =>
        new(draft, 1, conflicts ?? [], problem, refusal, refused ?? [], impact, issues ?? [], [], new(true, startLabel, ""));
    static readonly WarpTomoCheckpointStatus Collecting = WarpTomoCheckpointStatus.Unknown;

    // Every setting is on exactly one page. Each is set by its path to a value other than its default without touching the
    // original or another setting, reads back, survives its JSON and is formatted.
    [Fact]
    public void TheCatalogHoldsEverySettingOnceAndEachRoundTripsByItsPath()
    {
        var leaves = typeof(WarpTomoSettings).GetProperties().SelectMany(section => section.PropertyType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() == null).Select(p => $"{section.Name}.{p.Name}")).Order().ToArray();
        Assert.Equal(leaves, WarpTomoSetupCatalog.Fields.Select(f => f.Setting).Order());
        Assert.All(WarpTomoSetupCatalog.Fields, f => Assert.Equal(f.Page, WarpTomoSetupCatalog.PageOf(f.Setting)));

        foreach (var field in WarpTomoSetupCatalog.Fields)
        {
            object before = SettingPaths<WarpTomoSettings>.Get(Base, field.Setting), value = Other(SettingPaths<WarpTomoSettings>.TypeOf(field.Setting), before);
            var changed = SettingPaths<WarpTomoSettings>.Set(Base, field.Setting, value);
            Assert.Equal(value, SettingPaths<WarpTomoSettings>.Get(changed, field.Setting));
            Assert.Equal(before, SettingPaths<WarpTomoSettings>.Get(Base, field.Setting));
            Assert.Equal([field.Setting], SettingPaths<WarpTomoSettings>.Changes(Base, changed).Select(c => c.Setting));
            string json = SettingPaths<WarpTomoSettings>.Json(changed, field.Setting);
            Assert.Equal(json, SettingPaths<WarpTomoSettings>.Json(field.Setting, SettingPaths<WarpTomoSettings>.FromJson(field.Setting, json)));
            Assert.NotEqual(SettingPaths<WarpTomoSettings>.Json(Base, field.Setting), json);
            Assert.False(string.IsNullOrWhiteSpace(WarpTomoSetupCatalog.Format(field, SettingJson.Text(json))), field.Setting);
        }
    }
    /// <summary>A value of <paramref name="type"/> other than <paramref name="value"/>.</summary>
    static object Other(Type type, object value)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum) return Enum.GetValues(t).Cast<object>().First(v => !v.Equals(value));
        return value switch
        {
            bool b => !b,
            int i => i + 1,
            decimal d => d + 1,
            double x => x + 1,
            string text => text + "x",
            string[] list => (string[])[.. list, "x"],
            null when t == typeof(int) => 3,
            null when t == typeof(decimal) => 3m,
            null when t == typeof(double) => 3.0,
            null when t == typeof(string) => "x",
            null when t == typeof(string[]) => new[] { "x" },
            _ => throw new NotSupportedException($"No other value of {type.Name}")
        };
    }

    // Without the Live queue's cluster queue, Queues & workers needs input and says what keeps processing from starting.
    [Fact]
    public void QueuesAndWorkersNeedTheLiveQueue()
    {
        var setup = Setup(Impact([], []), Base);
        Assert.Null(Rail(Base, setup, Collecting, _ => "", LanesIssue(true)).Single(e => e.Page == WarpTomoSetupPage.Lanes).Issue);
        var issue = Rail(Base, setup, Collecting, _ => "", LanesIssue(false)).Single(e => e.Page == WarpTomoSetupPage.Lanes).Issue;
        Assert.Equal((SettingIssueKind.NeedsInput, NoLiveQueue), (issue.Kind, issue.Message));
    }

    // Only AreTomo reads the expected sample thickness and the local patches; Etomo's settings leave them out.
    [Theory]
    [InlineData(WarpTomoAligner.EtomoPatchTracking, false)]
    [InlineData(WarpTomoAligner.EtomoFiducials, false)]
    [InlineData(WarpTomoAligner.AreTomo2, true)]
    [InlineData(WarpTomoAligner.AreTomo3, true)]
    public void AreTomoSettingsShowOnlyForAreTomo(WarpTomoAligner aligner, bool shown)
    {
        var s = Base with { Alignment = Base.Alignment with { Aligner = aligner } };
        foreach (string setting in new[] { "Alignment.ExpectedThicknessAngstrom", "Alignment.LocalPatchesX", "Alignment.LocalPatchesY", "Checkpoint.AxisSearchPasses" })
            Assert.Equal(shown, WarpTomoSetupCatalog.Field(setting).ShownFor(s));
    }

    // A page's entry counts its changed settings, shows its worst issue, is off with its stage, and counts what its step
    // redoes. The stages' pages sit on the line, Denoising on a branch off Reconstruction; the checkpoint is drawn by its
    // phase and marked when applying estimates it anew.
    [Fact]
    public void RailEntriesMarkChangesIssuesStagesOffAndRedoneResults()
    {
        var s = Base with { TemplateMatching = Base.TemplateMatching with { Enabled = false } };
        var impact = Impact(
            [new("tilts", true, "Live", 40), new("ctf", false, "Heavy", 6), new("reconstruct", false, "Heavy", 6), new("stack", false, "Heavy", 2)],
            [new("SeriesCtf.HighResolutionAngstrom", "7", "5"), new("SeriesCtf.LowResolutionAngstrom", "40", "30"), new("MotionAndCtf.CtfHighResolutionAngstrom", "5", "4")],
            series: 6, tilts: 40);
        var setup = Setup(impact, s, issues: [new("ParticleExport.BoxPx", SettingIssueKind.Note, "slow", false), new("ParticleExport.BoxPx", SettingIssueKind.Error, "odd"),
            new("Input.MovieFolder", SettingIssueKind.NeedsInput, "missing")]);
        var rail = Rail(s, setup, Collecting, _ => "").ToDictionary(e => e.Page);

        Assert.Equal(Pages, rail.Keys);
        Assert.Equal(2, rail[WarpTomoSetupPage.SeriesCtf].Changed);
        Assert.Equal(1, rail[WarpTomoSetupPage.MotionAndCtf].Changed);
        Assert.Equal(0, rail[WarpTomoSetupPage.Import].Changed);
        Assert.Equal(SettingIssueKind.Error, rail[WarpTomoSetupPage.ParticleExport].Issue.Kind);
        Assert.Equal(SettingIssueKind.NeedsInput, rail[WarpTomoSetupPage.Input].Issue.Kind);
        Assert.Null(rail[WarpTomoSetupPage.Microscope].Issue);
        Assert.True(rail[WarpTomoSetupPage.TemplateMatching].Off);
        Assert.True(rail[WarpTomoSetupPage.ParticleExport].Off);
        Assert.False(rail[WarpTomoSetupPage.Reconstruction].Off);
        Assert.Equal((40, "Apply redoes 40 tilts"), (rail[WarpTomoSetupPage.MotionAndCtf].Redo, rail[WarpTomoSetupPage.MotionAndCtf].RedoText));
        Assert.Equal((6, "Apply redoes 6 series"), (rail[WarpTomoSetupPage.SeriesCtf].Redo, rail[WarpTomoSetupPage.SeriesCtf].RedoText));
        Assert.Equal(2, rail[WarpTomoSetupPage.Alignment].Redo);
        Assert.Equal((0, null), (rail[WarpTomoSetupPage.Denoising].Redo, rail[WarpTomoSetupPage.Denoising].RedoText));
        Assert.Equal([WarpTomoSetupPage.Summary, WarpTomoSetupPage.Lanes, WarpTomoSetupPage.History], rail.Values.Where(e => !e.Track).Select(e => e.Page));
        Assert.Equal([WarpTomoSetupPage.Lanes], rail.Values.Where(e => e.DividerBefore).Select(e => e.Page));
        Assert.Equal([WarpTomoSetupPage.Denoising], rail.Values.Where(e => e.Branch).Select(e => e.Page));
        Assert.Equal(("Completion criteria", "Queues & workers"), (Title(WarpTomoSetupPage.Completion), Title(WarpTomoSetupPage.Lanes)));
        Assert.Equal([WarpTomoSetupPage.Checkpoint], rail.Values.Where(e => e.Checkpoint != null).Select(e => e.Page));
        Assert.Equal(new SetupRailCheckpoint(SetupCheckpointLook.Collecting, false), rail[WarpTomoSetupPage.Checkpoint].Checkpoint);

        var settled = Collecting with { Phase = WarpTomoCheckpointPhase.Settled };
        var restarts = Setup(Impact([new("stack", false, "", 2)], series: 2, checkpoint: WarpTomoCheckpointEffect.Restarts), s);
        Assert.Equal(new SetupRailCheckpoint(SetupCheckpointLook.Settled, true),
            Rail(s, restarts, settled, _ => "").Single(e => e.Page == WarpTomoSetupPage.Checkpoint).Checkpoint);
        Assert.Equal(SetupCheckpointLook.Reestimating, CheckpointLook(settled with { HandednessStale = true }));
        Assert.Equal(SetupCheckpointLook.Known, CheckpointLook(Collecting with { Phase = WarpTomoCheckpointPhase.Manual }));
    }

    // The bar lists four changes with their units and counts the rest per page in pipeline order.
    [Fact]
    public void TheBarListsFourChangesAndCountsTheRestPerPage()
    {
        SettingChange[] changes =
        [
            new("ParticleExport.BoxPx", "240", "256"), new("SeriesCtf.HighResolutionAngstrom", "7", "5"), new("Denoising.Enabled", "false", "true"),
            new("Input.MovieFolder", "\"/data/a/frames\"", "\"/data/b/frames\""), new("SeriesCtf.LowResolutionAngstrom", "40", "30"), new("Import.TomogramZPx", "1500", "1800"),
            new("ParticleExport.MaxTilts", "null", "30")
        ];
        var (shown, more) = ChangeLines(changes, refused: ["SeriesCtf.HighResolutionAngstrom"]);
        Assert.Equal(4, shown.Count);
        Assert.Equal("Particle export · Box size 240 px → 256 px", shown[0].ToString());
        Assert.Equal("TS CTF · High-resolution limit 7 Å → 5 Å", shown[1].ToString());
        Assert.Equal(("off", "on"), (shown[2].Before, shown[2].After));
        Assert.Equal(("frames", "frames"), (shown[3].Before, shown[3].After));
        // A change that cannot apply while processing runs says so.
        Assert.Equal([null, "needs a stop", null, null], shown.Select(i => i.Tag));
        Assert.Equal("+ 3 more: Import 1 · TS CTF 1 · Particle export 1", more);
        Assert.Equal("", ChangeLines(changes[..4]).More);
    }

    // One sentence, or one line per consequence, says what applying does: tilts, series from their first step with
    // queues, stages turned on, the checkpoint, bounds and discards.
    [Fact]
    public void TheImpactSentenceNamesWhatApplyingRedoesAndDiscards()
    {
        Assert.Equal("Redoes nothing", ImpactSentence(Impact()));
        Assert.Equal("Exports 12 series anew", ImpactSentence(Impact([new("export", false, "Heavy", 12)], exported: 12)));
        // A result replaced on some series and exports made anew on more name the replaced ones.
        Assert.Equal("Redoes 6 series from TS CTF on Heavy",
            ImpactSentence(Impact([new("ctf", false, "Heavy", 6), new("export", false, "Heavy", 12)], series: 6, exported: 12)));
        Assert.Equal("Redoes Motion & CTF of 40 tilts · redoes 6 series from TS CTF on Heavy · discards 3 running tasks",
            ImpactSentence(Impact([new("tilts", true, "Live", 40), new("ctf", false, "Heavy", 6), new("reconstruct", false, "Heavy", 6)],
                discards: [new("CTF", false, "Heavy", 2), new("motion → average → CTF", true, "Live", 1)], series: 6, tilts: 40)));
        Assert.Equal("Redoes 1 series from Alignment · the tilt axis and defocus handedness are estimated anew; series wait after their stack meanwhile",
            ImpactSentence(Impact([new("stack", false, "", 1)], series: 1, checkpoint: WarpTomoCheckpointEffect.Restarts)));
        Assert.StartsWith("Score bounds kept, not applied", ImpactSentence(Impact(keepsBounds: true)));
        Assert.Equal("Runs Template matching for 13 series on Heavy", ImpactSentence(Impact() with { Starts = [new("match", false, "Heavy", 13)] }));
        Assert.Equal(["Redoes nothing"], ImpactLines(Impact()));
        Assert.Equal(["Redoes Motion & CTF of 40 tilts", "Redoes 6 series from TS CTF on Heavy", "Discards 3 running tasks"],
            ImpactLines(Impact([new("tilts", true, "Live", 40), new("ctf", false, "Heavy", 6), new("reconstruct", false, "Heavy", 6)],
                discards: [new("CTF", false, "Heavy", 2), new("motion → average → CTF", true, "Live", 1)], series: 6, tilts: 40)));
    }

    // Apply is "Apply" when it applies at once; one the session asks about first names its most consequential outcome: the
    // checkpoint, the denoiser, the series whose results are replaced (not those only exported anew), or the tilts.
    [Fact]
    public void ApplyNamesWhatTheSessionAsksAbout()
    {
        Assert.Equal("Apply", ApplyLabel(Impact()));
        Assert.Equal("Apply", ApplyLabel(Impact([new("export", false, "Heavy", 12)], exported: 12)));
        Assert.Equal("Apply and redo 6 series", ApplyLabel(Impact([new("ctf", false, "Heavy", 6), new("export", false, "Heavy", 12)], series: 6, exported: 12, asks: true)));
        Assert.Equal("Apply and redo 1 series", ApplyLabel(Impact([new("reconstruct", false, "Heavy", 1)], series: 1, asks: true)));
        Assert.Equal("Apply and redo 40 tilts", ApplyLabel(Impact([new("tilts", true, "Live", 40)], tilts: 40, asks: true)));
        Assert.Equal("Apply and retrain", ApplyLabel(Impact([new("denoise", false, "Denoiser", 4)], series: 4, retrains: true, asks: true)));
        Assert.Equal("Apply and re-estimate the axis & handedness", ApplyLabel(Impact([new("stack", false, "", 2)], series: 2, checkpoint: WarpTomoCheckpointEffect.Restarts, asks: true)));
        Assert.Equal("Apply and re-estimate the defocus handedness",
            ApplyLabel(Impact([new("ctf", false, "Heavy", 2)], series: 2, checkpoint: WarpTomoCheckpointEffect.HandednessReestimated, asks: true)));
        Assert.Equal("Re-estimate the defocus handedness", ReestimateLabel(Impact(checkpoint: WarpTomoCheckpointEffect.HandednessReestimated)));
        Assert.Equal("Re-estimate the axis & handedness", ReestimateLabel(Impact(checkpoint: WarpTomoCheckpointEffect.Restarts)));
    }

    // A conflict reads with both values formatted and who applied the other one; it blocks Apply. A refused Apply says
    // what changed since the impact the user saw.
    [Fact]
    public void ConflictsAndRefusedAppliesSayWhatChanged()
    {
        var at = new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Utc);
        var conflict = new DraftConflict("ParticleExport.BoxPx", "256", "200", "ana", at);
        var line = Conflict(conflict);
        Assert.Equal(("Particle export · Box size", "256 px", "200 px", "ana", $"at {at.ToLocalTime():HH:mm}"), (line.Name, line.Mine, line.Applied, line.By, line.At));
        var bar = Bar(Setup(Impact(), Base, conflicts: [conflict]), true, null);
        Assert.Equal("1 conflict blocks Apply", bar.Primary.Blocked);
        Assert.Equal(line, Assert.Single(bar.Conflicts));
        Assert.Equal("2 conflicts block Apply", Bar(Setup(Impact(), Base, conflicts: [conflict, conflict with { Setting = "SeriesCtf.HighResolutionAngstrom" }]), true, null).Primary.Blocked);

        Assert.Equal("Not applied: Particle export · Box size was edited and ana applied settings meanwhile. Review what applying does now and apply again.",
            DraftChangedText(new(["ParticleExport.BoxPx"], "ana")));
        Assert.Equal("Not applied: settings were applied meanwhile. Review what applying does now and apply again.", DraftChangedText(new([], "")));
    }

    // The primary action: none while running without a draft; Start while stopped; Apply (refused while the draft is invalid
    // or needs a stop) with one, asking first where the session does; "Apply and start" when the start gate applies the
    // draft. Only a start lists the settings it leaves waiting.
    [Fact]
    public void ThePrimaryActionFollowsTheDraftTheGateAndTheRefusals()
    {
        var waiting = new SettingIssue("Import.TomogramZPx", SettingIssueKind.NeedsInput, "Series wait for the tomogram size.", false);
        var clean = Setup(WarpTomoImpact.None, issues: [waiting]);
        Assert.Null(Bar(clean, executionActive: true, null).Primary);
        Assert.Empty(Bar(clean, executionActive: true, null).Waits);
        Assert.Equal(new SetupBarAction(StartGate.StartProcessing, null), Bar(clean, false, null).Primary);
        Assert.Equal([waiting.Message], Bar(clean, false, null).Waits);
        Assert.Equal(new SetupBarAction(StartGate.StartProcessing, "Select a queue."), Bar(clean, false, "Select a queue.").Primary);

        var exports = Impact([new("export", false, "Heavy", 12)], series: 12);
        Assert.Equal((new SetupBarAction("Apply", null), false), (Bar(Setup(exports, Base), true, null).Primary, Bar(Setup(exports, Base), true, null).Confirm));
        Assert.Equal(new SetupBarAction("Apply", "The box must be even."), Bar(Setup(exports, Base, problem: "The box must be even."), true, null).Primary);
        var refused = Bar(Setup(exports, Base, refusal: "Stop processing first."), true, null);
        Assert.Equal(("Stop processing first.", "Stop processing first."), (refused.Primary.Blocked, refused.Refusal));
        // A problem wins over a refusal.
        Assert.Equal("Invalid.", Bar(Setup(exports, Base, problem: "Invalid.", refusal: "Stop processing first."), true, null).Primary.Blocked);
        var redoes = Bar(Setup(Impact([new("ctf", false, "Heavy", 6)], series: 6, asks: true), Base, issues: [waiting]), true, null);
        Assert.Equal((new SetupBarAction("Apply and redo 6 series", null), true), (redoes.Primary, redoes.Confirm));
        Assert.Empty(redoes.Waits);

        var fresh = Setup(Impact(), Base, startLabel: StartGate.ApplyAndStart, issues: [waiting]);
        Assert.Equal(new SetupBarAction("Apply and start", null), Bar(fresh, false, null).Primary);
        Assert.Equal([waiting.Message], Bar(fresh, false, null).Waits);
        Assert.Equal("Select a queue.", Bar(fresh, false, "Select a queue.").Primary.Blocked);
        Assert.Equal("Apply", Bar(fresh, true, null).Primary.Label);
        Assert.Equal("Apply", Bar(Setup(Impact(), Base), false, null).Primary.Label);
    }

    // Apply with a re-estimate is offered beside Apply only with a draft whose checkpoint effect offers it, refused like
    // Apply; it names the defocus handedness alone when the tilt axis is known.
    [Fact]
    public void ReestimateIsOfferedWhereTheDraftOffersIt()
    {
        var offers = Impact(checkpoint: WarpTomoCheckpointEffect.OffersReestimate);
        Assert.Null(Bar(Setup(Impact(), Base), true, null).Alternative);
        Assert.Null(Bar(Setup(offers), true, null).Alternative);
        Assert.Equal(new SetupBarAction("Apply and re-estimate the axis & handedness", null), Bar(Setup(offers, Base), true, null).Alternative);
        var knownAxis = Base with { Checkpoint = Base.Checkpoint with { TiltAxis = WarpTomoAxisSource.Known } };
        Assert.Equal("Apply and re-estimate the defocus handedness", Bar(Setup(offers, knownAxis), true, null).Alternative.Label);
        Assert.Equal("Stop processing first.", Bar(Setup(offers, Base, refusal: "Stop processing first."), true, null).Alternative.Blocked);
    }

    // The details list each redone step with its queue and how many tilts or series, and each discarded task with its
    // queue; the series exported anew besides those redone are a fact of their own.
    [Fact]
    public void TheDetailsListRedoneStepsAndDiscardedTasksWithTheirQueues()
    {
        var impact = Impact([new("ctf", false, "Heavy", 6), new("tilts", true, "Live", 40), new("export", false, "Heavy", 12)],
            discards: [new("CTF", false, "Heavy", 2)], series: 6, exported: 12, tilts: 40);
        var view = ImpactView(impact);
        Assert.Equal(ImpactLines(impact), view.Consequences);
        static string Row(IReadOnlyList<string> cells) => string.Join(" | ", cells);
        var (redo, discard) = (view.Tables[0], view.Tables[1]);
        Assert.Equal(("Redoes | Queue | Results", 2), (Row(redo.Heads), redo.Labels));
        Assert.Equal(["Motion & CTF | Live | 40 tilts", "TS CTF | Heavy | 6 series", "Particle export | Heavy | 12 series"], redo.Rows.Select(Row));
        Assert.Equal(("Discards | Queue | Tasks", 2), (Row(discard.Heads), discard.Labels));
        Assert.Equal(["CTF | Heavy | 2"], discard.Rows.Select(Row));
        Assert.Equal([new KeyValuePair<string, string>("Exports anew", "12 series")], view.Facts);
        Assert.False(ImpactView(Impact()).HasDetails);
    }

    // The rail as the shared component draws it: the line runs from Input to Particle export; at Reconstruction it splits
    // off to Denoising's node beside it and carries on to Template matching; the checkpoint is a diamond.
    [Fact]
    public async Task TheRailDrawsDenoisingAsABranchAndTheCheckpointAsADiamond()
    {
        var impact = Impact([new("denoise", false, "Denoiser", 3), new("stack", false, "", 2)], series: 3, checkpoint: WarpTomoCheckpointEffect.Restarts);
        var s = Base with { Denoising = Base.Denoising with { Enabled = true } };
        var rail = Rail(s, Setup(impact, s), Collecting with { Phase = WarpTomoCheckpointPhase.Settled }, _ => "");
        string html = await Render<SetupRail<WarpTomoSetupPage>>(new() { ["Entries"] = rail, ["Selected"] = WarpTomoSetupPage.Summary });
        string Gutter(WarpTomoSetupPage page) => Regex.Match(html, $"id=\"rail-{page}\".*?<span class=\"gutter\"[^>]*>(.*?)</span>", RegexOptions.Singleline).Groups[1].Value;

        Assert.Contains("class=\"setup-rail branched\"", html);
        Assert.Matches("class=\"seg redo split\"", Gutter(WarpTomoSetupPage.Reconstruction));
        Assert.Matches("class=\"seg below\"", Gutter(WarpTomoSetupPage.Reconstruction));
        Assert.Matches("(?s)class=\"seg redo side above\".*class=\"node plain side\"", Gutter(WarpTomoSetupPage.Denoising));
        Assert.Matches("class=\"seg full\"", Gutter(WarpTomoSetupPage.Denoising));
        Assert.Matches("class=\"diamond settled anew\"", Gutter(WarpTomoSetupPage.Checkpoint));
        Assert.DoesNotContain("above", Gutter(WarpTomoSetupPage.Input));
        Assert.DoesNotContain("below", Gutter(WarpTomoSetupPage.ParticleExport));
        Assert.Equal("", Gutter(WarpTomoSetupPage.Lanes).Trim());
        Assert.Matches("title=\"Apply redoes 3 series\"[^>]*>↻ 3</span>", html);
    }

    // The bar as the shared component draws it for a Tomo draft: Apply named by what it redoes, Apply with a re-estimate
    // beside it, what applying does line by line, and the change that needs a stop.
    [Fact]
    public async Task TheBarShowsTomoConsequencesAndTheReestimate()
    {
        var impact = Impact([new("ctf", false, "Heavy", 6)], [new("SeriesCtf.HighResolutionAngstrom", "7", "5"), new("Import.TomogramZPx", "1500", "1800")],
            series: 6, checkpoint: WarpTomoCheckpointEffect.OffersReestimate, asks: true);
        var bar = Bar(Setup(impact, Base, refused: ["Import.TomogramZPx"]), true, null);
        string html = await Render<SetupChangesBar>(new() { ["View"] = bar });

        Assert.Contains("2 unapplied changes", html);
        Assert.Matches("id=\"setup-apply-alternative\"[^>]*>\\s*Apply and re-estimate the axis &amp; handedness\\s*<", html);
        Assert.Matches("id=\"setup-apply\"[^>]*>\\s*Apply and redo 6 series\\s*<", html);
        var lines = Regex.Matches(Regex.Match(html, "id=\"changes-impact\"[^>]*>(.*?)</ul>", RegexOptions.Singleline).Groups[1].Value, "<li[^>]*>(.*?)</li>").Select(m => m.Groups[1].Value);
        Assert.Equal(["Redoes 6 series from TS CTF on Heavy", "The checkpoint&#x27;s estimates are kept, but a member&#x27;s alignment is redone"], lines);
        Assert.Matches("(?s)data-setting=\"Import.TomogramZPx\".*?<span class=\"tag amber\"[^>]*>needs a stop</span>", html);
        Assert.Matches(">\\s*Details\\s*<", html);

        string clean = await Render<SetupChangesBar>(new() { ["View"] = Bar(Setup(WarpTomoImpact.None), false, null) });
        Assert.Matches("id=\"changes-clean\"[^>]*>All settings applied", clean);
        Assert.Matches($">\\s*{StartGate.StartProcessing}\\s*<", clean);
    }

    // Apply with a re-estimate asks first: its confirm shows what re-estimating does, projected when asked, in the details
    // and the bar's lines, and confirming applies with the re-estimate for the draft version the user saw. An edit since
    // closes the confirm.
    [Fact]
    public async Task TheReestimateConfirmShowsItsOwnProjectedImpact()
    {
        var impact = Impact([new("ctf", false, "Heavy", 6)], series: 6, checkpoint: WarpTomoCheckpointEffect.OffersReestimate, asks: true);
        var reestimated = Impact([new("stack", false, "", 2), new("ctf", false, "Heavy", 8)], series: 8, checkpoint: WarpTomoCheckpointEffect.Restarts, asks: true);
        var bar = Bar(Setup(impact, Base) with { DraftVersion = 4 }, true, null);
        int? applied = null, withReestimate = null;
        var parameters = new Dictionary<string, object>
        {
            ["View"] = bar,
            ["AlternativeImpact"] = (Func<Task<SetupImpactView>>)(() => Task.FromResult(ImpactView(reestimated))),
            ["OnAct"] = EventCallback.Factory.Create<int>(this, v => applied = v),
            ["OnAlternative"] = EventCallback.Factory.Create<int>(this, v => withReestimate = v)
        };
        await using var rendered = await Rendered<SetupChangesBar>.Create(parameters);
        string Lines(string html) => string.Join(" / ", Regex.Matches(Regex.Match(html, "id=\"changes-impact\"[^>]*>(.*?)</ul>", RegexOptions.Singleline).Groups[1].Value, "<li[^>]*>(.*?)</li>")
            .Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("details confirm", await rendered.Html());
        Assert.Equal("Redoes 6 series from TS CTF on Heavy / The checkpoint&#x27;s estimates are kept, but a member&#x27;s alignment is redone", Lines(await rendered.Html()));

        await rendered.Call("AskAlternative");
        string asking = await rendered.Html();
        Assert.Contains("class=\"details confirm\"", asking);
        Assert.Matches("(?s)class=\"details-head\"[^>]*><b[^>]*>Apply and re-estimate the axis &amp; handedness</b>", asking);
        Assert.Matches("<td[^>]*>Alignment</td>\\s*<td[^>]*></td>\\s*<td class=\"num\"[^>]*>2 series</td>", asking);
        Assert.Equal("Redoes 8 series from Alignment on Heavy / The tilt axis and defocus handedness are estimated anew; series wait after their stack meanwhile", Lines(asking));

        await rendered.Call("Confirm");
        Assert.Equal((null, 4), (applied, withReestimate));
        Assert.DoesNotContain("details confirm", await rendered.Html());

        await rendered.Call("AskAlternative");
        await rendered.SetParameters(new Dictionary<string, object>(parameters) { ["View"] = bar with { Version = 5 } });
        Assert.DoesNotContain("details confirm", await rendered.Html());
    }

    /// <summary>A component rendered statically and kept, so its own methods can run as its event handlers do.</summary>
    sealed class Rendered<TComponent> : IAsyncDisposable where TComponent : ComponentBase
    {
        readonly ServiceProvider _services;
        readonly HtmlRenderer _renderer;
        HtmlRootComponent _root;
        TComponent _component;
        Rendered(ServiceProvider services) { _services = services; _renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>()); }

        public static async Task<Rendered<TComponent>> Create(Dictionary<string, object> parameters)
        {
            var activator = new Activator();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFluentUIComponents();
            services.AddSingleton<IJSRuntime, NoJsRuntime>();
            services.AddSingleton<IComponentActivator>(activator);
            var provider = services.BuildServiceProvider();
            activator.Services = provider;
            var r = new Rendered<TComponent>(provider);
            r._root = await r._renderer.Dispatcher.InvokeAsync(() => r._renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters)));
            r._component = activator.Created.OfType<TComponent>().First();
            return r;
        }
        public Task<string> Html() => _renderer.Dispatcher.InvokeAsync(() => _root.ToHtmlString());
        /// <summary>Runs a method of the component and renders it again, as an event handler does.</summary>
        public Task Call(string method) => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (typeof(TComponent).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(_component, []) is Task task) await task;
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_component, []);
        });
        public Task SetParameters(Dictionary<string, object> parameters) => _renderer.Dispatcher.InvokeAsync(() => _component.SetParametersAsync(ParameterView.FromDictionary(parameters)));
        public async ValueTask DisposeAsync() { await _renderer.DisposeAsync(); await _services.DisposeAsync(); }

        sealed class Activator : IComponentActivator
        {
            public IServiceProvider Services;
            public List<IComponent> Created { get; } = [];
            public IComponent CreateInstance(Type type)
            {
                var component = (IComponent)ActivatorUtilities.CreateInstance(Services, type);
                Created.Add(component);
                return component;
            }
        }
    }

    /// <summary>A component rendered statically, as the server first renders it.</summary>
    static Task<string> Render<TComponent>(Dictionary<string, object> parameters) where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddFluentUIComponents();
        services.AddSingleton<IJSRuntime, NoJsRuntime>();
        var provider = services.BuildServiceProvider();
        var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return renderer.Dispatcher.InvokeAsync(async () =>
        {
            try { return (await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters))).ToHtmlString(); }
            finally { await renderer.DisposeAsync(); await provider.DisposeAsync(); }
        });
    }
    sealed class NoJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => throw new InvalidOperationException("Static rendering must not call JavaScript.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object[] args) => InvokeAsync<TValue>(identifier, args);
    }

    // An odd box is an error on the box; a slow even one a note that does not block.
    [Fact]
    public void TheBoxIssuesSitOnTheBoxSetting()
    {
        Assert.DoesNotContain(WarpTomoSession.SettingIssues(Base), i => i.Setting == "ParticleExport.BoxPx");
        var odd = Assert.Single(WarpTomoSession.SettingIssues(Base with { ParticleExport = Base.ParticleExport with { BoxPx = 241 } }), i => i.Setting == "ParticleExport.BoxPx");
        Assert.Equal((SettingIssueKind.Error, true), (odd.Kind, odd.Blocks));
        var slow = Assert.Single(WarpTomoSession.SettingIssues(Base with { ParticleExport = Base.ParticleExport with { BoxPx = 242 } }), i => i.Setting == "ParticleExport.BoxPx");
        Assert.Equal((SettingIssueKind.Note, false, "A box of 242 px is slow to Fourier transform; 250 px is not."), (slow.Kind, slow.Blocks, slow.Message));
        Assert.All(WarpTomoSession.SettingIssues(Base with { Input = new() }), i => Assert.NotNull(WarpTomoSetupCatalog.Field(i.Setting)));
    }

    [Fact]
    public void ScoreBoundsReadAsOneLine()
    {
        Assert.Equal("no bounds", new WarpTomoScoreBounds().Text);
        Assert.Equal("score ≥ 7.5 · depth 100–800 Å", new WarpTomoScoreBounds { MinScore = 7.5, MinDepthAngstrom = 100, MaxDepthAngstrom = 800 }.Text);
        Assert.Equal("amplitude ≤ 3 · own minimum score for 2 tomograms",
            new WarpTomoScoreBounds { MaxAmplitude = 3, TomogramMinimumScores = new Dictionary<string, double> { ["a"] = 6, ["b"] = 7 } }.Text);

        var picking = WarpTomoPickingStatus.Empty;
        Assert.Equal(("None", "particle export waits until they are applied", true), Bounds(picking));
        Assert.Equal(("Kept, not applied", "score ≥ 7", true), Bounds(picking with { Kept = new() { MinScore = 7 } }));
        Assert.Equal(("Applied", "score ≥ 8", false), Bounds(picking with { Applied = new() { MinScore = 8 }, Kept = new() { MinScore = 7 } }));
    }

    // The checkpoint's estimates name each setting they predate once, from its value then to now, with the time it was
    // last applied on the local clock; the members a series action changed follow.
    [Fact]
    public void EstimatedBeforeListsEachSettingTheEstimatesPredate()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus-two", TimeSpan.FromHours(2), "plus-two", "plus-two");
        var at = new DateTime(2026, 3, 2, 1, 38, 0, DateTimeKind.Utc);
        WarpTomoCheckpointStatus Status(IReadOnlyList<WarpTomoNetChange> since, params string[] members) =>
            WarpTomoCheckpointStatus.Unknown with { State = new() { ChangedMembers = members }, SinceEstimate = since };
        var patch = new WarpTomoNetChange("Alignment.PatchSizeAngstrom", "500", "700", at);
        var pixel = new WarpTomoNetChange("Alignment.AlignmentPixelSizeAngstrom", "4", "5", at.AddMinutes(-30));
        Assert.Null(EstimatedBefore(Status([]), zone));
        Assert.Equal("Estimated before 1 applied change: Patch size 500 Å → 700 Å (03:38)", EstimatedBefore(Status([patch]), zone));
        const string pixelText = "Alignment pixel size 4 Å/px → 5 Å/px (03:08)";
        Assert.Equal($"Estimated before 2 applied changes: Patch size 500 Å → 700 Å (03:38); {pixelText} · 1 member changed since",
            EstimatedBefore(Status([patch, pixel], "TS_01"), zone));
        Assert.Equal("Estimated before 4 applied changes: Patch size 500 Å → 700 Å (03:38); " + pixelText + "; Patch size 500 Å → 700 Å; …",
            EstimatedBefore(Status([patch, pixel, patch with { LastAppliedAt = null }, patch]), zone));
        Assert.Equal("2 members changed since the estimate", EstimatedBefore(Status([], "TS_01", "TS_02"), zone));
    }
}
