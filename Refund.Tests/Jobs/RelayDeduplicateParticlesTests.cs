using System.Text.Json;
using Refund.DataModel;
using Refund.JobQueues;
using Refund.JobResources;
using Refund.Jobs.Common.Tools.DeduplicateParticles;
using Refund.Jobs.Common.Tools.RelayDeduplicateParticles;
using Refund.Utils;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public class RelayDeduplicateParticlesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay native dedup " + Guid.NewGuid().ToString("N"));

    public RelayDeduplicateParticlesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private RelayDeduplicateParticles NewJob(params ParticleSet[] inputs)
    {
        JobRegistry.EnsurePopulated();
        var job = new RelayDeduplicateParticles { Id = 7, Space = new Space { RootDirectory = _root } };
        var port = job.PortsIn[RelayDeduplicateParticles.PortInParticles];
        foreach (var input in inputs)
        {
            var source = new PortOut(job, typeof(ParticleSet), "source", "Source", _ => input.Copy());
            port.Edges.Add(new Edge { Source = source, Target = port });
        }
        return job;
    }

    private static ParticleSet SingleStar(string path = "J1/particles.star", decimal pixelSize = 1.35M) => new()
    {
        ParticlesSingleStarPath = path,
        HasData = true,
        HasPositions = true,
        HasShifts = true,
        CoordPixelSize = pixelSize,
        ItemCount = 1000
    };

    private static ParticleDeduplicator.Options Options(double distance, double? pixelSize = 1, bool dropBoth = false,
        string[]? scores = null, bool lowerIsBetter = false) =>
        new(distance, dropBoth, scores ?? [], ScoreRequired: false, lowerIsBetter, pixelSize);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string[] ImageNames(string path) => File.ReadAllLines(path)
        .SelectMany(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(t => t.Contains("@a")).ToArray();

    #region Geometry

    private static (double, double, double)[] Line(params double[] xs) => xs.Select(x => (x, 0.0, 0.0)).ToArray();

    [Fact]
    public void GreedyKeepsBothEndsOfAChainUnlikeRelion()
    {
        // 0–10 and 10–20 are duplicates at 12 Å, 0–20 is not. RELION would keep only the last particle.
        Assert.Equal([true, false, true], ParticleDeduplicator.Deduplicate(Line(0, 10, 20), null, 12, dropBoth: false));
        // With the middle one best, it alone survives.
        Assert.Equal([false, true, false], ParticleDeduplicator.Deduplicate(Line(0, 10, 20), [1, 3, 2], 12, dropBoth: false));
    }

    [Fact]
    public void DropBothRemovesEveryParticleWithANeighbour()
    {
        Assert.Equal([false, false, false, true], ParticleDeduplicator.Deduplicate(Line(0, 10, 20, 100), null, 12, dropBoth: true));
    }

    [Fact]
    public void DistanceIsInclusiveAndThreeDimensional()
    {
        Assert.Equal([true, false], ParticleDeduplicator.Deduplicate(Line(0, 12), null, 12, false));
        Assert.Equal([true, true], ParticleDeduplicator.Deduplicate(new[] { (0.0, 0.0, 0.0), (0.0, 0.0, 12.5) }, null, 12, false));
    }

    [Fact]
    public void NearestNeighboursMatchBruteForce()
    {
        var random = new Random(4);
        var points = Enumerable.Range(0, 400).Select(_ => (random.NextDouble() * 4000, random.NextDouble() * 4000, random.NextDouble() * 300))
            .Append((50000.0, 50000.0, 0.0)).ToArray();
        var actual = ParticleDeduplicator.NearestNeighbours(points);
        for (int i = 0; i < points.Length; i++)
        {
            double expected = Enumerable.Range(0, points.Length).Where(j => j != i).Min(j =>
                Math.Sqrt(Math.Pow(points[i].Item1 - points[j].Item1, 2) + Math.Pow(points[i].Item2 - points[j].Item2, 2) +
                          Math.Pow(points[i].Item3 - points[j].Item3, 2)));
            Assert.Equal(expected, actual[i], 9);
        }
        Assert.Equal([double.PositiveInfinity], ParticleDeduplicator.NearestNeighbours(Line(5)));
    }

    #endregion

    #region STAR files

    private const string Optics2D = """

        data_optics

        loop_
        _rlnOpticsGroup #1
        _rlnImagePixelSize #2
        1 2.0

        """;

    // Warp ts_export_particles: pixel coordinates at 4 Å/px, shifts in Å, tilt series in rlnMicrographName.
    // 1/2 differ by 40 Å in Z only; 3/4 are 12 Å apart; 6 is shifted 20 Å in Z onto 5.
    private static string WarpTomo(string idColumn) => $"""

        data_optics

        loop_
        _rlnOpticsGroup #1
        _rlnImagePixelSize #2
        1 4.0

        data_particles

        loop_
        _{idColumn} #1
        _rlnCoordinateX #2
        _rlnCoordinateY #3
        _rlnCoordinateZ #4
        _rlnOriginXAngst #5
        _rlnOriginYAngst #6
        _rlnOriginZAngst #7
        _rlnOpticsGroup #8
        _rlnImageName #9
        t1 100 100 100 0 0 0 1 1@a
        t1 100 100 110 0 0 0 1 2@a
        t1 300 300 50 0 0 0 1 3@a
        t1 303 300 50 0 0 0 1 4@a
        t2 100 100 100 0 0 0 1 5@a
        t2 100 100 100 0 0 -20 1 6@a

        """;

    [Theory]
    [InlineData("rlnMicrographName")]
    [InlineData("rlnTomoName")]
    public void WarpTomogramPixelCoordinatesAreComparedIn3DAngstrom(string idColumn)
    {
        string input = Write("warp.star", WarpTomo(idColumn)), output = Path.Combine(_root, "out.star");
        var result = ParticleDeduplicator.ProcessFile(input, output, Options(20, pixelSize: 4), CancellationToken.None);
        Assert.Equal(["1@a", "2@a", "3@a", "5@a"], ImageNames(output));
        Assert.True(result.Is3D);
        Assert.Equal(2, result.Groups);
        Assert.Equal(6, result.Particles);
        Assert.Equal(4, result.Kept);
    }

    [Fact]
    public void Relion5CentredAngstromCoordinatesNeedNoPixelSize()
    {
        string input = Write("relion5.star", """

            data_particles

            loop_
            _rlnTomoName #1
            _rlnCenteredCoordinateXAngst #2
            _rlnCenteredCoordinateYAngst #3
            _rlnCenteredCoordinateZAngst #4
            _rlnOriginXAngst #5
            _rlnOriginYAngst #6
            _rlnOriginZAngst #7
            _rlnImageName #8
            t1 0 0 0 0 0 0 1@a
            t1 0 0 10 0 0 0 2@a
            t1 0 0 100 0 0 0 3@a
            t2 0 0 40 0 0 25 4@a
            t2 0 0 10 0 0 0 5@a

            """);
        string output = Path.Combine(_root, "out.star");
        var result = ParticleDeduplicator.ProcessFile(input, output, Options(20, pixelSize: null), CancellationToken.None);
        Assert.Equal(["1@a", "3@a", "4@a"], ImageNames(output));
        Assert.True(result.ByTomogram);
    }

    private const string Scored = """

        data_particles

        loop_
        _rlnMicrographName #1
        _rlnCoordinateX #2
        _rlnCoordinateY #3
        _rlnOriginXAngst #4
        _rlnOriginYAngst #5
        _rlnOpticsGroup #6
        _rlnImageName #7
        _rlnAutopickFigureOfMerit #8
        _rlnLCCmax #9
        m1.mrc 100 100 0 0 1 1@a 0.5 3
        m1.mrc 105 100 0 0 1 2@a 0.9 1
        'm 2.mrc' 300 300 20 0 1 3@a nan 2
        'm 2.mrc' 290 300 0 0 1 4@a 0.1 2
        m3.mrc 500 500 0 0 1 5@a 0.1 2

        data_extra

        _rlnFoo bar
        """;

    [Fact]
    public void BetterScoreSurvivesAndEverythingElseIsCopiedVerbatim()
    {
        string input = Write("scored.star", Optics2D + Scored), output = Path.Combine(_root, "out.star");
        var result = ParticleDeduplicator.ProcessFile(input, output, Options(15, pixelSize: null, scores: RelayDeduplicateParticles.AutoScoreColumns),
            CancellationToken.None);
        // 2@a outscores 1@a; 3@a (shifted 20 Å = 10 px onto 4@a) has an unparseable score and loses.
        Assert.Equal(["2@a", "4@a", "5@a"], ImageNames(output));
        Assert.Equal("rlnAutopickFigureOfMerit", result.ScoreColumn);
        Assert.Equal(2.0, result.PixelSizeFromStar);
        string text = File.ReadAllText(output);
        Assert.StartsWith((Optics2D + Scored)[..(Optics2D + Scored).IndexOf("m1.mrc 100", StringComparison.Ordinal)], text);
        Assert.EndsWith("data_extra\n\n_rlnFoo bar", text.TrimEnd());
        Assert.Contains("'m 2.mrc'", text);

        ParticleDeduplicator.ProcessFile(input, output, Options(15, pixelSize: null, scores: ["rlnLCCmax"], lowerIsBetter: true), CancellationToken.None);
        Assert.Equal(["2@a", "3@a", "5@a"], ImageNames(output));
    }

    [Fact]
    public void MissingRequiredScoreColumnFails()
    {
        string input = Write("scored.star", Optics2D + Scored);
        var options = Options(15, scores: ["rlnMissing"]) with { ScoreRequired = true };
        Assert.Throws<InvalidDataException>(() => ParticleDeduplicator.ProcessFile(input, Path.Combine(_root, "o.star"), options, CancellationToken.None));
    }

    [Fact]
    public void MicrographPixelSizeInTheOpticsTableBeatsTheImagePixelSize()
    {
        string optics = Optics2D.Replace("_rlnImagePixelSize #2\n1 2.0", "_rlnImagePixelSize #2\n_rlnMicrographPixelSize #3\n1 2.0 0.5");
        string input = Write("mic.star", optics + Scored);
        var result = ParticleDeduplicator.ProcessFile(input, Path.Combine(_root, "o.star"), Options(15, pixelSize: null), CancellationToken.None);
        Assert.Equal(0.5, result.PixelSizeFromStar);
        // 5 px at 0.5 Å/px is 2.5 Å; 1@a/2@a and 3@a/4@a (a 20 Å shift onto 15 Å apart) still collide within 15 Å.
        Assert.Equal(3, result.Kept);
    }

    #endregion

    #region Job

    [Fact]
    public void RunsInProcessWithoutExternalModules()
    {
        var job = NewJob(SingleStar());
        Assert.IsAssignableFrom<ILocalJob>(job);
        Assert.Equal(JobQueueType.Local, job.QueueType);
        Assert.DoesNotContain("beam", job.RequiredModules);
        Assert.DoesNotContain("relion", job.RequiredModules);
        Assert.Empty(job.ValidateInputs());
        Assert.Empty(job.ValidatePortInputs());
    }

    [Fact]
    public void OptionsFollowTheParameters()
    {
        var job = NewJob(SingleStar());
        var options = job.ComposeOptions(SingleStar());
        Assert.Equal(20, options.DistanceAngstrom);
        Assert.False(options.DropBoth);
        Assert.Equal(RelayDeduplicateParticles.AutoScoreColumns, options.ScoreCandidates);
        Assert.Equal(1.35, options.CoordinatePixelSize);

        job.CoordinatePixelSize = 0.83M;
        Assert.Equal(0.83, job.ComposeOptions(SingleStar()).CoordinatePixelSize);
        job.CoordinatePixelSize = null;
        var unknown = SingleStar();
        unknown.HasCoordPixelSize = false;
        Assert.Null(job.ComposeOptions(unknown).CoordinatePixelSize);

        job.Score = DuplicateScore.Column;
        Assert.Contains(nameof(RelayDeduplicateParticles.ScoreColumn), job.ValidateInputs().Keys);
        job.ScoreColumn = " rlnLCCmax ";
        job.LowerIsBetter = true;
        options = job.ComposeOptions(SingleStar());
        Assert.Equal(["rlnLCCmax"], options.ScoreCandidates);
        Assert.True(options.ScoreRequired && options.LowerIsBetter);

        job.Removal = DuplicateRemoval.Both;
        options = job.ComposeOptions(SingleStar());
        Assert.True(options.DropBoth);
        Assert.Empty(options.ScoreCandidates);
        Assert.False(options.LowerIsBetter);
    }

    [Fact]
    public void NormalizedCoordinatesAreRejected()
    {
        var normalized = SingleStar();
        normalized.HasNormalizedCoords = true;
        Assert.NotEmpty(NewJob(normalized).ValidatePortInputs());
    }

    [Fact]
    public void SeveralWarpTiltSeriesSetsMergeWithoutTomogramsStar()
    {
        var tilt1 = SingleStar("/data/J4/particles.star");
        var tilt2 = SingleStar("/data/J5/particles.star");
        tilt1.DataDimensionality = tilt2.DataDimensionality = ParticleType.Tiltseries;
        Assert.Empty(NewJob(tilt1, tilt2).ValidatePortInputs());
    }

    [Fact]
    public void RunLocalWritesParticlesReportAndCard()
    {
        Write("J1/particles.star", WarpTomo("rlnMicrographName"));
        var job = NewJob(SingleStar(pixelSize: 4));
        var port = job.PortsOut[RelayDeduplicateParticles.PortOutParticles];
        Assert.Null(port.GetResource().ItemCount);
        Assert.Null(job.TrackProgressResults());

        job.Stage();
        job.RunLocal(CancellationToken.None);
        Assert.Equal(["1@a", "2@a", "3@a", "5@a"], ImageNames(job.ResParticlesStar));

        var report = JsonDocument.Parse(File.ReadAllText(job.ResReport)).RootElement;
        Assert.Equal(6, report.GetProperty("particles").GetInt32());
        Assert.Equal(4, report.GetProperty("kept").GetInt32());
        Assert.Equal(2, report.GetProperty("removed").GetInt32());
        Assert.Equal("worse", report.GetProperty("drop").GetString());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("score").ValueKind);
        Assert.Equal("tilt series", report.GetProperty("group_kind").GetString());
        var neighbours = report.GetProperty("nearest_neighbour_angstrom");
        Assert.Equal(6, neighbours.GetProperty("particles").GetInt32());
        Assert.True(neighbours.GetProperty("quantiles").GetProperty("p95").GetDouble() > 0);

        string[]? arguments = null;
        Action? update;
        using (BakeryWrapper.BeginBatch(manifest =>
               {
                   using var json = JsonDocument.Parse(File.ReadAllText(manifest));
                   arguments = json.RootElement[0].GetProperty("ArgumentList").EnumerateArray().Select(a => a.GetString()!).ToArray();
               }))
            update = job.TrackProgressResults();
        update!.Invoke();
        Assert.Equal(["deduplicate-particles-job-card", "--report-file", job.ResReport, "--output-file", job.VisCard(0)], arguments);
        Assert.Equal(4, job.KeptParticleCount);
        Assert.Equal(4, port.GetResource().ItemCount);
        Assert.Null(job.TrackProgressResults());
    }

    [Fact]
    public void FolderInputStaysAFolder()
    {
        Write("picks/a.star", Optics2D + Scored);
        Write("picks/b.star", WarpTomo("rlnTomoName"));
        var job = NewJob(new ParticleSet
        {
            ParticlesMultiStarDirectory = "picks", HasPositions = true, CoordPixelSize = 2,
            ToMultiStarPath = item => Path.Combine(_root, "picks", item + ".star")
        });
        Assert.Equal(Path.Combine(job.ResParticlesDirectory, "a.star"),
            ((ParticleSet)job.PortsOut[RelayDeduplicateParticles.PortOutParticles].GetResource()).ToMultiStarPath("a"));

        job.Removal = DuplicateRemoval.Both;
        job.RunLocal(CancellationToken.None);
        // At 2 Å/px: 1@a/2@a (10 Å) and 3@a/4@a collide; in b, 3@a/4@a (6 Å) and 5@a/6@a (20 Å) do, 1@a/2@a (20 Å) too.
        Assert.Equal(["5@a"], ImageNames(Path.Combine(job.ResParticlesDirectory, "a.star")));
        Assert.Empty(ImageNames(Path.Combine(job.ResParticlesDirectory, "b.star")));
        Assert.DoesNotContain(Directory.GetDirectories(job.DirectoryPath), d => d.EndsWith(".tmp"));
    }

    #endregion
}
