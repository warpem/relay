using Refund.Services.Warp;

namespace Refund.Tests.Warp;

public sealed class WarpEpuTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "warp-epu-" + Guid.NewGuid().ToString("N"));

    /// <summary>The shape of an EPU exposure XML around its beam shift (namespaces as EPU writes them).</summary>
    internal static string Xml(double x, double y) =>
        "<MicroscopeImage xmlns=\"http://schemas.datacontract.org/2004/07/Fei.SharedObjects\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        "<microscopeData><optics><BeamDiameter>6.5E-07</BeamDiameter>" +
        $"<BeamShift xmlns:a=\"http://schemas.datacontract.org/2004/07/Fei.Types\"><a:_x>{x.ToString(System.Globalization.CultureInfo.InvariantCulture)}</a:_x><a:_y>{y.ToString(System.Globalization.CultureInfo.InvariantCulture)}</a:_y></BeamShift>" +
        "<BeamTilt xmlns:a=\"http://schemas.datacontract.org/2004/07/Fei.Types\"><a:_x>9</a:_x><a:_y>9</a:_y></BeamTilt></optics></microscopeData></MicroscopeImage>";

    [Theory]
    [InlineData("FoilHole_1_Data_2_3_20250101_120000_Fractions.tiff")]
    [InlineData("FoilHole_1_Data_2_3_20250101_120000_fractions.tiff")]
    [InlineData("FoilHole_1_Data_2_3_20250101_120000_Fractions.mrc")]
    [InlineData("FoilHole_1_Data_2_3_20250101_120000_EER.eer")]
    public void MoviesShareTheirXmlsName(string movie)
    {
        Assert.Equal("FoilHole_1_Data_2_3_20250101_120000", WarpEpu.Stem(movie));
        Assert.Equal("foilhole_1_data_2_3_20250101_120000", WarpEpu.Key(movie));
        // Copies often add a prefix; the exposure's core still matches.
        Assert.Equal(WarpEpu.Key(movie), WarpEpu.Key("123456789012345678901_" + movie));
    }

    [Fact]
    public void BeamShiftIsReadBesideTheMovieOrFromAMetadataFolder()
    {
        string session = Path.Combine(_root, "epu session"), data = Path.Combine(session, "Images-Disc1", "GridSquare_7", "Data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "FoilHole_1_Data_2_3_20250101_120000.xml"), Xml(.049, -.113));
        // Fraction metadata carries no beam shift, and is never taken for the exposure's XML.
        File.WriteAllText(Path.Combine(data, "FoilHole_1_Data_2_4_20250101_120100_Fractions.xml"), Xml(5, 5));
        string beside = Path.Combine(data, "FoilHole_1_Data_2_3_20250101_120000_Fractions.tiff");
        var shift = WarpEpu.Read(WarpEpu.Beside(beside)!)!;
        Assert.Equal((.049, -.113, session), (shift.X, shift.Y, shift.Session));

        // Movies stored elsewhere are matched in the metadata folder, searched recursively.
        string movies = Path.Combine(_root, "movies");
        Directory.CreateDirectory(movies);
        string apart = Path.Combine(movies, "FoilHole_1_Data_2_3_20250101_120000_EER.eer");
        Assert.Null(WarpEpu.Beside(apart));
        Assert.Null(new WarpEpu.Finder("").Find(apart));
        var finder = new WarpEpu.Finder(session);
        Assert.Equal(WarpEpu.Beside(beside), finder.Find(apart));
        Assert.Null(finder.Find(Path.Combine(movies, "FoilHole_1_Data_2_4_20250101_120100_EER.eer")));

        File.WriteAllText(Path.Combine(data, "broken.xml"), "<MicroscopeImage>");
        Assert.Null(WarpEpu.Read(Path.Combine(data, "broken.xml")));
        Assert.Equal("", WarpEpu.SessionOf(Path.Combine(movies, "a.xml")));
    }

    [Fact]
    public void AMovieFoundAsALinkHasItsXmlBesideTheMovieItLeadsTo()
    {
        string data = Path.Combine(_root, "epu", "Images-Disc1", "GridSquare_7", "Data"), input = Path.Combine(_root, "input");
        Directory.CreateDirectory(data); Directory.CreateDirectory(input);
        const string stem = "FoilHole_1_Data_2_3_20250101_120000";
        string xml = Path.Combine(data, stem + ".xml"), movie = Path.Combine(data, stem + "_EER.eer");
        File.WriteAllText(xml, Xml(.049, -.113)); File.WriteAllBytes(movie, []);
        // The input folder links to EPU's storage, under the movie's own name or another one.
        string link = Path.Combine(input, stem + "_EER.eer"), renamed = Path.Combine(input, "movie_0001.eer");
        File.CreateSymbolicLink(link, movie); File.CreateSymbolicLink(renamed, Path.Combine("..", "epu", "Images-Disc1", "GridSquare_7", "Data", stem + "_EER.eer"));
        var finder = new WarpEpu.Finder("");
        Assert.Equal(xml, finder.Find(link));
        Assert.Equal(xml, finder.Find(renamed));
        Assert.Equal(Path.Combine(_root, "epu"), WarpEpu.Read(finder.Find(link)!)!.Session);
        // An XML beside the link itself comes first.
        string own = Path.Combine(input, stem + ".xml");
        File.WriteAllText(own, Xml(1, 1));
        Assert.Equal(own, finder.Find(link));

        // Movies stored apart from their XMLs are matched in the metadata folder by what the link leads to.
        string movies = Path.Combine(_root, "movies"), elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(movies); Directory.CreateDirectory(elsewhere);
        string apart = Path.Combine(movies, "FoilHole_1_Data_2_4_20250101_120100_EER.eer"), apartXml = Path.Combine(data, "FoilHole_1_Data_2_4_20250101_120100.xml");
        File.WriteAllBytes(apart, []); File.WriteAllText(apartXml, Xml(0, 0));
        string alias = Path.Combine(elsewhere, "movie_0002.eer");
        File.CreateSymbolicLink(alias, apart);
        Assert.Null(new WarpEpu.Finder("").Find(alias));
        Assert.Equal(apartXml, new WarpEpu.Finder(Path.Combine(_root, "epu")).Find(alias));
    }

    [Fact]
    public void GroupsFollowBeamShiftPerSessionAndNeverChangeAsMoviesArrive()
    {
        // Two holes, two shots each (0.025 apart), a later return to the first hole, one exposure without metadata,
        // and the same position in another EPU session.
        WarpBeamShift[] shifts =
        [
            new(0, 0, "a"), new(.025, 0, "a"), new(.1, 0, "a"), new(.125, .002, "a"),
            null, new(.004, .001, "a"), new(0, 0, "b")
        ];
        Assert.Equal([1, 1, 2, 2, 0, 1, 3], WarpEpu.Group(shifts, .05));
        // A smaller radius separates the shots.
        Assert.Equal([1, 2, 3, 4, 0, 1, 5], WarpEpu.Group(shifts, .01));
        // Groups given to earlier exposures do not depend on later ones.
        for (int n = 1; n <= shifts.Length; n++)
            Assert.Equal(WarpEpu.Group(shifts, .05)[..n], WarpEpu.Group(shifts[..n], .05));
    }

    [Fact]
    public void AShiftReadLaterIsGroupedAfterThoseReadBeforeIt()
    {
        // The first exposure's XML could not be read at the first export; the others' were.
        WarpBeamShift[] second = [new(.2, 0, "a", 2), new(0, 0, "a", 1), new(.1, 0, "a", 1), new(.02, 0, "a", 1)];
        WarpBeamShift?[] first = [null, .. second[1..]];
        Assert.Equal([0, 1, 2, 1], WarpEpu.Group(first, .05));
        // Read at the second export, it is taken after them: it starts a group here, and moves no exposure grouped before.
        Assert.Equal([3, 1, 2, 1], WarpEpu.Group(second, .05));
        // Taken in acquisition order instead, it would start the first group and renumber the others.
        Assert.Equal([1, 2, 3, 2], WarpEpu.Group(second.Select(s => s with { Sequence = 0 }).ToArray(), .05));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
