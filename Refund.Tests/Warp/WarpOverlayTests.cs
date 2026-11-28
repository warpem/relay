
namespace Refund.Tests.Warp;

/// <summary>
/// The particle overlays Picking and the Monitor draw are computed while rendering; an unreadable pick list or an
/// unwritable overlay folder shows no overlay instead of failing the view.
/// </summary>
public sealed class WarpOverlayTests
{
    private const string Header = WarpSessionFixture.Header;

    [Fact]
    public void UnparsablePicksShowNoOverlay()
    {
        using var f = new WarpSessionFixture();
        f.AddMovie(picks: Header + "ten 20 0.5 1\n");
        Assert.Null(f.Session.GetPicksWithinStar(0, new()));
    }

    // A repeated column, and a column past the end of the rows.
    [Theory]
    [InlineData("data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateX #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n10 20 0.5 1\n")]
    [InlineData("data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #9\n10 20 0.5 1\n")]
    public void MalformedStarShowsNoOverlay(string star)
    {
        using var f = new WarpSessionFixture();
        f.AddMovie(picks: star, extracted: star);
        Assert.Null(f.Session.GetPicksWithinStar(0, new()));
        Assert.Null(f.Session.GetExtractedParticleStar(0));
    }

    [Fact]
    public void UnwritableOverlayFolderShowsNoOverlay()
    {
        using var f = new WarpSessionFixture();
        f.AddMovie(picks: Header + "10 20 0.5 1\n30 40 0.9 2\n", extracted: Header + "10 20 0.5 1\n");
        // A file where the overlay folder should be: creating the folder fails as a full or broken file system would.
        File.WriteAllText(Path.Combine(f.Root, "overlays"), "not a folder");
        Assert.Null(f.Session.GetPicksWithinStar(0, new()));
        Assert.Null(f.Session.GetExtractedParticleStar(0));
    }

    [Fact]
    public void ExistingExtractedOverlayIsNotReadAgain()
    {
        using var f = new WarpSessionFixture();
        var movie = f.AddMovie(picks: Header + "10 20 0.5 1\n", extracted: Header + "10 20 0.5 1\n");
        string overlay = f.Session.GetExtractedParticleStar(0);
        Assert.True(File.Exists(overlay));
        // Every render asks again; the overlay for this extraction is already there, so the list is not read.
        File.WriteAllText(movie.ExtractedStarPath, Header + "ten 20 0.5 1\n");
        Assert.Equal(overlay, f.Session.GetExtractedParticleStar(0));
    }

    [Fact]
    public void PicksOnADenoisedMicrographScaleAlongEachAxisOntoTheImageShown()
    {
        // A denoised micrograph's sides are rounded to even pixels, so its pixel size differs per axis.
        using var f = new WarpSessionFixture();
        var movie = f.AddMovie(picks: Header + "12 30 0.5 1\n");
        movie.EnhancedPixelSize = 6; movie.EnhancedPixelSizeY = 5;
        string[] Row(double pixel, bool? onEnhanced = null) => File.ReadLines(f.Session.GetPicksWithinStar(0, new(), pixel, onEnhanced)!).Last().Split(' ')[..2];
        // Shown on the micrograph itself the picks stay as they are; on the 2 Å average each axis scales by its own size.
        Assert.Equal(["12", "30"], Row(6));
        Assert.Equal(["36", "75"], Row(2));
        // At 6 Å or more the average is not resampled, so it can share the micrograph's X size: the view says which it shows.
        Assert.Equal(["12", "25"], Row(6, onEnhanced: false));
        Assert.Equal(["12", "30"], Row(6, onEnhanced: true));
    }
}
