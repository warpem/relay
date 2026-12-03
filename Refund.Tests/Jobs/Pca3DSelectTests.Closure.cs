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
using static Refund.Tests.Jobs.Pca3DClosureTestData;

namespace Refund.Tests.Jobs;

/// <summary>
/// Exports of generator-closure results (round 3): the committed closure fixtures against the export section of
/// closure-gates-golden.json, in both pose modes, with re-posed angles and priors, class numbers and tilt-series names;
/// the format checks; streaming in constant memory; and, opt-in, parity with a real Beam run.
/// </summary>
public partial class Pca3DSelectTests
{
    public static TheoryData<string, string> ClosureExportFiles()
    {
        var data = new TheoryData<string, string>();
        foreach (string fixture in FixtureNames)
            foreach (var file in Fixture(fixture).GetProperty("export").GetProperty("files").EnumerateObject())
                data.Add(fixture, file.Name);
        return data;
    }

    /// <summary>A writable copy of a closure fixture; with <paramref name="tilt"/> its tilt-series STAR is the particles'.</summary>
    private string CopyClosure(string fixture, string directory, bool tilt = false)
    {
        Pca3DTestData.CopyDirectory(Folder(fixture), directory);
        if (tilt)
            File.Copy(Path.Combine(directory, "pca3d_particles_tilt.star"), Path.Combine(directory, Pca3DModel.ParticlesName), true);
        return directory;
    }

    private static Pca3DSelectionExportInput ClosureInput(JsonElement fixture, string source, Pca3DSelection selection, string output,
        Pca3DPoses poses)
    {
        int K = fixture.GetProperty("generators").GetInt32();
        return new(Path.Combine(source, Pca3DModel.ParticlesName), Path.Combine(source, Pca3DModel.EmbeddingName),
            Path.Combine(source, Pca3DModel.MapName(0)), Enumerable.Range(1, K).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray(),
            0, selection, output)
        {
            Poses = poses,
            Sites = fixture.GetProperty("sites").GetInt32(),
            Characters = Ints(fixture.GetProperty("characters")),
            Format = "closure",
            Group = fixture.GetProperty("group").GetString(),
        };
    }

    private static string Unquote(string token) =>
        token.Length >= 2 && token[0] == token[^1] && token[0] is '\'' or '"' ? token[1..^1] : token;

    private static readonly string[] Angles = ["rlnAngleRot", "rlnAngleTilt", "rlnAnglePsi"];
    private static readonly string[] Priors = ["rlnAngleRotPrior", "rlnAngleTiltPrior", "rlnAnglePsiPrior"];

    [Theory]
    [MemberData(nameof(ClosureExportFiles))]
    public void ClosureExportsWriteTheGoldensRowsAndReferences(string fixtureName, string fileName)
    {
        var fixture = Fixture(fixtureName);
        var export = fixture.GetProperty("export");
        var expected = export.GetProperty("files").GetProperty(fileName);
        var poses = expected.GetProperty("poses").GetString() == "repose" ? Pca3DPoses.Repose : Pca3DPoses.Original;
        bool tilt = fileName.StartsWith("tilt", StringComparison.Ordinal);
        var kase = fixture.GetProperty("cases").GetProperty(export.GetProperty("selectionCase").GetString()!);
        var selection = Selection(kase.GetProperty("selection"));
        string source = CopyClosure(fixtureName, Path.Combine(_root, "beam"), tilt), output = Path.Combine(_root, "export");
        var log = new StringWriter();
        var result = Pca3DSelectionExport.Run(ClosureInput(fixture, source, selection, output, poses), log, CancellationToken.None);
        Pca3DSelectionExport.Commit(output, selection.Gates.Count);
        string text = log.ToString();

        var mode = kase.GetProperty("modes").GetProperty(poses == Pca3DPoses.Repose ? "repose" : "original");
        var expectedCounts = JsonSerializer.Deserialize<Pca3DShownCounts>(mode.GetProperty("counts").GetRawText())!;
        Assert.Null(result.Counts.FirstDifference(expectedCounts));
        Assert.Equal(expectedCounts, result.Counts);
        Assert.Equal(expected.GetProperty("reposedRows").GetInt32(), result.ReposedRows);
        Assert.Equal(expected.GetProperty("droppedColumns").EnumerateArray().Select(c => c.GetString()), result.DroppedColumns);
        Assert.Equal(expected.GetProperty("appendedColumns").EnumerateArray().Select(c => c.GetString()), result.AppendedColumns);
        var means = mode.GetProperty("gateMeans").EnumerateArray().ToArray();
        for (int g = 0; g < means.Length; g++)
            Assert.Equal(Doubles(means[g]), result.GateMeans[g]);

        var sourceRows = Rows(Path.Combine(source, Pca3DModel.ParticlesName), out var sourceColumns);
        var selected = Rows(Path.Combine(output, Pca3DSelect.SelectedStarName), out var selectedColumns);
        var complement = Rows(Path.Combine(output, Pca3DSelect.ComplementStarName), out var complementColumns);
        Assert.Equal(expected.GetProperty("selectedColumns").EnumerateArray().Select(c => c.GetString()), selectedColumns);
        Assert.Equal(expected.GetProperty("complementColumns").EnumerateArray().Select(c => c.GetString()), complementColumns);
        Assert.Equal(selectedColumns, result.SelectedColumns);
        bool reposedPriors = expected.GetProperty("reposedPriors").GetBoolean();
        Assert.Equal(reposedPriors, selectedColumns.Contains("rlnAngleRotPrior") && poses == Pca3DPoses.Repose && result.ReposedRows > 0);

        var entries = expected.GetProperty("selected").EnumerateArray().ToArray();
        Assert.Equal(entries.Length, selected.Count);
        int gates = selection.Gates.Count;
        for (int r = 0; r < entries.Length; r++)
        {
            var entry = entries[r];
            int row = entry.GetProperty("row").GetInt32();
            var written = selected[r];
            Assert.Equal(selectedColumns.Count, written.Length);
            for (int c = 0; c < selectedColumns.Count; c++)
            {
                string column = selectedColumns[c];
                int sourceColumn = sourceColumns.IndexOf(column);
                if (column == "rlnClassNumber" && gates >= 2)
                    Assert.Equal(entry.GetProperty("class").GetInt32().ToString(CultureInfo.InvariantCulture), written[c]);
                else if (Array.IndexOf(Angles, column) is var a && a >= 0 && entry.TryGetProperty("angles", out var angles))
                    Assert.True(AngleDistance(double.Parse(written[c], CultureInfo.InvariantCulture), angles[a].GetDouble()) < 1e-9,
                        $"row {r} {column}: {written[c]}, expected {angles[a].GetDouble():R}");
                else if (Array.IndexOf(Priors, column) is var p && p >= 0 && entry.TryGetProperty("priors", out var priors))
                    Assert.True(AngleDistance(double.Parse(written[c], CultureInfo.InvariantCulture), priors[p].GetDouble()) < 1e-9,
                        $"row {r} {column}: {written[c]}");
                else if (column == "rlnTomoParticleName" && entry.TryGetProperty("tomoParticleName", out var name))
                    Assert.Equal(name.GetString(), Unquote(written[c]));
                else
                    Assert.True(sourceRows[row][sourceColumn] == written[c], $"row {r} (source {row}) {column}: {written[c]}, source {sourceRows[row][sourceColumn]}");
            }
            // Re-posed rows are those of another relabelling; tilt (re-posed) and tilt angles are in range.
            Assert.Equal(entry.TryGetProperty("angles", out _), poses == Pca3DPoses.Repose && entry.GetProperty("w").GetInt32() > 0);
        }
        var complementRows = Ints(expected.GetProperty("complement"));
        Assert.Equal(complementRows.Length, complement.Count);
        for (int r = 0; r < complementRows.Length; r++)
            Assert.Equal(complementColumns.Select(c => sourceRows[complementRows[r]][sourceColumns.IndexOf(c)]), complement[r]);

        // Warnings: re-posed rows are copies of images; tilt-series copies are new particles; Beam ignores subtomogram angles.
        bool subtomogram = expected.GetProperty("warnings").EnumerateArray().Any(w => w.GetString() == "subtomogramAngles");
        Assert.Equal(subtomogram, result.Warnings.Any(w => w.Contains("rlnTomoSubtomogram", StringComparison.Ordinal)));
        Assert.Equal(poses == Pca3DPoses.Repose, text.Contains($"Each image can appear up to {fixture.GetProperty("sites").GetInt32()} times"));
        Assert.Equal(tilt && poses == Pca3DPoses.Repose, text.Contains("<name>/symN"));
        Assert.Equal(tilt && poses == Pca3DPoses.Repose ? result.ReposedRows : 0, result.TomoNamesSuffixed);
        if (expected.GetProperty("droppedColumns").EnumerateArray().Any(c => c.GetString()!.EndsWith("Prior", StringComparison.Ordinal)))
            Assert.Contains("partial angle priors cannot be re-posed", text);
        Assert.Contains(fixtureName == "d4" ? "D4: 8 sites × 2 components; PC2 signed (+ at sites 1, 2, 4, 7)" : "C2: 2 sites × 2 components", text);

        // References: S(reference latent), against the golden's samples.
        var references = export.GetProperty("references").GetProperty(poses == Pca3DPoses.Repose ? "repose" : "original").EnumerateArray().ToArray();
        var voxels = Ints(export.GetProperty("voxels"));
        var expectedReferences = mode.GetProperty("referenceLatents").EnumerateArray().ToArray();
        for (int g = 0; g < gates; g++)
        {
            Assert.Equal(Doubles(expectedReferences[g]), result.ReferenceLatents[g]);
            var reference = references[g];
            using var map = Image.FromFile(Path.Combine(output, Pca3DSelect.ReferenceName(g + 1)));
            float[] values = map.GetHostContinuousCopy();
            double maxAbs = reference.GetProperty("maxAbs").GetDouble(), tolerance = 1e-5 * maxAbs;
            Assert.Equal(reference.GetProperty("maxAbs").GetDouble(), values.Max(v => Math.Abs((double)v)), tolerance);
            Assert.Equal(reference.GetProperty("sum").GetDouble(), values.Sum(v => (double)v), tolerance);
            Assert.Equal(reference.GetProperty("sumOfSquares").GetDouble(), values.Sum(v => (double)v * v), tolerance);
            var samples = Doubles(reference.GetProperty("voxels"));
            for (int v = 0; v < voxels.Length; v++)
                Assert.True(Math.Abs(samples[v] - values[voxels[v]]) <= tolerance, $"gate {g + 1} voxel {voxels[v]}: {values[voxels[v]]}, expected {samples[v]}");
        }
    }

    [Fact]
    public void TiltNamesComeFromAnExistingNameColumn()
    {
        // c2's tilt STAR with rlnTomoParticleId replaced by rlnTomoParticleName TS_nn/<id>.
        var fixture = Fixture("c2");
        string source = CopyClosure("c2", Path.Combine(_root, "beam"), tilt: true);
        string star = Path.Combine(source, Pca3DModel.ParticlesName);
        var lines = File.ReadAllLines(star);
        bool particles = false;
        int nameIndex = -1, tomoIndex = -1, column = 0;
        for (int l = 0; l < lines.Length; l++)
        {
            if (lines[l].StartsWith("data_particles", StringComparison.Ordinal)) particles = true;
            if (!particles) continue;
            if (lines[l].StartsWith('_'))
            {
                if (lines[l].StartsWith("_rlnTomoName ", StringComparison.Ordinal)) tomoIndex = column;
                if (lines[l].StartsWith("_rlnTomoParticleId ", StringComparison.Ordinal))
                {
                    nameIndex = column;
                    lines[l] = lines[l].Replace("_rlnTomoParticleId", "_rlnTomoParticleName");
                }
                column++;
            }
            else if (nameIndex >= 0 && lines[l].Length > 0 && !lines[l].StartsWith('#') && !lines[l].StartsWith("loop_", StringComparison.Ordinal))
            {
                var tokens = lines[l].Split(' ');
                tokens[nameIndex] = tokens[tomoIndex] + "/" + tokens[nameIndex];
                lines[l] = string.Join(' ', tokens);
            }
        }
        File.WriteAllLines(star, lines);
        var expected = fixture.GetProperty("export").GetProperty("files").GetProperty("tilt-repose");
        var selection = Selection(fixture.GetProperty("cases").GetProperty("export").GetProperty("selection"));
        string output = Path.Combine(_root, "export");
        var result = Pca3DSelectionExport.Run(ClosureInput(fixture, source, selection, output, Pca3DPoses.Repose), TextWriter.Null, CancellationToken.None);
        Pca3DSelectionExport.Commit(output, selection.Gates.Count);
        var selected = Rows(Path.Combine(output, Pca3DSelect.SelectedStarName), out var columns);
        var wanted = expected.GetProperty("selectedColumns").EnumerateArray().Select(c => c.GetString()!).Where(c => c != "rlnTomoParticleName")
            .Select(c => c == "rlnTomoParticleId" ? "rlnTomoParticleName" : c).ToList();
        Assert.Equal(wanted, columns);
        Assert.Equal(["rlnClassNumber"], result.AppendedColumns);
        int name = columns.IndexOf("rlnTomoParticleName");
        var entries = expected.GetProperty("selected").EnumerateArray().ToArray();
        Assert.Equal(entries.Length, selected.Count);
        for (int r = 0; r < entries.Length; r++)
            Assert.Equal(entries[r].GetProperty("tomoParticleName").GetString(), Unquote(selected[r][name]));
        Assert.Equal(expected.GetProperty("reposedRows").GetInt32(), result.TomoNamesSuffixed);
    }

    [Fact]
    public void ReposingNeedsAnglesAndTiltNames()
    {
        var fixture = Fixture("c2");
        var selection = Selection(fixture.GetProperty("cases").GetProperty("export").GetProperty("selection"));

        // Without rlnAnglePsi: no re-posed rows, but the original poses still export.
        string source = CopyClosure("c2", Path.Combine(_root, "beam"));
        string star = Path.Combine(source, Pca3DModel.ParticlesName);
        File.WriteAllText(star, File.ReadAllText(star).Replace("_rlnAnglePsi ", "_rlnAnglePsiX "));
        string output = Path.Combine(_root, "export");
        var failure = Assert.Throws<InvalidOperationException>(() =>
            Pca3DSelectionExport.Run(ClosureInput(fixture, source, selection, output, Pca3DPoses.Repose), TextWriter.Null, CancellationToken.None));
        Assert.Equal("Re-posing needs rlnAngleRot, rlnAngleTilt and rlnAnglePsi; export with 'Keep original poses' instead.", failure.Message);
        Assert.Empty(Directory.GetFiles(output));
        Pca3DSelectionExport.Run(ClosureInput(fixture, source, selection, Path.Combine(_root, "original"), Pca3DPoses.Original),
            TextWriter.Null, CancellationToken.None);

        // Tilt series without names or ids cannot be told apart once re-posed.
        string tilt = CopyClosure("c2", Path.Combine(_root, "tilt"), tilt: true);
        string tiltStar = Path.Combine(tilt, Pca3DModel.ParticlesName);
        File.WriteAllText(tiltStar, File.ReadAllText(tiltStar).Replace("_rlnTomoParticleId ", "_rlnTomoParticleNumber "));
        failure = Assert.Throws<InvalidOperationException>(() =>
            Pca3DSelectionExport.Run(ClosureInput(fixture, tilt, selection, Path.Combine(_root, "tilt-export"), Pca3DPoses.Repose),
                TextWriter.Null, CancellationToken.None));
        Assert.Contains("need rlnTomoParticleName or rlnTomoParticleId", failure.Message);
        Assert.Contains("'Keep original poses'", failure.Message);

        // An angle that is not a number fails naming the row and the column.
        string bad = CopyClosure("c2", Path.Combine(_root, "bad"));
        string badStar = Path.Combine(bad, Pca3DModel.ParticlesName);
        var lines = File.ReadAllLines(badStar).ToList();
        int first = lines.FindIndex(l => l.StartsWith("_bmPca3dValid", StringComparison.Ordinal)) + 1;
        int rot = lines.FindIndex(l => l.StartsWith("_rlnAngleRot ", StringComparison.Ordinal)) - lines.FindIndex(l => l.StartsWith("_rlnCoordinateX ", StringComparison.Ordinal));
        // Row 5 (particle 4) is re-posed in the golden export (w = 1).
        var tokens = lines[first + 4].Split(' ');
        tokens[rot] = "nan";
        lines[first + 4] = string.Join(' ', tokens);
        File.WriteAllLines(badStar, lines);
        var nan = Assert.Throws<InvalidDataException>(() =>
            Pca3DSelectionExport.Run(ClosureInput(fixture, bad, selection, Path.Combine(_root, "bad-export"), Pca3DPoses.Repose),
                TextWriter.Null, CancellationToken.None));
        Assert.Equal("pca3d_particles.star row 5: rlnAngleRot is not a finite number ('nan').", nan.Message);
    }

    // ---- Format checks (contract §2.1) ----

    /// <summary>A small C2 closure result: R particles, K generators, 4³ maps; the npz arrays as given.</summary>
    private string SmallClosure(string name, Dictionary<string, Pca3DTestData.NpyArray> arrays, int rows, int components, bool angles = true)
    {
        string source = Path.Combine(_root, name);
        Directory.CreateDirectory(source);
        Pca3DTestData.WriteNpz(Path.Combine(source, Pca3DModel.EmbeddingName), arrays);
        var star = new StringBuilder("data_particles\n\nloop_\n_rlnImageName #1\n_rlnRandomSubset #2\n" +
                                     (angles ? "_rlnAngleRot #3\n_rlnAngleTilt #4\n_rlnAnglePsi #5\n" : ""));
        for (int r = 0; r < rows; r++)
            star.Append(CultureInfo.InvariantCulture, $"{r + 1:D6}@stack.mrcs {r % 2 + 1}{(angles ? $" {r * 10} {r * 5} {-r * 7}" : "")}\n");
        File.WriteAllText(Path.Combine(source, Pca3DModel.ParticlesName), star.ToString());
        for (int c = 0; c <= components; c++)
        {
            var data = new float[64];
            data[21 + c] = 1;
            using var image = new Image(data, new int3(4, 4, 4));
            image.WriteMRC(Path.Combine(source, Pca3DModel.MapName(c)), 1f, true);
        }
        return source;
    }

    private static Dictionary<string, Pca3DTestData.NpyArray> SmallArrays(int rows, int sites, int components, int columns,
        bool operators = true, long[]? latentSite = null)
    {
        var c2 = Operators("C2");
        var arrays = new Dictionary<string, Pca3DTestData.NpyArray>
        {
            ["half"] = Pca3DTestData.Int64(Enumerable.Range(0, rows).Select(r => (long)(r % 2)).ToArray()),
            ["amplitude"] = Pca3DTestData.Float64(Enumerable.Repeat(1.0, rows).ToArray()),
            ["embedding"] = Pca3DTestData.Float64(Enumerable.Range(0, rows * columns).Select(i => Math.Sin(i)).ToArray(), rows, columns),
            ["valid"] = Pca3DTestData.Bool(Enumerable.Repeat(true, rows).ToArray()),
        };
        if (operators)
            arrays["operators"] = Pca3DTestData.Float64(c2.Take(sites).SelectMany(h => h).ToArray(), sites, 3, 3);
        arrays["latent_site"] = Pca3DTestData.Int64(latentSite ?? Enumerable.Range(0, columns).Select(j => (long)(j / components)).ToArray());
        arrays["latent_generator"] = Pca3DTestData.Int64(Enumerable.Range(0, columns).Select(j => (long)(j % components)).ToArray());
        return arrays;
    }

    private static Pca3DSelection SiteSlab(int axis = 0) => new()
    {
        Gates = [new Pca3DGate { Id = "a", Name = "A", Color = "#eb6834", Shape = Pca3DGateShape.Slab, AxisX = axis, Slab = new Pca3DSlab { Lo = -2, Hi = 2 } }],
    };

    private static Pca3DSelectionExportInput SmallInput(string source, int components, Pca3DSelection selection, int sites = 2,
        IReadOnlyList<int>? characters = null) =>
        new(Path.Combine(source, Pca3DModel.ParticlesName), Path.Combine(source, Pca3DModel.EmbeddingName), Path.Combine(source, Pca3DModel.MapName(0)),
            Enumerable.Range(1, components).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray(), 1, selection,
            Path.Combine(source, "export"))
        {
            Sites = sites,
            Characters = characters,
        };

    [Fact]
    public void EmbeddingsThatDoNotMatchTheLayoutAreRefused()
    {
        InvalidDataException Refused(string name, Dictionary<string, Pca3DTestData.NpyArray> arrays, int components, int sites = 2,
            IReadOnlyList<int>? characters = null)
        {
            string source = SmallClosure(name, arrays, 4, components);
            var error = Assert.Throws<InvalidDataException>(() =>
                Pca3DSelectionExport.Run(SmallInput(source, components, SiteSlab(), sites, characters), TextWriter.Null, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(source, "export", Pca3DSelect.SelectedStarName + Pca3DSelectionExport.PartialSuffix)));
            return error;
        }

        Assert.Equal("pca3d_embedding.npz has 3 latent columns, but 2 sites × 1 generator make 2.",
            Refused("columns", SmallArrays(4, 2, 1, 3, latentSite: [0, 0, 1]), 1).Message);
        Assert.Contains("has no 'operators'", Refused("operators", SmallArrays(4, 2, 1, 2, operators: false), 1).Message);
        Assert.Contains("is not site 1; Relay reads site-major latents only", Refused("order", SmallArrays(4, 2, 1, 2, latentSite: [1, 0]), 1).Message);
        Assert.Contains("made on 4 symmetry sites, but pca3d_embedding.npz has 2", Refused("sites", SmallArrays(4, 2, 1, 2), 1, sites: 4).Message);
        Assert.Contains("site-sum signs list 4 values", Refused("characters", SmallArrays(4, 2, 1, 2), 1, characters: [1, 1, 1, 1]).Message);
        // An old copy-format embedding cannot be exported as closure results, and vice versa.
        string legacy = CopySet("sym", Path.Combine(_root, "legacy"));
        var input = Input(legacy, SelectionOf(Case("sym", "one")), Path.Combine(_root, "legacy-export")) with { Format = "closure" };
        Assert.Contains("holds results with a row per symmetry copy",
            Assert.Throws<InvalidDataException>(() => Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None)).Message);

        // A frozen sign character that is not a character of the embedding's group.
        var d4 = Fixture("d4");
        string source = CopyClosure("d4", Path.Combine(_root, "d4"));
        var characters = Ints(d4.GetProperty("characters"));
        characters[8 + 2] = -characters[8 + 2];
        var selection = Selection(d4.GetProperty("cases").GetProperty("export").GetProperty("selection"));
        var error = Assert.Throws<InvalidDataException>(() => Pca3DSelectionExport.Run(
            ClosureInput(d4, source, selection, Path.Combine(_root, "d4-export"), Pca3DPoses.Repose) with { Characters = characters },
            TextWriter.Null, CancellationToken.None));
        Assert.Contains("The site-sum signs of PC2 are not a character of the D4 operators", error.Message);
    }

    [Fact]
    public void ClosureExportsStreamInConstantMemory()
    {
        long Allocated(int rows)
        {
            string source = SmallClosure($"large{rows}", SmallArrays(rows, 2, 1, 2), rows, 1);
            // A site gate and an invariant one: most particles get a re-posed row.
            var selection = new Pca3DSelection
            {
                Gates =
                [
                    new Pca3DGate { Id = "a", Name = "A", Color = "#eb6834", Shape = Pca3DGateShape.Slab, AxisX = 0, Slab = new Pca3DSlab { Lo = -0.5, Hi = 2 } },
                    new Pca3DGate { Id = "b", Name = "B", Color = "#1baf7a", Shape = Pca3DGateShape.Slab, AxisX = 2, Slab = new Pca3DSlab { Lo = -2, Hi = 0 } },
                ],
            };
            var input = SmallInput(source, 1, selection) with { Poses = Pca3DPoses.Repose };
            Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None); // Warms up code paths and caches.
            long before = GC.GetAllocatedBytesForCurrentThread();
            var result = Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(rows, result.Counts.Rows);
            Assert.True(result.ReposedRows > rows / 10, $"{result.ReposedRows} re-posed rows");
            return allocated;
        }

        long small = Allocated(150_000), large = Allocated(450_000);
        Assert.True(large - small < 1024 * 1024, $"150k rows allocated {small:N0} bytes, 450k rows {large:N0}");
        Assert.True(large < 16 * 1024 * 1024, $"450k rows allocated {large:N0} bytes");
    }

    [Fact]
    public void ReferencesWithSymmetryAreTheSameWithinAnyBudget()
    {
        var fixture = Fixture("d4");
        var layout = Layout(fixture);
        string source = Folder("d4");
        var mean = Path.Combine(source, Pca3DModel.MapName(0));
        var components = Enumerable.Range(1, 2).Select(c => Path.Combine(source, Pca3DModel.MapName(c))).ToArray();
        var latents = fixture.GetProperty("cases").GetProperty("export").GetProperty("modes").GetProperty("repose")
            .GetProperty("referenceLatents").EnumerateArray().Select(Doubles).Append(null).ToArray();
        Directory.CreateDirectory(_root);
        string[] Paths(string tag) => latents.Select((_, g) => Path.Combine(_root, $"{tag}_{g}.mrc")).ToArray();
        long map = 16 * 16 * 16 * 4;
        // Premixed with every output at once, premixed one at a time, and too little memory to keep the components.
        var premixed = Paths("premixed");
        Pca3DReferenceBuilder.Write(mean, components, layout, latents, premixed, 6.0);
        var single = Paths("single");
        Assert.Equal((8, 0), Pca3DReferenceBuilder.Write(mean, components, layout, latents, single, 6.0, (2 + 1 + 1) * map));
        var fallback = Paths("fallback");
        Pca3DReferenceBuilder.Write(mean, components, layout, latents, fallback, 6.0, 1);
        for (int g = 0; g < latents.Length; g++)
        {
            Assert.Equal(File.ReadAllBytes(premixed[g]), File.ReadAllBytes(single[g]));
            var a = ReadClosureMap(premixed[g]);
            var b = ReadClosureMap(fallback[g]);
            for (int i = 0; i < a.Length; i++)
                Assert.True(Math.Abs(a[i] - b[i]) <= 1e-6, $"gate {g} voxel {i}");
        }
        // No latent: the mean itself.
        Assert.Equal(ReadClosureMap(mean), ReadClosureMap(premixed[^1]));
    }

    private static float[] ReadClosureMap(string path)
    {
        using var image = Image.FromFile(path);
        return image.GetHostContinuousCopy();
    }

    // ---- The job ----

    /// <summary>A finished pca3d job with closure/d4's results, recorded as Relay collects them.</summary>
    private BeamPca3D NewClosureBeam()
    {
        JobRegistry.EnsurePopulated();
        var space = new Space { RootDirectory = _root };
        var beam = new BeamPca3D { Id = 7, Space = space, Components = 2, Symmetry = "D4" };
        Connect(beam.PortsIn["Particles"], new ParticleSet
        {
            HasData = true, HasAngles = true, HasShifts = true, HasCtf = true, DataDimensionality = ParticleType.Image,
            ParticlesSingleStarPath = Path.Combine(_root, "refine", "data.star"), ItemCount = 64
        });
        Connect(beam.PortsIn["Reference"], new MapList([new Map(averageVolumePath: Path.Combine(_root, "refine", "class001.mrc"))]));
        Connect(beam.PortsIn["Mask"], new Mask(Path.Combine(_root, "refine", "mask.mrc")));
        CopyClosure("d4", beam.BeamDirectory);
        Write(beam.VisCard(0), "card");
        beam.TrackProgressResults()!();
        beam.Status = JobStatus.Finished;
        return beam;
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Theory]
    [InlineData("repose")]
    [InlineData("original")]
    public void TheJobExportsClosureResultsAndReportsThem(string poses)
    {
        var beam = NewClosureBeam();
        Assert.Equal("closure", beam.ResultFormat);
        Assert.Equal(8, beam.LatentSites);
        var model = Assert.IsType<Pca3DModel>(beam.PortsOut[BeamPca3D.PortOutModel].GetResource());
        Assert.Equal(8, model.LatentSites);
        Assert.Equal(16, model.LatentDimension);
        Assert.Equal("closure", model.ResultFormat);
        var fixture = Fixture("d4");
        var kase = fixture.GetProperty("cases").GetProperty("export");
        var mode = kase.GetProperty("modes").GetProperty(poses);
        var layout = beam.ResultLayout();
        Assert.Equal(Ints(fixture.GetProperty("characters")), layout.Characters.ToArray().Select(c => (int)c));
        var select = new Pca3DSelect
        {
            Id = 8,
            Space = beam.Space,
            Selection = Selection(kase.GetProperty("selection"), requestIds: true),
            ComponentCount = 2,
            Sites = 8,
            Poses = poses,
            Characters = layout.Characters.ToArray().Select(c => (int)c).ToArray(),
            SourceResultStamp = beam.ResultStamp,
            EmbeddingFingerprint = Pca3DFileFingerprint.Of(beam.EmbeddingPath),
            ParticlesFingerprint = Pca3DFileFingerprint.Of(beam.ParticlesPath),
            ShownCounts = JsonSerializer.Deserialize<Pca3DShownCounts>(mode.GetProperty("counts").GetRawText()),
        };
        var edge = new Edge { Source = beam.PortsOut[BeamPca3D.PortOutModel], Target = select.PortsIn[Pca3DSelect.PortInModel] };
        beam.PortsOut[BeamPca3D.PortOutModel].Edges.Add(edge);
        select.PortsIn[Pca3DSelect.PortInModel].Edges.Add(edge);
        Assert.Empty(select.ValidateInputs());
        Assert.Empty(select.ValidatePortInputs());
        Run(select);

        var report = JsonSerializer.Deserialize<Pca3DSelectionReport>(File.ReadAllText(select.ReportPath))!;
        var expected = fixture.GetProperty("export").GetProperty("files").GetProperty("single-" + poses);
        Assert.Equal(2, report.Format);
        Assert.True(report.CountsMatch);
        Assert.Equal(poses, report.Poses);
        Assert.Equal(8, report.Sites);
        Assert.Equal(2, report.Generators);
        Assert.Equal("D4", report.Group);
        Assert.Equal(select.Characters, report.Characters);
        Assert.Equal(select.ShownCounts, report.Counts);
        Assert.Equal(expected.GetProperty("reposedRows").GetInt32(), report.ReposedRows);
        Assert.Equal(0, report.TomoNamesSuffixed);
        Assert.Equal(new Pca3DReferenceRotation { Exact = 8, Trilinear = 0 }, report.ReferenceRotation);
        Assert.Equal(poses == "repose", report.Warnings.Any(w => w.StartsWith("Each image can appear up to 8 times", StringComparison.Ordinal)));
        Assert.Equal(kase.GetProperty("invariantGates").EnumerateArray().Select(e => e.GetBoolean()), report.Gates.Select(g => g.Invariant));
        Assert.Equal(select.ShownCounts!.PerGate, report.Gates.Select(g => g.Rows));
        Assert.Equal(select.ShownCounts.PerGateParticles, report.Gates.Select(g => g.Particles));
        var means = mode.GetProperty("gateMeans").EnumerateArray().ToArray();
        var references = mode.GetProperty("referenceLatents").EnumerateArray().ToArray();
        for (int g = 0; g < report.Gates.Count; g++)
        {
            Assert.Equal(Doubles(means[g]), report.Gates[g].MeanLatent);
            Assert.Equal(Doubles(references[g]), report.Gates[g].ReferenceLatent);
        }
        string log = File.ReadAllText(select.LogFilePath(0));
        Assert.Contains("The counts match the explorer's.", log);
        Assert.Contains(poses == "repose" ? "Rows: one per matching site, re-posed" : "Rows: one per particle, at its original pose", log);
        Assert.Equal(expected.GetProperty("selected").GetArrayLength(), Rows(select.SelectedStarPath, out var columns).Count);
        Assert.Equal(expected.GetProperty("selectedColumns").EnumerateArray().Select(c => c.GetString()), columns);
        Assert.Contains(poses == "repose" ? "re-posed copies" : "one row per particle", Pca3DSelectExpandedView.ModeText(report));
        Assert.Equal("Σ±PC2", Pca3DSelectExpandedView.AxisLabel(17, 8, 2, report.Characters));
        Assert.Equal("ΣPC1", Pca3DSelectExpandedView.AxisLabel(16, 8, 2, report.Characters));
        Assert.Equal("s2PC1", Pca3DSelectExpandedView.AxisLabel(2, 8, 2, report.Characters));
        Assert.Equal("PC3", Pca3DSelectExpandedView.AxisLabel(2, 1, 4, null));

        // A model whose sites changed since the selection refuses it.
        var stale = new Pca3DSelect
        {
            Id = 9, Space = beam.Space, Selection = select.Selection, ComponentCount = 2, Sites = 2, Poses = poses,
            Characters = [1, 1, 1, 1], SourceResultStamp = beam.ResultStamp, EmbeddingFingerprint = select.EmbeddingFingerprint,
            ParticlesFingerprint = select.ParticlesFingerprint, ShownCounts = select.ShownCounts,
        };
        var staleEdge = new Edge { Source = beam.PortsOut[BeamPca3D.PortOutModel], Target = stale.PortsIn[Pca3DSelect.PortInModel] };
        beam.PortsOut[BeamPca3D.PortOutModel].Edges.Add(staleEdge);
        stale.PortsIn[Pca3DSelect.PortInModel].Edges.Add(staleEdge);
        Assert.Contains(Pca3DSelect.PortInModel, stale.ValidatePortInputs().Keys);
        Assert.Contains("changed or were removed", Assert.Throws<InvalidOperationException>(() => Run(stale)).Message);
    }

    [Fact]
    public void FrozenClosureFieldsSurviveSavingAndAreChecked()
    {
        JobRegistry.EnsurePopulated();
        var fixture = Fixture("d4");
        var kase = fixture.GetProperty("cases").GetProperty("export");
        var select = new Pca3DSelect
        {
            Id = 8,
            Space = new Space { RootDirectory = _root },
            Selection = Selection(kase.GetProperty("selection"), requestIds: true),
            ComponentCount = 2,
            Sites = 8,
            Poses = "repose",
            Characters = Ints(fixture.GetProperty("characters")),
            SourceResultStamp = 1,
            EmbeddingFingerprint = new Pca3DFileFingerprint { Length = 1, WriteTicks = 1 },
            ParticlesFingerprint = new Pca3DFileFingerprint { Length = 1, WriteTicks = 1 },
            ShownCounts = JsonSerializer.Deserialize<Pca3DShownCounts>(kase.GetProperty("modes").GetProperty("repose").GetProperty("counts").GetRawText()),
        };
        Assert.Empty(select.ValidateInputs());
        var saved = Assert.IsType<Pca3DSelect>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(select), select.Space, new List<User>().AsReadOnly()));
        Assert.Equal(8, saved.Sites);
        Assert.Equal("repose", saved.Poses);
        Assert.Equal(select.Characters, saved.Characters);
        Assert.Equal(select.ShownCounts, saved.ShownCounts);
        Assert.True(saved.ShownCounts.HasParticleCounts);
        Assert.Empty(saved.ValidateInputs());
        var readOnly = (ReadOnlyPca3DSelect)saved.AsReadOnly();
        Assert.Equal(8, readOnly.Sites);

        // The counts of one mode do not pass for the other; a non-canonical gate, odd poses or signs are refused.
        Assert.Contains(nameof(Pca3DSelect.ShownCounts), WithPoses("original").ValidateInputs().Keys);
        var gate = select.Selection.Gates[0] with { AxisX = 2, AxisY = 0 };
        select.Selection = select.Selection with { Gates = [gate, .. select.Selection.Gates.Skip(1)] };
        Assert.Contains("reads site 2 first", select.ValidateInputs()[nameof(Pca3DSelect.Selection)]);
        Assert.Contains(nameof(Pca3DSelect.Poses), new Pca3DSelect { Poses = "sideways", ComponentCount = 2 }.ValidateInputs().Keys);
        Assert.Contains(nameof(Pca3DSelect.Characters), new Pca3DSelect { Sites = 2, ComponentCount = 1, Characters = [-1, 1] }.ValidateInputs().Keys);
        Assert.Contains(nameof(Pca3DSelect.Characters), new Pca3DSelect { Sites = 2, ComponentCount = 1, Characters = [1, 1, 1] }.ValidateInputs().Keys);

        Pca3DSelect WithPoses(string mode)
        {
            var copy = Assert.IsType<Pca3DSelect>(Job.CreateFromPolymorphicJson(Job.ToPolymorphicJson(saved), saved.Space, new List<User>().AsReadOnly()));
            copy.Poses = mode;
            return copy;
        }
    }

    // ---- Opt-in parity with a real Beam run (c2coop), from the round-3 scratch goldens ----

    [Fact]
    public void RealClosureExportsEqualTheGoldens()
    {
        string? fixture = Environment.GetEnvironmentVariable("PCA3D_R3_FIXTURE");
        if (string.IsNullOrEmpty(fixture) || !Directory.Exists(fixture)) return;
        var summary = Pca3DSummary.Read(Path.Combine(fixture, Pca3DModel.SummaryName));
        var layout = BeamPca3D.ResultLayout(summary.LatentGenerators, summary.LatentSites, summary.Format, summary.SymmetryMatrices,
            summary.ClosureRank, summary.ClosureGram, summary.Group);
        int K = layout.Generators;
        int tested = 0;
        foreach (var (selectionVariable, goldenVariable) in new[] { ("PCA3D_R3_SELECTION", "PCA3D_R3_GOLDEN") })
        {
            string? selectionPath = Environment.GetEnvironmentVariable(selectionVariable);
            string? goldenPath = Environment.GetEnvironmentVariable(goldenVariable);
            if (!File.Exists(selectionPath) || !File.Exists(goldenPath)) continue;
            foreach (var (selection, golden) in new[] { (selectionPath, goldenPath), (Sibling(selectionPath, "-one"), Sibling(goldenPath, "-one")) })
            {
                if (!File.Exists(selection) || !File.Exists(golden)) continue;
                using var canned = JsonDocument.Parse(File.ReadAllText(selection));
                using var expected = JsonDocument.Parse(File.ReadAllText(golden));
                var parsed = Pca3DSelection.FromJson(canned.RootElement.GetProperty("selection").GetRawText());
                foreach (var poses in new[] { Pca3DPoses.Repose, Pca3DPoses.Original })
                {
                    string name = poses == Pca3DPoses.Repose ? "repose" : "original";
                    var input = new Pca3DSelectionExportInput(Path.Combine(fixture, Pca3DModel.ParticlesName), Path.Combine(fixture, Pca3DModel.EmbeddingName),
                        Path.Combine(fixture, Pca3DModel.MapName(0)), Enumerable.Range(1, K).Select(c => Path.Combine(fixture, Pca3DModel.MapName(c))).ToArray(),
                        0, parsed, Path.Combine(_root, $"real-{tested}-{name}"))
                    {
                        Poses = poses, Sites = layout.Sites, Characters = layout.Characters.ToArray().Select(c => (int)c).ToArray(), Format = "closure",
                        Group = summary.Group,
                    };
                    var result = Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None);
                    Pca3DSelectionExport.Commit(input.OutputDirectory, parsed.Gates.Count);
                    var mode = expected.RootElement.GetProperty("modes").GetProperty(name);
                    var counts = JsonSerializer.Deserialize<Pca3DShownCounts>(mode.GetProperty("counts").GetRawText())!;
                    Assert.Null(result.Counts.FirstDifference(counts));
                    var means = mode.GetProperty("gateMeans").EnumerateArray().ToArray();
                    for (int g = 0; g < means.Length; g++)
                        Assert.Equal(means[g].ValueKind == JsonValueKind.Null ? null : Doubles(means[g]), result.GateMeans[g]);
                    var export = expected.RootElement.GetProperty("export").GetProperty(name);
                    var rows = Rows(Path.Combine(input.OutputDirectory, Pca3DSelect.SelectedStarName), out var columns);
                    var entries = export.GetProperty("selected").EnumerateArray().ToArray();
                    Assert.Equal(entries.Length, rows.Count);
                    int[] angle = Angles.Select(a => columns.IndexOf(a)).ToArray();
                    int cls = columns.IndexOf("rlnClassNumber");
                    for (int r = 0; r < entries.Length; r++)
                    {
                        if (parsed.Gates.Count >= 2)
                            Assert.Equal(entries[r].GetProperty("class").GetInt32().ToString(CultureInfo.InvariantCulture), rows[r][cls]);
                        if (entries[r].TryGetProperty("angles", out var angles))
                            for (int a = 0; a < 3; a++)
                                Assert.True(AngleDistance(double.Parse(rows[r][angle[a]], CultureInfo.InvariantCulture), angles[a].GetDouble()) < 1e-9);
                    }
                    var complement = Rows(Path.Combine(input.OutputDirectory, Pca3DSelect.ComplementStarName), out _);
                    Assert.Equal(export.GetProperty("complement").GetArrayLength(), complement.Count);
                    var voxels = Ints(expected.RootElement.GetProperty("voxels"));
                    var references = expected.RootElement.GetProperty("references").GetProperty(name).EnumerateArray().ToArray();
                    for (int g = 0; g < references.Length; g++)
                    {
                        if (references[g].ValueKind == JsonValueKind.Null) continue;
                        using var map = Image.FromFile(Path.Combine(input.OutputDirectory, Pca3DSelect.ReferenceName(g + 1)));
                        float[] values = map.GetHostContinuousCopy();
                        double tolerance = 1e-5 * references[g].GetProperty("maxAbs").GetDouble();
                        var samples = Doubles(references[g].GetProperty("voxels"));
                        for (int v = 0; v < voxels.Length; v++)
                            Assert.True(Math.Abs(samples[v] - values[voxels[v]]) <= tolerance, $"gate {g + 1} voxel {voxels[v]}");
                    }
                    tested++;
                }
            }
        }
        if (File.Exists(Environment.GetEnvironmentVariable("PCA3D_R3_SELECTION")) && File.Exists(Environment.GetEnvironmentVariable("PCA3D_R3_GOLDEN")))
            Assert.True(tested >= 2, $"{tested} exports compared");
        string? requestPath = Environment.GetEnvironmentVariable("PCA3D_R3_REQUEST");
        if (File.Exists(requestPath))
        {
            var request = JsonSerializer.Deserialize<Pca3DExportRequest>(File.ReadAllText(requestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Pca3DSelect.ValidateRequest(request, layout);
            var input = new Pca3DSelectionExportInput(Path.Combine(fixture, Pca3DModel.ParticlesName), Path.Combine(fixture, Pca3DModel.EmbeddingName),
                Path.Combine(fixture, Pca3DModel.MapName(0)), Enumerable.Range(1, K).Select(c => Path.Combine(fixture, Pca3DModel.MapName(c))).ToArray(),
                0, request.Selection!, Path.Combine(_root, "real-request"))
            {
                Poses = Pca3DSelect.ParsePoses(request.Poses) ?? Pca3DPoses.Repose, Sites = layout.Sites, Characters = request.Characters,
                Format = "closure", Group = summary.Group,
            };
            Assert.Null(Pca3DSelectionExport.Run(input, TextWriter.Null, CancellationToken.None).Counts.FirstDifference(request.Counts!));
        }

        static string Sibling(string path, string suffix) =>
            Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + suffix + Path.GetExtension(path));
    }
}
