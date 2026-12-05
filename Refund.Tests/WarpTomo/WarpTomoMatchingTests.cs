using Refund.Services;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

/// <summary>Template matching's rules: EMDB's addresses, the template's identity, the matching's key, the score bounds and the histogram axes.</summary>
public sealed class WarpTomoMatchingTests
{
    // EMDB keeps an entry's images in a folder named by the ID's hundreds: their first 2 digits, then the rest if any.
    [Fact]
    public void EmdbAddressesAnEntryByItsPaddedId()
    {
        Assert.Equal("EMD-0001", Emdb.Name(1));
        Assert.Equal("https://www.ebi.ac.uk/emdb/static/em/00/0001/images/400_0001.gif", Emdb.PreviewUrl(1));
        Assert.Equal("https://www.ebi.ac.uk/emdb/static/em/32/3228/images/400_3228.gif", Emdb.PreviewUrl(3228));
        Assert.Equal("https://www.ebi.ac.uk/emdb/static/em/15/6/15636/images/400_15636.gif", Emdb.PreviewUrl(15636));
        Assert.Equal("https://ftp.ebi.ac.uk/pub/databases/emdb/structures/EMD-0042/map/emd_0042.map.gz", Emdb.MapUrl(42));
        Assert.Equal("https://www.ebi.ac.uk/emdb/api/entry/EMD-15636", Emdb.EntryUrl(15636));
    }

    [Fact]
    public void AnEntrysMetadataGivesItsTitleResolutionPixelSizeAndSymmetry()
    {
        const string json = """
        {
          "admin": { "title": "Synthetic assembly" },
          "map": { "pixel_spacing": { "x": { "valueOf_": "1.06", "units": "A" } } },
          "structure_determination_list": { "structure_determination": [ { "image_processing": [ {
            "final_reconstruction": { "resolution": { "valueOf_": 3.2, "units": "A" }, "applied_symmetry": { "point_group": "D7" } } } ] } ] }
        }
        """;
        var entry = Emdb.ParseEntry(1234, json);
        Assert.Equal((1234, "Synthetic assembly", 3.2m, 1.06m, "D7"), (entry.Id, entry.Title, entry.ResolutionAngstrom, entry.PixelSizeAngstrom, entry.Symmetry));
        Assert.Equal(Emdb.PreviewUrl(1234), entry.PreviewUrl);
        // A value the entry does not give is null; nothing else is made up for it.
        var bare = Emdb.ParseEntry(7, """{ "admin": { "title": "Bare" }, "structure_determination_list": { "structure_determination": [] } }""");
        Assert.Equal(("Bare", null, null, null), (bare.Title, bare.ResolutionAngstrom, bare.PixelSizeAngstrom, bare.Symmetry));
    }

    // Doubling merges pairs of bins, so counts made over the smaller range add up as if counted over the larger one.
    [Fact]
    public void ADoubledAxisCountsAsIfCountedOverItsRange()
    {
        double[] values = [.1, 1.9, 2, 3.99, 5.5, 7.99, 0];
        int[] Counted(double maximum) { var c = new int[8]; foreach (double v in values) c[GrowingAxis.Bin(v, maximum, 8)]++; return c; }
        Assert.Equal(Counted(16), GrowingAxis.Doubled(Counted(8), 8, 1));
        Assert.Equal(Counted(32), GrowingAxis.Doubled(Counted(8), 8, 1, 2));
        // Rows merge; the columns of each row stay apart.
        Assert.Equal([1 + 3, 2 + 4, 5 + 7, 6 + 8, 0, 0, 0, 0], GrowingAxis.Doubled([1, 2, 3, 4, 5, 6, 7, 8], 4, 2));
        Assert.Equal((0, 7), (GrowingAxis.Bin(-1, 8, 8), GrowingAxis.Bin(9, 8, 8)));
    }

    static readonly WarpTomoSettings Base = new()
    {
        Input = new() { MovieFolder = "/frames", MoviePattern = "*.tif" },
        Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m },
        Import = new() { TomogramXAngstrom = 4000, TomogramYAngstrom = 4000, TomogramZAngstrom = 1500 },
        TemplateMatching = new() { Enabled = true, TemplateSource = WarpTomoTemplateSource.Emdb, EmdbEntry = 1234 }
    };
    static readonly WarpTomoSession.SeriesKeyInputs Inputs = new(1, null, 85, false, true, Template: 11);
    static string[] Outdated(WarpTomoSettings s, WarpTomoSettings changed, WarpTomoSession.SeriesKeyInputs x = null, WarpTomoSession.SeriesKeyInputs changedInputs = null)
    {
        var before = WarpTomoSession.SeriesStageKeys(s, x ?? Inputs); var after = WarpTomoSession.SeriesStageKeys(changed, changedInputs ?? x ?? Inputs);
        return [.. WarpTomoSession.SeriesStageNames.Where(stage => before.GetValueOrDefault(stage) != after.GetValueOrDefault(stage))];
    }

    // Matching is made from the CTF: the template, the matching settings and the matched pixel size are its own, and
    // everything before the CTF reaches it through the CTF's key.
    [Fact]
    public void TheMatchingKeyFollowsTheTemplateItsSettingsAndTheCtf()
    {
        var s = Base;
        Assert.Equal(["stack", "align", "miss", "ctf", "reconstruct", "thumbnail", "denoise", "match"], WarpTomoSession.SeriesStageKeys(s, Inputs).Keys.Skip(1));
        // Without a template there is no matching key; turned off, there is no matching.
        Assert.DoesNotContain("match", WarpTomoSession.SeriesStageKeys(s, Inputs with { Template = null }).Keys);
        Assert.DoesNotContain("match", WarpTomoSession.SeriesStageKeys(s with { TemplateMatching = s.TemplateMatching with { Enabled = false } }, Inputs).Keys);

        Assert.Equal(["match"], Outdated(s, s, changedInputs: Inputs with { Template = 12 }));
        foreach (var tm in new[]
        {
            s.TemplateMatching with { DiameterAngstrom = 150 }, s.TemplateMatching with { Symmetry = "C2" }, s.TemplateMatching with { SamplingHealpixOrder = 4 },
            s.TemplateMatching with { MaxCandidatesPerTomogram = 100 }, s.TemplateMatching with { PeakDistanceAngstrom = 40 },
            s.TemplateMatching with { LowpassNyquist = .5m }, s.TemplateMatching with { TiltRangeDegrees = 30 }, s.TemplateMatching with { FitAmplitudeAndBfactor = false }
        })
            Assert.Equal(["match"], Outdated(s, s with { TemplateMatching = tm }));
        // How many orientations a batch holds changes how fast matching runs, and the tilt spectra are exported beside its
        // result: neither changes the picks.
        Assert.Empty(Outdated(s, s with { TemplateMatching = s.TemplateMatching with { BatchOrientations = 8, ExportTiltSpectra = true } }));
        // Where the template comes from, its pixel size and flip reach the key only through its fingerprint.
        Assert.Empty(Outdated(s, s with { TemplateMatching = s.TemplateMatching with { TemplateSource = WarpTomoTemplateSource.File, TemplatePath = "t.mrc", TemplatePixelSizeAngstrom = 5, FlipTemplate = true } }));

        Assert.Equal(["reconstruct", "thumbnail", "denoise", "match"], Outdated(s, s with { Reconstruction = s.Reconstruction with { PixelSizeAngstrom = 12 } }));
        Assert.Equal(["ctf", "reconstruct", "thumbnail", "denoise", "match"], Outdated(s, s with { SeriesCtf = s.SeriesCtf with { HighResolutionAngstrom = 8 } }));
        Assert.Equal(["miss", "ctf", "reconstruct", "thumbnail", "denoise", "match"], Outdated(s, s with { MissAlignment = s.MissAlignment with { WarpGridX = 5 } }));
        Assert.Equal(["align", "miss", "ctf", "reconstruct", "thumbnail", "denoise", "match"], Outdated(s, s, changedInputs: Inputs with { FixedAxisDegrees = 85.4 }));
        // Denoising is not what matching reads.
        Assert.Equal(["denoise"], Outdated(s, s with { Denoising = s.Denoising with { Enabled = false } }));
    }

    // The template's identity: its contents, pixel size and flip. What the settings name is its spec, which another
    // source, pixel size or flip changes, and a matching setting does not.
    [Fact]
    public void TheTemplateIsKnownByItsContentsAndItsSpecByItsSource()
    {
        var t = new WarpTomoTemplate { Hash = "ab", PixelSizeAngstrom = 2, Flipped = false, Path = "/a.mrc", Source = "EMD-1234" };
        Assert.Equal(t.Fingerprint, (t with { Path = "/b.mrc", Source = "x.mrc", SourcePath = "/x.mrc", SourceWriteTicks = 5 }).Fingerprint);
        Assert.NotEqual(t.Fingerprint, (t with { Hash = "cd" }).Fingerprint);
        Assert.NotEqual(t.Fingerprint, (t with { PixelSizeAngstrom = 2.1m }).Fingerprint);
        Assert.NotEqual(t.Fingerprint, (t with { Flipped = true }).Fingerprint);

        var tm = Base.TemplateMatching;
        ulong spec = WarpTomoSession.TemplateSpec(tm)!.Value;
        Assert.Equal(spec, WarpTomoSession.TemplateSpec(tm with { DiameterAngstrom = 150, TemplatePath = "unused.mrc" }));
        Assert.NotEqual(spec, WarpTomoSession.TemplateSpec(tm with { EmdbEntry = 1235 }));
        Assert.NotEqual(spec, WarpTomoSession.TemplateSpec(tm with { TemplatePixelSizeAngstrom = 2 }));
        Assert.NotEqual(spec, WarpTomoSession.TemplateSpec(tm with { FlipTemplate = true }));
        var job = tm with { TemplateSource = WarpTomoTemplateSource.JobOutput, TemplateJobId = 5, TemplatePort = "Maps", TemplateMapIndex = 0 };
        Assert.NotEqual(WarpTomoSession.TemplateSpec(job), WarpTomoSession.TemplateSpec(job with { TemplateMapIndex = 1 }));
        Assert.Null(WarpTomoSession.TemplateSpec(tm with { TemplateSource = null }));
    }

    // A tomogram's own minimum score replaces the session's for it; a limit left open bounds nothing, and a value that is
    // not finite is never within bounds.
    [Fact]
    public void ScoreBoundsTakeATomogramsOwnMinimumScore()
    {
        var b = new WarpTomoScoreBounds { MinScore = 5, MinDepthAngstrom = 10, MaxDepthAngstrom = 50, TomogramMinimumScores = new Dictionary<string, double> { ["A"] = 7 } };
        Assert.True(b.Contains("B", 5, 10, 1));
        Assert.False(b.Contains("A", 6, 30, 1));
        Assert.True(b.Contains("A", 7, 50, 100));
        Assert.False(b.Contains("B", 4.99f, 30, 1));
        Assert.False(b.Contains("B", 6, 50.5f, 1));
        Assert.False(b.Contains("B", float.NaN, 30, 1));
        Assert.False(b.Contains("B", 6, 30, float.PositiveInfinity));
        Assert.True(new WarpTomoScoreBounds().Contains("B", -100, -1, 0));
        // The bounds each tomogram is counted with: another tomogram's own minimum leaves them as they are.
        Assert.NotEqual(b.For("A"), b.For("B"));
        Assert.Equal(b.For("B"), (b with { TomogramMinimumScores = new Dictionary<string, double> { ["C"] = 1 } }).For("B"));
        Assert.Equal(b.For("B"), (b with { TomogramMinimumScores = new Dictionary<string, double>() }).For("B"));
        Assert.Equal(b.For("A"), (b with { MinScore = 1 }).For("A"));
    }

    // A pick's depth is its Z fraction of the tomogram's depth, Å; the table's columns are Warp's.
    [Fact]
    public void PicksAreReadWithTheirDepthInAngstrom()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Warp Tomo picks " + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var table = new Star(TiltSeries.MatchTableColumns(0));
            table.AddRow(["0.5", "0.5", "0.25", "0", "90", "0", "A.tomostar", "6.5", "10", "1.05"]);
            table.AddRow(["0.1", "0.9", "0.75", "0", "90", "0", "A.tomostar", "4", "10", "0.95"]);
            string path = Path.Combine(dir, "A.star"); table.Save(path);
            var picks = WarpTomoSession.ReadPicks(path, 640);
            Assert.Equal([6.5f, 4f], picks.Score);
            Assert.Equal([160f, 480f], picks.Depth);
            Assert.Equal([1.05f, .95f], picks.Amplitude);
            Assert.Equal(0, picks.Rejected);

            // A pick without a finite score or amplitude, or outside the volume's depth, is not a pick.
            table.AddRow(["0.5", "0.5", "0.5", "0", "90", "0", "A.tomostar", "-Infinity", "10", "1"]);
            table.AddRow(["0.5", "0.5", "0.5", "0", "90", "0", "A.tomostar", "5", "10", "NaN"]);
            table.AddRow(["0.5", "0.5", "1", "0", "90", "0", "A.tomostar", "5", "10", "1"]);
            table.AddRow(["0.5", "0.5", "-0.1", "0", "90", "0", "A.tomostar", "5", "10", "1"]);
            table.Save(path);
            picks = WarpTomoSession.ReadPicks(path, 640);
            Assert.Equal([6.5f, 4f], picks.Score);
            Assert.Equal(4, picks.Rejected);

            var bare = new Star(["rlnCoordinateZ", "rlnAutopickFigureOfMerit"]); bare.AddRow(["0.5", "3"]); bare.Save(path);
            Assert.Contains("wrpTemplateMatchAmplitude", Assert.Throws<InvalidDataException>(() => WarpTomoSession.ReadPicks(path, 640)).Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ValidationNamesWhatTemplateMatchingNeeds()
    {
        var s = Base with
        {
            Microscope = Base.Microscope with { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2 },
            MotionAndCtf = Base.MotionAndCtf with { CtfHighResolutionAngstrom = 5 },
            Denoising = Base.Denoising with { Enabled = false }
        };
        Assert.Null(WarpTomoSession.Validate(s));
        string Problem(WarpTomoTemplateMatching tm) => WarpTomoSession.Validate(s with { TemplateMatching = tm });
        var tm = s.TemplateMatching;
        Assert.Equal("Choose the template to match.", Problem(tm with { TemplateSource = null }));
        Assert.Null(Problem(tm with { TemplateSource = null, Enabled = false }));
        Assert.Equal("Set the template's EMDB entry.", Problem(tm with { EmdbEntry = null }));
        Assert.Equal("Select the template's map file.", Problem(tm with { TemplateSource = WarpTomoTemplateSource.File }));
        Assert.Equal("Select the job output the template comes from.", Problem(tm with { TemplateSource = WarpTomoTemplateSource.JobOutput, TemplateJobId = 5 }));
        Assert.Null(Problem(tm with { TemplateSource = WarpTomoTemplateSource.JobOutput, TemplateJobId = 5, TemplatePort = "Maps" }));
        Assert.Equal("The template's pixel size must be positive.", Problem(tm with { TemplatePixelSizeAngstrom = 0 }));
        Assert.Equal("The template symmetry X9 is not a point group.", Problem(tm with { Symmetry = "X9" }));
        Assert.Null(Problem(tm with { Symmetry = "D7" }));
        Assert.StartsWith("The matching low-pass", Problem(tm with { LowpassNyquist = 1.5m }));
        Assert.Equal("The template's tilt range is from 0° to 90°.", Problem(tm with { TiltRangeDegrees = 95 }));
        // Poses are refined at most at the matching's pixel size.
        var coarse = s with { Reconstruction = s.Reconstruction with { PixelSizeAngstrom = 10 } };
        const string pose = "The pose refinement pixel size must be from the binned pixel size, 2 Å, to the matching's, 10 Å.";
        Assert.Equal(pose, WarpTomoSession.Validate(coarse with { TemplateMatching = tm with { PoseRefinementPixelSizeAngstrom = 1 } }));
        Assert.Equal(pose, WarpTomoSession.Validate(coarse with { TemplateMatching = tm with { PoseRefinementPixelSizeAngstrom = 12 } }));
        Assert.Null(WarpTomoSession.Validate(coarse with { TemplateMatching = tm with { PoseRefinementPixelSizeAngstrom = 8 } }));
    }
}
