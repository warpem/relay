using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Refund.Components.TomogramViewer;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;
using Refund.Services.LiveSession;

namespace Refund.Tests.WarpTomo;

// What the Series detail reads per tilt and how it draws it: tiltalign's residuals by stack view, the alignment's axis
// offsets, the CTF fit per tilt, the tilt draft's rows and plot sets, the picks in the shown tomogram and the runs.
public sealed class WarpTomoSeriesDetailTests
{
    [Fact]
    public void TiltalignsLastTableInNanometersGivesEachViewsResidual()
    {
        string[] log =
        [
            " view   rotation    tilt    deltilt     mag      dmag      skew    resid-pixels",
            "    1     -85.0    -40.00     0.00    1.0000    0.0000     0.00     9.000",
            " view   rotation    tilt    deltilt     mag      dmag      skew    resid-nm",
            "    1     -85.0    -40.00     0.00    1.0000    0.0000     0.00     0.900",
            "    2     -85.0    -20.00     0.00    1.0000    0.0000     0.00     0.800",
            "",
            " Residual error mean and sd:      0.850    0.050 nm",
            " view   rotation    tilt    deltilt     mag      dmag      skew    resid-nm",
            "    1     -85.0    -40.00     0.00    1.0000    0.0000     0.00     0.600",
            "    3     -85.0      0.00     0.00    1.0000    0.0000     0.00     0.400",
            "",
            " Residual error mean and sd:      0.500    0.100 nm",
        ];
        var parsed = TiltAlignLog.Parse(log);
        Assert.Equal(0.5, parsed.MeanResidualNanometer);
        // The later fit wins whole: view 2, which it left out, has no residual from the earlier one.
        Assert.Equal(new Dictionary<int, double> { [1] = 0.6, [3] = 0.4 }, parsed.ViewResidualNanometer);

        var pixels = TiltAlignLog.Parse(log.Take(2).Append(" Residual error mean and sd:      9.000    1.000 pixels"));
        Assert.Equal((null, 0), (pixels.MeanResidualNanometer, pixels.ViewResidualNanometer.Count));
    }

    [Fact]
    public void TiltalignsTableIsReadByItsHeaderPastTheColumnsAFitAdds()
    {
        string[] log =
        [
            " view   rotation    tilt    deltilt     mag      dmag      skew    X-stretch    resid-nm   weight",
            "    1     -85.0    -40.00     0.00    1.0000    0.0000     0.00      1.0020       0.700     0.91",
            "    2     -85.0    -20.00     0.00    1.0000    0.0000     0.00      1.0010       0.500     1.00",
            "",
            " Residual error mean and sd:      0.600    0.100 nm",
        ];
        var parsed = TiltAlignLog.Parse(log);
        Assert.Equal(new Dictionary<int, double> { [1] = 0.7, [2] = 0.5 }, parsed.ViewResidualNanometer);
        Assert.Equal(0.6, parsed.MeanResidualNanometer);

        // Local alignments follow the global mean with one per area; robust fitting adds a weighted mean. The global one counts.
        var local = TiltAlignLog.Parse(log[..3].Concat([
            "", " Residual error mean and sd:    0.0410   0.026 nm    (Global)", " Residual error weighted mean:  0.0388         nm",
            " Residual error mean and sd:    0.0394   0.026 nm    (Local area   1   1)", " Residual error local mean:     0.0399    range   0.039 to   0.042 nm"]));
        Assert.Equal(0.041, local.MeanResidualNanometer);
        // A fit solving for compression lists no residual per view.
        var compression = TiltAlignLog.Parse([
            " view   rotation    tilt      mag    comp-inc  comp-abs    dmag      skew",
            "   1       0.0     -60.0    1.0002    0.9998    0.9999    0.0000      0.00", "", " Residual error mean and sd:    0.0397   0.025 nm"]);
        Assert.Equal((0.0397, 0), (compression.MeanResidualNanometer!.Value, compression.ViewResidualNanometer.Count));

        // A table in nm whose first line is no row of it is an error, not a log without residuals.
        var broken = Assert.Throws<InvalidDataException>(() => TiltAlignLog.Parse([log[0], "    1     -85.0    -40.00     0.00", log[4]]));
        Assert.Contains("Line 2", broken.Message);
    }

    [Fact]
    public void AnUnreadableTiltalignLogLeavesTheAlignmentAndSaysWhy()
    {
        using var synthetic = new SyntheticTiltSeries();
        var series = synthetic.Series([-20, 0, 20]);
        string log = Path.ChangeExtension(series.Path, ".log");
        File.WriteAllLines(log, [" view   rotation    tilt    deltilt     mag      dmag      skew    resid-nm", "    1     -85.0"]);

        var (tilts, error) = new WarpTomoEvidenceReader().Alignment(series.Path, series.Path, log, Path.GetDirectoryName(series.Path)!);
        Assert.Equal(3, tilts.Count);
        Assert.All(tilts, t => Assert.Null(t.ResidualNanometer));
        Assert.StartsWith("Can't read the residuals in tiltalign's log: Line 2", error);
    }

    [Fact]
    public void AViewIsTheStacksKthTiltAndACutTiltHasNoResidual()
    {
        WarpTomoAlignedTilt Tilt(int t, bool used) => new(t, -40 + 20 * t, used, 85, 0, 0, null);
        WarpTomoAlignedTilt[] tilts = [Tilt(0, true), Tilt(1, false), Tilt(2, true), Tilt(3, true), Tilt(4, false)];
        // Tilt 1 is not in the stack; the aligner cut tilt 4, whose view tiltalign still lists.
        bool[] stack = [true, false, true, true, true];
        var log = new TiltAlignLog(0.6, new Dictionary<int, double> { [1] = 0.5, [2] = 0.6, [3] = 0.7, [4] = 0.8 });

        var result = WarpTomoEvidenceReader.WithResiduals(tilts, stack, log);
        Assert.Equal(new double?[] { 0.5, null, 0.6, 0.7, null }, result.Select(t => t.ResidualNanometer));
        // Without the stack's tilts every tilt is a view.
        Assert.Equal(new double?[] { 0.5, null, 0.7, 0.8, null }, WarpTomoEvidenceReader.WithResiduals(tilts, null, log).Select(t => t.ResidualNanometer));

        var sets = WarpTomoSeriesDetailModel.ResidualSets(result);
        Assert.Equal([(0, 0.5), (2, 0.6), (3, 0.7)], sets.Single().Points.Select(p => (p.Key, p.Y!.Value)));
    }

    [Fact]
    public void TheAxisOffsetsKeepXAndYApartAndLeaveOutTheTiltsTheAlignerCut()
    {
        using var synthetic = new SyntheticTiltSeries();
        var series = synthetic.Series([-20, 0, 20]);
        series.UseTilt = [true, true, false];
        series.TiltAxisOffsetX = [12, -4, 99];
        series.TiltAxisOffsetY = [-3, 7, 99];

        var tilts = WarpTomoEvidenceReader.ReadAlignment(series, Path.GetDirectoryName(series.Path)!);
        Assert.Equal([(-20.0, true, 12.0, -3.0), (0.0, true, -4.0, 7.0), (20.0, false, 99.0, 99.0)], tilts.Select(t => (t.AngleDegrees, t.Used, t.ShiftXAngstrom, t.ShiftYAngstrom)));

        var sets = WarpTomoSeriesDetailModel.ShiftSets(tilts);
        Assert.Equal(("x", "y"), (sets[0].Class, sets[1].Class));
        Assert.Equal(new double?[] { 12, -4 }, sets[0].Points.Select(p => p.Y));
        Assert.Equal(new double?[] { -3, 7 }, sets[1].Points.Select(p => p.Y));
        Assert.Equal("X +12.0 · Y −3.0 Å", WarpTomoSeriesDetailModel.XyReading(sets, 0));
        Assert.Null(WarpTomoSeriesDetailModel.XyReading(sets, 2));
    }

    [Fact]
    public void TheAlignmentViewerStepsThroughTheKeptTiltsWithThumbnailsAndPlotsTheAxisBesideTheMdocs()
    {
        using var synthetic = new SyntheticTiltSeries();
        var series = synthetic.Series([0, -20, 20, 40]);
        series.UseTilt = [true, true, true, false];
        series.TiltAxisAngles = [84.5f, 84.1f, 0.2f, 84];
        series.TiltAxisOffsetX = [16, -8, 0, 0];
        series.TiltAxisOffsetY = [-4, 2, 0, 0];
        string directory = Path.GetDirectoryName(series.Path)!;
        var tilts = WarpTomoEvidenceReader.ReadAlignment(series, directory);
        Assert.Equal([84.5, 84.1, 0.2, 84], tilts.Select(t => Math.Round(t.AxisDegrees, 2)));
        // The tomostar's movie names are relative to its folder.
        Assert.Equal(Path.Combine(directory, "series0_tilt1.mrc"), tilts[1].MoviePath);

        // A 64 × 48 stack at 4 Å/px with 32 × 24 thumbnails: the thumbnails are at 8 Å/px. The tilt the aligner cut and
        // the one without a thumbnail are not shown.
        string folder = Path.Combine(Path.GetDirectoryName(series.Path)!, "tiltstack", "series0"), thumbnails = Path.Combine(folder, "thumbnails");
        Directory.CreateDirectory(thumbnails);
        using (var stack = new Image(new[] { new float[64 * 48] }, new int3(64, 48, 1))) stack.WriteMRC(Path.Combine(folder, "series0.st"), 4, true);
        foreach (int t in new[] { 0, 1, 3 })
            using (var png = new Image(new[] { new float[32 * 24] }, new int3(32, 24, 1))) png.WritePNG(Path.Combine(thumbnails, $"series0_tilt{t}.png"));
        var images = new WarpTomoEvidenceReader().TiltImages(tilts, Path.Combine(folder, "series0.st"), movie => Path.Combine(thumbnails, Path.GetFileNameWithoutExtension(movie) + ".png"));
        Assert.Equal(8, images!.PixelSizeAngstrom);
        Assert.Equal([0, 1], images.Thumbnails.Keys.Order());
        Assert.Null(new WarpTomoEvidenceReader().TiltImages(tilts, Path.Combine(folder, "missing.st"), movie => Path.Combine(thumbnails, Path.GetFileNameWithoutExtension(movie) + ".png")));

        var shown = WarpTomoSeriesDetailModel.ViewerTilts(tilts, images);
        Assert.Equal([1, 0], shown.Select(t => t.Index));
        // The selected tilt, or the shown one nearest it in angle; without a selection the one nearest 0°.
        Assert.Equal((0, 1, 1), (WarpTomoSeriesDetailModel.ViewerIndex(shown, tilts, 1), WarpTomoSeriesDetailModel.ViewerIndex(shown, tilts, 2), WarpTomoSeriesDetailModel.ViewerIndex(shown, tilts, null)));

        // The mdoc entry of each tilt is the one whose session tilt has the tilt's processing path: the session's tilts
        // parallel the mdoc's, and a tilt without a session tilt (one of an earlier import) has none.
        WarpTomoSeriesTilt Mdoc(string movie, float axis) => new() { MovieName = movie, AxisAngleDegrees = axis };
        WarpTomoSeriesTilt[] mdoc = [Mdoc("TS_001.eer", 84.2f), Mdoc("TS_000.eer", 84.3f), Mdoc("TS_002.eer", 84.4f)];
        WarpTomoTilt[] movies = [new() { ProcessingPath = Path.Combine(directory, "series0_tilt1.mrc") }, new() { ProcessingPath = Path.Combine(directory, "sub", "..", "series0_tilt0.mrc") }, null];
        var matched = WarpTomoSeriesDetailModel.MetadataMatches(movies, mdoc, tilts.Select(t => t.MoviePath));
        Assert.Equal([mdoc[1], mdoc[0], null, null], matched);
        var axes = WarpTomoSeriesDetailModel.AxisSets(tilts, matched);
        Assert.Equal(["ref", "used"], axes.Select(a => a.Class));
        Assert.Equal(new double?[] { 84.3f, 84.2f, null }, axes[0].Points.Select(p => p.Y));
        Assert.Equal(new double?[] { 84.5f, 84.1f, 0.2f }, axes[1].Points.Select(p => p.Y));
    }

    [Theory]
    [InlineData(84, 0)]
    [InlineData(84, -50)]
    [InlineData(-95.5, 30)]
    [InlineData(3, 60)]
    public void TheViewersRotationByTheAxisAnglePutsWarpsTiltAxisOnTheVertical(float axis, float tilt)
    {
        // Warp projects the specimen's tilt axis (its Y) into a tilt image with its tilt matrix; the thumbnail is written
        // with Y up, and the viewer draws it in SVG's Y-down frame, rotated by the axis angle (clockwise on screen).
        float3 direction = Matrix3.Euler(tilt: tilt * MathF.PI / 180, rot: 0, psi: -axis * MathF.PI / 180) * new float3(0, 1, 0);
        (double x, double y) screen = (direction.X, -direction.Y);
        double a = axis * Math.PI / 180;
        var rotated = (x: screen.x * Math.Cos(a) - screen.y * Math.Sin(a), y: screen.x * Math.Sin(a) + screen.y * Math.Cos(a));
        Assert.Equal(0, rotated.x, 5);
        Assert.Equal(-1, rotated.y, 5);
    }

    [Fact]
    public void ATiltWithoutAFitHasNoDefocusOrResolutionRatherThanZero()
    {
        using var synthetic = new SyntheticTiltSeries();
        var series = synthetic.Series([-20, 0, 20]);
        string directory = Path.GetDirectoryName(series.Path)!, root = Path.GetFileNameWithoutExtension(series.Path);
        Assert.Empty(WarpTomoEvidenceReader.ReadCtf(series, directory));

        series.OptionsCTF = new ProcessingOptionsMovieCTF();
        series.GridCTFDefocus = new CubicGrid(new int3(1, 1, 3), [3.1f, 0, 2.9f]);
        series.GridCTFDefocusDelta = new CubicGrid(new int3(1, 1, 3), [0.05f, 0, 0]);
        series.GridCTFDefocusAngle = new CubicGrid(new int3(1, 1, 3), [30, 0, 0]);
        series.UseTilt = [true, true, false];
        var tilts = WarpTomoEvidenceReader.ReadCtf(series, directory);
        Assert.Equal(new double?[] { 3.1f, null, 2.9f }, tilts.Select(t => t.DefocusMicrometer));
        Assert.Equal(0.05, tilts[0].AstigmatismMicrometer!.Value, 6);
        Assert.Equal((30.0, (double?)null), (tilts[0].AstigmatismAngleDegrees!.Value, tilts[1].AstigmatismMicrometer));
        Assert.Equal(new double?[] { 1, 2, 3 }, tilts.Select(t => t.DoseElectronsPerA2));
        Assert.Equal([true, true, false], tilts.Select(t => t.Used));
        // The tomostar's movie names are relative to its folder.
        Assert.Equal(Path.Combine(directory, root + "_tilt0.mrc"), tilts[0].MoviePath);
        // No fit quality was kept, so no tilt has a fit resolution.
        Assert.All(tilts, t => Assert.Null(t.FitAngstrom));

        // The tilt movie's own fit failed for the second tilt: no point, not a point at 0. The tilt the fit left out is drawn apart.
        var movies = new[] { Movie(0, ctf: 6.5, defocus: 3.0), Movie(1, ctf: double.NaN, defocus: double.NaN), Movie(2, ctf: 7, defocus: 3.2) };
        var defocus = WarpTomoSeriesDetailModel.CtfSets(tilts, movies, fit: false);
        Assert.Equal(["ref", "used", "excluded"], defocus.Select(d => d.Class));
        Assert.Equal(new double?[] { 3.0, null, 3.2 }, defocus[0].Points.Select(p => p.Y));
        Assert.Equal(new double?[] { 3.1f, null }, defocus[1].Points.Select(p => p.Y));
        Assert.Equal([(2, (double?)2.9f)], defocus[2].Points.Select(p => (p.Key, p.Y)));
        Assert.Equal("—", WarpTomoSeriesDetailModel.Reading(double.NaN, "0.0", " Å").Value);
        Assert.Equal("—", WarpTomoSeriesDetailModel.Reading(null, "0.0", " Å").Value);
    }

    [Fact]
    public void ADroppedTiltIsDrawnApartFromTheUsedOnesAndTheDraftShowsWhatItChanges()
    {
        var s = DraftSeries(out var movies);
        var draft = WarpTomoTiltDraft.Of(s);
        Assert.False(draft.Differs(s));
        var rows = WarpTomoSeriesDetailModel.Rows(s, movies, draft);

        Assert.Equal([-40f, -20f, 0f, 20f, 40f], rows.Select(r => r.Tilt.AngleDegrees));
        Assert.Equal([WarpTomoTileState.Used, WarpTomoTileState.Excluded, WarpTomoTileState.Used, WarpTomoTileState.Deselected, WarpTomoTileState.Missing], rows.Select(r => r.State));
        Assert.Equal(WarpTomoTiltExclusion.CtfFit, rows[1].Reason);
        Assert.All(rows, r => Assert.False(r.Changed));

        var sets = WarpTomoSeriesDetailModel.TiltSets(rows, r => r.Movie?.CtfAngstrom);
        Assert.Equal(["excluded", "used", "draft"], sets.Select(x => x.Class));
        // The tilt the import dropped for its CTF fit is not among the used points.
        Assert.Equal([0, 2], sets[1].Points.Select(p => p.Key));
        Assert.Equal([1, 3, 4], sets[0].Points.Select(p => p.Key));
        Assert.Null(sets[0].Points.Single(p => p.Key == 4).Y);

        // Deselect −40°, use +20° again and keep ±30°: the trim takes −40° and +40°, whose movie is missing anyway.
        draft = new WarpTomoTiltDraft { Deselected = [rows[0].Tilt.Identity], TrimDegrees = 30 };
        Assert.True(draft.Differs(s));
        rows = WarpTomoSeriesDetailModel.Rows(s, movies, draft);
        Assert.Equal([WarpTomoTileState.Deselected, WarpTomoTileState.Excluded, WarpTomoTileState.Used, WarpTomoTileState.Used, WarpTomoTileState.Missing], rows.Select(r => r.State));
        Assert.Equal([true, false, false, true, true], rows.Select(r => r.Changed));
        Assert.Equal([true, false, false, false, true], rows.Select(r => r.Trimmed));
        Assert.Equal("Use again +20°; keep ±30° → 2 of 5 used", WarpTomoSeriesDetailModel.DraftText(s, rows, draft));
        sets = WarpTomoSeriesDetailModel.TiltSets(rows, r => r.Movie?.CtfAngstrom);
        Assert.Equal([0, 3, 4], sets[2].Points.Select(p => p.Key));
        Assert.Equal([2], sets[1].Points.Select(p => p.Key));
    }

    [Fact]
    public void TheFitsTiltsAreMatchedToTheImportedMoviesByPathWhateverTheirRefinedAngle()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ts");
        WarpTomoTilt Imported(int index, string file) => new() { Index = index, Id = $"m{index}", ProcessingPath = Path.Combine(folder, "frames", "..", "frames", file) };
        WarpTomoCtfTilt Fitted(int index, double angle, string file) =>
            new(index, angle, true, file.Length == 0 ? "" : Path.Combine(folder, "frames", file), 3, null, null, null, null);
        IReadOnlyList<WarpTomoTilt> movies = [Imported(0, "TS_000.eer"), Imported(1, "TS_001.eer"), null];
        // The aligner refined −40° to −40.27° and 0° to +0.18°; a tilt from a movie the import no longer has, or without one, has none.
        WarpTomoCtfTilt[] tilts = [Fitted(0, -40.27, "TS_001.eer"), Fitted(1, 0.18, "TS_000.eer"), Fitted(2, 20, "TS_009.eer"), Fitted(3, 40, "")];
        Assert.Equal([movies[1], movies[0], null, null], WarpTomoSeriesDetailModel.MetadataMovies(movies, tilts.Select(t => t.MoviePath)));
    }

    [Fact]
    public void ThePlotsCoordinatesAreWrittenTheSameInEveryCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            string html = renderer.Dispatcher.InvokeAsync(async () =>
            {
                var component = await renderer.RenderComponentAsync<WarpTomoTiltPlot>(ParameterView.FromDictionary(new Dictionary<string, object>
                {
                    [nameof(WarpTomoTiltPlot.Label)] = "Defocus", [nameof(WarpTomoTiltPlot.Unit)] = "µm", [nameof(WarpTomoTiltPlot.Threshold)] = 3.25,
                    [nameof(WarpTomoTiltPlot.ThresholdLabel)] = "limit", [nameof(WarpTomoTiltPlot.Selected)] = 0, [nameof(WarpTomoTiltPlot.Height)] = 101,
                    [nameof(WarpTomoTiltPlot.Sets)] = new WarpTomoTiltPlot.Set[]
                    {
                        new("used", [new(-37.3, 3.137, 0), new(11.1, 2.981, 1)]), new("y", [new(-37.3, 3.05, 0)], "square")
                    }
                }));
                return component.ToHtmlString();
            }).GetAwaiter().GetResult();
            string[] coordinates = Regex.Matches(html, "\\b(cx|cy|x1|x2|y1|y2|x|y|r|width|height)=\"([^\"]*)\"").Select(m => m.Groups[2].Value).ToArray();
            Assert.NotEmpty(coordinates);
            Assert.All(coordinates, c => Assert.DoesNotContain(",", c));
            Assert.Contains("cx=\"20.16%\"", html);
            string[] offsets = Regex.Matches(html, "(top|left):([^;\"]*)").Select(m => m.Groups[2].Value).ToArray();
            Assert.NotEmpty(offsets);
            Assert.All(offsets, v => Assert.DoesNotContain(",", v));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }


    [Fact]
    public void PicksArePlacedAlongEachAxisOfTheTomogramShown()
    {
        var picks = new WarpTomoPicks([0.5f, 1], [0.25f, 0], [0.1f, 0.5f], [10, 0], [20, 0], [30, 0], [4.5f, 6]);
        var raw = WarpTomoSeriesDetailModel.Particles(picks, new WarpTomoVolume(200, 100, 50, 10));
        Assert.Equal([new float3(100, 25, 5), new float3(200, 0, 25)], raw.Select(p => p.Position));
        Assert.Equal((new float3(10, 20, 30), 4.5f), (raw[0].Angles, raw[0].Score));
        // Angles are wrapped as Select Particles wraps them: rot into [−180, 180), tilt into [0, 180).
        Assert.Equal(new float3(-170, 170, 30), Particle.WrapAngles(new float3(190, -10, 30)));
        // The same picks in a tomogram binned twice as much land on half the voxel coordinates.
        var binned = WarpTomoSeriesDetailModel.Particles(picks, new WarpTomoVolume(100, 50, 25, 20));
        Assert.Equal([new float3(50, 12.5f, 2.5f), new float3(100, 0, 12.5f)], binned.Select(p => p.Position));

        var s = new WarpTomoSeries { TomogramPath = "raw.mrc" };
        Assert.Equal(("raw.mrc", "raw.mrc"), (WarpTomoSeriesDetailModel.ShownTomogram(s, true), WarpTomoSeriesDetailModel.ShownTomogram(s, false)));
        s.DenoisedTomogramPath = "denoised.mrc";
        Assert.Equal(("denoised.mrc", "raw.mrc"), (WarpTomoSeriesDetailModel.ShownTomogram(s, true), WarpTomoSeriesDetailModel.ShownTomogram(s, false)));
        Assert.Null(WarpTomoSeriesDetailModel.ShownTomogram(new WarpTomoSeries(), false));
    }

    [Fact]
    public void ScoresAreBinnedAsTheSessionsHistogramSkippingTheUnscored()
    {
        Assert.Equal([1, 0, 1, 2], WarpTomoSeriesDetailModel.Counts([0.1f, float.NaN, 1.2f, 1.9f, 5f], 2, 4));
        Assert.Equal([0, 0], WarpTomoSeriesDetailModel.Counts([1f], 0, 2));
    }

    [Fact]
    public void HistoryCountsAttemptsAndShowsTheErrorOnlyOnTheFailureThatStands()
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        WarpTomoTaskRun Run(int minute, WarpTomoRunOutcome outcome, params string[] stages) =>
            new(stages, WarpTomoSession.Live, at.AddMinutes(minute), at.AddMinutes(minute), at.AddMinutes(minute + 1), outcome);
        var s = new WarpTomoSeries
        {
            Runs =
            [
                Run(0, WarpTomoRunOutcome.Done, "import"),
                Run(1, WarpTomoRunOutcome.Failed, "stack", "align"),
                Run(2, WarpTomoRunOutcome.Interrupted, "stack", "align"),
                Run(3, WarpTomoRunOutcome.Done, "align"),
                Run(4, WarpTomoRunOutcome.Failed, "ctf", "reconstruct"),
                Run(5, WarpTomoRunOutcome.Failed, "ctf", "reconstruct"),
            ],
            StageFailure = new("ctf", 1, "No CTF fit"),
            Steps = new Dictionary<string, StageStatus> { ["align"] = StageStatus.Done, ["ctf"] = StageStatus.Failed }
        };
        var history = WarpTomoSeriesDetailModel.History(s);
        Assert.Equal([5, 4, 3, 2, 1, 0], history.Select(r => (int)(r.Run.IssuedAt - at).TotalMinutes));
        Assert.Equal([2, 1, 3, 2, 1, 1], history.Select(r => r.Attempt));
        Assert.Equal(["No CTF fit", null, null, null, null, null], history.Select(r => r.Error));
        Assert.Equal(["failed", "failed", "done", "interrupted", "failed", "done"], history.Select(r => WarpTomoSeriesDetailModel.Outcome(r.Run)));

        // Retried and done since: the failure is history and its run carries no error.
        s.Steps = new Dictionary<string, StageStatus> { ["ctf"] = StageStatus.Done };
        Assert.All(WarpTomoSeriesDetailModel.History(s), r => Assert.Null(r.Error));
        Assert.Equal("queued", WarpTomoSeriesDetailModel.Outcome(new(["ctf"], WarpTomoSession.Live, at, null, null, WarpTomoRunOutcome.Open)));
    }

    [Fact]
    public void RunsWaitFromIssueToStartAndTakeFromStartToEnd()
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var done = new WarpTomoSeriesDetailModel.HistoryRow(new(["ctf"], WarpTomoSession.Live, at, at.AddSeconds(30), at.AddSeconds(150), WarpTomoRunOutcome.Done), 1, null);
        Assert.Equal((TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)), (done.Waited, done.Took));
        var running = done with { Run = new(["ctf"], WarpTomoSession.Live, at, at.AddSeconds(30), null, WarpTomoRunOutcome.Open) };
        Assert.Equal((TimeSpan.FromSeconds(30), (TimeSpan?)null), (running.Waited, running.Took));
        var queued = done with { Run = new(["ctf"], WarpTomoSession.Live, at, null, null, WarpTomoRunOutcome.Open) };
        Assert.Equal(((TimeSpan?)null, (TimeSpan?)null), (queued.Waited, queued.Took));
    }

    [Fact]
    public void DurationsTakeExcelsColourScaleOverTheirColumn()
    {
        TimeSpan S(double s) => TimeSpan.FromSeconds(s);
        // Shortest green, median yellow, longest red; between them along the scale; no colour where there is no duration.
        Assert.Equal(["#63be7b", "#ffeb84", null, "#f8696b", "#fcaa78", "#ffeb84"], WarpTomoSeriesDetailModel.HeatColors([S(10), S(20), null, S(40), S(30), S(20)]));
        // An even count's median lies between its middle two, so neither is yellow.
        Assert.Equal(["#63be7b", "#b1d480", "#fcaa78", "#f8696b"], WarpTomoSeriesDetailModel.HeatColors([S(0), S(10), S(30), S(40)]));
        // Nothing to compare: one duration, or all the same.
        Assert.All(WarpTomoSeriesDetailModel.HeatColors([S(10), null]), Assert.Null);
        Assert.All(WarpTomoSeriesDetailModel.HeatColors([S(10), S(10)]), Assert.Null);
    }

    [Fact]
    public void HistoryShowsTheDetailColumnOnlyForAFailureThatStandsAndColoursTheTimes()
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        WarpTomoTaskRun Run(int minute, int waitedS, int tookS, WarpTomoRunOutcome outcome, string stage) =>
            new([stage], WarpTomoSession.Live, at.AddMinutes(minute), at.AddMinutes(minute).AddSeconds(waitedS), at.AddMinutes(minute).AddSeconds(waitedS + tookS), outcome);
        var s = new WarpTomoSeries
        {
            Runs = [Run(0, 5, 60, WarpTomoRunOutcome.Done, "import"), Run(1, 20, 300, WarpTomoRunOutcome.Done, "align"), Run(2, 50, 30, WarpTomoRunOutcome.Failed, "ctf")],
            Steps = new Dictionary<string, StageStatus> { ["ctf"] = StageStatus.Done }
        };
        string Render()
        {
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            return renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<WarpTomoSeriesHistory>(ParameterView.FromDictionary(
                new Dictionary<string, object> { [nameof(WarpTomoSeriesHistory.Series)] = s }))).ToHtmlString()).GetAwaiter().GetResult();
        }

        string html = Render();
        Assert.DoesNotContain(">Detail<", html);
        Assert.Contains(">Queue<", html);
        // Newest first, a wait then a duration per row: the ctf run waited longest and ran shortest, the align run ran
        // longest, the import waited shortest; the middle of each column is yellow.
        Assert.Equal(["#f8696b", "#63be7b", "#ffeb84", "#f8696b", "#63be7b", "#ffeb84"], Regex.Matches(html, "--heat:(#[0-9a-f]{6})").Select(m => m.Groups[1].Value));

        s.StageFailure = new("ctf", 1, "No CTF fit");
        s.Steps = new Dictionary<string, StageStatus> { ["ctf"] = StageStatus.Failed };
        html = Render();
        Assert.Contains(">Detail<", html);
        Assert.Contains("No CTF fit", html);
    }

    [Fact]
    public void PicksAreDrawnAtTheTemplatesDiameterWithItsMapInTheViewersColour()
    {
        var picks = new WarpTomoPicks([0.5f], [0.5f], [0.5f], [0], [0], [0], [6]);
        var species = WarpTomoSeriesDetailModel.Species(picks, new WarpTomoVolume(100, 100, 50, 10), 180, "template.mrc");
        Assert.Equal((180f, "template.mrc", 1), (species.Diameter, species.ModelVolumePath, species.Particles.Count));
        Assert.Null(species.Color);
        Assert.Null(WarpTomoSeriesDetailModel.Species(picks, new WarpTomoVolume(100, 100, 50, 10), 180, null).ModelVolumePath);
    }

    [Fact]
    public void EachStepOpensTheSubTabThatShowsIt()
    {
        Assert.All(WarpTomoSession.Steps, step => Assert.Contains(WarpTomoSeriesDetailModel.TabFor(step.Key), WarpTomoSeriesDetailModel.Tabs.Select(t => t.Id)));
        Assert.Equal(["tilts", "tilts", "alignment", "alignment", "tsctf", "tomogram", "tomogram", "picking", "picking"], WarpTomoSession.Steps.Select(s => WarpTomoSeriesDetailModel.TabFor(s.Key)));
        Assert.All(WarpTomoSession.Steps.SelectMany(s => s.Stages), stage => Assert.Equal(WarpTomoSeriesDetailModel.TabFor(WarpTomoSession.StepOf(stage)), WarpTomoSeriesDetailModel.TabFor(stage)));
    }

    private static WarpTomoTilt Movie(int index, double ctf, double defocus = 3, double motion = 1) =>
        new() { Index = index, Id = $"m{index}", CtfAngstrom = ctf, DefocusMicrometer = defocus, MotionAngstrom = motion };

    /// <summary>
    /// Five tilts at −40 … +40°: −20° dropped by the import for its CTF fit, +20° deselected, +40°'s movie not found; the
    /// movies in mdoc order, which is not angle order.
    /// </summary>
    private static WarpTomoSeries DraftSeries(out IReadOnlyList<WarpTomoTilt> movies)
    {
        float[] mdoc = [0, 20, -20, 40, -40];
        var tilts = mdoc.Select((a, z) => new WarpTomoSeriesTilt { ZValue = z, MovieName = $"TS_{z:000}.eer", AngleDegrees = a }).ToArray();
        var byAngle = tilts.ToDictionary(t => t.AngleDegrees, t => t.Identity);
        movies = mdoc.Select((a, z) => a == 40 ? null : Movie(z, ctf: a == -20 ? 15 : 6)).ToArray();
        return new WarpTomoSeries
        {
            Name = "TS", State = WarpTomoSeriesState.Imported, Tilts = tilts, Deselected = [byAngle[20]],
            ImportedTilts =
            [
                new() { Identity = byAngle[-40], AngleDegrees = -40 }, new() { Identity = byAngle[-20], Excluded = WarpTomoTiltExclusion.CtfFit },
                new() { Identity = byAngle[0], AngleDegrees = 0 }, new() { Identity = byAngle[20], Excluded = WarpTomoTiltExclusion.Deselected },
                new() { Identity = byAngle[40], Excluded = WarpTomoTiltExclusion.MovieMissing }
            ]
        };
    }
}
