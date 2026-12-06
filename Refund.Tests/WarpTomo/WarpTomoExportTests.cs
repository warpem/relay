using Refund.DataModel;
using Refund.Jobs.Ts.Extraction;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Tests.WarpTomo;

/// <summary>Particle export's rules: the box, the settings' validation and what the export's key takes.</summary>
public sealed class WarpTomoExportTests
{
    // A manifest without the tomogram size describes no outputs: its card shows no thumbnails, and its job offers no tomograms.
    [Fact]
    public void AnExportWhoseManifestLacksTheTomogramSizeHasNoOutputs()
    {
        var job = new WarpTomoTomogramsExportJob
        {
            Space = new Space { RootDirectory = Path.GetTempPath() },
            Manifest = new(new(WarpTomoExportKind.Tomograms), DateTime.UtcNow, ["A"], 0, new WarpTomoSettings(), "series", "frames", "input", "", [])
        };
        Assert.Null(job.ThumbnailPath("A"));
        Assert.Null(job.PortsOut["Tomograms"].GetResourceDescription());
    }

    // The default box holds 2 × the diameter and is the next even size whose prime factors are 2, 3, 5 and 7.
    [Fact]
    public void TheDefaultBoxIsTheSmallestEvenFftFriendlySizeHoldingTheParticle()
    {
        Assert.Equal(300, ParticleExportRules.DefaultBox(300, 2));
        Assert.Equal(140, ParticleExportRules.DefaultBox(130, 2));
        Assert.Equal(40, ParticleExportRules.DefaultBox(40, 2));
        Assert.Equal(126, ParticleExportRules.DefaultBox(100, 1.6m));
        Assert.Equal([2, 4, 6, 8, 10, 12, 14, 16, 18, 20], Enumerable.Range(1, 20).Select(ParticleExportRules.FftFriendlyEven).Distinct());
        Assert.All(new[] { 224, 240, 250, 252, 256 }, n => Assert.True(ParticleExportRules.IsFftFriendly(n), $"{n}"));
        Assert.All(new[] { 0, 226, 242, 254 }, n => Assert.False(ParticleExportRules.IsFftFriendly(n), $"{n}"));
    }

    // An odd box cannot be exported; an even one that Fourier transforms are slow for is exported, with a note.
    [Fact]
    public void AnOddBoxIsAnErrorAndASlowEvenBoxAHint()
    {
        Assert.Equal("The box must be an even number of pixels; 241 is not.", ParticleExportRules.BoxProblem(241));
        Assert.NotNull(ParticleExportRules.BoxProblem(0));
        Assert.Null(ParticleExportRules.BoxProblem(242));
        Assert.Equal("A box of 242 px is slow to Fourier transform; 250 px is not.", ParticleExportRules.BoxHint(242));
        Assert.Null(ParticleExportRules.BoxHint(240));
        Assert.Null(ParticleExportRules.BoxHint(241));
    }

    static readonly WarpTomoSettings Base = new()
    {
        Input = new() { MovieFolder = "/frames", MoviePattern = "*.tif" },
        Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m },
        MotionAndCtf = new() { CtfHighResolutionAngstrom = 5 },
        Import = new() { TomogramXPx = 4000, TomogramYPx = 4000, TomogramZPx = 1500 },
        Denoising = new() { Enabled = false },
        TemplateMatching = new() { Enabled = true, TemplateSource = WarpTomoTemplateSource.Emdb, EmdbEntry = 1234, DiameterAngstrom = 300 }
    };
    static WarpTomoSettings Export(Func<WarpTomoParticleExport, WarpTomoParticleExport> change) => Base with { ParticleExport = change(Base.ParticleExport) };

    // The diameter defaults to the template's and the box to the diameter's; Beam's tilt stacks are raw, and only tilt
    // series have a format and leave out particles missing from too many tilts.
    [Fact]
    public void TheExportTakesTheTemplatesDiameterAndItsBoxUnlessSet()
    {
        Assert.Equal(new WarpTomoSession.ExportSpec(true, true, 2, 300, 300, null, 5), WarpTomoSession.ParticleExportSpec(Base));
        Assert.Equal(new WarpTomoSession.ExportSpec(true, false, 4, 200, 76, 30, 3), WarpTomoSession.ParticleExportSpec(Export(e => e with
        {
            StackFormat = WarpTomoStackFormat.Relion, OutputPixelSizeAngstrom = 4, DiameterAngstrom = 200, BoxPx = 76, MaxTilts = 30, MaxMissingTilts = 3
        })));
        Assert.Equal(new WarpTomoSession.ExportSpec(false, false, 2, 300, 300, null, null),
            WarpTomoSession.ParticleExportSpec(Export(e => e with { ParticleType = WarpTomoParticleType.Subtomograms })));
    }

    [Fact]
    public void ValidationNamesWhatParticleExportNeeds()
    {
        Assert.Null(WarpTomoSession.Validate(Base));
        string Problem(Func<WarpTomoParticleExport, WarpTomoParticleExport> change) => WarpTomoSession.Validate(Export(change));
        Assert.Equal("The box must be an even number of pixels; 241 is not.", Problem(e => e with { BoxPx = 241 }));
        // A diameter whose default box would be odd cannot be: the default is always even.
        Assert.Null(Problem(e => e with { DiameterAngstrom = 301 }));
        Assert.Equal("The particle export pixel size must be at least the binned pixel size, 2 Å.", Problem(e => e with { OutputPixelSizeAngstrom = 1.5m }));
        Assert.Equal("The particle diameter must be positive.", Problem(e => e with { DiameterAngstrom = 0 }));
        Assert.Equal("Particle export uses at least one tilt.", Problem(e => e with { MaxTilts = 0 }));
        Assert.Equal("The maximum missing tilts cannot be negative.", Problem(e => e with { MaxMissingTilts = -1 }));
        // Nothing of particle export is checked while it, or template matching, is off.
        Assert.Null(Problem(e => e with { Enabled = false, BoxPx = 241 }));
        Assert.Null(WarpTomoSession.Validate(Export(e => e with { BoxPx = 241 }) with { TemplateMatching = Base.TemplateMatching with { Enabled = false } }));

        // A slow even box is exported, with a note.
        Assert.Null(Problem(e => e with { BoxPx = 242 }));
        Assert.Equal("A box of 242 px is slow to Fourier transform; 250 px is not.", WarpTomoSession.ParticleExportHint(Export(e => e with { BoxPx = 242 })));
        Assert.Null(WarpTomoSession.ParticleExportHint(Base));
        Assert.Null(WarpTomoSession.ParticleExportHint(Export(e => e with { BoxPx = 241 })));
        Assert.Null(WarpTomoSession.ParticleExportHint(Export(e => e with { Enabled = false, BoxPx = 242 })));
    }

    static readonly WarpTomoSession.SeriesKeyInputs NoPicks = new(1, null, 85, false, true, Template: 11);
    static ulong MatchKey(WarpTomoSettings s) => WarpTomoSession.SeriesStageKeys(s, NoPicks)["match"];
    static WarpTomoSession.SeriesKeyInputs Picked(WarpTomoSettings s, ulong within) => NoPicks with { Picks = new(MatchKey(s), within) };
    static string[] Outdated(WarpTomoSettings s, WarpTomoSession.SeriesKeyInputs x, WarpTomoSettings changed, WarpTomoSession.SeriesKeyInputs changedInputs = null)
    {
        var before = WarpTomoSession.SeriesStageKeys(s, x); var after = WarpTomoSession.SeriesStageKeys(changed, changedInputs ?? x);
        return [.. WarpTomoSession.SeriesStageNames.Where(stage => before.GetValueOrDefault(stage) != after.GetValueOrDefault(stage))];
    }

    // Particle export follows the CTF and has a key only with picks counted from the current matching. Its key takes the
    // picks within the bounds and the export settings, nothing else of the matching: picks within the bounds that did not
    // change keep it.
    [Fact]
    public void TheExportKeyTakesThePicksWithinTheBoundsAndTheExportSettings()
    {
        var s = Base; var x = Picked(s, 7);
        Assert.Equal(["ctf"], WarpTomoSession.SeriesStageInputs("export", false));
        Assert.DoesNotContain("export", WarpTomoSession.SeriesStageKeys(s, NoPicks).Keys);
        Assert.DoesNotContain("export", WarpTomoSession.SeriesStageKeys(s, NoPicks with { Picks = new(MatchKey(s) + 1, 7) }).Keys);
        Assert.Equal("export", WarpTomoSession.SeriesStageKeys(s, x).Keys.Last());
        Assert.DoesNotContain("export", WarpTomoSession.SeriesStageKeys(Export(e => e with { Enabled = false }), x).Keys);

        Assert.Equal(["export"], Outdated(s, x, s, Picked(s, 8)));
        foreach (var change in new Func<WarpTomoParticleExport, WarpTomoParticleExport>[]
        {
            e => e with { ParticleType = WarpTomoParticleType.Subtomograms }, e => e with { StackFormat = WarpTomoStackFormat.Relion },
            e => e with { OutputPixelSizeAngstrom = 3 }, e => e with { DiameterAngstrom = 250 }, e => e with { BoxPx = 256 },
            e => e with { MaxTilts = 20 }, e => e with { MaxMissingTilts = 2 }
        })
        {
            var changed = Export(change);
            Assert.Equal(["export"], Outdated(s, x, changed, Picked(changed, 7)));
        }
        // The box set to its default, or the diameter to the template's, changes nothing.
        Assert.Empty(Outdated(s, x, Export(e => e with { BoxPx = 300, DiameterAngstrom = 300 })));
        // Subtomograms have no tilt-stack format and keep every particle.
        var subtomos = Export(e => e with { ParticleType = WarpTomoParticleType.Subtomograms });
        Assert.Empty(Outdated(subtomos, x, Export(e => e with { ParticleType = WarpTomoParticleType.Subtomograms, StackFormat = WarpTomoStackFormat.Relion, MaxMissingTilts = 1 })));
        // A CTF setting reaches the export through the CTF's key.
        var ctf = s with { SeriesCtf = s.SeriesCtf with { HighResolutionAngstrom = 8 } };
        Assert.Contains("export", Outdated(s, x, ctf, Picked(ctf, 7)));
    }

    // The picks within the bounds are fingerprinted by their rows and every value the export takes of them: a pick outside
    // them changing, or bounds that take the same picks, keep the key; a pick within them moving, turning or scoring
    // otherwise, or the bounds taking another, change it.
    [Fact]
    public void ThePicksWithinTheBoundsKeepTheirKeyWhileTheyAreTheSame()
    {
        float[] Values(float first) => [first, first + .1f, first + .2f, first + .3f];
        static T[] At<T>(T[] values, int index, T value) { var changed = values.ToArray(); changed[index] = value; return changed; }
        var picks = new WarpTomoSession.PickValues([.2f, .6f, .7f, .9f], [10, 20, 30, 40], [1, 1, 1, 1], Values(.1f), Values(.2f), Values(.3f),
            Values(10), Values(20), Values(30), [0, 1, 2, 5]);
        var bounds = new WarpTomoScoreBounds { MinScore = .5 };
        var (within, key) = WarpTomoSession.WithinPicks(bounds, "A", picks);
        Assert.Equal([1, 2, 3], within);
        // Moved only within its plane, or turned only, a pick within the bounds is another.
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { X = At(picks.X, 1, .5f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Y = At(picks.Y, 3, .9f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Z = At(picks.Z, 2, .9f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Rot = At(picks.Rot, 1, 90f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Tilt = At(picks.Tilt, 2, 90f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Psi = At(picks.Psi, 3, 90f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Amplitude = At(picks.Amplitude, 2, 1.5f) }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Rows = At(picks.Rows, 3, 4) }).Key);
        // One outside them may change in every value.
        Assert.Equal(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { X = At(picks.X, 0, .9f), Rot = At(picks.Rot, 0, 90f), Rows = At(picks.Rows, 0, 7) }).Key);
        Assert.Equal(key, WarpTomoSession.WithinPicks(bounds with { MinScore = .4 }, "A", picks).Key);
        Assert.Equal(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Score = [.3f, .6f, .7f, .9f] }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Score = [.2f, .6f, .75f, .9f] }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds, "A", picks with { Depth = [10, 21, 30, 40] }).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds with { MinScore = .65 }, "A", picks).Key);
        Assert.NotEqual(key, WarpTomoSession.WithinPicks(bounds with { TomogramMinimumScores = new Dictionary<string, double> { ["A"] = .8 } }, "A", picks).Key);
        // Another series' own minimum does not change this one's picks.
        Assert.Equal(key, WarpTomoSession.WithinPicks(bounds with { TomogramMinimumScores = new Dictionary<string, double> { ["B"] = .8 } }, "A", picks).Key);
    }

    // The worker command as the queue carries it cuts every format with the contrast inverted, as Extract particles does.
    // RELION's tilt stacks and subtomograms come from normalized images and are CTF-premultiplied, subtomograms normalized
    // themselves; Beam's raw stacks are neither. A particle has a position and angles per tilt.
    [Theory]
    [InlineData(WarpTomoParticleType.TiltSeries, WarpTomoStackFormat.Relion, true, false, false)]
    [InlineData(WarpTomoParticleType.TiltSeries, WarpTomoStackFormat.Beam, false, false, true)]
    [InlineData(WarpTomoParticleType.Subtomograms, WarpTomoStackFormat.Beam, true, true, false)]
    public void TheQueuedExportCommandCarriesEachFormatsImageConventions(WarpTomoParticleType type, WarpTomoStackFormat format, bool normalizeInput, bool normalizeOutput, bool dontPremultiply)
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-tomo-export-command-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string tomostar = Path.Combine(root, "A.tomostar");
            File.WriteAllText(tomostar, "data_\n\nloop_\n_wrpMovieName #1\n_wrpAngleTilt #2\n_wrpDose #3\ntilt0.mrc 0 0\ntilt1.mrc 3 2.5\ntilt2.mrc -3 5\n");
            var settings = Export(e => e with { ParticleType = type, StackFormat = format });
            var spec = WarpTomoSession.ParticleExportSpec(settings);
            var command = WarpTomoSession.ExportCommand(new TiltSeries(tomostar), spec, WarpTomoSession.ExportOptions(settings, spec),
                [new(100, 200, 300), new(400, 500, 600)], [new(10, 20, 30), new(40, 50, 60)], root + "/", Path.Combine(root, "A_temp.star"));
            var queued = Assert.Single(TaskItem.FromJson(new TaskItem { Main = [command] }.ToJson()).Main);
            Assert.Equal(type == WarpTomoParticleType.TiltSeries ? WorkerCommandNames.TomoExportParticleSeries : WorkerCommandNames.TomoExportParticleSubtomos, queued.Name);
            var options = Assert.IsType<ProcessingOptionsTomoSubReconstruction>(queued.Content[1]);
            Assert.Equal((true, normalizeInput, normalizeOutput, dontPremultiply), (options.Invert, options.NormalizeInput, options.NormalizeOutput, options.DontPremultiply));
            Assert.Equal((spec.BoxPx, spec.DiameterAngstrom), (options.BoxSize, options.ParticleDiameter));
            Assert.Equal([new(100, 200, 300), new(100, 200, 300), new(100, 200, 300), new(400, 500, 600), new(400, 500, 600), new(400, 500, 600)], Assert.IsType<float3[]>(queued.Content[2]));
            Assert.Equal(new float3(40, 50, 60), Assert.IsType<float3[]>(queued.Content[3])[5]);
        }
        finally { Directory.Delete(root, true); }
    }
}
