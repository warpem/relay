using Refund.Components.ThumbnailPanel;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Refund.Services.LiveSession;

namespace Refund.Tests.WarpTomo;

public sealed class WarpTomoPickingModelTests
{
    static readonly WarpTomoScoreBounds Applied = new() { MinScore = 7.5 };
    static WarpTomoTomogramPicking Row(string series, int picks = 2842, int? withinDraft = 601, int? withinReference = 651, double? own = null, bool excluded = false,
        StageStatus export = StageStatus.Done) => new(series, 1, 7, picks, withinDraft, withinReference, own, null, excluded, export, "");

    [Fact]
    public void CountsReadTheDraftAgainstTheBoundsInEffect()
    {
        var none = WarpTomoPickingStatus.Empty;
        Assert.Equal("15,652 picks · no score bounds yet", WarpTomoPickingModel.Counts(15652, 15652, null, none));
        var drafted = none with { Draft = new() { MinScore = 7 } };
        Assert.Equal("15,652 picks → 3,344 particles", WarpTomoPickingModel.Counts(15652, 3344, null, drafted));
        var applied = none with { Draft = new() { MinScore = 7 }, Applied = Applied };
        Assert.Equal("41,463 picks → 8,459 particles (applied: 7,701)", WarpTomoPickingModel.Counts(41463, 8459, 7701, applied));
        Assert.Equal("41,463 picks → 7,701 particles", WarpTomoPickingModel.Counts(41463, 7701, 7701, applied with { Draft = Applied }));
        // A tomogram whose count the draft leaves as it is shows no applied count, even while the draft is pending.
        Assert.Equal("2,842 picks → 601 particles", WarpTomoPickingModel.Counts(2842, 601, 601, applied));
        Assert.Equal("1 pick → 1 particle", WarpTomoPickingModel.Counts(1, 1, null, drafted));
        // Kept bounds are never read as applied.
        var kept = none with { Draft = Applied, Kept = Applied };
        Assert.Equal("15,377 picks → 3,344 within the kept bounds", WarpTomoPickingModel.Counts(15377, 3344, 3344, kept));
        Assert.Equal("15,377 picks → 3,000 particles (kept: 3,344)", WarpTomoPickingModel.Counts(15377, 3000, 3344, kept with { Draft = new() { MinScore = 8 } }));
        Assert.Equal("15,377 picks → … particles (kept: …)", WarpTomoPickingModel.Counts(15377, null, null, kept with { Draft = new() { MinScore = 8 } }));
    }

    [Fact]
    public void TheBarIsAppliedOnlyWhenTheDraftIsTheAppliedBounds()
    {
        var none = WarpTomoPickingStatus.Empty;
        // Before any bounds, even the open draft waits to be applied.
        Assert.Equal(WarpTomoPickingModel.BarState.Draft, WarpTomoPickingModel.Bar(none));
        Assert.Equal(WarpTomoPickingModel.BarState.Applied, WarpTomoPickingModel.Bar(none with { Draft = Applied, Applied = Applied }));
        Assert.Equal(WarpTomoPickingModel.BarState.Kept, WarpTomoPickingModel.Bar(none with { Draft = Applied, Kept = Applied }));
        Assert.Equal(WarpTomoPickingModel.BarState.Draft, WarpTomoPickingModel.Bar(none with { Draft = new() { MinScore = 8 }, Kept = Applied }));
        // A tomogram's own minimum is a change of its own.
        var own = Applied with { TomogramMinimumScores = new Dictionary<string, double> { ["TS_01"] = 8 } };
        Assert.Equal(WarpTomoPickingModel.BarState.Draft, WarpTomoPickingModel.Bar(none with { Draft = own, Applied = Applied }));
    }

    [Fact]
    public void TheImpactSaysWhichExportsApplyRedoesOrStarts()
    {
        var applied = WarpTomoPickingStatus.Empty with { Applied = Applied };
        Assert.Equal("Redo particle export for 12 series · start it for 3 series", WarpTomoPickingModel.Impact(applied with { Impact = new(12, 3, 0) }));
        Assert.Equal("Particle export stays as it is", WarpTomoPickingModel.Impact(applied));
        Assert.Equal("Particle export stays as it is", WarpTomoPickingModel.Impact(WarpTomoPickingStatus.Empty with { Kept = Applied }));
        Assert.Equal("Particle export stays as it is · picks of 1 tomogram still being read", WarpTomoPickingModel.Impact(applied with { Impact = new(0, 0, 1) }));
        Assert.Equal("Start particle export for 3 series", WarpTomoPickingModel.Impact(WarpTomoPickingStatus.Empty with { Impact = new(0, 3, 0) }));
        Assert.Equal("Particle export starts as series are matched", WarpTomoPickingModel.Impact(WarpTomoPickingStatus.Empty));
    }

    [Fact]
    public void TheStripMarksExcludedAndOwnBoundTomograms()
    {
        var applied = WarpTomoPickingStatus.Empty with { Draft = new() { MinScore = 8 }, Applied = Applied };
        Assert.Equal("651 → 601", WarpTomoPickingModel.StripCount(Row("TS_01"), applied));
        Assert.Equal("601", WarpTomoPickingModel.StripCount(Row("TS_01", withinReference: 601), applied));
        Assert.Equal("2,842 picks", WarpTomoPickingModel.StripCount(Row("TS_01", withinDraft: null), applied));
        Assert.Equal("2,842 picks", WarpTomoPickingModel.StripCount(Row("TS_01"), WarpTomoPickingStatus.Empty));
        Assert.Equal("1 pick", WarpTomoPickingModel.StripCount(Row("TS_05", picks: 1), WarpTomoPickingStatus.Empty));
        Assert.Equal((ProcessingStatus.Deselected, "excluded"), (WarpTomoPickingModel.StripStatus(Row("TS_02", excluded: true)), WarpTomoPickingModel.StripNote(Row("TS_02", excluded: true))));
        Assert.Equal((ProcessingStatus.Processed, "own ≥ 8.5"), (WarpTomoPickingModel.StripStatus(Row("TS_03", own: 8.5)), WarpTomoPickingModel.StripNote(Row("TS_03", own: 8.5))));
        Assert.Equal(ProcessingStatus.Outdated, WarpTomoPickingModel.StripStatus(Row("TS_04", export: StageStatus.Outdated)));
    }

    [Fact]
    public void AHandleAtTheAxisEndLeavesThatSideOpen()
    {
        (double?, double?) open = (null, null);
        Assert.Equal(open, WarpTomoPickingModel.Limits(0, 16, 16, ((double?)7.5, (double?)null)));
        Assert.Equal(((double?)7.5, (double?)null), WarpTomoPickingModel.Limits(7.5m, 16, 16, open));
        Assert.Equal(((double?)null, (double?)12), WarpTomoPickingModel.Limits(0, 12, 16, open));
        Assert.Equal((0m, 16m), (WarpTomoPickingModel.Handle(null, 16, false), WarpTomoPickingModel.Handle(null, 16, true)));
        Assert.Equal(7.5m, WarpTomoPickingModel.Handle(7.5, 16, false));
    }

    // A limit beyond the axis sits at its end and is read as beyond it; moving the other handle keeps it, and only
    // moving its own handle changes it.
    [Fact]
    public void ASinglePrecisionAxisEndReadsAsItsRoundedValueAndStillOpensTheSide()
    {
        double maximum = (double)789.4f; // 789.39996337890625, a tomogram depth from a float pixel size
        Assert.Equal(789.4m, WarpTomoPickingModel.Handle(null, maximum, true));
        var open = ((double?)null, (double?)null);
        Assert.Equal(open, WarpTomoPickingModel.Limits(0, WarpTomoPickingModel.Handle(null, maximum, true), maximum, ((double?)null, (double?)300)));
        Assert.Equal(open, WarpTomoPickingModel.Limits(0, 789.4m, 789.404, ((double?)null, (double?)300)));
    }

    [Fact]
    public void ALimitBeyondTheAxisStaysUntilItsOwnHandleMoves()
    {
        (double? Min, double? Max) depth = (100, 900);
        Assert.Equal(600m, WarpTomoPickingModel.Handle(depth.Max, 600, true));
        Assert.Equal("max 900 beyond the axis end", WarpTomoPickingModel.BeyondAxis(depth.Min, depth.Max, 600));
        Assert.Equal(((double?)200, (double?)900), WarpTomoPickingModel.Limits(200, 600, 600, depth));
        Assert.Equal(((double?)100, (double?)550), WarpTomoPickingModel.Limits(100, 550, 600, depth));
        // A minimum below the axis' start, likewise.
        (double? Min, double? Max) score = (-0.5, 6);
        Assert.Equal("min -0.5 below the axis start", WarpTomoPickingModel.BeyondAxis(score.Min, score.Max, 8));
        Assert.Equal(((double?)-0.5, (double?)7), WarpTomoPickingModel.Limits(0, 7, 8, score));
        Assert.Equal(((double?)0.5, (double?)6), WarpTomoPickingModel.Limits(0.5m, 6, 8, score));
        Assert.Null(WarpTomoPickingModel.BeyondAxis(1, 6, 8));
    }

    [Fact]
    public void TheKeptNoticeListsEachSettingChangedSinceTheBoundsWereApplied()
    {
        Assert.Equal("Template matching was made anew", WarpTomoPickingModel.KeptCause([]));
        var at = new DateTime(2026, 3, 4, 3, 41, 0, DateTimeKind.Utc);
        var zone = TimeZoneInfo.Utc;
        Assert.Equal("Template matching made anew by Template diameter 300 Å → 250 Å (03:41); Flip template off → on",
            WarpTomoPickingModel.KeptCause([new("TemplateMatching.DiameterAngstrom", "300", "250", at), new("TemplateMatching.FlipTemplate", "false", "true", null)], zone));
    }

    [Fact]
    public void TheMatchLineCountsMatchedSeriesAndLeavesExcludedOutOfTheTotals()
    {
        static WarpTomoSeries Series(string name, StageStatus match) =>
            new() { Name = name, State = WarpTomoSeriesState.Imported, Stages = new Dictionary<string, StageStatus> { ["match"] = match } };
        var series = new[] { Series("A", StageStatus.Done), Series("B", StageStatus.Done), Series("C", StageStatus.Running), Series("D", StageStatus.Failed) };
        var p = WarpTomoPickingStatus.Empty with { TomogramRows = [Row("A"), Row("B", excluded: true, own: 8)] };
        Assert.Equal("2 of 4 matched · 1 running · 1 failed, won't be matched · 1 excluded, not counted · 1 with its own bound", WarpTomoPickingModel.MatchLine(series, p));
    }
}
