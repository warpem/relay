using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

/// <summary>The tilt stage's rules: the motion grid each tilt gets, and which settings outdate which results.</summary>
public sealed class WarpTomoStageTests
{
    static readonly WarpTomoSettings Base = new()
    {
        Input = new() { MovieFolder = "/frames", MoviePattern = "*.tif" },
        Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m }
    };

    // The tomogram's size is set in unbinned pixels: each axis keeps its own, its Å size is at the unbinned pixel size,
    // and the reconstruction's voxels are at its pixel size. Without every axis there is no size.
    [Fact]
    public void TheTomogramSizeIsInUnbinnedPixels()
    {
        var s = Base with { Microscope = Base.Microscope with { PixelSizeAngstrom = 1.7005m, BinnedPixelSizeAngstrom = 6.802m },
            Import = new() { TomogramXPx = 3712, TomogramYPx = 3200, TomogramZPx = 800 }, Reconstruction = new() { PixelSizeAngstrom = 6.802m } };
        Assert.Equal((6312.256m, 5441.6m, 1360.4m), WarpTomoSession.TomogramAngstrom(s));
        Assert.Equal(new int3(928, 800, 200), WarpTomoSession.ReconstructionVoxels(s));
        string Note(string setting) => WarpTomoSetupCatalog.Fields.Single(f => f.Setting == setting).Note!(s);
        Assert.Equal(["6312 Å at 1.7005 Å/px", "5442 Å at 1.7005 Å/px", "1360 Å at 1.7005 Å/px"],
            new[] { "Import.TomogramXPx", "Import.TomogramYPx", "Import.TomogramZPx" }.Select(Note));
        // A change lists the pixel size as entered.
        Assert.Equal("1.7005 Å/px", WarpTomoSetupCatalog.Format(WarpTomoSetupCatalog.Field("Microscope.PixelSizeAngstrom"), "1.7005"));
        var partial = s with { Import = s.Import with { TomogramYPx = null } };
        Assert.Null(WarpTomoSession.TomogramAngstrom(partial));
        Assert.Null(WarpTomoSession.ReconstructionVoxels(partial));
    }

    // The flips orient the camera references: without one they leave the tilts' keys alone, with the gain they redo them.
    [Fact]
    public void CameraFlipsOutdateTiltsOnlyWithAReference()
    {
        ulong Motion(WarpTomoSettings s) => WarpTomoSession.StageKeys(s, "gain-revision", "", 4096, 4096)!["motion"];
        WarpTomoSettings Flipped(WarpTomoSettings s) => s with { Microscope = s.Microscope with { GainFlipY = true } };
        Assert.Equal(Motion(Base), Motion(Flipped(Base)));
        var gain = Base with { Microscope = Base.Microscope with { CorrectGain = true, GainPath = "/gain.mrc" } };
        Assert.NotEqual(Motion(gain), Motion(Flipped(gain)));
    }

    // A node per 500 nm of field of view along each axis (rounded down), and per e⁻/Å² of the tilt's dose (rounded up).
    [Fact]
    public void MotionGridFollowsEachAxisFieldOfViewAndTheDose()
    {
        Assert.Equal((3, 2, 3), WarpTomoSession.MotionGrid(Base, 16000, 11000));
        // The same frame turned: the axes are not swapped into each other.
        Assert.Equal((2, 3, 3), WarpTomoSession.MotionGrid(Base, 11000, 16000));
        // The pixel size scales the field of view; a dose just past a whole number adds a node.
        var fine = Base with { Microscope = Base.Microscope with { PixelSizeAngstrom = .8m, DosePerTiltElectronsPerA2 = 3.01m } };
        Assert.Equal((2, 1, 4), WarpTomoSession.MotionGrid(fine, 16000, 11000));
        // A small frame and a low dose still get one node along each axis.
        var small = Base with { Microscope = Base.Microscope with { DosePerTiltElectronsPerA2 = .4m } };
        Assert.Equal((1, 1, 1), WarpTomoSession.MotionGrid(small, 4000, 4000));
        // A fixed grid is taken as it is.
        var manual = Base with { MotionAndCtf = Base.MotionAndCtf with { ManualMotionGrid = true, MotionGridX = 5, MotionGridY = 4, MotionGridTime = 7 } };
        Assert.Equal((5, 4, 7), WarpTomoSession.MotionGrid(manual, 16000, 11000));
    }

    [Fact]
    public void CommandsCarryTheTiltsGridsAndBinning()
    {
        var p = WarpTomoSession.Processing(Base, 16000, 11000);
        Assert.Equal((3, 2, 3), (p.MotionGridX, p.MotionGridY, p.MotionGridZ));
        Assert.Equal((2, 2), (p.CtfGridX, p.CtfGridY));
        Assert.Equal(1m, p.BinTimes);
        Assert.Equal(2.5m, p.DosePerMovie);
        Assert.False(p.FitThickness);
    }

    static Dictionary<string, ulong> Keys(WarpTomoSettings s, int width = 16000, int height = 11000) => WarpTomoSession.StageKeys(s, null, null, width, height);

    [Fact]
    public void EachSettingOutdatesItsStageAndTheStagesAfterIt()
    {
        var before = Keys(Base);
        Assert.Equal(["motion", "average", "halves", "ctf"], before.Keys);

        // A CTF setting redoes CTF alone.
        var ctf = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { CtfHighResolutionAngstrom = 6 } });
        Assert.Equal((before["motion"], before["average"], before["halves"]), (ctf["motion"], ctf["average"], ctf["halves"]));
        Assert.NotEqual(before["ctf"], ctf["ctf"]);

        // A motion setting redoes motion and everything made from it.
        var motion = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { MotionBfactorA2 = -300 } });
        Assert.All(before.Keys, stage => Assert.NotEqual(before[stage], motion[stage]));

        // Frame skips change the average and its halves, not motion or CTF.
        var skips = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { SkipFirstGroups = 1 } });
        Assert.Equal((before["motion"], before["ctf"]), (skips["motion"], skips["ctf"]));
        Assert.NotEqual(before["average"], skips["average"]);
        Assert.NotEqual(before["halves"], skips["halves"]);

        // Settings of later stages leave the tilt results current.
        var later = Base with
        {
            Reconstruction = Base.Reconstruction with { PixelSizeAngstrom = 12 },
            TemplateMatching = Base.TemplateMatching with { Enabled = true, DiameterAngstrom = 150 },
            Alignment = Base.Alignment with { Aligner = WarpTomoAligner.AreTomo2 },
            Denoising = Base.Denoising with { Enabled = !Base.Denoising.Enabled, TrainingIterations = 600 }
        };
        Assert.Equal(before, Keys(later));
    }

    // The motion grid follows the frame size, so tilts of another size have other keys; a tilt not measured yet has none.
    [Fact]
    public void KeysFollowTheFrameSize()
    {
        Assert.NotEqual(Keys(Base)["motion"], Keys(Base, 11000, 16000)["motion"]);
        // The same grid: 16000 and 15999 px both give 3 nodes.
        Assert.Equal(Keys(Base), Keys(Base, 15999, 11000));
        Assert.Null(Keys(Base, 0, 0));
    }

    // EER frame groups apply only to EER movies.
    [Fact]
    public void EerGroupsMatterOnlyForEerMovies()
    {
        var tif = Base with { Microscope = Base.Microscope with { EerFrameGroups = 8 } };
        Assert.Equal(Keys(Base), Keys(tif));
        var eer = Base with { Input = Base.Input with { MoviePattern = "*.eer" } };
        Assert.NotEqual(Keys(eer)["motion"], Keys(eer with { Microscope = eer.Microscope with { EerFrameGroups = 8 } })["motion"]);
    }

    static readonly WarpTomoSettings SeriesBase = Base with { Import = Base.Import with { TomogramXPx = 4000, TomogramYPx = 4000, TomogramZPx = 1500 } };
    static readonly WarpTomoSession.SeriesKeyInputs Searched = new(1, null, 85, false, true, Template: null);
    static string[] Outdated(WarpTomoSettings s, WarpTomoSession.SeriesKeyInputs x, WarpTomoSettings changed, WarpTomoSession.SeriesKeyInputs changedInputs = null)
    {
        var before = WarpTomoSession.SeriesStageKeys(s, x); var after = WarpTomoSession.SeriesStageKeys(changed, changedInputs ?? x);
        return [.. WarpTomoSession.SeriesStageNames.Where(stage => before.GetValueOrDefault(stage) != after.GetValueOrDefault(stage))];
    }

    // Each series stage's key holds its own settings, the keys of its inputs and the checkpoint values it uses: a change
    // outdates that stage and those made from it.
    [Fact]
    public void EachSeriesSettingOutdatesItsStageAndTheStagesAfterIt()
    {
        var s = SeriesBase; var x = Searched;
        string[] all = ["stack", "align", "miss", "ctf", "reconstruct", "thumbnail", "denoise"], fromAlign = all[1..], fromCtf = all[3..];
        Assert.Equal(all, WarpTomoSession.SeriesStageKeys(s, x).Keys.Skip(1));

        Assert.Equal(all, Outdated(s, x, s, x with { Import = 2 }));
        Assert.Equal(all, Outdated(s, x, s with { Alignment = s.Alignment with { AlignmentPixelSizeAngstrom = 12 } }));
        Assert.Equal(fromAlign, Outdated(s, x, s with { Alignment = s.Alignment with { PatchSizeAngstrom = 400 } }));
        Assert.Equal(fromAlign, Outdated(s, x, s with { Alignment = s.Alignment with { MinFieldOfViewPercent = 80 } }));
        Assert.Equal(fromAlign, Outdated(s, x, s with { Alignment = s.Alignment with { Aligner = WarpTomoAligner.AreTomo2 } }));
        // Settings of another aligner leave the alignment as it is.
        Assert.Empty(Outdated(s, x, s with { Alignment = s.Alignment with { FiducialDiameterNanometer = 5, LocalPatchesX = 4, LocalPatchesY = 4, ExpectedThicknessAngstrom = 900 } }));
        // AreTomo 2 aligns with the expected thickness, or the tomogram's without one.
        var aretomo = s with { Alignment = s.Alignment with { Aligner = WarpTomoAligner.AreTomo2 } };
        Assert.Equal(fromAlign, Outdated(aretomo, x, aretomo with { Alignment = aretomo.Alignment with { ExpectedThicknessAngstrom = 900 } }));
        Assert.Empty(Outdated(aretomo, x, aretomo with { Alignment = aretomo.Alignment with { ExpectedThicknessAngstrom = 1500 } }));

        // The checkpoint's axis: a fixed axis aligns again, and the searched axis' start no longer matters.
        var fixedAxis = x with { FixedAxisDegrees = 85.4 };
        Assert.Equal(fromAlign, Outdated(s, x, s, fixedAxis));
        Assert.Empty(Outdated(s, fixedAxis, s, fixedAxis with { SearchFromDegrees = 80 }));
        Assert.Equal(fromAlign, Outdated(s, x, s, x with { SearchFromDegrees = 80 }));
        // The defocus handedness reaches every stage after the alignment; without one, those stages have no keys.
        string[] fromMiss = all[2..];
        Assert.Equal(fromMiss, Outdated(s, x, s, x with { Flipped = true }));
        Assert.Equal(["stack", "align"], WarpTomoSession.SeriesStageKeys(s, x with { Flipped = null }).Keys.Skip(1));

        Assert.Equal(fromMiss, Outdated(s, x, s with { MissAlignment = s.MissAlignment with { WarpGridX = 5 } }));
        Assert.Equal(fromMiss, Outdated(s, x, s with { MissAlignment = s.MissAlignment with { WarpGridY = 2 } }));
        // Whether MissAlignment's result is applied decides what the CTF starts from; what decides it (the run's outcome and
        // the failed-step rule) is not in MissAlignment's own key, nor is the patch batch, which leaves the result as it is.
        Assert.Equal(fromCtf, Outdated(s, x, s, x with { MissApplied = false }));
        Assert.Empty(Outdated(s, x, s with { MissAlignment = s.MissAlignment with { OnFailedStep = WarpTomoFailedStep.RevertToGlobalAlignment, PatchBatch = 8 } }));
        // Turned off, MissAlignment has no key and the CTF is made from the alignment.
        var off = s with { MissAlignment = s.MissAlignment with { Enabled = false } };
        Assert.Equal(["stack", "align", "ctf", "reconstruct", "thumbnail", "denoise"], WarpTomoSession.SeriesStageKeys(off, x).Keys.Skip(1));
        Assert.Equal(["miss", "ctf", "reconstruct", "thumbnail", "denoise"], Outdated(s, x, off));
        Assert.Empty(Outdated(off, x, off, x with { MissApplied = false }));
        Assert.Equal(fromCtf, Outdated(off, x, off, x with { Flipped = true }));
        Assert.Empty(Outdated(off, x, off with { MissAlignment = off.MissAlignment with { WarpGridX = 5 } }));

        Assert.Equal(fromCtf, Outdated(s, x, s with { SeriesCtf = s.SeriesCtf with { HighResolutionAngstrom = 8 } }));
        Assert.Equal(fromCtf, Outdated(s, x, s with { Microscope = s.Microscope with { VoltageKv = 200 } }));
        Assert.Equal(["reconstruct", "thumbnail", "denoise"], Outdated(s, x, s with { Reconstruction = s.Reconstruction with { PixelSizeAngstrom = 12 } }));
        // The half-tomograms are an extra output of the reconstruction, in no key: one made without those denoising asks for
        // is made again while denoising is on, and turning denoising off redoes nothing before it.
        Assert.Empty(Outdated(s, x, s with { Reconstruction = s.Reconstruction with { HalvesFrom = WarpTomoHalves.Tilts } }));
        var noDenoising = s with { Denoising = s.Denoising with { Enabled = false } };
        Assert.Equal(["stack", "align", "miss", "ctf", "reconstruct", "thumbnail"], WarpTomoSession.SeriesStageKeys(noDenoising, x).Keys.Skip(1));
        Assert.Equal(["denoise"], Outdated(s, x, noDenoising));
        Assert.Empty(Outdated(noDenoising, x, noDenoising with { Reconstruction = s.Reconstruction with { HalvesFrom = WarpTomoHalves.Tilts } }));
        // The denoiser's schedule, starting model and re-denoising are not in any key: its versions are kept apart from them.
        Assert.Empty(Outdated(s, x, s with { Denoising = s.Denoising with { FirstTrainingAfterTomograms = 2, RetrainEveryTomograms = 3, TrainingIterations = 10,
            TrainOnAtMostTomograms = 4, KeepRetraining = false, RedenoiseAutomatically = false, Base = WarpTomoDenoiserBase.ModelFile, ModelFile = "start.pt" } }));

        // The checkpoint's own settings reach the stages only through the values it gives them; tilt settings, only through
        // the import's key.
        Assert.Empty(Outdated(s, x, s with { Checkpoint = s.Checkpoint with { SeriesForTiltAxis = 3, DefocusHandedness = WarpTomoHandedness.Flipped } }));
        Assert.Empty(Outdated(s, x, s with { MotionAndCtf = s.MotionAndCtf with { CtfHighResolutionAngstrom = 6 } }));
    }
    // The denoiser's versions are dropped by what changes the half-tomograms it trained on and by its starting model; the
    // schedule, the tomograms' other stages and denoising's own output settings keep them.
    [Fact]
    public void TheDenoiserModelKeyFollowsTheHalfTomogramsItTrainsOn()
    {
        var s = SeriesBase; ulong key = WarpTomoSession.ModelKey(s);
        Assert.NotEqual(key, WarpTomoSession.ModelKey(s with { Reconstruction = s.Reconstruction with { PixelSizeAngstrom = 12 } }));
        Assert.NotEqual(key, WarpTomoSession.ModelKey(s with { Reconstruction = s.Reconstruction with { InvertContrast = !s.Reconstruction.InvertContrast } }));
        Assert.NotEqual(key, WarpTomoSession.ModelKey(s with { Reconstruction = s.Reconstruction with { NormalizeTilts = !s.Reconstruction.NormalizeTilts } }));
        Assert.NotEqual(key, WarpTomoSession.ModelKey(s with { Reconstruction = s.Reconstruction with { HalvesFrom = WarpTomoHalves.Tilts } }));
        Assert.Equal(key, WarpTomoSession.ModelKey(s with { Denoising = s.Denoising with { FirstTrainingAfterTomograms = 2, RetrainEveryTomograms = 3, TrainingIterations = 10 } }));
        Assert.Equal(key, WarpTomoSession.ModelKey(s with { SeriesCtf = s.SeriesCtf with { HighResolutionAngstrom = 8 } }));
        Assert.Equal(TomoDenoising.PretrainedModel, WarpTomoSession.StartingModel(s));
        Assert.Equal("start.pt", WarpTomoSession.StartingModel(s with { Denoising = s.Denoising with { Base = WarpTomoDenoiserBase.ModelFile, ModelFile = "start.pt" } }));
    }
}
