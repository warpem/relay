using System.Globalization;
using System.Text.Json;
using Refund.Tests.Jobs;
using Refund.Utils;
using static Refund.Tests.Jobs.Pca3DClosureTestData;

namespace Refund.Tests.Utils;

/// <summary>
/// The symmetry arithmetic of pca3d exports against closure-vectors.json, which the browser's pca3d-layout.js and
/// symmetry-rotate.js are tested against too: Beam's group tables, the RELION Euler port and re-posing, exact and
/// trilinear map rotation, relabelling, site sums, sign characters and canonical gates.
/// </summary>
public class Pca3DSymmetryTests
{
    private static JsonElement Group(string name) => Vectors.GetProperty("groups").GetProperty(name);

    public static TheoryData<string> GroupNames() =>
        new(Vectors.GetProperty("groups").EnumerateObject().Select(p => p.Name));

    [Theory]
    [MemberData(nameof(GroupNames))]
    public void GroupTablesInversesAndExactnessAreBeams(string name)
    {
        var group = Group(name);
        var operators = Operators(name);
        var (table, inverse) = Pca3DSymmetry.GroupTable(operators);
        int G = operators.Length;
        Assert.Equal(group.GetProperty("sites").GetInt32(), G);
        Assert.Equal(group.GetProperty("table").EnumerateArray().SelectMany(row => Ints(row)).ToArray(), table);
        Assert.Equal(Ints(group.GetProperty("inverse")), inverse);
        Assert.Equal(group.GetProperty("exact").EnumerateArray().Select(e => e.GetBoolean()).ToArray(),
            operators.Select(Pca3DSymmetry.IsSignedPermutation).ToArray());
        var layout = Pca3DLatentLayout.FromOperators(operators, 2, group: name);
        Assert.Equal(G, layout.Sites);
        Assert.Equal(2 * G, layout.Dimension);
        Assert.Equal(2 * G + (G > 1 ? 2 : 0), layout.AxisCount);
        bool abelian = Enumerable.Range(0, G).All(a => Enumerable.Range(0, G).All(b => table[a * G + b] == table[b * G + a]));
        Assert.Equal(group.GetProperty("abelian").GetBoolean(), abelian);
    }

    [Fact]
    public void OperatorsThatAreNoGroupAreRefused()
    {
        var c4 = Operators("C4");
        Assert.Throws<InvalidDataException>(() => Pca3DSymmetry.GroupTable([c4[0], c4[1]]));
        Assert.Throws<InvalidDataException>(() => Pca3DSymmetry.GroupTable([c4[1], c4[0], c4[2], c4[3]]));
        Assert.Throws<InvalidDataException>(() => Pca3DSymmetry.GroupTable([c4[0], c4[1], c4[1], c4[3]]));
        Assert.Throws<InvalidDataException>(() => Pca3DLatentLayout.FromOperators([c4[0], c4[1]], 2));
    }

    [Fact]
    public void TheSevenReposeVectorsMatchBeamToANanodegreeAlsoAsWritten()
    {
        foreach (var vector in Vectors.GetProperty("reposeVectors").EnumerateArray())
        {
            var input = Doubles(vector.GetProperty("in"));
            var expected = Doubles(vector.GetProperty("out"));
            double[] h = vector.GetProperty("operator").EnumerateArray().SelectMany(row => Doubles(row)).ToArray();
            string group = vector.GetProperty("group").GetString()!;
            int w = vector.GetProperty("w").GetInt32();
            // The operator is the group's own, and its table column is the vector's.
            Assert.Equal(Operators(group)[w], h);
            var (table, _) = Pca3DSymmetry.GroupTable(Operators(group));
            int G = Operators(group).Length;
            Assert.Equal(Ints(vector.GetProperty("tableColumn")), Enumerable.Range(0, G).Select(g => table[g * G + w]).ToArray());

            var (rot, tilt, psi) = Pca3DSymmetry.Repose(input[0], input[1], input[2], h);
            double[] got = [rot, tilt, psi];
            for (int i = 0; i < 3; i++)
            {
                Assert.True(AngleDistance(got[i], expected[i]) < 1e-9, $"{group} w {w} angle {i}: {got[i]:R}, expected {expected[i]:R}");
                double written = double.Parse(Pca3DSymmetry.FormatAngle(got[i]), CultureInfo.InvariantCulture);
                Assert.True(AngleDistance(written, expected[i]) < 1e-9, $"{group} w {w} angle {i} as written: {written:R}");
                var utf8 = new byte[64];
                int length = Pca3DSymmetry.FormatAngle(got[i], utf8);
                Assert.Equal(Pca3DSymmetry.FormatAngle(got[i]), System.Text.Encoding.UTF8.GetString(utf8[..length]));
            }
            // Tilt stays in [0, 180].
            Assert.InRange(tilt, 0, 180);
        }
    }

    [Fact]
    public void AnglesAreWrittenWithoutExponentOrNegativeZero()
    {
        Assert.Equal("0", Pca3DSymmetry.FormatAngle(-1e-14));
        Assert.Equal("0", Pca3DSymmetry.FormatAngle(4.9e-13));
        Assert.Equal("0", Pca3DSymmetry.FormatAngle(-0.0));
        Assert.Equal("176.55532", Pca3DSymmetry.FormatAngle(176.55532000000002));
        Assert.Equal("-0.000000000001", Pca3DSymmetry.FormatAngle(-1e-12));
        Assert.DoesNotContain("E", Pca3DSymmetry.FormatAngle(1e-7), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EulerAnglesRoundTripTheirMatrices()
    {
        var random = new Random(31);
        for (int i = 0; i < 1000; i++)
        {
            double rot = random.NextDouble() * 360 - 180, tilt = random.NextDouble() * 180, psi = random.NextDouble() * 360 - 180;
            if (i % 50 == 0) tilt = 0;
            if (i % 50 == 1) tilt = 180;
            var M = Pca3DSymmetry.EulerToMatrix(rot, tilt, psi);
            var (r, t, p) = Pca3DSymmetry.MatrixToEuler(M);
            var again = Pca3DSymmetry.EulerToMatrix(r, t, p);
            for (int j = 0; j < 9; j++)
                Assert.True(Math.Abs(M[j] - again[j]) < 1e-12, $"pose {i} ({rot}, {tilt}, {psi}) entry {j}");
        }
    }

    // ---- Rotation kernels ----

    private static JsonElement Rotation => Vectors.GetProperty("rotation");
    private static double[] Box6 => Doubles(Rotation.GetProperty("box6"));

    private static float[][] Slices(double[] flat, int n) =>
        Enumerable.Range(0, n).Select(z => flat.Skip(z * n * n).Take(n * n).Select(v => (float)v).ToArray()).ToArray();

    [Fact]
    public void ExactRotationsGatherBeamsVoxelsBitForBit()
    {
        double[] box = Box6;
        Assert.Equal(216, box.Distinct().Count());
        foreach (var entry in Rotation.GetProperty("exact").EnumerateArray())
        {
            var h = Operators(entry.GetProperty("group").GetString()!)[entry.GetProperty("w").GetInt32()];
            var source = Ints(entry.GetProperty("source"));
            var plan = Pca3DSymmetry.PrepareRotation(h, 6);
            Assert.True(plan.Exact);
            var output = new double[216];
            Pca3DSymmetry.GatherAdd(output, box, plan, 1.0);
            Assert.Equal(source.Select(i => box[i]).ToArray(), output);
            // The float slices Warp reads give the same voxels.
            var slices = Enumerable.Range(0, 6).Select(_ => new float[36]).ToArray();
            Pca3DSymmetry.GatherAdd(slices, Slices(box, 6), plan, 1.0);
            Assert.Equal(source.Select(i => (float)box[i]).ToArray(), slices.SelectMany(s => s).ToArray());
        }
    }

    [Fact]
    public void RotationsComposeAsTheGroupTableSays()
    {
        double[] box = Box6;
        var composition = Rotation.GetProperty("composition");
        var ops = Operators(composition.GetProperty("group").GetString()!);
        int g = composition.GetProperty("g").GetInt32(), w = composition.GetProperty("w").GetInt32();
        var once = new double[216];
        Pca3DSymmetry.GatherAdd(once, box, Pca3DSymmetry.PrepareRotation(ops[g], 6), 1.0);
        var twice = new double[216];
        Pca3DSymmetry.GatherAdd(twice, once, Pca3DSymmetry.PrepareRotation(ops[w], 6), 1.0);
        Assert.Equal(Ints(composition.GetProperty("source")).Select(i => box[i]).ToArray(), twice);

        // h_w·(h_g·V) = (h_g h_w)·V for every D4 pair and 20 O pairs; the forward order fails on non-abelian groups.
        foreach (var (name, pairs) in new[] { ("D4", 64), ("O", 20) })
        {
            var operators = Operators(name);
            var (table, _) = Pca3DSymmetry.GroupTable(operators);
            int G = operators.Length;
            var random = new Random(G);
            for (int pair = 0; pair < pairs; pair++)
            {
                int a = name == "D4" ? pair / G : random.Next(G), b = name == "D4" ? pair % G : random.Next(G);
                var first = new double[216];
                Pca3DSymmetry.GatherAdd(first, box, Pca3DSymmetry.PrepareRotation(operators[a], 6), 1.0);
                var second = new double[216];
                Pca3DSymmetry.GatherAdd(second, first, Pca3DSymmetry.PrepareRotation(operators[b], 6), 1.0);
                var direct = new double[216];
                Pca3DSymmetry.GatherAdd(direct, box, Pca3DSymmetry.PrepareRotation(operators[table[a * G + b]], 6), 1.0);
                Assert.Equal(direct, second);
            }
        }
    }

    [Fact]
    public void TrilinearRotationsReadZeroOutsideTheBox()
    {
        double[] box = Box6;
        foreach (var entry in Rotation.GetProperty("trilinear").EnumerateArray())
        {
            string group = entry.GetProperty("group").GetString()!;
            var operators = Operators(group);
            // D3 is mixed: some of its operators are exact.
            Assert.Equal(Ints(entry.GetProperty("exactOperators")),
                Enumerable.Range(0, operators.Length).Where(g => Pca3DSymmetry.IsSignedPermutation(operators[g])).ToArray());
            var plan = Pca3DSymmetry.PrepareRotation(operators[entry.GetProperty("w").GetInt32()], 6);
            Assert.False(plan.Exact);
            var output = new double[216];
            Pca3DSymmetry.GatherAdd(output, box, plan, 1.0);
            var expected = Doubles(entry.GetProperty("rotated"));
            for (int i = 0; i < 216; i++)
                Assert.True(Math.Abs(expected[i] - output[i]) <= 1e-9, $"{group} voxel {i}: {output[i]:R}, expected {expected[i]:R}");
            var slices = Enumerable.Range(0, 6).Select(_ => new float[36]).ToArray();
            Pca3DSymmetry.GatherAdd(slices, Slices(box, 6), plan, 1.0);
            var flat = slices.SelectMany(s => s).ToArray();
            for (int i = 0; i < 216; i++)
                Assert.True(Math.Abs(expected[i] - flat[i]) <= 1e-5, $"{group} float voxel {i}");
        }

        var constant = Rotation.GetProperty("trilinearConstant");
        int n = constant.GetProperty("box").GetInt32();
        var h = Operators(constant.GetProperty("group").GetString()!)[constant.GetProperty("w").GetInt32()];
        var rotated = new double[n * n * n];
        Pca3DSymmetry.GatherAdd(rotated, Enumerable.Repeat(1.0, n * n * n).ToArray(), Pca3DSymmetry.PrepareRotation(h, n), 1.0);
        Assert.Equal(constant.GetProperty("corner").GetDouble(), rotated[0], 12);
        int c = n / 2;
        Assert.Equal(constant.GetProperty("centre").GetDouble(), rotated[(c * n + c) * n + c], 12);
        Assert.Equal(constant.GetProperty("zeroVoxels").GetInt32(), rotated.Count(v => Math.Abs(v) < 1e-12));
        Assert.Equal(constant.GetProperty("oneVoxels").GetInt32(), rotated.Count(v => Math.Abs(v - 1) < 1e-12));
    }

    /// <summary>S(z) = m + Σ_g h_g·(Σ_k z[g·K + k] V_k) in double precision.</summary>
    private static double[] Structure(double[] mean, double[][] components, double[][] operators, IReadOnlyList<double> z, int n)
    {
        int K = components.Length;
        var output = (double[])mean.Clone();
        for (int g = 0; g < operators.Length; g++)
        {
            var w = new double[mean.Length];
            bool any = false;
            for (int k = 0; k < K; k++)
                if (z[g * K + k] != 0)
                {
                    any = true;
                    for (int i = 0; i < w.Length; i++)
                        w[i] += z[g * K + k] * components[k][i];
                }
            if (any)
                Pca3DSymmetry.GatherAdd(output, w, Pca3DSymmetry.PrepareRotation(operators[g], n), 1.0);
        }
        return output;
    }

    [Fact]
    public void TheStructureAtALatentAndItsRelabellings()
    {
        var structure = Rotation.GetProperty("structure");
        string group = structure.GetProperty("group").GetString()!;
        var operators = Operators(group);
        var mean = Doubles(structure.GetProperty("mean"));
        var components = structure.GetProperty("components").EnumerateArray().Select(Doubles).ToArray();
        var z = Doubles(structure.GetProperty("z"));
        var expected = Doubles(structure.GetProperty("S"));
        var S = Structure(mean, components, operators, z, 6);
        for (int i = 0; i < 216; i++)
            Assert.True(Math.Abs(expected[i] - S[i]) <= 1e-12, $"voxel {i}");

        // h_w·S(z[p_w]) = S(z) for every w: relabelling re-poses the structure, nothing else.
        var layout = Pca3DLatentLayout.FromOperators(operators, components.Length);
        for (int w = 0; w < layout.Sites; w++)
        {
            var p = layout.RelabelIndex(w);
            var relabelled = Structure(mean, components, operators, p.Select(j => z[j]).ToArray(), 6);
            var back = new double[216];
            Pca3DSymmetry.GatherAdd(back, relabelled, Pca3DSymmetry.PrepareRotation(operators[w], 6), 1.0);
            // The mean is symmetric: h_w·m = m.
            for (int i = 0; i < 216; i++)
                Assert.True(Math.Abs(back[i] - S[i]) <= 1e-12, $"w {w} voxel {i}");
        }
    }

    // ---- Relabelling ----

    [Theory]
    [InlineData("D4")]
    [InlineData("O")]
    public void RelabellingTablesComposeOnTheRightSide(string name)
    {
        var relabel = Vectors.GetProperty("relabel").GetProperty(name);
        int K = relabel.GetProperty("generators").GetInt32();
        var layout = Pca3DLatentLayout.FromOperators(Operators(name), K);
        var p = relabel.GetProperty("p").EnumerateArray().Select(Ints).ToArray();
        for (int w = 0; w < layout.Sites; w++)
            Assert.Equal(p[w], layout.RelabelIndex(w));
        var z = Doubles(relabel.GetProperty("z"));
        foreach (var triple in relabel.GetProperty("composition").EnumerateArray().Select(Ints))
        {
            int v = triple[0], w = triple[1], vw = triple[2];
            Assert.Equal(layout.Table[w * layout.Sites + v], vw);
            var zv = p[v].Select(j => z[j]).ToArray();
            Assert.Equal(p[vw].Select(j => z[j]), p[w].Select(j => zv[j]));
        }
        // The left-sided variant (table[w][g]) gives another table on a non-abelian group.
        var wrong = relabel.GetProperty("wrongSide");
        Assert.NotEqual(Ints(wrong.GetProperty("p")), layout.RelabelIndex(wrong.GetProperty("w").GetInt32()));
    }

    // ---- Site sums ----

    [Fact]
    public void SiteSumsFollowTheFloatRule()
    {
        foreach (var group in Vectors.GetProperty("siteSums").GetProperty("groups").EnumerateArray())
        {
            var layout = Pca3DLatentLayout.FromOperators(Operators(group.GetProperty("group").GetString()!), group.GetProperty("generators").GetInt32());
            foreach (var kase in group.GetProperty("cases").EnumerateArray())
            {
                var row = Doubles(kase.GetProperty("row"));
                double u = layout.SiteSum(row, 0);
                Assert.Equal(kase.GetProperty("u0").GetDouble(), u);
                Assert.NotEqual(kase.GetProperty("float32Accumulation").GetDouble(), u);
            }
        }
    }

    [Fact]
    public void SignedSiteSumsUseTheCharacterOfTheClosureStatistics()
    {
        foreach (var group in Vectors.GetProperty("signedSiteSums").GetProperty("groups").EnumerateArray())
        {
            string name = group.GetProperty("group").GetString()!;
            int K = group.GetProperty("generators").GetInt32();
            var operators = Operators(name);
            var (table, _) = Pca3DSymmetry.GroupTable(operators);
            int G = operators.Length;
            var closure = group.GetProperty("closure").EnumerateArray().ToArray();
            int[] rank = closure.Select(c => c.GetProperty("rank").GetInt32()).ToArray();
            double?[] gram = closure.SelectMany(c => c.GetProperty("gram").EnumerateArray().Select(v => (double?)v.GetDouble())).ToArray();
            var (characters, status) = Pca3DSymmetry.ClosureCharacters(table, G, K, rank, gram);
            Assert.Equal(Ints(group.GetProperty("characters")), characters.Select(c => (int)c));
            Assert.All(status, s => Assert.Equal("signed", s));
            var layout = Pca3DLatentLayout.FromOperators(operators, K, "closure", characters.Select(c => (int)c).ToArray(), name, status);
            Assert.True(layout.IsSigned(0));
            Assert.Equal("Σ±PC1", layout.AxisLabel(layout.Dimension));
            foreach (var kase in group.GetProperty("cases").EnumerateArray())
            {
                var row = Doubles(kase.GetProperty("row"));
                Assert.Equal(kase.GetProperty("u0").GetDouble(), layout.SiteSum(row, 0));
                Assert.NotEqual(kase.GetProperty("float32Accumulation").GetDouble(), layout.SiteSum(row, 0));
            }
        }
    }

    // ---- Sign characters ----

    [Fact]
    public void TheSignRuleMatchesEveryCase()
    {
        int tested = 0;
        foreach (var kase in Vectors.GetProperty("characters").GetProperty("cases").EnumerateArray())
        {
            string name = kase.GetProperty("group").GetString()!;
            var operators = Operators(name);
            var (table, _) = Pca3DSymmetry.GroupTable(operators);
            var closure = kase.GetProperty("closure");
            int? rank = closure.GetProperty("rank").ValueKind == JsonValueKind.Number ? closure.GetProperty("rank").GetInt32() : null;
            double?[]? gram = closure.GetProperty("gram").ValueKind == JsonValueKind.Array
                ? closure.GetProperty("gram").EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null).ToArray()
                : null;
            var (chi, status) = Pca3DSymmetry.ClosureCharacter(table, operators.Length, rank, gram);
            string note = kase.GetProperty("note").GetString()!;
            Assert.True(Ints(kase.GetProperty("characters")).SequenceEqual(chi.Select(c => (int)c)), $"{name}: {note}");
            Assert.True(kase.GetProperty("status").GetString() == status, $"{name}: {note}: {status}");
            // As the K·G arrays BeamPca3D keeps (a gram of another length is stored as unknown).
            int G = operators.Length;
            double?[] stored = gram != null && gram.Length == G ? gram : new double?[G];
            var (characters, statuses) = Pca3DSymmetry.ClosureCharacters(table, G, 1, [rank ?? -1], stored);
            Assert.Equal(chi, characters);
            Assert.Equal(status, statuses[0]);
            tested++;
        }
        Assert.True(tested >= 30);
    }

    [Theory]
    [InlineData("d4")]
    [InlineData("c2")]
    public void TheFixturesCharactersComeFromTheirSummaries(string name)
    {
        var fixture = Fixture(name);
        string summaryPath = Path.Combine(Folder(name), Refund.JobResources.Pca3DModel.SummaryName);
        using var document = JsonDocument.Parse(File.ReadAllText(summaryPath));
        var components = document.RootElement.GetProperty("components").EnumerateArray().ToArray();
        var operators = Operators(fixture.GetProperty("group").GetString()!);
        var (table, _) = Pca3DSymmetry.GroupTable(operators);
        int G = operators.Length, K = fixture.GetProperty("generators").GetInt32();
        var (characters, status) = Pca3DSymmetry.ClosureCharacters(table, G, K,
            components.Select(c => c.GetProperty("closure_rank").GetInt32()).ToArray(),
            components.SelectMany(c => c.GetProperty("closure_gram").EnumerateArray().Select(v => (double?)v.GetDouble())).ToArray());
        Assert.Equal(Ints(fixture.GetProperty("characters")), characters.Select(c => (int)c));
        Assert.Equal(fixture.GetProperty("characterStatus").EnumerateArray().Select(s => s.GetString()), status);
    }

    // ---- Axes and canonical gates ----

    [Fact]
    public void AxesAreLabelledAsTheExplorerLabelsThem()
    {
        var d4 = Layout(Fixture("d4"));
        Assert.Equal(18, d4.AxisCount);
        Assert.Equal("s1PC1", d4.AxisLabel(0));
        Assert.Equal("s8PC2", d4.AxisLabel(15));
        Assert.Equal("ΣPC1", d4.AxisLabel(16));
        Assert.Equal("Σ±PC2", d4.AxisLabel(17));
        Assert.False(d4.IsSigned(0));
        Assert.True(d4.IsSigned(1));
        Assert.Equal(-1, d4.AxisSign(17, 2));
        Assert.Equal(1, d4.AxisSign(16, 2));
        Assert.Equal(1, d4.AxisSign(3, 2));
        Assert.Equal(-1, d4.AxisColumn(17, 0));
        Assert.Equal(new[] { 1, 2, 4, 7 }, d4.CharacterSites(1).Plus);
        Assert.Equal("1–4, 7, 9", Pca3DSymmetry.SiteList([1, 2, 3, 4, 7, 9]));
        Assert.Equal("1, 2, 4, 7", Pca3DSymmetry.SiteList(d4.CharacterSites(1).Plus));
        Assert.Equal("D4: 8 sites × 2 components; PC2 signed (+ at sites 1, 2, 4, 7)", d4.Describe());
        Assert.Equal("PC3", Pca3DLatentLayout.Single(4).AxisLabel(2));
        Assert.Equal("C2: 2 sites × 2 components", Layout(Fixture("c2")).Describe());
        // sym(z) is the group average.
        var c2 = Layout(Fixture("c2"));
        Assert.Equal(new[] { 2.0, 0.5, 2.0, 0.5 }, c2.Symmetrize(new double[] { 1, 0, 3, 1 }));
    }

    [Theory]
    [InlineData("d4")]
    [InlineData("c2")]
    public void NonCanonicalGatesBecomeTheirCanonicalForms(string name)
    {
        var fixture = Fixture(name);
        var layout = Layout(fixture);
        int mirroredCases = 0;
        foreach (var entry in fixture.GetProperty("canonicalization").EnumerateArray())
        {
            var gate = GateOf(entry.GetProperty("gate"));
            var expected = GateOf(entry.GetProperty("canonical"));
            Assert.False(layout.IsCanonical(gate));
            var (canonical, map, mirrored) = layout.Canonicalize(gate);
            Assert.Equal(expected, canonical);
            Assert.True(layout.IsCanonical(canonical));
            Assert.Equal(Ints(entry.GetProperty("relabelling")), map);
            Assert.Equal(entry.GetProperty("mirrored").EnumerateArray().Select(m => m.GetString()), mirrored);
            if (mirrored.Length > 0) mirroredCases++;
            // A canonical gate is its own canonical form.
            Assert.Equal(canonical, layout.Canonicalize(canonical).Gate);
        }
        Assert.Equal(name == "d4" ? 2 : 0, mirroredCases);
    }

    private static Pca3DGate GateOf(JsonElement gate) => JsonSerializer.Deserialize<Pca3DGate>(gate.GetRawText())!;

    [Theory]
    [InlineData("C1", 1)]
    [InlineData("c2", 2)]
    [InlineData("C7", 7)]
    [InlineData("D4", 8)]
    [InlineData("D11", 22)]
    [InlineData("T", 12)]
    [InlineData("O", 24)]
    [InlineData("I", 60)]
    [InlineData("I3", 60)]
    [InlineData("I5", null)]
    [InlineData("C0", null)]
    [InlineData("Oh", null)]
    [InlineData("", null)]
    public void GroupOrdersFromSymmetryNames(string name, int? order) => Assert.Equal(order, Pca3DSymmetry.GroupOrder(name));
}
