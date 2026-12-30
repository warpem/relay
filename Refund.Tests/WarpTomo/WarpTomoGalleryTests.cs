using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;

namespace Refund.Tests.WarpTomo;

// The Gallery's rules: the tilt glyph's geometry, its sort orders and filters, the rating keys and the quiet timer; and
// the banners under the tabs, with Revert setting's values.
public sealed class WarpTomoGalleryTests
{
    private static readonly DateTime Start = new(2026, 11, 3, 9, 0, 0);

    private static WarpTomoSeries Series(string name, int number, double? acquiredMinute = null, IEnumerable<float> angles = null)
    {
        var tilts = (angles ?? [0f]).Select((a, i) => new WarpTomoSeriesTilt
        {
            ZValue = i, MovieName = $"{name}_{i:000}.tif", AngleDegrees = a,
            AcquiredAt = acquiredMinute is { } m ? Start.AddMinutes(m + i * 0.1) : default, FirstSeenAt = Start.AddMinutes(i),
        }).ToList();
        return new WarpTomoSeries { Name = name, Number = number, Tilts = tilts };
    }

    private static IReadOnlyList<WarpTomoTiltRow> Used(WarpTomoSeries s) =>
        s.Tilts.Select(t => new WarpTomoTiltRow(t, null, null, WarpTomoTileState.Used, null, false, false)).ToList();

    /// <summary>The angles (° from the horizontal, counter-clockwise) of the slices' ends above the centre.</summary>
    private static List<double> UpperEnds(IEnumerable<WarpTomoGalleryModel.GlyphSlice> slices) => slices
        .SelectMany(s => new[] { (s.X1, s.Y1), (s.X2, s.Y2) })
        .Where(p => p.Item2 < 62 - 1e-9)
        .Select(p => Math.Atan2(62 - p.Item2, p.Item1 - 100) * 180 / Math.PI).ToList();

    /// <summary>Import settings under which the tomogram uses the mdoc's angles.</summary>
    private static readonly WarpTomoImport AsAcquired = new() { InvertTiltAngles = false };

    [Fact]
    public void TheGlyphDrawsTheAnglesTheTomogramUses()
    {
        float[] angles = [-60, -50, -40, -30, -20, -10, 0, 10, 20, 30, 40];
        var s = Series("TS_01", 1, 0, angles);
        var inverted = new WarpTomoImport { InvertTiltAngles = true };
        (double, double) Range(IReadOnlyList<WarpTomoGalleryModel.GlyphSlice> g) => (g.Min(x => x.AngleDegrees), g.Max(x => x.AngleDegrees));

        // Before import, from the settings: inverted, −60…+40° is −40…+60°, so the wider side of the wedge is on the left.
        var glyph = WarpTomoGalleryModel.Glyph(s, Used(s), inverted);
        Assert.Equal((-40.0, 60.0), Range(glyph));
        var ends = UpperEnds(glyph);
        Assert.Equal((60, 140), (Math.Round(ends.Where(a => a < 90).Max()), Math.Round(ends.Where(a => a > 90).Min())));
        // A fixed offset comes off the mdoc angles first; zeroed automatically, the tilt nearest 0° is 0°.
        Assert.Equal((-35.0, 65.0), Range(WarpTomoGalleryModel.Glyph(s, Used(s), inverted with { TiltOffsetDegrees = 5 })));
        var offCentre = Series("TS_02", 2, 0, [-58, -28, 2, 32]);
        Assert.Equal((-30.0, 60.0), Range(WarpTomoGalleryModel.Glyph(offCentre, Used(offCentre), inverted with { TiltZeroing = WarpTomoTiltZeroing.Automatic })));

        // Imported: the angles its import wrote; a tilt it left out under the zeroing it applied (here 2°).
        var rows = s.Tilts.Select(t => new WarpTomoTiltRow(t, null, t.AngleDegrees == 40
            ? new WarpTomoImportedTilt { Identity = t.Identity, Excluded = WarpTomoTiltExclusion.MaxTilt }
            : new WarpTomoImportedTilt { Identity = t.Identity, AngleDegrees = (float)SeriesImport.TomogramAngle(inverted, t.AngleDegrees - 2) },
            t.AngleDegrees == 40 ? WarpTomoTileState.Excluded : WarpTomoTileState.Used, null, false, false)).ToList();
        s.State = WarpTomoSeriesState.Imported;
        var imported = WarpTomoGalleryModel.Glyph(s, rows, inverted);
        Assert.Equal((-28.0, 62.0), Range(imported.Where(x => x.State == "done").ToList()));
        Assert.Equal(-38, imported.Single(x => x.State == "auto").AngleDegrees, 4);
    }

    [Fact]
    public void AnAsymmetricTiltRangeLeavesAnAsymmetricWedge()
    {
        float[] angles = [-60, -50, -40, -30, -20, -10, 0, 10, 20, 30, 40];
        var glyph = WarpTomoGalleryModel.Glyph(Series("TS_01", 1, 0, angles), Used(Series("TS_01", 1, 0, angles)), AsAcquired);
        Assert.Equal(angles.Length, glyph.Count);
        // 0° is horizontal; +40° rises to the right; −60° rises to the left (its far end at 120°).
        var flat = glyph.Single(s => s.AngleDegrees == 0);
        Assert.Equal(flat.Y1, flat.Y2, 6);
        var up = glyph.Single(s => s.AngleDegrees == 40);
        Assert.True(up.X2 > 100 && up.Y2 < 62);
        Assert.Equal(WarpTomoGalleryModel.GlyphRadius, Math.Sqrt(Math.Pow(up.X2 - 100, 2) + Math.Pow(up.Y2 - 62, 2)), 6);

        // The empty cone above the centre runs from the highest positive tilt to the lowest negative one's far end.
        var ends = UpperEnds(glyph);
        double right = ends.Where(a => a < 90).Max(), left = ends.Where(a => a > 90).Min();
        Assert.Equal((40, 120), (Math.Round(right), Math.Round(left)));
        Assert.Equal(50, 90 - right, 6);
        Assert.Equal(30, left - 90, 6);

        float[] symmetric = [-50, -25, 0, 25, 50];
        var even = UpperEnds(WarpTomoGalleryModel.Glyph(Series("TS_02", 2, 0, symmetric), Used(Series("TS_02", 2, 0, symmetric)), AsAcquired));
        Assert.Equal(90 - even.Where(a => a < 90).Max(), even.Where(a => a > 90).Min() - 90, 6);
    }

    [Fact]
    public void TheGlyphDrawsEachTiltInItsStateWithTheNewestOnTopWhileAcquiring()
    {
        var s = Series("TS_01", 1, 0, [0, 3, -3, 6]);
        s.State = WarpTomoSeriesState.Imported;
        var rows = new List<WarpTomoTiltRow>
        {
            new(s.Tilts[0], null, null, WarpTomoTileState.Used, null, false, false),
            new(s.Tilts[1], null, null, WarpTomoTileState.Deselected, null, false, false),
            new(s.Tilts[2], null, null, WarpTomoTileState.Excluded, WarpTomoTiltExclusion.MovieFailed, false, false),
            new(s.Tilts[3], null, null, WarpTomoTileState.Pending, null, false, false),
        };
        var imported = WarpTomoGalleryModel.Glyph(s, rows, AsAcquired);
        Assert.Equal(["done", "processing", "manual", "auto"], imported.Select(x => x.State));
        Assert.Equal(new double[] { 0, 6, 3, -3 }, imported.Select(x => x.AngleDegrees));

        s.State = WarpTomoSeriesState.Collecting;
        var growing = WarpTomoGalleryModel.Glyph(s, rows, AsAcquired);
        Assert.Equal(("latest", 6.0), (growing[^1].State, growing[^1].AngleDegrees));
    }

    private static List<WarpTomoSeries> Rated()
    {
        // Found in number order, acquired in another: #3 first, then #1, #4, #2.
        var a = Series("TS_a", 1, 10); a.Rating = 3; a.CtfResolutionAngstrom = 6.1; a.PicksWithinBounds = 0;
        var b = Series("TS_b", 2, 30); b.Rating = null; b.CtfResolutionAngstrom = 8.2; b.PicksWithinBounds = 120;
        var c = Series("TS_c", 3, 0); c.Rating = 5; c.CtfResolutionAngstrom = null; c.PicksWithinBounds = null;
        var d = Series("TS_d", 4, 20); d.Rating = 3; d.CtfResolutionAngstrom = 6.1; d.PicksWithinBounds = 120;
        List<WarpTomoSeries> series = [a, b, c, d];
        WarpTomoOverview.RankByAcquisition(series);
        return series;
    }

    [Theory]
    [InlineData("acquisition", "TS_c TS_a TS_d TS_b")]
    [InlineData("newest", "TS_b TS_d TS_a TS_c")]
    // Highest first, ties in acquisition order, unrated last.
    [InlineData("rating", "TS_c TS_a TS_d TS_b")]
    // Most first; 0 is a count, no picks yet comes last.
    [InlineData("particles", "TS_d TS_b TS_a TS_c")]
    // Best (lowest Å) first; without a TS CTF fit last, not as 0 Å.
    [InlineData("ctf", "TS_a TS_d TS_b TS_c")]
    public void EachSortPutsMissingReadingsLastAndBreaksTiesByAcquisition(string sort, string expected)
    {
        Assert.Equal(expected, string.Join(" ", WarpTomoGalleryModel.Order(Rated(), sort, null).Select(s => s.Name)));
        Assert.Equal("TS_b", WarpTomoGalleryModel.Newest(Rated()).Name);
    }

    [Theory]
    [InlineData("acquisition", "acquired", false)]
    [InlineData("newest", "acquired", true)]
    [InlineData("rating", "rating", true)]
    [InlineData("particles", "particles", true)]
    [InlineData("ctf", "tsctf", false)]
    public void TheGalleryAndTheSeriesTableSortAlike(string sort, string column, bool descending)
    {
        // #5 has no time stamp: it keeps its place after #4, the series found before it, in both.
        var series = Rated();
        var e = Series("TS_e", 5); e.Rating = 3; e.CtfResolutionAngstrom = 6.1; e.PicksWithinBounds = 0;
        series.Add(e);
        WarpTomoOverview.RankByAcquisition(series);
        Assert.Equal("TS_c TS_a TS_d TS_e TS_b", string.Join(" ", WarpTomoSeriesTable.Order(series, "acquired", false, null).Select(s => s.Name)));
        Assert.Equal(WarpTomoSeriesTable.Order(series, column, descending, null).Select(s => s.Name), WarpTomoGalleryModel.Order(series, sort, null).Select(s => s.Name));
    }

    [Fact]
    public void TheFiltersKeepTheSeriesTheSeriesTabKeeps()
    {
        var series = Rated();
        series[1].Excluded = true;
        series[2].TomogramPath = "c.mrc"; series[2].Rating = null;
        series[3].State = WarpTomoSeriesState.Collecting;
        series[0].Steps = new Dictionary<string, StageStatus> { ["ctf"] = StageStatus.Failed };
        var chips = WarpTomoText.NamedChips(series, null);
        Assert.Equal(("All", 4), (chips[0].Label, chips[0].Count));
        foreach (var filter in WarpTomoText.NamedFilters)
        {
            var tab = series.Where(s => WarpTomoText.Matches(s, filter.Id)).Select(s => s.Name).Order().ToList();
            var gallery = WarpTomoGalleryModel.Order(series, "rating", filter.Id).Select(s => s.Name).Order().ToList();
            Assert.Equal(tab, gallery);
            Assert.Equal(tab.Count, chips.SingleOrDefault(c => c.Filter == filter.Id)?.Count ?? 0);
        }
        Assert.Equal(["attention", "growing", "failed", "unrated", "excluded"], chips.Skip(1).Select(c => c.Filter));
        // An active filter keeps its chip at 0.
        Assert.Contains(WarpTomoText.NamedChips(series, "held"), c => c is { Filter: "held", Count: 0 });
    }

    [Theory]
    [InlineData("1", null, true, 1)]
    [InlineData("5", 2, true, 5)]
    [InlineData("0", 4, true, null)]
    [InlineData("Delete", 4, true, null)]
    [InlineData("Backspace", 4, true, null)]
    [InlineData("ArrowRight", 4, true, 5)]
    [InlineData("ArrowRight", 5, true, 5)]
    [InlineData("ArrowUp", null, true, 1)]
    [InlineData("ArrowLeft", 1, true, null)]
    [InlineData("ArrowDown", 3, true, 2)]
    public void TheRatingKeysRateAndClear(string key, int? current, bool handled, int? rating)
    {
        Assert.Equal((handled, rating), (WarpTomoText.RatingKey(key, current, steps: true, out var r), r));
    }

    [Theory]
    [InlineData("6")]
    [InlineData("a")]
    [InlineData("Enter")]
    [InlineData(" ")]
    [InlineData("ArrowRight")]
    [InlineData("ArrowDown")]
    public void OtherKeysAndArrowsOnAnImageDoNotRate(string key)
    {
        // On a card's image the arrows are left to the page.
        Assert.False(WarpTomoText.RatingKey(key, 3, steps: false, out _));
        Assert.True(WarpTomoText.RatingKey("4", 3, steps: false, out var four) && four == 4);
    }

    [Fact]
    public void TheQuietTimerCountsFromTheLastMdocChangeToTheEarliestSignal()
    {
        var s = Series("TS_01", 1, 0);
        s.State = WarpTomoSeriesState.Collecting;
        s.FingerprintChangedAt = Start;
        s.Completion = new(WarpTomoCompletionSignal.None, false, [new(WarpTomoWaitKind.Signal, Until: Start.AddMinutes(5), Signal: WarpTomoCompletionSignal.AdaptiveQuiet)], []);
        Assert.Equal((TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)), WarpTomoGalleryModel.QuietTimer(s, Start.AddMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(5), WarpTomoGalleryModel.QuietTimer(s, Start.AddMinutes(9))!.Value.Quiet);

        s.Override = WarpTomoCompletionOverride.KeepWaiting;
        Assert.Null(WarpTomoGalleryModel.QuietTimer(s, Start.AddMinutes(2)));
        s.Override = WarpTomoCompletionOverride.None; s.State = WarpTomoSeriesState.Imported;
        Assert.Null(WarpTomoGalleryModel.QuietTimer(s, Start.AddMinutes(2)));
    }

    [Fact]
    public void TheSlabIsTheDenoisedOneWhereThereIsOne()
    {
        var s = Series("TS_01", 1, 0);
        Assert.Null(WarpTomoGalleryModel.Slab(s));
        s.ThumbnailPath = "raw.png"; s.ReconstructedAt = Start;
        Assert.Equal(("raw.png", false), (WarpTomoGalleryModel.Slab(s)!.Value.Path, WarpTomoGalleryModel.Slab(s)!.Value.Denoised));
        s.DenoisedThumbnailPath = "TS_01_v2_slab.png"; s.DenoiseModel = 2;
        Assert.Equal(("TS_01_v2_slab.png", true), (WarpTomoGalleryModel.Slab(s)!.Value.Path, WarpTomoGalleryModel.Slab(s)!.Value.Denoised));
    }

    // The values Revert drafts are the ones the apply recorded, as SettingChanges records them: a string set to null and an
    // unset number among them.
    [Fact]
    public void RevertSettingDraftsTheValuesTheirApplyRecorded()
    {
        var before = new WarpTomoSettings
        {
            Input = new() { MovieFolder = "/data/frames" },
            Microscope = new() { GainPath = null },
            Import = new() { TiltOffsetDegrees = null, InvertTiltAngles = false },
            Checkpoint = new() { DefocusHandedness = WarpTomoHandedness.Flipped, KnownAxisDegrees = -84.5m, SeriesForTiltAxis = 7 },
            MissAlignment = new() { Enabled = false },
        };
        var after = new WarpTomoSettings { Microscope = new() { GainPath = "/data/gain.mrc" }, Import = new() { TiltOffsetDegrees = 1.5m } };
        var changes = SettingPaths<WarpTomoSettings>.Changes(before, after);
        Assert.Equal(new[] { "Input.MovieFolder", "Microscope.GainPath", "Import.InvertTiltAngles", "Import.TiltOffsetDegrees", "Checkpoint.DefocusHandedness",
            "Checkpoint.KnownAxisDegrees", "Checkpoint.SeriesForTiltAxis", "MissAlignment.Enabled" }.Order(), changes.Select(c => c.Setting).Order());
        var byName = changes.ToDictionary(c => c.Setting);
        Assert.Equal(("null", "null"), (byName["Microscope.GainPath"].Before, byName["Import.TiltOffsetDegrees"].Before));
        foreach (var change in changes)
        {
            Assert.Equal(SettingPaths<WarpTomoSettings>.Get(before, change.Setting), SettingPaths<WarpTomoSettings>.FromJson(change.Setting, change.Before));
            Assert.Equal(SettingPaths<WarpTomoSettings>.Get(after, change.Setting), SettingPaths<WarpTomoSettings>.FromJson(change.Setting, change.After));
        }
        // Shown as text: a string as it is, null as nothing.
        Assert.Equal(("", "/data/gain.mrc", "-84.5"), (SettingJson.Text(byName["Microscope.GainPath"].Before), SettingJson.Text(byName["Microscope.GainPath"].After),
            SettingJson.Text(byName["Checkpoint.KnownAxisDegrees"].Before)));
    }

    private static WarpTomoSessionSummary Summary(int held = 0, params WarpTomoSeriesFailure[] failed) =>
        new(10, 10, 0, 0, 0, 4, 4, null, true, 0, null, held, 0, 0, failed, null, null, new(0, 4 - held - failed.Length, held, 0, 0, failed.Length), WarpTomoCheckpointStatus.Unknown, WarpTomoDenoiserStatus.Unknown);

    private static WarpTomoCheckpointStatus Checkpoint(WarpTomoCheckpointPhase phase, int collected = 2, bool stale = false, WarpTomoCheckpointState state = null) =>
        new(phase, collected, 5, phase == WarpTomoCheckpointPhase.Settled ? -84.2 : null, null, stale, true, "", state ?? new());

    private static readonly WarpTomoDenoiserStatus Training = new(true, 1, true, true, 40, 3, null, "", 0, 0);

    private static WarpTomoTaskRun FailedRun(params string[] stages) => new(stages, "Live", Start, Start, Start.AddMinutes(1), WarpTomoRunOutcome.Failed);

    [Fact]
    public void BannersComeInSeverityOrderThenPipelineOrder()
    {
        var failed = Series("TS_b", 2, 0);
        failed.StageFailure = new("ctf", 1, "System.InvalidOperationException: no minimum within ±1.5 µm.\n   at Fit(Series s) in /src/Ctf.cs:line 12");
        failed.Steps = new Dictionary<string, StageStatus> { ["ctf"] = StageStatus.Failed };
        failed.Runs = [FailedRun("ctf"), FailedRun("ctf")];
        // A file-system error is tried again on its own: no banner lists it.
        var retrying = Series("TS_c", 3, 0);
        retrying.StageFailure = new("align", 1, "IOException: the disk is full", Start.AddMinutes(5));
        retrying.Steps = new Dictionary<string, StageStatus> { ["align"] = StageStatus.Failed };
        var banners = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Collecting), Summary(3, new(2, "TS_b", "ctf"), new(3, "TS_c", "align")), Training, 2,
            [], [failed, retrying], "The movie folder is gone.", "Two workers were lost", TimeZoneInfo.Utc);
        Assert.Equal(["problem", "execution", "checkpoint", "failed", "denoiser"], banners.Select(b => b.Kind));
        Assert.Equal([WarpTomoBannerTone.Danger, WarpTomoBannerTone.Warning, WarpTomoBannerTone.Warning, WarpTomoBannerTone.Warning, WarpTomoBannerTone.Info],
            banners.Select(b => b.Tone));
        var checkpoint = banners[2];
        Assert.Equal(("Held at the tilt axis & defocus handedness checkpoint", "3 series wait for the estimates.", (2, 5, "2 of 5 aligned")),
            (checkpoint.Title, checkpoint.Text, checkpoint.Progress));
        Assert.Equal(("1 series failed", "ctf"), (banners[3].Title, banners[3].Step));
        Assert.Equal("#2 TS_b: TS CTF, no minimum within ±1.5 µm (2 attempts).", banners[3].Text);
        Assert.Equal((WarpTomoBannerAction.RetryFailed, "Retry"), (banners[3].Action, banners[3].ActionLabel));
        Assert.Equal(("Training denoiser v2", (40, 100, "40%")), (banners[4].Title, banners[4].Progress));
        Assert.Equal("v1 keeps denoising new tomograms on the other worker until it finishes.", banners[4].Text);

        // Nothing held: the checkpoint only informs.
        var quiet = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Collecting), Summary(0), WarpTomoDenoiserStatus.Unknown, 1, [], [], null, null);
        Assert.Equal([("checkpoint", WarpTomoBannerTone.Info)], quiet.Select(b => (b.Kind, b.Tone)));
        Assert.Empty(WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Settled), Summary(0, new WarpTomoSeriesFailure(3, "TS_c", "align")),
            WarpTomoDenoiserStatus.Unknown, 1, [], [retrying], null, null));

        // Many failed series: the first three, then how many more.
        var many = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Settled), Summary(0, [.. Enumerable.Range(1, 5).Select(i => new WarpTomoSeriesFailure(i, $"TS_{i}", "align"))]),
            WarpTomoDenoiserStatus.Unknown, 1, [], [], null, null);
        Assert.Equal(("5 series failed", "#1 TS_1: Alignment; #2 TS_2: Alignment; #3 TS_3: Alignment; and 2 more.", "align"), (many[0].Title, many[0].Text, many[0].Step));

        // Series MissAlignment failed on, which went on from their alignment, with the commonest error; one whose
        // MissAlignment runs again, or that succeeded, is left out.
        WarpTomoSeries Missed(string name, int number, string error, bool rerunning = false)
        {
            var s = Series(name, number, 0);
            s.State = WarpTomoSeriesState.Imported;
            s.Completed = rerunning ? new Dictionary<string, ulong> { ["align"] = 1 } : new Dictionary<string, ulong> { ["align"] = 1, ["miss"] = 2 };
            s.Miss = new(8, 0, [], null, error, new());
            return s;
        }
        const string padding = "miss-alignment exited with code 1: RuntimeError: Alignment failed for 1 tilt series";
        var missed = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Settled), Summary(), WarpTomoDenoiserStatus.Unknown, 1, [],
            [Missed("TS_1", 1, padding), Missed("TS_2", 2, padding), Missed("TS_3", 3, "out of memory"), Missed("TS_4", 4, padding, rerunning: true), Missed("TS_5", 5, "")], null, null).Single();
        Assert.Equal(("miss", WarpTomoBannerTone.Warning, "miss", "MissAlignment failed on 3 series"), (missed.Kind, missed.Tone, missed.Step, missed.Title));
        Assert.Equal($"{padding} (2 series), and 1 other error; they went on from their alignment.", missed.Text);
        Assert.Equal((WarpTomoBannerAction.RetryMissAlignment, "Retry all"), (missed.Action, missed.ActionLabel));

        // Before the first start, and once settled, the checkpoint shows nothing.
        Assert.Empty(WarpTomoBanners.Of(false, Checkpoint(WarpTomoCheckpointPhase.Collecting), Summary(), WarpTomoDenoiserStatus.Unknown, 1, [], [], null, null));
        Assert.Empty(WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Settled), Summary(), WarpTomoDenoiserStatus.Unknown, 1, [], [], null, null));
    }

    [Theory]
    // One Denoiser worker trains: new tomograms wait.
    [InlineData(1, 1, WarpTomoBannerTone.Warning, "New tomograms wait for denoising until it finishes; tomograms denoised so far keep v1.")]
    [InlineData(0, 1, WarpTomoBannerTone.Warning, "New tomograms wait for denoising until it finishes.")]
    // More: the others go on with the current version, or wait for the first.
    [InlineData(1, 3, WarpTomoBannerTone.Info, "v1 keeps denoising new tomograms on the other 2 workers until it finishes.")]
    [InlineData(0, 3, WarpTomoBannerTone.Warning, "New tomograms wait for the first version; the other workers stay idle until it finishes.")]
    public void TheTrainingBannerSaysWhatTheDenoiserLaneDoesMeanwhile(int version, int workers, WarpTomoBannerTone tone, string text)
    {
        var banner = WarpTomoBanners.Of(false, Checkpoint(WarpTomoCheckpointPhase.Collecting), Summary(), Training with { Version = version }, workers, [], [], null, null).Single();
        Assert.Equal(($"Training denoiser v{version + 1}", tone, text), (banner.Title, banner.Tone, banner.Text));
    }

    [Fact]
    public void AFailedStepsErrorIsOneBoundedLine()
    {
        Assert.Equal("no minimum within ±1.5 µm", WarpTomoText.ErrorLine("System.InvalidOperationException: no minimum within ±1.5 µm.\n   at Fit()"));
        Assert.Equal("the series has 3 usable tilts: 5 are needed", WarpTomoText.ErrorLine("the series has 3 usable tilts: 5 are needed"));
        string line = WarpTomoText.ErrorLine("IOException: " + string.Join(" ", Enumerable.Repeat("word", 60)));
        Assert.True(line.Length <= 120 && line.EndsWith("word…"), line);
    }

    [Fact]
    public void AStaleCheckpointNamesItsCauseAndItsPreviousValuesAndRevertsOnlyWhatMadeItStale()
    {
        var invert = new SettingChange("Import.InvertTiltAngles", "false", "true");
        var timeout = new SettingChange("Completion.MissingMovieTimeoutMinutes", "15", "20");
        var at = Start.AddHours(5).AddMinutes(2);
        var applied = new WarpTomoAppliedChange(at, "user", WarpTomoImpact.None with { Changes = [invert, timeout], Checkpoint = WarpTomoCheckpointEffect.HandednessReestimated }, false)
            { CheckpointSettings = ["Import.InvertTiltAngles"] };
        // A later entry at another time is not the cause.
        var later = new WarpTomoAppliedChange(at.AddMinutes(3), "user", WarpTomoImpact.None with { Changes = [timeout] }, false);
        var stale = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Settled, stale: true, state: new() { KeptFlipped = true, StaleBy = at }), Summary(2),
            WarpTomoDenoiserStatus.Unknown, 1, [applied, later], [], null, null, TimeZoneInfo.Utc).Single();
        Assert.Equal("Defocus handedness stale", stale.Title);
        Assert.Equal("Setup › Import › Invert tilt angles changed at 14:02; the tilt axis is kept (-84.2°); 2 series wait for the estimates.", stale.Text);
        Assert.Equal("The defocus handedness was flipped.", stale.Extra);
        Assert.Equal((WarpTomoBannerAction.RevertSetting, "Revert setting"), (stale.Action, stale.ActionLabel));
        Assert.Equal([invert], stale.Revert);

        // A restart by two settings: the whole checkpoint is stale, with the values it had; both go back.
        var restart = applied with { Impact = applied.Impact with { Checkpoint = WarpTomoCheckpointEffect.Restarts }, CheckpointSettings = [invert.Setting, timeout.Setting] };
        var whole = WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Collecting, 0, state: new() { Restart = new(at, -84.2, false), StaleBy = at, KeptFlipped = false }),
            Summary(), WarpTomoDenoiserStatus.Unknown, 1, [restart], [], null, null, TimeZoneInfo.Utc).Single();
        Assert.Equal(("Checkpoint stale", "Was -84.2°, defocus handedness not flipped.", WarpTomoBannerAction.RevertSetting, "Revert settings"),
            (whole.Title, whole.Extra, whole.Action, whole.ActionLabel));
        Assert.Equal([invert, timeout], whole.Revert);
        // Restarted with no values yet: nothing to show of them.
        Assert.Null(WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Collecting, 0, state: new() { Restart = new(at, null, null), StaleBy = at }),
            Summary(), WarpTomoDenoiserStatus.Unknown, 1, [restart], [], null, null, TimeZoneInfo.Utc).Single().Extra);

        // Re-estimate: from other series, then, once there are no others, from the earlier members; nothing to revert.
        var reestimate = new WarpTomoAppliedChange(Start.AddHours(6), "user", WarpTomoImpact.None with { Checkpoint = WarpTomoCheckpointEffect.Restarts }, true);
        WarpTomoBanner Again(IReadOnlyList<string> members) => WarpTomoBanners.Of(true, Checkpoint(WarpTomoCheckpointPhase.Collecting, 1,
            state: new() { Restart = new(reestimate.At, 84.8, false), StaleBy = reestimate.At, Previous = ["TS_a", "TS_b"], Members = members }),
            Summary(), WarpTomoDenoiserStatus.Unknown, 1, [restart, reestimate], [], null, null, TimeZoneInfo.Utc).Single();
        var again = Again(["TS_c"]);
        Assert.Equal(("Re-estimating the tilt axis & defocus handedness", WarpTomoBannerAction.ReviewCheckpoint), (again.Title, again.Action));
        Assert.Equal(("Re-estimate at 15:00: estimated anew from 5 series other than the earlier members.", "Was 84.8°, defocus handedness not flipped."), (again.Text, again.Extra));
        Assert.Equal("Re-estimate at 15:00: estimated anew from 5 series, 2 of them earlier members.", Again(["TS_c", "TS_a", "TS_b"]).Text);
    }
}
