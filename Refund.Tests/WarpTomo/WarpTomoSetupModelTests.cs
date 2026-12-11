using System.Reflection;
using Refund.Services.LiveSession;
using System.Text.Json.Serialization;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using static Refund.Jobs.Ts.WarpTomo.WarpTomoSetupModel;

namespace Refund.Tests.WarpTomo;

/// <summary>Setup's catalog, its rail marks, the changes bar's text and its actions' labels.</summary>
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
        IReadOnlyList<SettingIssue> issues = null, IReadOnlyList<DraftConflict> conflicts = null) =>
        new(draft, 1, conflicts ?? [], problem, refusal, [], impact, issues ?? [], [], new(true, startLabel, ""));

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
        Assert.Null(Rail(Base, setup, _ => "", LanesIssue(true)).Single(e => e.Page == WarpTomoSetupPage.Lanes).Issue);
        var issue = Rail(Base, setup, _ => "", LanesIssue(false)).Single(e => e.Page == WarpTomoSetupPage.Lanes).Issue;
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

    // A page's entry counts its changed settings, shows its worst issue, is off with its stage, and counts what its step redoes.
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
        var rail = Rail(s, setup, _ => "").ToDictionary(e => e.Page);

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
        Assert.Equal((40, true), (rail[WarpTomoSetupPage.MotionAndCtf].Redo, rail[WarpTomoSetupPage.MotionAndCtf].RedoTilts));
        Assert.Equal((6, false), (rail[WarpTomoSetupPage.SeriesCtf].Redo, rail[WarpTomoSetupPage.SeriesCtf].RedoTilts));
        Assert.Equal(2, rail[WarpTomoSetupPage.Alignment].Redo);
        Assert.Equal(0, rail[WarpTomoSetupPage.Denoising].Redo);
        Assert.Equal([WarpTomoSetupPage.Denoising], rail.Values.Where(e => e.Branch).Select(e => e.Page));
        Assert.Equal(("Completion criteria", "Queues & workers"), (Title(WarpTomoSetupPage.Completion), Title(WarpTomoSetupPage.Lanes)));
        Assert.True(rail[WarpTomoSetupPage.Checkpoint].Checkpoint);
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
        var (shown, more) = ChangeLines(changes);
        Assert.Equal(4, shown.Count);
        Assert.Equal("Particle export · Box size 240 px → 256 px", shown[0].ToString());
        Assert.Equal("TS CTF · High-resolution limit 7 Å → 5 Å", shown[1].ToString());
        Assert.Equal(("off", "on"), (shown[2].Before, shown[2].After));
        Assert.Equal(("frames", "frames"), (shown[3].Before, shown[3].After));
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

    // Apply applies at once unless the session asks first; then its confirm names the most consequential outcome: the
    // checkpoint, the denoiser, the series whose results are replaced (not those only exported anew), or the tilts.
    [Fact]
    public void TheConfirmNamesWhatTheSessionAsksAbout()
    {
        Assert.Null(ConfirmLabel(Impact()));
        Assert.Null(ConfirmLabel(Impact([new("export", false, "Heavy", 12)], exported: 12)));
        Assert.Equal("Apply and redo 6 series", ConfirmLabel(Impact([new("ctf", false, "Heavy", 6), new("export", false, "Heavy", 12)], series: 6, exported: 12, asks: true)));
        Assert.Equal("Apply and redo 1 series", ConfirmLabel(Impact([new("reconstruct", false, "Heavy", 1)], series: 1, asks: true)));
        Assert.Equal("Apply and redo 40 tilts", ConfirmLabel(Impact([new("tilts", true, "Live", 40)], tilts: 40, asks: true)));
        Assert.Equal("Apply and retrain", ConfirmLabel(Impact([new("denoise", false, "Denoiser", 4)], series: 4, retrains: true, asks: true)));
        Assert.Equal("Apply and re-estimate the axis & handedness", ConfirmLabel(Impact([new("stack", false, "", 2)], series: 2, checkpoint: WarpTomoCheckpointEffect.Restarts, asks: true)));
        Assert.Equal("Apply and re-estimate the defocus handedness",
            ConfirmLabel(Impact([new("ctf", false, "Heavy", 2)], series: 2, checkpoint: WarpTomoCheckpointEffect.HandednessReestimated, asks: true)));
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
        var setup = Setup(Impact(), Base, conflicts: [conflict]);
        Assert.Equal("1 conflict blocks Apply", Primary(setup, true, null).Blocked);
        Assert.Equal("2 conflicts block Apply", ConflictsText(2));

        Assert.Equal("Not applied: Particle export · Box size was edited and ana applied settings meanwhile. Review what applying does now and apply again.",
            DraftChangedText(new(["ParticleExport.BoxPx"], "ana")));
        Assert.Equal("Not applied: settings were applied meanwhile. Review what applying does now and apply again.", DraftChangedText(new([], "")));
    }

    // The primary action: none while running without a draft; Start while stopped; Apply (refused while the draft is invalid
    // or needs a stop) with one; "Apply and start" when the start gate applies the draft.
    [Fact]
    public void ThePrimaryActionFollowsTheDraftTheGateAndTheRefusals()
    {
        var clean = Setup(WarpTomoImpact.None);
        Assert.Null(Primary(clean, executionActive: true, null));
        Assert.Equal(new SetupAction(ActionKind.Start, StartGate.StartProcessing, null), Primary(clean, false, null));
        Assert.Equal(new SetupAction(ActionKind.Start, StartGate.StartProcessing, "Select a queue."), Primary(clean, false, "Select a queue."));

        var exports = Impact([new("export", false, "Heavy", 12)], series: 12);
        Assert.Equal(new SetupAction(ActionKind.Apply, "Apply", null), Primary(Setup(exports, Base), true, null));
        Assert.Equal(new SetupAction(ActionKind.Apply, "Apply", "The box must be even."), Primary(Setup(exports, Base, problem: "The box must be even."), true, null));
        Assert.Equal("Stop processing first.", Primary(Setup(exports, Base, refusal: "Stop processing first."), true, null).Blocked);
        // A problem wins over a refusal.
        Assert.Equal("Invalid.", Primary(Setup(exports, Base, problem: "Invalid.", refusal: "Stop processing first."), true, null).Blocked);

        var fresh = Setup(Impact(), Base, startLabel: StartGate.ApplyAndStart);
        Assert.Equal(new SetupAction(ActionKind.ApplyAndStart, "Apply and start", null), Primary(fresh, false, null));
        Assert.Equal("Select a queue.", Primary(fresh, false, "Select a queue.").Blocked);
        Assert.Equal(ActionKind.Apply, Primary(fresh, true, null).Kind);
        Assert.Equal(ActionKind.Apply, Primary(Setup(Impact(), Base), false, null).Kind);
    }

    // Apply with a re-estimate is offered only with a draft whose checkpoint effect offers it, refused like Apply; it names
    // the defocus handedness alone when the tilt axis is known.
    [Fact]
    public void ReestimateIsOfferedWhereTheDraftOffersIt()
    {
        var offers = Impact(checkpoint: WarpTomoCheckpointEffect.OffersReestimate);
        Assert.Null(Reestimate(Setup(Impact(), Base)));
        Assert.Null(Reestimate(Setup(offers)));
        Assert.Equal(new SetupAction(ActionKind.Apply, "Apply and re-estimate the axis & handedness", null), Reestimate(Setup(offers, Base)));
        var knownAxis = Base with { Checkpoint = Base.Checkpoint with { TiltAxis = WarpTomoAxisSource.Known } };
        Assert.Equal("Apply and re-estimate the defocus handedness", Reestimate(Setup(offers, knownAxis)).Label);
        Assert.Equal("Stop processing first.", Reestimate(Setup(offers, Base, refusal: "Stop processing first.")).Blocked);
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
        var pixelItem = Item(new(pixel.Setting, "4", "5"));
        string pixelText = $"{pixelItem.Label} {pixelItem.Before} → {pixelItem.After} (03:08)";
        Assert.Equal($"Estimated before 2 applied changes: Patch size 500 Å → 700 Å (03:38); {pixelText} · 1 member changed since",
            EstimatedBefore(Status([patch, pixel], "TS_01"), zone));
        Assert.Equal("Estimated before 4 applied changes: Patch size 500 Å → 700 Å (03:38); " + pixelText + "; Patch size 500 Å → 700 Å; …",
            EstimatedBefore(Status([patch, pixel, patch with { LastAppliedAt = null }, patch]), zone));
        Assert.Equal("2 members changed since the estimate", EstimatedBefore(Status([], "TS_01", "TS_02"), zone));
    }
}
