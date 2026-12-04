using Refund.Services.WarpTomo;

namespace Refund.Tests.WarpTomo;

/// <summary>The tilt stage's rules: the motion grid each tilt gets, and which settings outdate which results.</summary>
public sealed class WarpTomoStageTests
{
    static readonly WarpTomoSettings Base = new()
    {
        Input = new() { MovieFolder = "/frames", MoviePattern = "*.tif" },
        Microscope = new() { PixelSizeAngstrom = 1, BinnedPixelSizeAngstrom = 2, DosePerTiltElectronsPerA2 = 2.5m }
    };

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
        Assert.Equal(["motion", "average", "ctf"], before.Keys);

        // A CTF setting redoes CTF alone.
        var ctf = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { CtfHighResolutionAngstrom = 6 } });
        Assert.Equal((before["motion"], before["average"]), (ctf["motion"], ctf["average"]));
        Assert.NotEqual(before["ctf"], ctf["ctf"]);

        // A motion setting redoes motion and everything made from it.
        var motion = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { MotionBfactorA2 = -300 } });
        Assert.All(before.Keys, stage => Assert.NotEqual(before[stage], motion[stage]));

        // Frame skips change the average, not motion or CTF.
        var skips = Keys(Base with { MotionAndCtf = Base.MotionAndCtf with { SkipFirstGroups = 1 } });
        Assert.Equal((before["motion"], before["ctf"]), (skips["motion"], skips["ctf"]));
        Assert.NotEqual(before["average"], skips["average"]);

        // Settings of later stages leave the tilt results current.
        var later = Base with
        {
            Reconstruction = Base.Reconstruction with { PixelSizeAngstrom = 12 },
            TemplateMatching = Base.TemplateMatching with { Enabled = true, DiameterAngstrom = 150 },
            Alignment = Base.Alignment with { Aligner = WarpTomoAligner.AreTomo2 },
            Denoising = Base.Denoising with { TrainingIterations = 600 }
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
}
