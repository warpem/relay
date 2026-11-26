using Refund.DataModel;
using Refund.JobQueues;
using Refund.JobResources;
using Refund.Jobs.Common.Tools.RelionDeduplicateParticles;
using Refund.Utils;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public class RelionDeduplicateParticlesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay relion dedup " + Guid.NewGuid().ToString("N"));

    public RelionDeduplicateParticlesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private RelionDeduplicateParticles NewJob(params ParticleSet[] inputs)
    {
        JobRegistry.EnsurePopulated();
        var job = new RelionDeduplicateParticles { Id = 7, Space = new Space { RootDirectory = _root } };
        var port = job.PortsIn[RelionDeduplicateParticles.PortInParticles];
        foreach (var input in inputs)
        {
            var source = new PortOut(job, typeof(ParticleSet), "source", "Source", _ => input.Copy());
            port.Edges.Add(new Edge { Source = source, Target = port });
        }
        return job;
    }

    private static ParticleSet SingleStar(string path = "J1/particles.star") => new()
    {
        ParticlesSingleStarPath = path,
        HasData = true,
        HasPositions = true,
        HasShifts = true,
        CoordPixelSize = 1.35M,
        ItemCount = 1000
    };

    [Fact]
    public void RunsRelionStarHandlerOnTheCpuQueue()
    {
        var job = NewJob(SingleStar());
        Assert.IsAssignableFrom<IClusterJob>(job);
        Assert.Equal(JobQueueType.CPU, job.QueueType);
        Assert.Contains("relion", job.RequiredModules);
        Assert.DoesNotContain("beam", job.RequiredModules);
        Assert.Equal(0, job.GpuCount);
        Assert.Equal("relion_star_handler", job.CommandName);
        Assert.Contains(job.PathSuccess, job.CommandSuffix);
    }

    [Fact]
    public void DefaultsDeduplicateTheScoreSortedCopyWithin20Angstrom()
    {
        var job = NewJob(SingleStar());
        Assert.Empty(job.ValidateInputs());
        Assert.Empty(job.ValidatePortInputs());
        var args = job.ComposeCommandArguments();
        Assert.EndsWith("sorted_input.star", args["i"]);
        Assert.False(Path.IsPathRooted(args["i"]));
        Assert.EndsWith("particles.star", args["o"]);
        Assert.Equal("20", args["remove_duplicates"]);
        Assert.Equal("1.35", args["image_angpix"]);

        job.CoordinatePixelSize = 0.83M;
        Assert.Equal("0.83", job.ComposeCommandArguments()["image_angpix"]);
    }

    [Fact]
    public void FileOrderReadsTheInputDirectly()
    {
        var job = NewJob(SingleStar());
        job.Score = RelionDuplicateScore.None;
        Assert.Equal(Path.Combine("J1", "particles.star"), job.ComposeCommandArguments()["i"]);
    }

    [Fact]
    public void PixelSizeIsLeftToRelionWhenUnknownOrCoordinatesAreCentredAngstrom()
    {
        var unknown = SingleStar();
        unknown.HasCoordPixelSize = false;
        Assert.False(NewJob(unknown).ComposeCommandArguments().ContainsKey("image_angpix"));

        var centred = SingleStar();
        centred.HasCenteredCoords = true;
        Assert.False(NewJob(centred).ComposeCommandArguments().ContainsKey("image_angpix"));
    }

    [Fact]
    public void FoldersAndNormalizedCoordinatesAreRejected()
    {
        var folder = new ParticleSet { ParticlesMultiStarDirectory = "J1/particles", HasPositions = true };
        Assert.NotEmpty(NewJob(folder).ValidatePortInputs());

        var normalized = SingleStar();
        normalized.HasNormalizedCoords = true;
        Assert.NotEmpty(NewJob(normalized).ValidatePortInputs());
    }

    [Fact]
    public void ScoreColumnMustBeNamed()
    {
        var job = NewJob(SingleStar());
        job.Score = RelionDuplicateScore.Column;
        Assert.Contains(nameof(RelionDeduplicateParticles.ScoreColumn), job.ValidateInputs().Keys);
        job.ScoreColumn = "rln Bad";
        Assert.Contains(nameof(RelionDeduplicateParticles.ScoreColumn), job.ValidateInputs().Keys);
        job.ScoreColumn = "rlnLCCmax";
        Assert.Empty(job.ValidateInputs());
    }

    private const string Star = """

        # version 50001

        data_optics

        loop_
        _rlnOpticsGroup #1
        _rlnImagePixelSize #2
        1 2.0

        data_particles

        loop_
        _rlnMicrographName #1
        _rlnImageName #2
        _rlnAutopickFigureOfMerit #3
        _rlnLCCmax #4
        m1.mrc 1@a.mrcs 0.5 3
        m1.mrc 2@a.mrcs 0.9 1
        'm 2.mrc' 3@a.mrcs nan 2
        m2.mrc 4@a.mrcs 0.5 2

        data_extra

        _rlnFoo bar
        """;

    private string[] SortedImageNames(string[] candidates, bool lowerIsBetter, out string used)
    {
        string input = Path.Combine(_root, "in.star"), output = Path.Combine(_root, "out.star");
        File.WriteAllText(input, Star);
        used = RelionDeduplicateParticles.SortWorstFirst(input, output, candidates, lowerIsBetter, required: false);
        var text = File.ReadAllText(output);
        Assert.StartsWith(Star[..Star.IndexOf("m1.mrc", StringComparison.Ordinal)], text);
        Assert.EndsWith("data_extra\n\n_rlnFoo bar", text.TrimEnd());
        Assert.Contains("'m 2.mrc'", text);
        return text.Split('\n').Where(l => l.Contains("@a.mrcs")).Select(l => l.Split(' ').First(t => t.Contains('@'))).ToArray();
    }

    [Fact]
    public void SortPutsTheBestLastStablyAndUnparseableFirst()
    {
        Assert.Equal(["3@a.mrcs", "1@a.mrcs", "4@a.mrcs", "2@a.mrcs"],
            SortedImageNames(RelionDeduplicateParticles.AutoScoreColumns, false, out var used));
        Assert.Equal("rlnAutopickFigureOfMerit", used);

        // rlnLCCmax 3, 1, 2, 2 with lower better: the highest goes first, the lowest last, ties keep file order.
        Assert.Equal(["1@a.mrcs", "3@a.mrcs", "4@a.mrcs", "2@a.mrcs"], SortedImageNames(["rlnLCCmax"], true, out _));
    }

    [Fact]
    public void WithoutAScoreColumnTheFileIsCopiedUnchanged()
    {
        Assert.Equal(["1@a.mrcs", "2@a.mrcs", "3@a.mrcs", "4@a.mrcs"], SortedImageNames(["rlnMissing"], false, out var used));
        Assert.Null(used);
        Assert.Throws<InvalidDataException>(() => RelionDeduplicateParticles.SortWorstFirst(
            Path.Combine(_root, "in.star"), Path.Combine(_root, "x.star"), ["rlnMissing"], false, required: true));
    }

    [Fact]
    public void OutputCountIsUnknownUntilRelionFinishes()
    {
        var job = NewJob(SingleStar());
        Assert.Null(job.PortsOut[RelionDeduplicateParticles.PortOutParticles].GetResource().ItemCount);
        Assert.Null(job.TrackProgressResults());

        Directory.CreateDirectory(job.DirectoryPath);
        File.WriteAllText(job.ResParticlesStar, Star);
        Assert.Null(job.TrackProgressResults());
        File.WriteAllText(job.PathSuccess, "");
        job.TrackProgressResults()!();
        Assert.Equal(4, job.KeptParticleCount);
        Assert.Equal(4, job.PortsOut[RelionDeduplicateParticles.PortOutParticles].GetResource().ItemCount);
    }
    [Fact]
    public void SortedCopyMakesRelionKeepTheBetterParticle()
    {
        if (!File.Exists("/usr/local/bin/relion_star_handler"))
            return;
        // p1/p2 and p3/p4 are duplicates; the better of each pair is listed first, so RELION alone would drop it.
        string input = Path.Combine(_root, "in.star"), sorted = Path.Combine(_root, "sorted.star"), output = Path.Combine(_root, "out.star");
        File.WriteAllText(input, """

            data_optics

            loop_
            _rlnOpticsGroup #1
            _rlnOpticsGroupName #2
            _rlnImagePixelSize #3
            _rlnImageSize #4
            _rlnImageDimensionality #5
            _rlnVoltage #6
            _rlnSphericalAberration #7
            _rlnAmplitudeContrast #8
            1 opticsGroup1 2.0 64 2 300 2.7 0.1

            data_particles

            loop_
            _rlnCoordinateX #1
            _rlnCoordinateY #2
            _rlnMicrographName #3
            _rlnOriginXAngst #4
            _rlnOriginYAngst #5
            _rlnOpticsGroup #6
            _rlnImageName #7
            _rlnLogLikeliContribution #8
            100 100 m1.mrc 0 0 1 1@a.mrcs 9
            105 100 m1.mrc 0 0 1 2@a.mrcs 1
            300 300 m1.mrc 0 0 1 3@a.mrcs 8
            300 305 m1.mrc 0 0 1 4@a.mrcs 2
            500 500 m1.mrc 0 0 1 5@a.mrcs 1
            """);
        RelionDeduplicateParticles.SortWorstFirst(input, sorted, RelionDeduplicateParticles.AutoScoreColumns, false, required: false);
        var process = System.Diagnostics.Process.Start("relion_star_handler",
            ["--i", sorted, "--o", output, "--remove_duplicates", "15", "--image_angpix", "1"])!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        var kept = File.ReadAllText(output).Split('\n').Where(l => l.Contains("@a.mrcs"))
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[6]).Order().ToArray();
        Assert.Equal(["1@a.mrcs", "3@a.mrcs", "5@a.mrcs"], kept);
    }
}
