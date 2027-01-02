using Refund.DataModel;
using Refund.JobResources;
using Refund.Jobs.Refinement.Classes2D.Class2D;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.UIFields;
using Refund.Utils;
using Refine3DJob = Refund.Jobs.Refinement.Refinement3D.Refine3D.Refine3D;

namespace Refund.Tests.Jobs;

/// <summary>
/// Relay's angular sampling and search parameters must reach RELION in RELION's conventions. The expected values
/// mirror what the RELION GUI (pipeline_jobs.cpp, Refine3D/Class3D/Class2D getCommands) writes for the same settings,
/// and were checked against relion_refine 5.0.1: offsets are in pixels (as in the GUI and in Relay's UI), the offset
/// step is doubled, and HEALPix orders are given before adaptive oversampling.
/// </summary>
[Collection("JobRegistry")]
public class RelionSamplingTests
{
    private const string Root = "/tmp/relay-sampling-tests";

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
    public void OffsetStep_IsDoubledForOversampling() =>
        Assert.Equal(1.5m, RelionSampling.ToCliOffsetStep(0.75m));

    [Theory]
    [InlineData(15f, 5f)]
    [InlineData(9f, 3f)]
    [InlineData(120f, 30f)] // GUI caps the range at 90°
    [InlineData(-1f, 0f)]   // GUI clamps negative ranges to 0
    [InlineData(0f, 0f)]
    public void HelicalRange_BecomesSigma(float range, float sigma) =>
        Assert.Equal(sigma, RelionSampling.ToCliSigma(range), 4);

    #endregion

    #region UI

    [Fact]
    public void RelionJobs_DoNotOfferTheSixtyDegreeSampling()
    {
        foreach (var (type, property) in new[]
                 {
                     (typeof(Class3D), nameof(Class3D.HealpixOrder)),
                     (typeof(Class3DContinue), nameof(Class3D.HealpixOrder)),
                     (typeof(Refine3DJob), nameof(Refine3DJob.HealpixOrder)),
                     (typeof(Refine3DJob), nameof(Refine3DJob.LocalSearchesFrom)),
                 })
        {
            var field = (UiHealpix)type.GetProperty(property)!.GetCustomAttributes(typeof(UiHealpix), true).Single();
            Assert.Equal(1, field.MinOrder);
        }
    }

    [Fact]
    public void FieldsWithoutAMinimumStillOfferEveryOrder() =>
        Assert.Equal(0, new UiHealpix("subdivisions", "x").MinOrder);

    [Fact]
    public void OffsetFields_AreInPixels()
    {
        foreach (var (type, property) in new[]
                 {
                     (typeof(Class3D), nameof(Class3D.OffsetRange)), (typeof(Class3D), nameof(Class3D.OffsetSampling)),
                     (typeof(Class2D), nameof(Class2D.OffsetRange)), (typeof(Class2D), nameof(Class2D.OffsetSampling)),
                     (typeof(Refine3DJob), nameof(Refine3DJob.OffsetRange)), (typeof(Refine3DJob), nameof(Refine3DJob.OffsetSampling)),
                 })
        {
            var field = (UiFieldBase)type.GetProperty(property)!.GetCustomAttributes(typeof(UiFieldBase), true).Single();
            Assert.Equal("px", ((UiDecimal)field).Unit);
        }
    }

    #endregion

    #region Jobs

    private static void Connect<T>(PortIn input, T resource) where T : Resource
    {
        var source = new PortOut(input.Job, typeof(T), "source", "Source", _ => resource);
        input.Edges.Add(new Edge { Source = source, Target = input });
    }

    private static ParticleSet Particles() => new()
    {
        HasData = true, HasAngles = true, HasShifts = true, HasCtf = true,
        ParticlesSingleStarPath = Root + "/input.star"
    };

    private static Refine3DJob NewRefine3D()
    {
        JobRegistry.EnsurePopulated();
        var job = new Refine3DJob { Id = 1, Space = new Space { RootDirectory = Root } };
        Connect(job.PortsIn["Particles"], Particles());
        Connect(job.PortsIn["Reference"], new MapList([new Map(averageVolumePath: Root + "/map.mrc")]));
        return job;
    }

    private static Class3D NewClass3D()
    {
        JobRegistry.EnsurePopulated();
        var job = new Class3D { Id = 1, Space = new Space { RootDirectory = Root } };
        Connect(job.PortsIn[Class3D.PortInParticles], Particles());
        Connect(job.PortsIn[Class3D.PortInMaps], new MapList([new Map(averageVolumePath: Root + "/map.mrc")]));
        return job;
    }

    [Fact]
    public void Refine3D_PassesOffsetsInPixelsAndOrdersBeforeOversampling()
    {
        var job = NewRefine3D();
        job.HealpixOrder = 3;      // 7.5°
        job.LocalSearchesFrom = 5; // 1.8°
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("2", args["healpix_order"]);
        Assert.Equal("4", args["auto_local_healpix_order"]);
        Assert.Equal("5", args["offset_range"]);
        Assert.Equal("2", args["offset_step"]);
        Assert.Equal("1", args["oversampling"]);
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

        Assert.Equal("0", args["sigma_rot"]);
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
    public void Refine3D_SixtyDegreeSamplingFailsLoudly()
    {
        var job = NewRefine3D();
        job.HealpixOrder = 0;

        Assert.Throws<ArgumentOutOfRangeException>(() => job.ComposeCommandArguments());
    }

    [Fact]
    public void Refine3D_AdditionalArgumentsAreRawRelionValues()
    {
        var job = NewRefine3D();
        job.AdditionalArguments = "--offset_step 3 --auto_local_healpix_order 3";

        var args = job.ComposeCommandArguments();

        Assert.Equal("3", args["offset_step"]);
        Assert.Equal("3", args["auto_local_healpix_order"]);
    }

    [Fact]
    public void Class3D_PassesOffsetsInPixelsAndOrdersBeforeOversampling()
    {
        var job = NewClass3D();
        job.HealpixOrder = 3;
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("2", args["healpix_order"]);
        Assert.Equal("5", args["offset_range"]);
        Assert.Equal("2", args["offset_step"]);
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
        job.AdditionalArguments = "--offset_step 3";

        Assert.Equal("3", job.ComposeCommandArguments()["offset_step"]);
    }

    [Fact]
    public void Class3DContinue_PassesOffsetsInPixelsAndOrdersBeforeOversampling()
    {
        JobRegistry.EnsurePopulated();
        var job = new Class3DContinue { Id = 2, Space = new Space { RootDirectory = Root } };
        Connect(job.PortsIn[Class3DContinue.PortInOptimizer], new ContinuableClass3D(Root + "/run_it010_optimiser.star"));
        job.HealpixOrder = 4;
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("3", args["healpix_order"]);
        Assert.Equal("5", args["offset_range"]);
        Assert.Equal("2", args["offset_step"]);
    }

    [Fact]
    public void Class2D_PassesOffsetsInPixels()
    {
        JobRegistry.EnsurePopulated();
        var job = new Class2D { Id = 1, Space = new Space { RootDirectory = Root } };
        Connect(job.PortsIn["Particles"], Particles());
        job.OffsetRange = 5m;
        job.OffsetSampling = 1m;

        var args = job.ComposeCommandArguments();

        Assert.Equal("5", args["offset_range"]);
        Assert.Equal("2", args["offset_step"]);
    }

    #endregion
}
