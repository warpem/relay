using Refund.DataModel;
using Refund.JobResources;
using Refund.Jobs.Refinement.Classes2D.Class2D;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Utils;
using Refine3DJob = Refund.Jobs.Refinement.Refinement3D.Refine3D.Refine3D;

namespace Refund.Tests.Jobs;

/// <summary>
/// Relay's angular sampling and offset parameters must reach RELION in RELION's units. The expected values mirror
/// what the RELION GUI (pipeline_jobs.cpp, Refine3D/Class3D/Class2D getCommands) writes for the same settings, and
/// were checked against relion_refine 5.0.1: <c>--offset_range 2.5 --offset_step 1</c> on 2.0 Å/px data is recorded
/// in run_it000_sampling.star as an offset range of 5 Å and a step of 2 Å, i.e. the CLI takes pixels.
/// </summary>
[Collection("JobRegistry")]
public class RelionSamplingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay sampling " + Guid.NewGuid().ToString("N"));

    public RelionSamplingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    #region Pure conversions

    // UI order -> RELION GUI "sampling" index -> CLI value: 30° is 1 -> 0, 7.5° is 3 -> 2, 1.8° is 5 -> 4.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 4)]
    [InlineData(9, 8)]
    public void HealpixOrder_IsOneLowerThanTheUiValue(int ui, int cli) =>
        Assert.Equal(cli, RelionSampling.ToCliHealpixOrder(ui));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10)]
    public void HealpixOrder_RejectsSamplingsRelionDoesNotHave(int ui) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RelionSampling.ToCliHealpixOrder(ui));

    [Fact]
    public void Offsets_AreConvertedFromAngstromToPixels_AndTheStepIsDoubled()
    {
        Assert.Equal(2.5m, RelionSampling.ToCliOffsetRange(5m, 2m));
        Assert.Equal(1m, RelionSampling.ToCliOffsetStep(1m, 2m));  // 1 Å = 0.5 px, doubled for oversampling 1
        Assert.Equal(1.5m, RelionSampling.ToCliOffsetStep(1.5m, 2m));
    }

    [Fact]
    public void Offsets_RejectAMissingPixelSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RelionSampling.ToCliOffsetRange(5m, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => RelionSampling.ToCliOffsetStep(5m, -1m));
    }

    [Theory]
    [InlineData(15f, 5f)]
    [InlineData(9f, 3f)]
    [InlineData(120f, 30f)] // GUI caps the range at 90°
    [InlineData(-1f, -1f)]  // "no prior"
    [InlineData(0f, 0f)]
    public void HelicalRange_BecomesSigma(float range, float sigma) =>
        Assert.Equal(sigma, RelionSampling.ToCliSigma(range), 4);

    #endregion

    #region Pixel size lookup

    private string WriteParticles(string name, string pixelSize)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path,
            "data_optics\n\nloop_\n_rlnOpticsGroup #1\n_rlnImagePixelSize #2\n_rlnImageSize #3\n" +
            $"1 {pixelSize} 64\n\ndata_particles\n\nloop_\n_rlnImageName #1\n000001@a.mrcs\n");
        return path;
    }

    [Fact]
    public void PixelSize_IsReadFromTheOpticsTable()
    {
        var particles = new ParticleSet { ParticlesSingleStarPath = WriteParticles("p.star", "1.3") };
        Assert.Equal(1.3m, RelionSampling.GetParticlePixelSize(particles, _root));
    }

    [Fact]
    public void PixelSize_ForTiltSeriesFollowsTheOptimisationSetToTheParticles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Select", "job001"));
        WriteParticles("Select/job001/particles.star", "3.4");
        string set = Path.Combine(_root, "Select", "job001", "optimisation_set.star");
        File.WriteAllText(set, "data_\n\n_rlnTomoParticlesFile Select/job001/particles.star\n_rlnTomoTomogramsFile tomograms.star\n");

        var particles = new ParticleSet { DataDimensionality = ParticleType.Tiltseries, OptimisationSetStarPath = set };
        Assert.Equal(3.4m, RelionSampling.GetParticlePixelSize(particles, _root));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("abc")]
    public void PixelSize_RejectsInvalidValues(string value)
    {
        var particles = new ParticleSet { ParticlesSingleStarPath = WriteParticles("bad.star", value) };
        Assert.Throws<InvalidOperationException>(() => RelionSampling.GetParticlePixelSize(particles, _root));
    }

    [Fact]
    public void PixelSize_ThrowsWhenTheParticlesAreMissing() =>
        Assert.Throws<FileNotFoundException>(() => RelionSampling.GetParticlePixelSize(
            new ParticleSet { ParticlesSingleStarPath = Path.Combine(_root, "none.star") }, _root));

    #endregion

    #region Jobs

    private static void Connect<T>(PortIn input, T resource) where T : Resource
    {
        var source = new PortOut(input.Job, typeof(T), "source", "Source", _ => resource);
        input.Edges.Add(new Edge { Source = source, Target = input });
    }

    private ParticleSet Particles(string pixelSize = "2") => new()
    {
        HasData = true, HasAngles = true, HasShifts = true, HasCtf = true,
        ParticlesSingleStarPath = WriteParticles("input.star", pixelSize)
    };

    private Refine3DJob NewRefine3D(string pixelSize = "2")
    {
        JobRegistry.EnsurePopulated();
        var job = new Refine3DJob { Id = 1, Space = new Space { RootDirectory = _root } };
        Connect(job.PortsIn["Particles"], Particles(pixelSize));
        Connect(job.PortsIn["Reference"], new MapList([new Map(averageVolumePath: Path.Combine(_root, "map.mrc"))]));
        return job;
    }

    private Class3D NewClass3D(string pixelSize = "2")
    {
        JobRegistry.EnsurePopulated();
        var job = new Class3D { Id = 1, Space = new Space { RootDirectory = _root } };
        Connect(job.PortsIn[Class3D.PortInParticles], Particles(pixelSize));
        Connect(job.PortsIn[Class3D.PortInMaps], new MapList([new Map(averageVolumePath: Path.Combine(_root, "map.mrc"))]));
        return job;
    }

    [Fact]
    public void Refine3D_PassesOffsetsInPixelsAndOrdersBeforeOversampling()
    {
        var job = NewRefine3D(pixelSize: "2");
        job.HealpixOrder = 3;      // 7.5°
        job.LocalSearchesFrom = 5; // 1.8°
        job.OffsetRange = 5m;      // Å
        job.OffsetSampling = 1m;   // Å

        var args = job.ComposeCommandArguments();

        Assert.Equal("2", args["healpix_order"]);
        Assert.Equal("4", args["auto_local_healpix_order"]);
        Assert.Equal("2.5", args["offset_range"]);
        Assert.Equal("1", args["offset_step"]);
        Assert.Equal("1", args["oversampling"]);
    }

    [Fact]
    public void Refine3D_OffsetsFollowThePixelSizeOfTheParticles()
    {
        var args = NewRefine3D(pixelSize: "1.25").ComposeCommandArguments();

        Assert.Equal("4", args["offset_range"]);  // 5 Å / 1.25
        Assert.Equal("1.6", args["offset_step"]); // 1 Å / 1.25 * 2
    }

    [Fact]
    public void Refine3D_HelicalRangeBecomesSigma_WhileGlobalSearchesAreStillRunning()
    {
        var job = NewRefine3D();
        job.DoHelical = true;
        job.HelicalAngleRange = new(-1, 15, 9);
        job.HealpixOrder = 3;
        job.LocalSearchesFrom = 5;

        var args = job.ComposeCommandArguments();

        Assert.Equal("-1", args["sigma_rot"]);
        Assert.Equal("5", args["sigma_tilt"]);
        Assert.Equal("3", args["sigma_psi"]);
    }

    [Fact]
    public void Refine3D_HelicalRangeIsNotPassedWhenSearchesStartLocal()
    {
        var job = NewRefine3D();
        job.DoHelical = true;
        job.HealpixOrder = 5;
        job.LocalSearchesFrom = 5;

        var args = job.ComposeCommandArguments();

        Assert.DoesNotContain("sigma_tilt", args.Keys);
        Assert.DoesNotContain("sigma_psi", args.Keys);
        Assert.DoesNotContain("sigma_rot", args.Keys);
    }

    [Fact]
    public void Refine3D_AdditionalArgumentsAreRawRelionValues()
    {
        var job = NewRefine3D(pixelSize: "2");
        job.AdditionalArguments = "--offset_range 7 --auto_local_healpix_order 3";

        var args = job.ComposeCommandArguments();

        Assert.Equal("7", args["offset_range"]);
        Assert.Equal("3", args["auto_local_healpix_order"]);
    }

    [Fact]
    public void Class3D_PassesOffsetsInPixelsAndOrdersBeforeOversampling()
    {
        var job = NewClass3D(pixelSize: "2");
        job.HealpixOrder = 3;
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("2", args["healpix_order"]);
        Assert.Equal("2.5", args["offset_range"]);
        Assert.Equal("1", args["offset_step"]);
    }

    [Fact]
    public void Class3D_LocalSearchUsesAThirdOfTheRangeAsSigma()
    {
        var job = NewClass3D();
        job.AlignmentType = Class3DAlignmentType.Local;
        job.AngularSearchRange = 6m;

        Assert.Equal("2.000", job.ComposeCommandArguments()["sigma_ang"]);
    }

    [Fact]
    public void Class3D_HelicalRangeBecomesSigmaOnlyForGlobalSearches()
    {
        var job = NewClass3D();
        job.DoHelical = true;
        job.HelicalAngleRange = new(-1, 15, 9);

        var args = job.ComposeCommandArguments();
        Assert.Equal("5", args["sigma_tilt"]);
        Assert.Equal("3", args["sigma_psi"]);

        job.AlignmentType = Class3DAlignmentType.Local;
        args = job.ComposeCommandArguments();
        Assert.DoesNotContain("sigma_tilt", args.Keys);
    }

    [Fact]
    public void Class3D_AdditionalArgumentsAreRawRelionValues()
    {
        var job = NewClass3D();
        job.AdditionalArguments = "--offset_range 7";

        Assert.Equal("7", job.ComposeCommandArguments()["offset_range"]);
    }

    [Fact]
    public void Class3DContinue_ConvertsUsingThePixelSizeOfTheContinuedRun()
    {
        JobRegistry.EnsurePopulated();
        string optimiser = Path.Combine(_root, "Class3D", "job001", "run_it010_optimiser.star");
        Directory.CreateDirectory(Path.GetDirectoryName(optimiser)!);
        File.WriteAllText(Path.Combine(_root, "Class3D", "job001", "run_it010_model.star"),
                          "data_model_general\n\n_rlnReferenceDimensionality 3\n_rlnPixelSize 2.000000\n");
        File.WriteAllText(optimiser,
                          "data_optimiser_general\n\n_rlnModelStarFile Class3D/job001/run_it010_model.star\n");

        var job = new Class3DContinue { Id = 2, Space = new Space { RootDirectory = _root } };
        Connect(job.PortsIn[Class3DContinue.PortInOptimizer], new ContinuableClass3D(optimiser));
        job.HealpixOrder = 4;
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("3", args["healpix_order"]);
        Assert.Equal("2.5", args["offset_range"]);
        Assert.Equal("1", args["offset_step"]);
    }

    [Fact]
    public void Class2D_PassesOffsetsInPixels()
    {
        JobRegistry.EnsurePopulated();
        var job = new Class2D { Id = 1, Space = new Space { RootDirectory = _root } };
        Connect(job.PortsIn["Particles"], Particles(pixelSize: "2"));
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("2.5", args["offset_range"]);
        Assert.Equal("1", args["offset_step"]);
    }

    #endregion
}
