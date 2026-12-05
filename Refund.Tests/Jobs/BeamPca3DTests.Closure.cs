using System.Text.Json;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Utils;
using static Refund.Tests.Jobs.Pca3DClosureTestData;

namespace Refund.Tests.Jobs;

/// <summary>
/// Round 3: the generator-closure results of the current Beam (closure/d4 and closure/c2), summaries of earlier Beam
/// versions, results collected before Relay read their layout, and the cost line of the job editor.
/// </summary>
public partial class BeamPca3DTests
{
    /// <summary>A job whose beam folder holds a closure fixture's results, collected as Relay does.</summary>
    private BeamPca3D CollectedClosureJob(string fixture, string symmetry)
    {
        var job = NewJob();
        job.Components = 2;
        job.Symmetry = symmetry;
        Pca3DTestData.CopyDirectory(Folder(fixture), job.BeamDirectory);
        Write(job.VisCard(0), "card");
        job.TrackProgressResults()!();
        job.Status = JobStatus.Finished;
        return job;
    }

    [Fact]
    public void ClosureSummariesAreRead()
    {
        var d4 = Pca3DSummary.Read(Path.Combine(Folder("d4"), Pca3DModel.SummaryName));
        Assert.Equal("closure", d4.Format);
        Assert.Equal("D4", d4.Group);
        Assert.Equal(8, d4.SymmetryOperators);
        Assert.Equal(8, d4.LatentSites);
        Assert.Equal(2, d4.LatentGenerators);
        Assert.Equal(16, d4.LatentDimension);
        Assert.Equal(Operators("D4").SelectMany(h => h), d4.SymmetryMatrices);
        Assert.Equal(16, d4.Box);
        Assert.Equal(6.0m, d4.PixelSize);
        Assert.Equal(64, d4.Particles);
        Assert.Equal(61, d4.ValidEmbeddings);
        Assert.Equal("population", d4.StarLatents);
        Assert.True(d4.HasDensity);
        Assert.Equal(new[] { 8, 1 }, d4.ClosureRank);
        Assert.Equal(16, d4.ClosureGram.Length);
        Assert.Equal(new double?[] { 1, 1, -1, 1, -1, -1, 1, -1 }, d4.ClosureGram[8..]);
        Assert.Equal(16, d4.ClosureSpectrum.Length);
        Assert.Equal(0.5109192384479241, d4.CrossSiteCorrelation[1]);
        Assert.Equal(0.14542312808465765, d4.CrossClosureOverlap[0]);
        Assert.Equal(9.16405193383933e-05, d4.MaskedEnergy[1]);
        Assert.Equal(new bool?[] { true, true, true }, d4.HalfSetResolved);
        Assert.Equal(new bool?[] { true, true, false }, d4.HalfSetBandLimited);
        Assert.Equal(new double?[] { 12.0, 12.0, 16.0 }, d4.HalfSetResolutions);
        Assert.Equal(2, d4.Warnings.Length);
        Assert.Contains("16-dimensional latent per particle", d4.Warnings[1]);
        Assert.Equal(new double?[] { 131.2, 541.0, 50.8, 10.9, 0.21, 218.4, 952.6 }, d4.Timings);

        var c2 = Pca3DSummary.Read(Path.Combine(Folder("c2"), Pca3DModel.SummaryName));
        Assert.Equal(("closure", 2, 2, 4), (c2.Format, c2.LatentSites, c2.LatentGenerators, c2.LatentDimension));
        Assert.Equal(new[] { 1, 2 }, c2.ClosureRank);
        Assert.Equal(new bool?[] { true, true, false }, c2.HalfSetResolved);
        Assert.Equal(92, c2.ValidEmbeddings);
    }

    [Fact]
    public void SummariesOfEarlierBeamVersionsAreRead()
    {
        // A pre-release closure summary: canonical_site_operator and final_gauge.cross_site, no cross_site_correlation,
        // and no symmetry.sites (plan.symmetry_sites instead).
        string path = Path.Combine(_root, "prerelease.json");
        Write(path, """
            {"plan": {"working_box": 64, "pixel_size": 4.0, "particles": 4000, "components": 2, "symmetry": "C2",
                      "symmetry_sites": 2, "latent_dimension": 4},
             "half_set_fsc": [{"channel": "mean", "control_shell": 21, "resolution": 12.2},
                              {"channel": "component001", "control_shell": 21, "resolution": 12.2},
                              {"channel": "component002", "control_shell": 5, "resolution": 51.2}],
             "components": [{"channel": "component001", "closure_gram": [1.0, 0.888], "closure_rank": 1, "canonical_site_operator": 1},
                            {"channel": "component002", "closure_gram": [1.0, -0.1, 0.2], "closure_rank": 2, "canonical_site_operator": null}],
             "final_gauge": {"cross_site": 0.0},
             "symmetry": {"group": "C2", "operators": [[[1,0,0],[0,1,0],[0,0,1]],[[-1,0,0],[0,-1,0],[0,0,1]]]},
             "density": null}
            """);
        var prerelease = Pca3DSummary.Read(path);
        Assert.Equal(("closure", 2, 2, 4, 2), (prerelease.Format, prerelease.SymmetryOperators, prerelease.LatentSites,
            prerelease.LatentDimension, prerelease.LatentGenerators));
        Assert.Equal(18, prerelease.SymmetryMatrices.Length);
        Assert.Equal(new double?[] { null, null }, prerelease.CrossSiteCorrelation);
        // A gram of another length than the sites is unknown.
        Assert.Equal(new double?[] { 1.0, 0.888, null, null }, prerelease.ClosureGram);
        Assert.False(prerelease.HasDensity);
        Assert.Equal(new bool?[] { null, null, null }, prerelease.HalfSetResolved);
        Assert.Equal(-1, prerelease.ValidEmbeddings);

        // A copy-format summary (rows per symmetry copy): one latent site, the group's two operators.
        Write(path, Summary);
        var legacy = Pca3DSummary.Read(path);
        Assert.Equal("copies", legacy.Format);
        Assert.Equal(1, legacy.LatentSites);
        Assert.Equal(2, legacy.SymmetryOperators);
        Assert.Equal(2, legacy.LatentGenerators);
        Assert.Equal(2, legacy.LatentDimension);
        Assert.Equal("C2", legacy.Group);
        Assert.Empty(legacy.SymmetryMatrices);
        Assert.Empty(legacy.ClosureGram);
        Assert.Equal(new[] { -1, -1 }, legacy.ClosureRank);
        Assert.Equal(40000, legacy.Particles);
    }

    [Fact]
    public void ClosureResultsAreCollectedAndDescribeTheirLayout()
    {
        var job = CollectedClosureJob("d4", "D4");
        Assert.Equal("closure", job.ResultFormat);
        Assert.Equal(8, job.LatentSites);
        Assert.Equal(8, job.SymmetryOperators);
        Assert.Equal(2, job.LatentGenerators);
        Assert.Equal(16, job.LatentDimension);
        Assert.Equal("D4", job.SymmetryGroup);
        Assert.Equal(72, job.SymmetryMatrices.Length);
        Assert.True(job.HasDensityResult);
        Assert.False(job.NeedsResultsRead);
        var layout = job.ResultLayout();
        Assert.Equal(Ints(Fixture("d4").GetProperty("characters")), layout.Characters.ToArray().Select(c => (int)c));
        Assert.Equal(new[] { "none", "signed" }, layout.CharacterStatus);

        // The run's own K and group, whatever the fields say after it finished.
        job.Components = 5;
        job.Symmetry = "C1";
        Assert.Equal(2, job.ResultGenerators);
        Assert.Equal("D4", job.ResultSymmetry);
        Assert.True(job.HasFinalOutputs());
        var model = Assert.IsType<Pca3DModel>(job.PortsOut[BeamPca3D.PortOutModel].GetResource());
        Assert.Equal(2, model.ComponentCount);
        Assert.Equal("D4", model.Symmetry);
        Assert.Equal(("closure", 8, 16), (model.ResultFormat, model.LatentSites, model.LatentDimension));

        var data = Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => "/api/file/" + Path.GetFileName(path))!;
        Assert.Equal(2, data.ComponentCount);
        Assert.Equal(2, data.ComponentUrls.Length);
        Assert.Equal("D4", data.Symmetry);
        Assert.Equal(("closure", 8, 16), (data.Format, data.Sites, data.LatentDimension));
        Assert.Equal(8, data.Operators.Length);
        Assert.Equal(Operators("D4")[5], data.Operators[5].SelectMany(row => row));
        Assert.Equal(2, data.Closure.Length);
        Assert.Equal(1, data.Closure[1].Rank);
        Assert.Equal(new double?[] { 1, 1, -1, 1, -1, -1, 1, -1 }, data.Closure[1].Gram);
        Assert.Equal(0.5109192384479241, data.Closure[1].CrossSiteCorrelation);
        Assert.Equal(61, data.ValidEmbeddings);
        Assert.Equal("population", data.StarLatents);
        Assert.NotNull(data.DensityUrl);
        var json = JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(new[] { "maskedEnergy", "gram", "spectrum", "rank", "crossClosureOverlap", "crossSiteCorrelation" },
            json.GetProperty("closure")[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, json.GetProperty("operators")[1].GetArrayLength());

        // The run line of the expanded view.
        Assert.Equal("61 of 64 particles embedded · D4: 2 components at 8 sites (16 coordinates) · band 2m 11s · " +
                     "Noise2Noise 9m 01s · combined 51 s · validation 11 s · density 3m 38s · total 15m 53s",
            BeamPca3DExpandedView.RunLine((ReadOnlyBeamPca3D)job.AsReadOnly()));
        Assert.Equal("1h 02m 03s", BeamPca3DExpandedView.Duration(3723));
        Assert.Equal("46 s", BeamPca3DExpandedView.Duration(45.5));
    }

    [Fact]
    public void ClosureResultsWithoutUsableOperatorsAreAnErrorNotOneSite()
    {
        var job = CollectedClosureJob("c2", "C2");
        Assert.Equal(2, job.ResultLayout().Sites);
        var rank = job.ClosureRank;
        var gram = job.ClosureGram;
        // Never quietly one site: the explorer would load the npz's 2 sites and every export be refused misleadingly.
        var none = Assert.Throws<InvalidDataException>(() => BeamPca3D.ResultLayout(2, 2, "closure", [], rank, gram, "C2"));
        Assert.Contains("2 symmetry sites but no usable symmetry operators", none.Message);
        Assert.Throws<InvalidDataException>(() => BeamPca3D.ResultLayout(2, 2, "closure", null, rank, gram, "C2"));
        var shape = Assert.Throws<InvalidDataException>(() =>
            BeamPca3D.ResultLayout(2, 2, "closure", job.SymmetryMatrices.Take(9).ToArray(), rank, gram, "C2"));
        Assert.Contains("9 operator values, not 18", shape.Message);
        var nan = job.SymmetryMatrices.ToArray();
        nan[13] = double.NaN;
        Assert.Contains("not a finite number",
            Assert.Throws<InvalidDataException>(() => BeamPca3D.ResultLayout(2, 2, "closure", nan, rank, gram, "C2")).Message);
        // Copies, one site and unknown formats keep a one-site layout without operators.
        Assert.Equal(1, BeamPca3D.ResultLayout(2, 2, "copies", [], rank, gram, "C2").Sites);
        Assert.Equal(1, BeamPca3D.ResultLayout(2, 1, "closure", [], rank, gram, "C1").Sites);
        Assert.Equal(1, BeamPca3D.ResultLayout(2, 0, null, [], [], [], "C2").Sites);
    }

    [Fact]
    public void TheExplorerDataSaysWhetherTheParticlesAreTiltSeries()
    {
        var job = CollectedClosureJob("c2", "C2");
        Assert.Equal("single images", job.ResultModality);
        Assert.False(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => path)!.TiltSeries);
        job.ResultModality = "tilt series";
        Assert.True(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => path)!.TiltSeries);
        // Results collected before Relay read the modality, with no tilt-series input connected: unknown.
        job.ResultModality = null;
        Assert.Null(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => path)!.TiltSeries);
        var json = JsonSerializer.SerializeToElement(Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("tiltSeries").ValueKind);

        string path = Path.Combine(job.BeamDirectory, "tilt-summary.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(job.SummaryPath))!.AsObject();
        root["plan"]!["modality"] = "tilt series";
        File.WriteAllText(path, root.ToJsonString());
        Assert.Equal("tilt series", Pca3DSummary.Read(path).Modality);
        root["plan"]!.AsObject().Remove("modality");
        File.WriteAllText(path, root.ToJsonString());
        Assert.Null(Pca3DSummary.Read(path).Modality);
    }

    [Fact]
    public void BeamsResolvedFlagIsPreferredAndAStaleDensityIsNoResult()
    {
        var job = CollectedClosureJob("c2", "C2");
        var data = Pca3DExplorerData.For((ReadOnlyBeamPca3D)job.AsReadOnly(), path => path)!;
        Assert.True(data.IsResolved(1));
        Assert.False(data.IsResolved(2));
        Assert.Equal(new bool?[] { true, true, false }, data.HalfSetResolved);
        // Beam's flag wins over the shell rule both ways; without it the rule applies.
        var flagged = data with { HalfSetResolved = [true, false, true], HalfSetControlShells = [21, 21, 2] };
        Assert.False(flagged.IsResolved(1));
        Assert.True(flagged.IsResolved(2));
        var unflagged = data with { HalfSetResolved = [null, null, null] };
        Assert.True(unflagged.IsResolved(1));
        Assert.False(unflagged.IsResolved(2));

        // A rerun without density leaves the earlier file; the summary says it is not this run's.
        var stale = NewJob();
        stale.Components = 2;
        Pca3DTestData.CopyDirectory(Folder("c2"), stale.BeamDirectory);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(stale.SummaryPath))!.AsObject();
        root["density"] = null;
        File.WriteAllText(stale.SummaryPath, root.ToJsonString());
        Write(stale.VisCard(0), "card");
        stale.TrackProgressResults()!();
        Assert.True(File.Exists(stale.DensityPath));
        Assert.False(stale.HasDensityResult);
    }

    [Fact]
    public void ResultsCollectedBeforeRound3AreReadAgainOnce()
    {
        var job = CollectedClosureJob("c2", "C2");
        // As Relay before round 3 recorded them: no format, one site.
        job.ResultFormat = null;
        job.LatentSites = 0;
        job.LatentGenerators = 0;
        job.SymmetryMatrices = [];
        job.ClosureRank = [];
        job.ClosureGram = [];
        job.SymmetryOperators = 1;
        Assert.True(job.NeedsResultsRead);
        Assert.Equal(1, job.ResultLayout().Sites);

        var read = BeamPca3D.ReadResults(job.SummaryPath, job.DensityPath);
        Assert.NotNull(read);
        Assert.True(job.ApplyResultsRead(read.Value.Summary, read.Value.Density));
        Assert.False(job.NeedsResultsRead);
        Assert.Equal(("closure", 2, 2, 2), (job.ResultFormat, job.LatentSites, job.SymmetryOperators, job.LatentGenerators));
        Assert.Equal(new[] { "trivial", "none" }, job.ResultLayout().CharacterStatus);
        // Once is enough.
        Assert.False(job.ApplyResultsRead(read.Value.Summary, read.Value.Density));

        // The summary gone: nothing to read (the explorer reports the missing files).
        File.Delete(job.SummaryPath);
        Assert.Null(BeamPca3D.ReadResults(job.SummaryPath, job.DensityPath));
    }

    [Fact]
    public void ClearingResetsTheClosureResults()
    {
        var job = CollectedClosureJob("d4", "D4");
        job.ClearProperties();
        Assert.Null(job.ResultFormat);
        Assert.Equal(0, job.LatentSites);
        Assert.Empty(job.SymmetryMatrices);
        Assert.Empty(job.BeamWarnings);
        Assert.Equal(-1, job.ValidEmbeddings);
        Assert.False(job.NeedsResultsRead);
        Assert.Equal(2, job.ResultGenerators);
        // The results survive saving.
        var collected = CollectedClosureJob("d4", "D4");
        var saved = Assert.IsType<BeamPca3D>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(collected), collected.Space, new List<User>().AsReadOnly()));
        Assert.Equal(collected.SymmetryMatrices, saved.SymmetryMatrices);
        Assert.Equal(collected.ClosureGram, saved.ClosureGram);
        Assert.Equal(collected.HalfSetResolved, saved.HalfSetResolved);
        Assert.Equal(collected.BeamWarnings, saved.BeamWarnings);
        Assert.Equal(collected.Timings, saved.Timings);
        Assert.Equal(("closure", 8, 2, "D4", 61), (saved.ResultFormat, saved.LatentSites, saved.LatentGenerators, saved.SymmetryGroup, saved.ValidEmbeddings));
    }

    [Theory]
    [InlineData("C2", 3, "2 sites × 3 components = 6 per particle; the cost per view grows as (1 + 6)² = 49; the explorer opens up to 67,108,864 particles")]
    [InlineData("D4", 2, "8 sites × 2 components = 16 per particle; the cost per view grows as (1 + 16)² = 289; the explorer opens up to 25,165,824 particles")]
    [InlineData("O", 4, "24 sites × 4 components = 96 per particle; the cost per view grows as (1 + 96)² = 9,409; the embedding's latent covariances take about 22 GB for 40,000 particles; the explorer opens up to 4,194,304 particles")]
    [InlineData("I3", 8, "60 sites × 8 components = 480 per particle; the cost per view grows as (1 + 480)² = 231,361; the embedding's latent covariances take about 549 GB for 40,000 particles; the explorer opens up to 838,860 particles")]
    [InlineData("C1", 4, "4 components = 4 per particle; the cost per view grows as (1 + 4)² = 25; the explorer opens up to 100,663,296 particles")]
    public void TheCostLineNamesTheLatentCoordinates(string symmetry, int components, string expected)
    {
        var job = NewJob();
        job.Symmetry = symmetry;
        job.Components = components;
        Assert.Equal(expected, job.LatentCoordinates);
        var field = typeof(BeamPca3D).GetProperty(nameof(BeamPca3D.LatentCoordinates))!;
        Assert.NotNull(field.GetCustomAttributes(typeof(Refund.UIFields.UiStatic), false).SingleOrDefault());
    }

    [Fact]
    public void HostMemoryMustHoldTheEmbedding()
    {
        // O with 4 components: 96 latents, 8 · 40,000 · 96² float64 values ≈ 22 GB.
        var job = NewJob();
        job.Symmetry = "O";
        job.Components = 4;
        Assert.Equal(21.97, BeamPca3D.EmbeddingMemoryGb(24, 4, 40000), 2);
        Assert.DoesNotContain(nameof(BeamPca3D.Memory), job.ValidateInputs().Keys);
        job.Memory = 16;
        Assert.Equal("The embedding's latent covariances alone take about 22 GB for 40,000 particles. Raise the host memory, " +
                     "or lower the components or the maximum particles.", job.ValidateInputs()[nameof(BeamPca3D.Memory)]);
        // A random subset embeds fewer particles.
        job.MaximumParticles = 20000;
        Assert.DoesNotContain(nameof(BeamPca3D.Memory), job.ValidateInputs().Keys);
        Assert.Contains("about 11 GB for 20,000 particles;", job.LatentCoordinates);
    }

    [Fact]
    public void FscMasksAreRead()
    {
        string path = Path.Combine(_root, "masks.json");
        Write(path, """
            {"plan": {"working_box": 64, "pixel_size": 4.0, "particles": 4000, "components": 2},
             "half_set_fsc": [{"channel": "mean", "control_shell": 21, "resolution": 12.2, "fsc_mask": "channel", "fsc_mask_fraction": 0.31},
                              {"channel": "component001", "control_shell": 21, "resolution": 12.2, "fsc_mask": "solvent", "fsc_mask_fraction": 1.0},
                              {"channel": "component002", "control_shell": 5, "resolution": 51.2, "fsc_mask": "other", "fsc_mask_fraction": 0}]}
            """);
        var summary = Pca3DSummary.Read(path);
        Assert.Equal(new[] { "channel", "solvent", null }, summary.HalfSetMasks);
        Assert.Equal(new double?[] { 0.31, 1.0, null }, summary.HalfSetMaskFractions);
        // Beam before per-channel masks says nothing.
        var d4 = Pca3DSummary.Read(Path.Combine(Folder("d4"), Pca3DModel.SummaryName));
        Assert.Equal(new string[] { null, null, null }, d4.HalfSetMasks);
    }
}
