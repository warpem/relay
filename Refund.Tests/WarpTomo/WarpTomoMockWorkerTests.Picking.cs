using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;

namespace Refund.Tests.WarpTomo;

// Inspect picking's score bounds on the mock workers: the shared draft, its counts and impact, Apply at the version shown,
// a tomogram's own minimum score, an excluded series' picks, and the bounds kept when template matching is made anew.
public sealed partial class WarpTomoMockWorkerTests
{
    static int[] WithinIndices(WarpTomoScoreBounds bounds, WarpTomoSeries s)
    {
        var p = Picks(s);
        return [.. Enumerable.Range(0, p.Score.Length).Where(i => bounds.Contains(s.Name, p.Score[i], p.Depth[i], p.Amplitude[i]))];
    }
    /// <summary>The draft's counts recounted from the tables: of the series not excluded, and binned over the session's axes.</summary>
    static void AssertDraftIsARecount(Fixture f)
    {
        var p = f.Session.Picking;
        var counted = f.Session.Series.Where(s => Matched(s) && !s.Excluded).ToArray();
        Assert.Equal(counted.Sum(s => (long)Within(p.Draft, s)), p.PicksWithinDraft);
        int[] Draft(Func<WarpTomoSession.PickValues, float[]> values, WarpTomoPickMetric metric)
        {
            var axis = p.Axis(metric); int n = Bins(metric, axis);
            var bins = new int[n];
            foreach (var s in counted) { var v = values(Picks(s)); foreach (int i in WithinIndices(p.Draft, s)) bins[GrowingAxis.Bin(v[i], axis.Maximum, n)]++; }
            return bins;
        }
        Assert.Equal(Draft(v => v.Score, WarpTomoPickMetric.Score), p.DraftScore);
        Assert.Equal(Draft(v => v.Depth, WarpTomoPickMetric.Depth), p.DraftDepth);
        Assert.Equal(Draft(v => v.Amplitude, WarpTomoPickMetric.Amplitude), p.DraftAmplitude);
        // Every matched tomogram has a row, an excluded one marked, with its own picks within the draft.
        Assert.All(f.Session.Series.Where(Matched), s =>
        {
            var row = p.TomogramRows.Single(r => r.Series == s.Name);
            Assert.Equal((s.Excluded, Picks(s).Score.Length, Within(p.Draft, s)), (row.Excluded, row.Picks, row.WithinDraft!.Value));
        });
    }
    static Task DraftCountedAsync(Fixture f) => f.UntilAsync(() => f.Session.Picking.PicksWithinDraft != null && f.Session.Picking.Impact.Unread == 0);
    static Dictionary<string, ulong> ExportKeys(Fixture f) => f.Session.Series.Where(s => s.Completed.ContainsKey("export")).ToDictionary(s => s.Name, s => s.Completed["export"]);

    // The draft is counted over the series not excluded, beside each tomogram's own count; what Apply would export is
    // counted as the export decides it, and Apply applies only the version whose counts were shown. The session's
    // particles are the picks within the applied bounds of the series not excluded.
    [Fact]
    public async Task TheDraftIsCountedWithoutExcludedSeriesAndAppliedOnlyAtTheVersionShown()
    {
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B"); f.WriteSeries("C");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 3), 120);

        // Before any bounds, the open draft is pending and every tomogram's export would start.
        int first = f.Session.SetScoreBounds(new() { MinScore = .5 });
        await DraftCountedAsync(f);
        var p = f.Session.Picking;
        Assert.Equal((first, true, null, null), (p.DraftVersion, p.DraftPending, p.Applied, p.PicksWithinBounds));
        Assert.Equal(new WarpTomoBoundsImpact(0, 3, 0), p.Impact);
        AssertDraftIsARecount(f);
        Assert.Equal(WarpTomoPickingModel.BarState.Draft, WarpTomoPickingModel.Bar(p));

        // Edited since it was shown, the draft shown is refused; nothing is applied.
        int second = f.Session.SetScoreRange(WarpTomoPickMetric.Depth, 64, 576);
        Assert.True(second > first);
        Assert.Equal("The score bounds changed meanwhile; review them and apply again.",
            Assert.Throws<InvalidOperationException>(() => f.Session.ApplyScoreBounds(first)).Message);
        Assert.Null(f.Session.Picking.Applied);

        // Excluded, C's picks leave every total; its row keeps them, marked excluded, and its export would not start.
        f.Session.SetSeriesExcluded("C", true);
        await DraftCountedAsync(f);
        p = f.Session.Picking;
        Assert.Equal((2, 1, new WarpTomoBoundsImpact(0, 2, 0)), (p.Tomograms, p.ExcludedTomograms, p.Impact));
        AssertDraftIsARecount(f);
        Assert.True(p.TomogramRows.Single(r => r.Series == "C").WithinDraft > 0);

        var impact = f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        Assert.Equal(2, impact.ReexportedSeries);
        await CountedAsync(f);
        await f.UntilAsync(() => Exported(Named(f, "A")) && Exported(Named(f, "B")), 120);
        p = f.Session.Picking;
        Assert.Equal((p.Draft, false), (p.Applied, p.DraftPending));
        Assert.Equal(Within(p.Applied!, Named(f, "A")) + Within(p.Applied!, Named(f, "B")), p.PicksWithinBounds);
        Assert.Equal(p.PicksWithinBounds, p.PicksWithinReference);
        Assert.Equal(p.PicksWithinBounds, f.Session.Summary.Particles);
        Assert.Equal(WarpTomoStageStatus.Off, Named(f, "C").Stages["export"]);
        Assert.Equal(WarpTomoPickingModel.BarState.Applied, WarpTomoPickingModel.Bar(p));

        // A draft that keeps the same picks redoes no export; applied, none is made again.
        var keys = ExportKeys(f);
        f.Session.SetScoreRange(WarpTomoPickMetric.Score, .5, 7);
        await DraftCountedAsync(f);
        Assert.Equal(new WarpTomoBoundsImpact(0, 0, 0), f.Session.Picking.Impact);
        Assert.Equal(0, f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion).ReexportedSeries);
        await CountedAsync(f);
        await f.PassesAsync();
        Assert.Equal(keys, ExportKeys(f));

        // A's own minimum redoes A's export alone, as the impact said.
        f.Session.SetTomogramMinimumScore("A", .65);
        await DraftCountedAsync(f);
        p = f.Session.Picking;
        Assert.Equal(new WarpTomoBoundsImpact(1, 0, 0), p.Impact);
        Assert.Equal((.65, (double?)null), (p.TomogramRows.Single(r => r.Series == "A").OwnMinimum, p.TomogramRows.Single(r => r.Series == "A").ReferenceOwnMinimum));
        Assert.Null(p.TomogramRows.Single(r => r.Series == "B").OwnMinimum);
        AssertDraftIsARecount(f);
        Assert.Equal(Within(p.Applied!, Named(f, "B")), p.TomogramRows.Single(r => r.Series == "B").WithinDraft);
        Assert.Equal(1, f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion).ReexportedSeries);
        await f.UntilAsync(() => Named(f, "A").Completed.GetValueOrDefault("export") is { } k && k != keys["A"] && Exported(Named(f, "A")), 120);
        await f.PassesAsync();
        var redone = ExportKeys(f);
        Assert.Equal(["A"], redone.Where(k => keys[k.Key] != k.Value).Select(k => k.Key));
        AssertWithinBoundsAreARecount(f);
        Assert.Equal(f.Session.Picking.PicksWithinBounds, f.Session.Summary.Particles);

        // The tomogram's view draws only picks within the draft: those within the applied bounds as well, and those it gains.
        f.Session.SetTomogramMinimumScore("A", .7);
        var stricter = f.Session.InspectTomogram("A")!;
        Assert.Empty(stricter.Gained.Score);
        Assert.Equal(Within(f.Session.Picking.Draft, Named(f, "A")), stricter.Kept.Score.Length);
        Assert.All(stricter.Kept.Score, score => Assert.True(score >= .7f, $"{score}"));
        f.Session.SetTomogramMinimumScore("A", .6);
        var looser = f.Session.InspectTomogram("A")!;
        Assert.Equal(Within(f.Session.Picking.Applied!, Named(f, "A")), looser.Kept.Score.Length);
        Assert.NotEmpty(looser.Gained.Score);
        Assert.All(looser.Gained.Score, score => Assert.InRange(score, .6f, .65f));
        Assert.Equal(Within(f.Session.Picking.Draft, Named(f, "A")), looser.Kept.Score.Length + looser.Gained.Score.Length);
        // An excluded tomogram is drawn as its own picks are.
        Assert.Equal(Within(f.Session.Picking.Draft, Named(f, "C")), f.Session.InspectTomogram("C")!.Kept.Score.Length);

        // Reverted, the draft is the applied bounds again.
        f.Session.RevertScoreBounds();
        Assert.True(f.Session.Picking.Draft.Same(f.Session.Picking.Applied));
        Assert.False(f.Session.Picking.DraftPending);
    }

    // A Setup change that makes template matching anew keeps the bounds without applying them: the session has no
    // particles, a draft version shown before is refused, and the notice lists each setting changed since the bounds
    // were applied, from its value then to its value now; one changed and changed back is not listed. Applied as they
    // are, the bounds count the new matchings and redo particle export for the series the bar named.
    [Fact]
    public async Task BoundsKeptByAMatchingChangeWaitUntilAppliedAsTheyAre()
    {
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await CountedAsync(f);
        await f.UntilAsync(() => f.Session.Series.All(Exported), 120);
        var bounds = f.Session.Picking.Applied;
        int shown = f.Session.Picking.DraftVersion;

        await f.StopAsync();
        var tm = f.Session.Settings.TemplateMatching;
        f.Session.Apply(f.Session.Settings with { TemplateMatching = tm with { DiameterAngstrom = 50 } }, appliedBy: "mock.user");
        var diameterAt = f.Session.Setup.History[^1].At;
        f.Session.Apply(f.Session.Settings with { TemplateMatching = f.Session.Settings.TemplateMatching with { MaxCandidatesPerTomogram = tm.MaxCandidatesPerTomogram + 1 } }, appliedBy: "mock.user");
        f.Session.Apply(f.Session.Settings with { TemplateMatching = f.Session.Settings.TemplateMatching with { MaxCandidatesPerTomogram = tm.MaxCandidatesPerTomogram } }, appliedBy: "mock.user");
        var p = f.Session.Picking;
        Assert.Equal((null, bounds, false), (p.Applied, p.Kept, p.DraftPending));
        Assert.True(p.DraftVersion > shown);
        Assert.Equal(new WarpTomoNetChange("TemplateMatching.DiameterAngstrom", "40", "50", diameterAt), Assert.Single(p.KeptBy));
        Assert.Equal("Template matching made anew by " + WarpTomoSetupModel.NetChangeLine(p.KeptBy[0]), WarpTomoPickingModel.KeptCause(p.KeptBy));
        Assert.Equal(WarpTomoPickingModel.BarState.Kept, WarpTomoPickingModel.Bar(p));
        Assert.Equal((null, null), (p.PicksWithinBounds, f.Session.Summary.Particles));
        Assert.Equal("waiting for score bounds", WarpTomoExpandedView.ParticleLine(f.Session, p));
        Assert.Throws<InvalidOperationException>(() => f.Session.ApplyScoreBounds(shown));

        // Reloaded, the bounds are kept as they were, with the version shown.
        int version = p.DraftVersion;
        f.Manager.Remove(f.Identity);
        f.Reload();
        p = f.Session.Picking;
        Assert.Equal((null, bounds!.Text, version), (p.Applied, p.Kept!.Text, p.DraftVersion));
        Assert.Equal("TemplateMatching.DiameterAngstrom", Assert.Single(p.KeptBy).Setting);

        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        await DraftCountedAsync(f);
        await f.PassesAsync();
        p = f.Session.Picking;
        Assert.Equal(WarpTomoPickingModel.BarState.Kept, WarpTomoPickingModel.Bar(p));
        var keys = ExportKeys(f);
        var impact = p.Impact;
        int reexported = f.Session.ApplyScoreBounds(p.DraftVersion).ReexportedSeries;
        Assert.Equal(impact.Redo + impact.Start + impact.Unread, reexported);
        await CountedAsync(f);
        await f.UntilAsync(() => f.Session.Series.All(Exported), 120);
        await f.PassesAsync();
        var after = ExportKeys(f);
        Assert.Equal(after.Count(k => !keys.TryGetValue(k.Key, out ulong was) || was != k.Value), reexported);
        p = f.Session.Picking;
        Assert.Equal((bounds.Text, null), (p.Applied!.Text, p.Kept));
        Assert.Empty(p.KeptBy);
        Assert.Equal(WarpTomoPickingModel.BarState.Applied, WarpTomoPickingModel.Bar(p));
        AssertWithinBoundsAreARecount(f);
        Assert.Equal(p.PicksWithinBounds, f.Session.Summary.Particles);
    }

    // Edits to the draft recount it without hashing any tomogram's picks; Apply hashes those of the series whose picks
    // within the bounds change, and redoes their export alone. A series that joins the counts makes the draft shown stale.
    [Fact]
    public async Task DraftEditsHashNoPicks()
    {
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await CountedAsync(f);
        await f.UntilAsync(() => f.Session.Series.All(Exported), 120);
        await f.PassesAsync();
        var keys = ExportKeys(f);

        long made = f.Session.PickKeysMade;
        for (int i = 1; i <= 50; i++) f.Session.SetScoreRange(WarpTomoPickMetric.Score, .5 + i * .004, null);
        f.Session.SetScoreRange(WarpTomoPickMetric.Score, .5, null);
        f.Session.SetTomogramMinimumScore("A", .65);
        await DraftCountedAsync(f);
        await f.PassesAsync();
        Assert.Equal(made, f.Session.PickKeysMade);
        Assert.Equal(new WarpTomoBoundsImpact(1, 0, 0), f.Session.Picking.Impact);

        Assert.Equal(1, f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion).ReexportedSeries);
        await CountedAsync(f);
        await f.UntilAsync(() => Named(f, "A").Completed.GetValueOrDefault("export") is { } k && k != keys["A"] && Exported(Named(f, "A")), 120);
        await f.PassesAsync();
        Assert.Equal(["A"], ExportKeys(f).Where(k => keys[k.Key] != k.Value).Select(k => k.Key));
        Assert.Equal(made + 1, f.Session.PickKeysMade);

        int shown = f.Session.Picking.DraftVersion;
        f.WriteSeries("C");
        await f.UntilAsync(() => AllMatched(f, 3), 120);
        Assert.True(f.Session.Picking.DraftVersion > shown);
        Assert.Equal("The score bounds changed meanwhile; review them and apply again.",
            Assert.Throws<InvalidOperationException>(() => f.Session.ApplyScoreBounds(shown)).Message);
    }
}
