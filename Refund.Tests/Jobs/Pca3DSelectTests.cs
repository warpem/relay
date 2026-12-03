using System.Globalization;
using System.Text;
using System.Text.Json;
using Refund.DataModel;
using Refund.JobResources;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;
using Refund.Utils;
using Refund.Utils.Star;
using Warp;
using Warp.Tools;

namespace Refund.Tests.Jobs;

/// <summary>
/// Exporting a pca3d selection. The committed fixture (TestData/pca3d/select, from make_select_fixture.py) holds two
/// small results laid out as beam writes them and, in expected.json, what a straightforward Python reference selects,
/// counts and averages for two selections of each.
/// </summary>
[Collection("JobRegistry")]
public partial class Pca3DSelectTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay pca3d select " + Guid.NewGuid().ToString("N"));
    private static readonly Lazy<JsonElement> Expected = new(() =>
        JsonDocument.Parse(File.ReadAllText(Pca3DTestData.Path("select", "expected.json"))).RootElement.Clone());
    private const int Components = 3;

    private static JsonElement Case(string set, string name) =>
        Expected.Value.GetProperty("sets").GetProperty(set).GetProperty("cases").GetProperty(name);

    private static Pca3DSelection SelectionOf(JsonElement kase) => Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText());

    private static Pca3DShownCounts CountsOf(JsonElement kase) =>
        JsonSerializer.Deserialize<Pca3DShownCounts>(kase.GetProperty("counts").GetRawText())!;

    /// <summary>A writable copy of a fixture result.</summary>
    private string CopySet(string set, string directory)
    {
        Pca3DTestData.CopyDirectory(Pca3DTestData.Path("select", set), directory);
        return directory;
    }

    /// <summary>
    /// Relay's counts of a one-site export equal the round-2 counts (which have no particle counts), and its particle
    /// counts equal its row counts.
    /// </summary>
    private static void AssertLegacyCounts(Pca3DShownCounts expected, Pca3DShownCounts actual)
    {
        Assert.False(expected.HasParticleCounts);
        Assert.Null(actual.FirstDifference(expected));
        Assert.Equal(expected, actual with { UnionParticles = null, PerGateParticles = null, UnionParticlesByHalf = null });
        Assert.Equal(actual.Union, actual.UnionParticles);
        Assert.Equal(actual.PerGate, actual.PerGateParticles);
        Assert.Equal(actual.UnionByHalf, actual.UnionParticlesByHalf);
    }

    private static Pca3DSelectionExportInput Input(string source, Pca3DSelection selection, string output) =>
        new(Path.Combine(source, Pca3DModel.ParticlesName), Path.Combine(source, Pca3DModel.EmbeddingName),
            Path.Combine(source, Pca3DModel.MapName(0)),
            Enumerable.Range(1, Components).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray(), 4.0, selection, output);

    private static List<string[]> Rows(string path, out List<string> columns)
    {
        var star = new StreamingStar(path, CancellationToken.None);
        var block = star.FindBlock("particles");
        columns = block.Columns.ToList();
        var rows = new List<string[]>();
        star.ReadRows(block, row => rows.Add((string[])row.Clone()), CancellationToken.None);
        return rows;
    }

    [Theory]
    [InlineData("sym", "one")]
    [InlineData("sym", "three")]
    [InlineData("c1", "one")]
    [InlineData("c1", "three")]
    public void ExportSelectsCountsAndAveragesAsTheReference(string set, string name)
    {
        var kase = Case(set, name);
        var selection = SelectionOf(kase);
        int gates = selection.Gates.Count;
        string source = CopySet(set, Path.Combine(_root, "beam")), output = Path.Combine(_root, "export");
        var result = Pca3DSelectionExport.Run(Input(source, selection, output), TextWriter.Null, CancellationToken.None);

        AssertLegacyCounts(CountsOf(kase), result.Counts);
        var means = kase.GetProperty("gateMeans").EnumerateArray().Select(m => m.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray();
        Assert.Equal(gates, result.GateMeans.Length);
        for (int g = 0; g < gates; g++)
            for (int k = 0; k < Components; k++)
                Assert.Equal(means[g][k], result.GateMeans[g][k], 12);
        int rowCount = Expected.Value.GetProperty("sets").GetProperty(set).GetProperty("rows").GetInt32();
        Assert.Equal(rowCount, result.RowsRead);
        string[] beamColumns = ["bmPca3dAmplitude", "bmPca3dLatent001", "bmPca3dLatent002", "bmPca3dLatent003", "bmPca3dValid"];
        string[] dropped = set == "sym" ? ["bmPca3dSymmetryCopy", .. beamColumns] : beamColumns;
        Assert.Equal(dropped, result.DroppedColumns);

        // Everything is written as .partial first.
        foreach (string file in Pca3DSelectionExport.OutputNames(gates))
        {
            Assert.True(File.Exists(Pca3DSelectionExport.Partial(output, file)), file);
            Assert.False(File.Exists(Path.Combine(output, file)), file);
        }
        Pca3DSelectionExport.Commit(output, gates);
        Assert.Empty(Directory.GetFiles(output, "*" + Pca3DSelectionExport.PartialSuffix));

        // Rows: copy-0 members in Selected, eligible non-members in Complement, the rest (invalid, filtered, copies)
        // in neither; tokens as in the source but for the bmPca3d* columns and, with several gates, the class.
        var classes = kase.GetProperty("classes").EnumerateArray().Select(c => c.GetInt32()).ToArray();
        var sourceRows = Rows(Path.Combine(source, Pca3DModel.ParticlesName), out var sourceColumns);
        var selected = Rows(Path.Combine(output, Pca3DSelect.SelectedStarName), out var selectedColumns);
        var complement = Rows(Path.Combine(output, Pca3DSelect.ComplementStarName), out var complementColumns);
        var inputColumns = sourceColumns.Where(c => !c.StartsWith("bmPca3d", StringComparison.Ordinal)).ToList();
        var expectedColumns = inputColumns.ToList();
        bool appendsClass = gates > 1 && !sourceColumns.Contains("rlnClassNumber");
        if (appendsClass) expectedColumns.Add("rlnClassNumber");
        Assert.Equal(expectedColumns, selectedColumns);
        // The complement keeps the input's columns.
        Assert.Equal(inputColumns, complementColumns);
        Assert.Equal(rowCount, classes.Length);
        Assert.Equal(classes.Count(c => c > 0), selected.Count);
        Assert.Equal(classes.Count(c => c == 0), complement.Count);
        Assert.Equal(result.SelectedRows, selected.Count);
        Assert.Equal(result.ComplementRows, complement.Count);
        int copyColumn = sourceColumns.IndexOf("bmPca3dSymmetryCopy");
        int nextSelected = 0, nextComplement = 0;
        for (int r = 0; r < rowCount; r++)
        {
            if (classes[r] < 0) continue;
            if (copyColumn >= 0) Assert.Equal("1", sourceRows[r][copyColumn]);
            bool member = classes[r] > 0;
            var written = member ? selected[nextSelected++] : complement[nextComplement++];
            var columns = member ? expectedColumns : inputColumns;
            Assert.Equal(columns.Count, written.Length);
            for (int c = 0; c < columns.Count; c++)
            {
                string column = columns[c];
                string want = column == "rlnClassNumber" && gates > 1 && member
                    ? classes[r].ToString(CultureInfo.InvariantCulture)
                    : sourceRows[r][sourceColumns.IndexOf(column)];
                Assert.Equal(want, written[c]);
            }
        }
        // Quoted values stay quoted.
        if (name == "one")
            Assert.Contains(selected.Concat(complement), row => row[0].StartsWith('\''));

        // Every other block is copied byte for byte.
        string sourceText = File.ReadAllText(Path.Combine(source, Pca3DModel.ParticlesName));
        string blocks = sourceText[sourceText.IndexOf("data_", StringComparison.Ordinal)..sourceText.IndexOf("data_particles", StringComparison.Ordinal)];
        Assert.StartsWith(blocks + "\ndata_particles\n\nloop_\n_rlnImageName #1\n", File.ReadAllText(Path.Combine(output, Pca3DSelect.SelectedStarName)));
        Assert.StartsWith(blocks, File.ReadAllText(Path.Combine(output, Pca3DSelect.ComplementStarName)));
        if (set == "sym") Assert.Contains("data_general", blocks);

        // References: mean + Σ z̄_k component_k, against the Python reference's voxels and a direct float64 sum.
        var maps = Enumerable.Range(0, Components + 1).Select(c => ReadMap(Path.Combine(source, Pca3DModel.MapName(c)))).ToArray();
        var voxels = Expected.Value.GetProperty("voxels").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        var expectedVoxels = kase.GetProperty("referenceVoxels").EnumerateArray().Select(m => m.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray();
        for (int g = 0; g < gates; g++)
        {
            using var reference = Image.FromFile(Path.Combine(output, Pca3DSelect.ReferenceName(g + 1)));
            Assert.Equal(4f, reference.PixelSize, 4);
            float[] values = reference.GetHostContinuousCopy();
            for (int v = 0; v < voxels.Length; v++)
                Assert.Equal(expectedVoxels[g][v], values[voxels[v]], 1e-6);
            for (int i = 0; i < values.Length; i++)
            {
                double sum = maps[0][i];
                for (int k = 0; k < Components; k++)
                    sum += result.GateMeans[g][k] * maps[k + 1][i];
                Assert.Equal(sum, values[i], 1e-6);
            }
        }
    }

    private static float[] ReadMap(string path)
    {
        using var image = Image.FromFile(path);
        return image.GetHostContinuousCopy();
    }

    [Fact]
    public void ReferencesBuiltOneAtATimeEqualThoseBuiltTogether()
    {
        string source = CopySet("sym", Path.Combine(_root, "beam"));
        double[][] means = [[0.5, -1.25, 0.125], [-2, 0, 0.75], [0, 0, 0]];
        string[] together = means.Select((_, g) => Path.Combine(_root, $"together_{g}.mrc")).ToArray();
        string[] apart = means.Select((_, g) => Path.Combine(_root, $"apart_{g}.mrc")).ToArray();
        string[] components = Enumerable.Range(1, Components).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray();
        Assert.Equal(3, Pca3DReferenceBuilder.BatchSize(512, Pca3DReferenceBuilder.DefaultBudgetBytes, 3));
        Assert.Equal(1, Pca3DReferenceBuilder.BatchSize(512, 1, 3));
        Assert.Equal(1, Pca3DReferenceBuilder.BatchSize(512, 2 * 512 * 4, 3));
        Assert.Equal(2, Pca3DReferenceBuilder.BatchSize(512, 3 * 512 * 4, 3));
        Pca3DReferenceBuilder.Write(Path.Combine(source, Pca3DModel.MapName(0)), components, means, together, 4.0);
        Pca3DReferenceBuilder.Write(Path.Combine(source, Pca3DModel.MapName(0)), components, means, apart, 4.0, memoryBudgetBytes: 1);
        for (int g = 0; g < means.Length; g++)
            Assert.Equal(File.ReadAllBytes(together[g]), File.ReadAllBytes(apart[g]));
        // A zero latent is the mean itself, in the very file Warp writes for it (header range included): the maps are
        // read and written slice by slice, without Warp images, but the same way.
        Assert.Equal(ReadMap(Path.Combine(source, Pca3DModel.MapName(0))), ReadMap(together[2]));
        string warpMean = Path.Combine(_root, "warp_mean.mrc");
        using (var mean = Image.FromFile(Path.Combine(source, Pca3DModel.MapName(0)))) mean.WriteMRC(warpMean, 4f, true);
        Assert.Equal(File.ReadAllBytes(warpMean), File.ReadAllBytes(together[2]));

        // Maps of different sizes are refused.
        string odd = Path.Combine(_root, "odd.mrc");
        using (var small = new Image(new float[4 * 4 * 4], new int3(4, 4, 4))) small.WriteMRC(odd, 4f, true);
        Assert.Throws<InvalidDataException>(() => Pca3DReferenceBuilder.Write(Path.Combine(source, Pca3DModel.MapName(0)),
            [components[0], odd, components[2]], [means[0]], [Path.Combine(_root, "refused.mrc")], 4.0));
    }

    [Fact]
    public void GoldenGateCasesCountTheSameWhenExported()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Pca3DTestData.Path("gates-golden.json")));
        var root = document.RootElement;
        int components = root.GetProperty("componentCount").GetInt32();
        var rows = root.GetProperty("rows");
        var latents = rows.GetProperty("latents").EnumerateArray().Select(r => r.EnumerateArray().Select(Pca3DTestData.Number).ToArray()).ToArray();
        var amplitude = rows.GetProperty("amplitude").EnumerateArray().Select(Pca3DTestData.Number).ToArray();
        var half = rows.GetProperty("half").EnumerateArray().Select(e => (long)e.GetInt32()).ToArray();
        var valid = rows.GetProperty("valid").EnumerateArray().Select(e => e.GetBoolean()).ToArray();
        var copy = rows.GetProperty("copy").EnumerateArray().Select(e => (long)e.GetInt32()).ToArray();
        int count = latents.Length;

        string source = Path.Combine(_root, "golden");
        Directory.CreateDirectory(source);
        Pca3DTestData.WriteNpz(Path.Combine(source, Pca3DModel.EmbeddingName), new Dictionary<string, Pca3DTestData.NpyArray>
        {
            ["copy"] = Pca3DTestData.Int64(copy),
            ["half"] = Pca3DTestData.Int64(half),
            ["amplitude"] = Pca3DTestData.Float64(amplitude),
            ["embedding"] = Pca3DTestData.Float64(latents.SelectMany(r => r).ToArray(), count, components),
            ["valid"] = Pca3DTestData.Bool(valid),
        });
        var star = new StringBuilder("data_optics\n\nloop_\n_rlnOpticsGroup #1\n1\n\ndata_particles\n\nloop_\n_rlnImageName #1\n_rlnRandomSubset #2\n_bmPca3dSymmetryCopy #3\n_bmPca3dValid #4\n");
        for (int r = 0; r < count; r++)
            star.Append(CultureInfo.InvariantCulture, $"{r + 1:D6}@stack.mrcs {half[r] + 1} {copy[r] + 1} {(valid[r] ? 1 : 0)}\n");
        File.WriteAllText(Path.Combine(source, Pca3DModel.ParticlesName), star.ToString());
        var maps = Enumerable.Range(0, components + 1).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray();
        foreach (string map in maps)
            using (var image = new Image(new float[8], new int3(2, 2, 2))) image.WriteMRC(map, 1f, true);

        int tested = 0;
        foreach (var kase in root.GetProperty("cases").EnumerateArray())
        {
            var selection = Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText());
            if (selection.Gates.Count == 0) continue;
            string output = Path.Combine(_root, "golden-" + kase.GetProperty("name").GetString());
            var result = Pca3DSelectionExport.Run(new Pca3DSelectionExportInput(Path.Combine(source, Pca3DModel.ParticlesName),
                Path.Combine(source, Pca3DModel.EmbeddingName), maps[0], maps[1..], 1, selection, output), TextWriter.Null, CancellationToken.None);
            var golden = JsonSerializer.Deserialize<Pca3DShownCounts>(kase.GetProperty("counts").GetRawText())!;
            // The explorer counts every row it is given; an export counts particles, its copy-0 rows.
            Assert.Equal(copy.Count(c => c == 0), result.Counts.Rows);
            Assert.Null(result.Counts.FirstDifference(golden with { Rows = result.Counts.Rows }));
            Assert.Equal(golden.Union, result.SelectedRows);
            Assert.Equal(golden.Complement, result.ComplementRows);
            tested++;
        }
        Assert.True(tested >= 10);
    }

    // ---- The job ----

    private BeamPca3D NewBeam(bool tilt = false)
    {
        JobRegistry.EnsurePopulated();
        var space = new Space { RootDirectory = _root };
        var beam = new BeamPca3D { Id = 7, Space = space, Components = Components, Symmetry = "C2" };
        Connect(beam.PortsIn["Particles"], new ParticleSet
        {
            HasData = true, HasAngles = true, HasShifts = true, HasCtf = true,
            DataDimensionality = tilt ? ParticleType.Tiltseries : ParticleType.Image,
            ParticlesSingleStarPath = Path.Combine(_root, "refine", "data.star"), ItemCount = 40
        });
        Connect(beam.PortsIn["Reference"], new MapList([new Map(averageVolumePath: Path.Combine(_root, "refine", "class001.mrc"))]));
        Connect(beam.PortsIn["Mask"], new Mask(Path.Combine(_root, "refine", "mask.mrc")));
        if (tilt)
            Connect(beam.PortsIn["TiltSeries"], new TiltSeriesSet { HasMetadata = true, LatestMetadataDirectory = "/refine/warp_metadata" });
        CopySet("sym", beam.BeamDirectory);
        beam.WorkingGridBox = 8;
        beam.WorkingPixelSize = 4m;
        beam.SymmetryOperators = 2;
        beam.EmbeddedParticles = 40;
        beam.ResultStamp = 638000000000000000;
        beam.HasRunToCompletion = true;
        beam.Status = JobStatus.Finished;
        return beam;
    }

    private static void Connect<T>(PortIn input, T resource) where T : Resource =>
        input.Edges.Add(new Edge { Target = input, Source = new PortOut(input.Job, typeof(T), "source", "Source", _ => resource) });

    private static Pca3DSelect NewSelect(BeamPca3D beam, string caseName = "three", Func<Pca3DShownCounts, Pca3DShownCounts>? counts = null)
    {
        var kase = Case("sym", caseName);
        var select = new Pca3DSelect
        {
            Id = 8,
            Space = beam.Space,
            Selection = SelectionOf(kase),
            ComponentCount = Components,
            SourceResultStamp = beam.ResultStamp,
            EmbeddingFingerprint = Pca3DFileFingerprint.Of(beam.EmbeddingPath),
            ParticlesFingerprint = Pca3DFileFingerprint.Of(beam.ParticlesPath),
            ShownCounts = (counts ?? (c => c))(CountsOf(kase)),
        };
        var edge = new Edge { Source = beam.PortsOut[BeamPca3D.PortOutModel], Target = select.PortsIn[Pca3DSelect.PortInModel] };
        beam.PortsOut[BeamPca3D.PortOutModel].Edges.Add(edge);
        select.PortsIn[Pca3DSelect.PortInModel].Edges.Add(edge);
        return select;
    }

    private static void Run(Pca3DSelect select)
    {
        // Captures the card's Bakery command instead of running Bakery.
        using (BakeryWrapper.BeginBatch(_ => { }))
            select.RunLocal(CancellationToken.None);
    }

    [Fact]
    public void TheJobExportsWritesItsReportAndDescribesItsOutputs()
    {
        var beam = NewBeam();
        var select = NewSelect(beam);
        Assert.Equal(beam.ResultStamp, Assert.IsType<Pca3DModel>(beam.PortsOut[BeamPca3D.PortOutModel].GetResource()).ResultStamp);
        Assert.Empty(select.ValidateInputs());
        Assert.Empty(select.ValidatePortInputs());
        Run(select);

        Assert.Equal(0, select.VisAvailableIteration);
        Assert.Contains("The counts match the explorer's.", File.ReadAllText(select.LogFilePath(0)));
        foreach (string name in Pca3DSelectionExport.OutputNames(3))
            Assert.True(File.Exists(Path.Combine(select.DirectoryPath, name)), name);
        Assert.Empty(Directory.GetFiles(select.DirectoryPath, "*" + Pca3DSelectionExport.PartialSuffix));

        var report = JsonSerializer.Deserialize<Pca3DSelectionReport>(File.ReadAllText(select.ReportPath))!;
        var kase = Case("sym", "three");
        Assert.Equal(2, report.Format);
        // An export made before pose modes: one site, the original poses, rows that are particles.
        Assert.Equal("original", report.Poses);
        Assert.Equal(1, report.Sites);
        Assert.Null(report.Characters);
        Assert.Equal(0, report.ReposedRows);
        Assert.Equal(7, report.SourceJobId);
        Assert.Equal(beam.ResultStamp.ToString(CultureInfo.InvariantCulture), report.SourceResultStamp);
        Assert.True(report.CountsMatch);
        AssertLegacyCounts(CountsOf(kase), report.Counts);
        Assert.Equal(CountsOf(kase), report.ShownCounts);
        Assert.Equal(select.Selection, report.Selection);
        Assert.Equal(select.EmbeddingFingerprint, report.Embedding);
        Assert.Equal(80, report.RowsRead);
        Assert.Equal(CountsOf(kase).Union, report.SelectedRows);
        Assert.Equal(CountsOf(kase).Complement, report.ComplementRows);
        Assert.Contains("bmPca3dSymmetryCopy", report.DroppedColumns);
        Assert.Equal(new[] { 1, 2, 3 }, report.Gates.Select(g => g.Number));
        Assert.Equal(select.Selection.Gates.Select(g => g.Id), report.Gates.Select(g => g.Id));
        Assert.Equal(CountsOf(kase).PerGate, report.Gates.Select(g => g.Particles));
        Assert.Equal(CountsOf(kase).PerGate, report.Gates.Select(g => g.Rows));
        Assert.All(report.Gates, g => Assert.False(g.Invariant));
        Assert.Equal(report.Gates.Select(g => g.MeanLatent), report.Gates.Select(g => g.ReferenceLatent));
        Assert.Equal("reference_002.mrc", report.Gates[1].Reference);
        Assert.Equal(Components, report.Gates[0].MeanLatent.Count);

        // Ports describe the outputs without reading files.
        var selected = Assert.IsType<ParticleSet>(select.PortsOut[Pca3DSelect.PortOutSelected].GetResource());
        Assert.Equal(select.SelectedStarPath, selected.ParticlesSingleStarPath);
        Assert.Null(selected.ItemCount);
        Assert.True(selected.HasClasses);
        Assert.True(selected.HasAngles);
        Assert.Equal("", selected.ParticlesMultiStarDirectory);
        Assert.Null(selected.OptimisationSetStarPath);
        var complement = Assert.IsType<ParticleSet>(select.PortsOut[Pca3DSelect.PortOutComplement].GetResource());
        Assert.Equal(select.ComplementStarPath, complement.ParticlesSingleStarPath);
        Assert.False(complement.HasClasses);
        var references = Assert.IsType<MapList>(select.PortsOut[Pca3DSelect.PortOutReferences].GetResource());
        Assert.Equal(new[] { 1, 2, 3 }, references.Maps.Select(m => m.ClassId ?? 0));
        Assert.Equal(select.ReferencePath(3), references.Maps[2].AverageVolumePath);
        Assert.Null(select.PortsOut[Pca3DSelect.PortOutTiltSeries].GetResource());
        Assert.Equal(Class3DCardLayout.SquareCount(3), select.CardSquareCount);
    }

    [Fact]
    public void OneGateKeepsTheInputClassesAndTiltMetadataPassesThrough()
    {
        var beam = NewBeam(tilt: true);
        var select = NewSelect(beam, "one");
        var selected = Assert.IsType<ParticleSet>(select.PortsOut[Pca3DSelect.PortOutSelected].GetResource());
        Assert.False(selected.HasClasses);
        Assert.Equal(ParticleType.Tiltseries, selected.DataDimensionality);
        Assert.Null(selected.TomogramsStarPath);
        var tilts = Assert.IsType<TiltSeriesSet>(select.PortsOut[Pca3DSelect.PortOutTiltSeries].GetResource());
        Assert.Equal("/refine/warp_metadata", tilts.LatestMetadataDirectory);
        Run(select);
        var rows = Rows(select.SelectedStarPath, out var columns);
        var source = Rows(beam.ParticlesPath, out var sourceColumns);
        int cls = columns.IndexOf("rlnClassNumber");
        var classes = Case("sym", "one").GetProperty("classes").EnumerateArray().Select(c => c.GetInt32()).ToArray();
        Assert.Equal(Enumerable.Range(0, classes.Length).Where(r => classes[r] > 0).Select(r => source[r][sourceColumns.IndexOf("rlnClassNumber")]),
            rows.Select(row => row[cls]));
    }

    [Fact]
    public void CountsThatDifferFromTheExplorersExportNothing()
    {
        var beam = NewBeam();
        var select = NewSelect(beam, counts: c => c with
        {
            Union = c.Union + 1, Complement = c.Complement - 1,
            PerGate = [c.PerGate[0] + 1, .. c.PerGate.Skip(1)],
            UnionByHalf = [c.UnionByHalf[0] + 1, c.UnionByHalf[1]],
            ComplementByHalf = [c.ComplementByHalf[0] - 1, c.ComplementByHalf[1]],
            PerGateByHalf = [[c.PerGateByHalf[0][0] + 1, c.PerGateByHalf[0][1]], .. c.PerGateByHalf.Skip(1)],
        });
        Assert.Empty(select.ValidateInputs());
        // An earlier export's files go too.
        Directory.CreateDirectory(select.DirectoryPath);
        File.WriteAllText(select.SelectedStarPath, "old");
        File.WriteAllText(select.ReferencePath(1), "old");

        var failure = Assert.Throws<InvalidOperationException>(() => Run(select));
        Assert.Contains("nothing was exported", failure.Message);
        Assert.Contains("selected particles: Relay counted 13, the explorer showed 14", failure.Message);
        // Stopped before the reference maps; the log was written as it went.
        string log = File.ReadAllText(select.LogFilePath(0));
        Assert.Contains("no reference map was built", log);
        Assert.DoesNotContain("Writing 3 reference maps", log);
        Assert.Empty(Directory.GetFiles(select.DirectoryPath, "*" + Pca3DSelectionExport.PartialSuffix));
        foreach (string name in Pca3DSelectionExport.OutputNames(3))
            Assert.False(File.Exists(Path.Combine(select.DirectoryPath, name)), name);
        var report = JsonSerializer.Deserialize<Pca3DSelectionReport>(File.ReadAllText(select.ReportPath))!;
        Assert.False(report.CountsMatch);
        AssertLegacyCounts(CountsOf(Case("sym", "three")), report.Counts);
        Assert.Equal(-1, select.VisAvailableIteration);
    }

    [Fact]
    public void ACountMismatchBuildsNoReferenceMap()
    {
        var kase = Case("sym", "three");
        var selection = SelectionOf(kase);
        string source = CopySet("sym", Path.Combine(_root, "beam")), output = Path.Combine(_root, "export");
        var shown = CountsOf(kase) with { Rows = CountsOf(kase).Rows + 1 };
        var result = Pca3DSelectionExport.Run(Input(source, selection, output), TextWriter.Null, CancellationToken.None, shown);
        AssertLegacyCounts(CountsOf(kase), result.Counts);
        Assert.NotNull(result.Counts.FirstDifference(shown));
        // The particle STARs are there for the caller to discard; no reference map was started.
        Assert.True(File.Exists(Pca3DSelectionExport.Partial(output, Pca3DSelect.SelectedStarName)));
        for (int g = 1; g <= selection.Gates.Count; g++)
            Assert.False(File.Exists(Pca3DSelectionExport.Partial(output, Pca3DSelect.ReferenceName(g))), Pca3DSelect.ReferenceName(g));

        // Matching counts go on to the references.
        string again = Path.Combine(_root, "again");
        Pca3DSelectionExport.Run(Input(source, selection, again), TextWriter.Null, CancellationToken.None, CountsOf(kase));
        Assert.True(File.Exists(Pca3DSelectionExport.Partial(again, Pca3DSelect.ReferenceName(3))));
    }

    [Fact]
    public void TheExpandedViewSpinsOnlyWhileTheExportIsUnderway()
    {
        Assert.All(new[] { JobStatus.Waiting, JobStatus.Staging, JobStatus.Running, JobStatus.Finalizing, JobStatus.Aborting, JobStatus.Clearing },
            status => Assert.True(Pca3DSelectExpandedView.IsUnderway(status), status.ToString()));
        Assert.All(new[] { JobStatus.Building, JobStatus.Finished, JobStatus.Failed, JobStatus.Aborted, JobStatus.Interrupted },
            status => Assert.False(Pca3DSelectExpandedView.IsUnderway(status), status.ToString()));
        Assert.Contains("Not queued", Pca3DSelectExpandedView.StatusText(JobStatus.Building));
        Assert.Contains("Stopped before it finished", Pca3DSelectExpandedView.StatusText(JobStatus.Aborted));
        Assert.Contains("Relay restart", Pca3DSelectExpandedView.StatusText(JobStatus.Interrupted));
    }

    [Fact]
    public void ChangedResultsAreRefused()
    {
        var beam = NewBeam();
        var stale = NewSelect(beam);
        stale.SourceResultStamp = beam.ResultStamp - 1;
        Assert.Contains("changed or were removed", Assert.Throws<InvalidOperationException>(() => Run(stale)).Message);

        var touched = NewSelect(beam);
        File.SetLastWriteTimeUtc(beam.EmbeddingPath, File.GetLastWriteTimeUtc(beam.EmbeddingPath).AddSeconds(5));
        Assert.Contains("changed or were removed", Assert.Throws<InvalidOperationException>(() => Run(touched)).Message);

        var removed = NewSelect(beam);
        removed.EmbeddingFingerprint = Pca3DFileFingerprint.Of(beam.EmbeddingPath);
        File.Delete(beam.ParticlesPath);
        Assert.Contains("changed or were removed", Assert.Throws<InvalidOperationException>(() => Run(removed)).Message);
        Assert.False(File.Exists(removed.SelectedStarPath));
    }

    [Fact]
    public void AStarRowThatDoesNotMatchTheEmbeddingFailsNamingIt()
    {
        string source = CopySet("sym", Path.Combine(_root, "beam"));
        string star = Path.Combine(source, Pca3DModel.ParticlesName);
        var lines = File.ReadAllLines(star).ToList();
        int first = lines.FindIndex(line => line.StartsWith("_bmPca3dValid", StringComparison.Ordinal)) + 1;
        // Row 5 is particle 2's first copy; claim it is the second.
        var tokens = lines[first + 4].Split(' ');
        Assert.Equal("1", tokens[7]);
        tokens[7] = "2";
        lines[first + 4] = string.Join(' ', tokens);
        File.WriteAllLines(star, lines);
        string output = Path.Combine(_root, "export");
        var failure = Assert.Throws<InvalidDataException>(() =>
            Pca3DSelectionExport.Run(Input(source, SelectionOf(Case("sym", "one")), output), TextWriter.Null, CancellationToken.None));
        Assert.Equal("pca3d_particles.star row 5 does not match pca3d_embedding.npz (bmPca3dSymmetryCopy).", failure.Message);
        Assert.Empty(Directory.GetFiles(output));

        // A STAR with another row count is refused before anything is written.
        File.WriteAllLines(star, lines.Take(lines.Count - 2));
        Assert.Contains("has 78 particle rows", Assert.Throws<InvalidDataException>(() =>
            Pca3DSelectionExport.Run(Input(source, SelectionOf(Case("sym", "one")), output), TextWriter.Null, CancellationToken.None)).Message);
        Assert.Empty(Directory.GetFiles(output));
    }

    [Fact]
    public void FrozenParametersSurviveSavingAndAdoption()
    {
        var beam = NewBeam();
        var select = NewSelect(beam);
        select.Alias = "Lasso + Swapped rectangle + Not a slab";
        var saved = Assert.IsType<Pca3DSelect>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(select), select.Space, new List<User>().AsReadOnly()));
        Assert.Equal(select.Selection, saved.Selection);
        Assert.Equal(select.ShownCounts, saved.ShownCounts);
        Assert.Equal(select.EmbeddingFingerprint, saved.EmbeddingFingerprint);
        Assert.Equal(select.ParticlesFingerprint, saved.ParticlesFingerprint);
        Assert.Equal(select.SourceResultStamp, saved.SourceResultStamp);
        Assert.Equal(Components, saved.ComponentCount);
        Assert.Equal(select.Alias, saved.Alias);
        Assert.Equal(3, saved.GateCount);
        Assert.Equal(CountsOf(Case("sym", "three")).PerGateByHalf[1], saved.ShownCounts.PerGateByHalf[1]);

        var adopted = new Pca3DSelect();
        Assert.True(adopted.AdoptState(select));
        Assert.Equal(select.Selection, adopted.Selection);
        Assert.Equal(select.ShownCounts, adopted.ShownCounts);

        var readOnly = (ReadOnlyPca3DSelect)select.AsReadOnly();
        Assert.Same(select.Selection, readOnly.Selection);
        Assert.Equal(select.ReferencePath(2), readOnly.ReferencePath(2));
    }

    [Fact]
    public void IncompleteJobsAreInvalid()
    {
        JobRegistry.EnsurePopulated();
        var empty = new Pca3DSelect();
        var errors = empty.ValidateInputs();
        Assert.Contains(nameof(Pca3DSelect.Selection), errors.Keys);
        Assert.Contains(nameof(Pca3DSelect.SourceResultStamp), errors.Keys);
        Assert.Contains(nameof(Pca3DSelect.EmbeddingFingerprint), errors.Keys);

        var beam = NewBeam();
        var inconsistent = NewSelect(beam, counts: c => c with { Union = c.Union + 1 });
        Assert.Contains(nameof(Pca3DSelect.ShownCounts), inconsistent.ValidateInputs().Keys);
        var wrongK = NewSelect(beam);
        wrongK.ComponentCount = 2;
        Assert.Contains(Pca3DSelect.PortInModel, wrongK.ValidatePortInputs().Keys);
    }

    [Fact]
    public void MemoryDoesNotGrowWithTheParticleCount()
    {
        long Allocated(int rows)
        {
            string source = Path.Combine(_root, $"large{rows}");
            Directory.CreateDirectory(source);
            var latents = new double[rows * 2];
            for (int i = 0; i < latents.Length; i++)
                latents[i] = Math.Sin(i * 0.37);
            Pca3DTestData.WriteNpz(Path.Combine(source, Pca3DModel.EmbeddingName), new Dictionary<string, Pca3DTestData.NpyArray>
            {
                ["half"] = Pca3DTestData.Int64(Enumerable.Range(0, rows).Select(r => (long)(r % 2)).ToArray()),
                ["amplitude"] = Pca3DTestData.Float64(Enumerable.Range(0, rows).Select(r => 1.0 + 0.1 * Math.Cos(r)).ToArray()),
                ["embedding"] = Pca3DTestData.Float64(latents, rows, 2),
                ["valid"] = Pca3DTestData.Bool(Enumerable.Range(0, rows).Select(r => r % 97 != 0).ToArray()),
            });
            using (var writer = new StreamWriter(Path.Combine(source, Pca3DModel.ParticlesName)))
            {
                writer.Write("data_optics\n\nloop_\n_rlnOpticsGroup #1\n1\n\ndata_particles\n\nloop_\n_rlnImageName #1\n_rlnMicrographName #2\n_rlnAngleRot #3\n_rlnRandomSubset #4\n_bmPca3dLatent001 #5\n_bmPca3dLatent002 #6\n");
                for (int r = 0; r < rows; r++)
                    writer.Write(string.Create(CultureInfo.InvariantCulture,
                        $"{r % 1000 + 1:D6}@stacks/s{r / 1000}.mrcs micrographs/m{r / 50}.mrc {r * 0.1:0.0} {r % 2 + 1} {latents[2 * r]:R} {latents[2 * r + 1]:R}\n"));
            }
            string[] maps = Enumerable.Range(0, 3).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray();
            foreach (string map in maps)
                using (var image = new Image(new float[8], new int3(2, 2, 2))) image.WriteMRC(map, 1f, true);
            var selection = new Pca3DSelection
            {
                Gates =
                [
                    new Pca3DGate { Id = "a", Name = "A", Color = "#eb6834", Shape = Pca3DGateShape.Rect, AxisX = 0, AxisY = 1, Rect = new Pca3DRect { X0 = -0.5, X1 = 0.5, Y0 = -0.5, Y1 = 0.5 } },
                    new Pca3DGate { Id = "b", Name = "B", Color = "#1baf7a", Shape = Pca3DGateShape.Slab, AxisX = 1, Slab = new Pca3DSlab { Lo = 0.2, Hi = 1 } },
                ],
                Filters = new Pca3DFilters { AmplitudeMin = 0.95 },
            };
            var input = new Pca3DSelectionExportInput(Path.Combine(source, Pca3DModel.ParticlesName), Path.Combine(source, Pca3DModel.EmbeddingName),
                maps[0], maps[1..], 1, selection, Path.Combine(source, "export"));
            Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None); // Warms up code paths and caches.
            long before = GC.GetAllocatedBytesForCurrentThread();
            var result = Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(rows, result.Counts.Rows);
            Assert.True(result.SelectedRows > rows / 10);
            return allocated;
        }

        // Each embedding array is read through a buffer of at most 1 MiB, the size of the array below that: past 131,072
        // rows only the one-byte 'valid' array's buffer still grows (by 300 KB here). Keeping the 300,000 extra rows
        // would take tens of megabytes.
        long small = Allocated(150_000), large = Allocated(450_000);
        Assert.True(large - small < 1024 * 1024, $"150k rows allocated {small:N0} bytes, 450k rows {large:N0}");
        Assert.True(large < 16 * 1024 * 1024, $"450k rows allocated {large:N0} bytes");
    }

    [Fact]
    public void RealDataExportCountsEqualTheExplorers()
    {
        // Opt-in parity with the browser on real beam output; without the variables there is nothing to compare.
        string? fixture = Environment.GetEnvironmentVariable("PCA3D_PARITY_FIXTURE");
        if (string.IsNullOrEmpty(fixture) || !Directory.Exists(fixture)) return;
        int components;
        using (var reader = Pca3DEmbeddingReader.Open(Path.Combine(fixture, Pca3DModel.EmbeddingName)))
            components = reader.ComponentCount;
        Pca3DSelectionExportResult Export(Pca3DSelection selection, string output) => Pca3DSelectionExport.Run(
            new Pca3DSelectionExportInput(Path.Combine(fixture, Pca3DModel.ParticlesName), Path.Combine(fixture, Pca3DModel.EmbeddingName),
                Path.Combine(fixture, Pca3DModel.MapName(0)),
                Enumerable.Range(1, components).Select(c => Path.Combine(fixture, Pca3DModel.MapName(c))).ToArray(), 0, selection,
                Path.Combine(_root, output)), TextWriter.Null, CancellationToken.None);

        string? selectionPath = Environment.GetEnvironmentVariable("PCA3D_PARITY_SELECTION");
        string? countsPath = Environment.GetEnvironmentVariable("PCA3D_PARITY_COUNTS");
        if (File.Exists(selectionPath) && File.Exists(countsPath))
        {
            var result = Export(Pca3DSelection.FromJson(File.ReadAllText(selectionPath)), "canned");
            var shown = JsonSerializer.Deserialize<Pca3DShownCounts>(File.ReadAllText(countsPath))!;
            Assert.Null(result.Counts.FirstDifference(shown));
            using var document = JsonDocument.Parse(File.ReadAllText(countsPath));
            var means = document.RootElement.GetProperty("gateMeans").EnumerateArray()
                .Select(m => m.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray();
            Assert.Equal(means.Length, result.GateMeans.Length);
            for (int g = 0; g < means.Length; g++)
                Assert.Equal(means[g], result.GateMeans[g]);
        }
        string? requestPath = Environment.GetEnvironmentVariable("PCA3D_PARITY_REQUEST");
        if (File.Exists(requestPath))
        {
            var request = JsonSerializer.Deserialize<Pca3DExportRequest>(File.ReadAllText(requestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            // What DataManager.ExportPca3DSelection checks before creating the job.
            Pca3DSelect.ValidateRequest(request, components);
            var result = Export(request.Selection!, "request");
            Assert.Null(result.Counts.FirstDifference(request.Counts!));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
