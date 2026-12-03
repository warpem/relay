using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;
using Refund.Tests.Jobs;
using Refund.Utils;

namespace Refund.Tests.Utils;

/// <summary>
/// Pca3DGates must select exactly the rows the browser counts. The golden fixture is shared
/// with tests/Relay.FluentMigration/pca3d-gates.test.mjs; make_gates_golden.py next to it
/// regenerates it from an independent reference.
/// </summary>
public class Pca3DGatesTests
{
    private static readonly Lazy<Golden> Fixture = new(Golden.Load);

    public static TheoryData<string> CaseNames() => new(Fixture.Value.Cases.Keys);

    public static TheoryData<string> InvalidNames() => new(Fixture.Value.Invalid.Keys);

    [Fact]
    public void FixtureCoversTheRules()
    {
        var golden = Fixture.Value;
        Assert.True(golden.RowCount > 1000);
        Assert.True(golden.Cases.Count >= 10);
        Assert.Contains(golden.Copy, c => c > 0);
        Assert.Contains(golden.Valid, v => !v);
        Assert.Contains(golden.Latents, row => row.Any(double.IsNaN));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void GoldenCaseClassesAndCounts(string name)
    {
        var golden = Fixture.Value;
        var kase = golden.Cases[name];
        var evaluator = Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText()).Compile(golden.ComponentCount);
        int[] expected = kase.GetProperty("classes").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        Assert.Equal(golden.RowCount, expected.Length);

        var counts = new Pca3DSelectionCounts(evaluator.GateCount);
        var raw = new long[evaluator.GateCount];
        var mismatches = new List<string>();
        for (int i = 0; i < golden.RowCount; i++)
        {
            ReadOnlySpan<double> row = golden.Latents[i];
            int cls = evaluator.Evaluate(row, golden.Amplitude[i], golden.Half[i], golden.Valid[i], golden.Copy[i]);
            if (cls != expected[i] && mismatches.Count < 10)
                mismatches.Add($"row {i}: class {cls}, expected {expected[i]}");

            bool eligible = evaluator.IsEligible(golden.Amplitude[i], golden.Half[i], golden.Valid[i], golden.Copy[i]);
            Assert.Equal(cls, eligible ? evaluator.ClassOf(row) : 0);
            counts.Add(eligible, cls, golden.Half[i]);
            if (eligible)
                for (int g = 0; g < evaluator.GateCount; g++)
                    if (evaluator.Contains(g, row))
                        raw[g]++;
        }
        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));

        var c = kase.GetProperty("counts");
        Assert.Equal(c.GetProperty("rows").GetInt64(), counts.Rows);
        Assert.Equal(c.GetProperty("eligible").GetInt64(), counts.Eligible);
        Assert.Equal(c.GetProperty("union").GetInt64(), counts.Union);
        Assert.Equal(c.GetProperty("complement").GetInt64(), counts.Complement);
        Assert.Equal(Longs(c.GetProperty("perGate")), counts.PerGate);
        Assert.Equal(Longs(c.GetProperty("unionByHalf")), counts.UnionByHalf);
        Assert.Equal(Longs(c.GetProperty("complementByHalf")), counts.ComplementByHalf);
        Assert.Equal(c.GetProperty("perGateByHalf").EnumerateArray().SelectMany(Longs).ToArray(), counts.PerGateByHalf.SelectMany(h => h).ToArray());
        Assert.Equal(Longs(c.GetProperty("rawPerGate")), raw);
    }

    [Fact]
    public void CountsSerializeWithTheBrowserNames()
    {
        // The round-3 names (closure-gates-golden.json), which add the particle counts to the round-2 ones.
        var expected = Pca3DClosureTestData.Fixture("d4").GetProperty("cases").GetProperty("mix").GetProperty("modes")
            .GetProperty("repose").GetProperty("counts").EnumerateObject().Select(p => p.Name).ToArray();
        var actual = JsonNode.Parse(JsonSerializer.Serialize(new Pca3DSelectionCounts(2)))!.AsObject().Select(p => p.Key).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        var r2 = Fixture.Value.Cases.Values.First().GetProperty("counts").EnumerateObject().Select(p => p.Name).Where(n => n != "rawPerGate");
        Assert.Empty(r2.Except(actual));
        // The shown counts carry the same names, the particle counts only when they are known.
        var shown = JsonNode.Parse(JsonSerializer.Serialize(Pca3DShownCounts.From(new Pca3DSelectionCounts(2))))!.AsObject().Select(p => p.Key);
        Assert.Equal(expected.Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));
        var r2Shown = JsonSerializer.Deserialize<Pca3DShownCounts>(Fixture.Value.Cases.Values.First().GetProperty("counts").GetRawText())!;
        Assert.False(r2Shown.HasParticleCounts);
        Assert.DoesNotContain("unionParticles", JsonSerializer.Serialize(r2Shown));
    }

    // ---- Round 3: membership over site relabellings (closure-gates-golden.json) ----

    public static TheoryData<string, string> ClosureCases()
    {
        var data = new TheoryData<string, string>();
        foreach (string fixture in Pca3DClosureTestData.FixtureNames)
            foreach (var kase in Pca3DClosureTestData.Fixture(fixture).GetProperty("cases").EnumerateObject())
                data.Add(fixture, kase.Name);
        return data;
    }

    private static readonly Dictionary<string, Pca3DClosureTestData.Rows> ClosureRows = new();

    private static Pca3DClosureTestData.Rows RowsOf(string fixture)
    {
        lock (ClosureRows)
        {
            if (!ClosureRows.TryGetValue(fixture, out var rows))
                ClosureRows[fixture] = rows = Pca3DClosureTestData.ReadRows(fixture);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(ClosureCases))]
    public void ClosureGoldenClassesRowsCountsAndMeans(string fixtureName, string caseName)
    {
        var fixture = Pca3DClosureTestData.Fixture(fixtureName);
        var kase = fixture.GetProperty("cases").GetProperty(caseName);
        var layout = Pca3DClosureTestData.Layout(fixture);
        var rows = RowsOf(fixtureName);
        Assert.Equal(fixture.GetProperty("particles").GetInt32(), rows.Latents.Length);
        var evaluator = Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText()).Compile(layout);
        Assert.Equal(kase.GetProperty("invariantGates").EnumerateArray().Select(e => e.GetBoolean()), evaluator.Invariant);

        int G = layout.Sites, n = rows.Latents.Length, gates = evaluator.GateCount;
        var eligible = Pca3DClosureTestData.Ints(kase.GetProperty("eligible"));
        var expectedClasses = kase.GetProperty("classes").EnumerateArray().Select(Pca3DClosureTestData.Ints).ToArray();
        var classes = new byte[n][];
        var mismatches = new List<string>();
        for (int i = 0; i < n; i++)
        {
            classes[i] = new byte[G];
            bool ok = evaluator.IsEligible(rows.Amplitude[i], rows.Half[i], rows.Valid[i]);
            Assert.True((eligible[i] == 1) == ok, $"particle {i} eligibility");
            if (ok) evaluator.Classify(rows.Latents[i], classes[i]);
            if (!classes[i].Select(c => (int)c).SequenceEqual(expectedClasses[i]) && mismatches.Count < 10)
                mismatches.Add($"particle {i}: [{string.Join(", ", classes[i])}], expected [{string.Join(", ", expectedClasses[i])}]");
        }
        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));
        var complement = Enumerable.Range(0, n).Where(i => eligible[i] == 1 && classes[i].All(c => c == 0)).ToArray();
        Assert.Equal(Pca3DClosureTestData.Ints(kase.GetProperty("complementParticles")), complement);

        foreach (var poses in new[] { Pca3DPoses.Repose, Pca3DPoses.Original })
        {
            var mode = kase.GetProperty("modes").GetProperty(poses == Pca3DPoses.Repose ? "repose" : "original");
            var counts = new Pca3DSelectionCounts(gates);
            var means = new Pca3DGateMeans(layout, gates, poses);
            var written = new List<int[]>();
            var planned = new (int W, int Gate)[G];
            for (int i = 0; i < n; i++)
            {
                int count = eligible[i] == 1 ? Pca3DSelectionEvaluator.PlanRows(classes[i], evaluator.Invariant.ToArray(), poses, planned) : 0;
                counts.Add(eligible[i] == 1, rows.Half[i], planned.AsSpan(0, count));
                means.Add(rows.Latents[i], planned.AsSpan(0, count));
                written.AddRange(planned.Take(count).Select(r => new[] { i, r.W, r.Gate }));
            }
            var expectedRows = mode.GetProperty("rows").EnumerateArray().Select(Pca3DClosureTestData.Ints).ToArray();
            Assert.Equal(expectedRows.Length, written.Count);
            for (int r = 0; r < written.Count; r++)
                Assert.True(expectedRows[r].SequenceEqual(written[r]), $"{poses} row {r}: [{string.Join(", ", written[r])}], expected [{string.Join(", ", expectedRows[r])}]");
            Assert.Equal(mode.GetProperty("reposedRows").GetInt32(), written.Count(r => r[1] > 0));

            var expectedCounts = JsonSerializer.Deserialize<Pca3DShownCounts>(mode.GetProperty("counts").GetRawText())!;
            var shown = Pca3DShownCounts.From(counts);
            Assert.True(shown.FirstDifference(expectedCounts) == null, $"{poses}: {shown.FirstDifference(expectedCounts)}");
            Assert.Equal(expectedCounts, shown);

            var gateMeans = means.Means(counts.PerGate);
            var references = means.References(gateMeans);
            var expectedMeans = mode.GetProperty("gateMeans").EnumerateArray().ToArray();
            var expectedReferences = mode.GetProperty("referenceLatents").EnumerateArray().ToArray();
            for (int g = 0; g < gates; g++)
            {
                if (expectedMeans[g].ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(gateMeans[g]);
                    Assert.Null(references[g]);
                    continue;
                }
                // Bit for bit, as the browser computes them.
                Assert.Equal(Pca3DClosureTestData.Doubles(expectedMeans[g]), gateMeans[g]);
                Assert.Equal(Pca3DClosureTestData.Doubles(expectedReferences[g]), references[g]);
            }
        }
    }

    [Fact]
    public void ClosureCasesCoverTheRules()
    {
        var d4 = Pca3DClosureTestData.Fixture("d4");
        var cases = d4.GetProperty("cases");
        // An invariant gate whose row goes to a re-posed relabelling, a signed-sum case, a gate without rows in one mode.
        Assert.True(cases.GetProperty("sum-after-site").GetProperty("modes").GetProperty("repose").GetProperty("reposedRows").GetInt32() > 0);
        Assert.Contains(cases.GetProperty("signed-sum").GetProperty("modes").GetProperty("original").GetProperty("gateMeans").EnumerateArray(),
            m => m.ValueKind == JsonValueKind.Null);
        Assert.Equal(new[] { "none", "signed" }, d4.GetProperty("characterStatus").EnumerateArray().Select(s => s.GetString()));
    }

    [Theory]
    [InlineData("d4")]
    [InlineData("c2")]
    public void TheEdgeGatesSeparateTheFloatRuleFromFloat32Accumulation(string fixtureName)
    {
        var fixture = Pca3DClosureTestData.Fixture(fixtureName);
        var layout = Pca3DClosureTestData.Layout(fixture);
        var rows = RowsOf(fixtureName);
        foreach (var edge in fixture.GetProperty("edgeGates").EnumerateObject())
        {
            int particle = edge.Value.GetProperty("particle").GetInt32(), k = edge.Value.GetProperty("generator").GetInt32();
            double u = layout.SiteSum(rows.Latents[particle], k);
            Assert.Equal(edge.Value.GetProperty("rule").GetDouble(), u);
            Assert.NotEqual(edge.Value.GetProperty("float32Accumulation").GetDouble(), u);
            Assert.Equal(edge.Value.GetProperty("character").GetString(), layout.CharacterStatus[k]);
            Assert.Equal(layout.CharacterStatus[k] == "signed", layout.IsSigned(k));
        }
    }

    [Theory]
    [InlineData("d4")]
    [InlineData("c2")]
    public void NonCanonicalGatesAndAxesBeyondTheLayoutAreRefused(string fixtureName)
    {
        var fixture = Pca3DClosureTestData.Fixture(fixtureName);
        var layout = Pca3DClosureTestData.Layout(fixture);
        foreach (var entry in fixture.GetProperty("canonicalization").EnumerateArray())
        {
            var gate = JsonSerializer.Deserialize<Pca3DGate>(entry.GetProperty("gate").GetRawText())!;
            var error = Assert.Throws<ArgumentException>(() => new Pca3DSelection { Gates = [gate] }.Compile(layout));
            Assert.Contains("Selection 1 reads site", error.Message);
            Assert.Contains("a selection must read site 1 first (or only sum axes)", error.Message);
            // Its canonical form compiles, and holds the same particles.
            var canonical = layout.Canonicalize(gate).Gate;
            var evaluator = new Pca3DSelection { Gates = [canonical] }.Compile(layout);
            var rows = RowsOf(fixtureName);
            var held = new List<int>();
            var classes = new byte[layout.Sites];
            for (int i = 0; i < rows.Latents.Length; i++)
            {
                if (!rows.Valid[i]) continue;
                evaluator.Classify(rows.Latents[i], classes);
                if (classes.Any(c => c > 0)) held.Add(i);
            }
            Assert.Equal(Pca3DClosureTestData.Ints(entry.GetProperty("particles")), held);
        }
        var slab = new Pca3DGate { Shape = Pca3DGateShape.Slab, AxisX = layout.AxisCount, Slab = new Pca3DSlab { Lo = 0, Hi = 1 } };
        Assert.Contains($"out of range for {layout.AxisCount} axes",
            Assert.Throws<ArgumentException>(() => new Pca3DSelection { Gates = [slab] }.Compile(layout)).Message);
        // One site: the round-2 behaviour, no canonical rule.
        Assert.Equal(1, new Pca3DSelection { Gates = [slab with { AxisX = 1 }] }.Compile(2).GateCount);
    }

    [Fact]
    public void TheTransposedTableGivesOtherClassesOnD4()
    {
        // Relabelling by table[w][g] instead of table[g][w]: the transposed operators have the transposed table.
        var fixture = Pca3DClosureTestData.Fixture("d4");
        Assert.True(fixture.GetProperty("wrongSideDiffers").GetBoolean());
        var layout = Pca3DClosureTestData.Layout(fixture);
        var transposed = Pca3DLatentLayout.FromOperators(
            layout.Operators.Select(h => new[] { h[0], h[3], h[6], h[1], h[4], h[7], h[2], h[5], h[8] }).ToArray(),
            layout.Generators, "closure", layout.Characters.ToArray().Select(c => (int)c).ToArray());
        var kase = fixture.GetProperty("cases").GetProperty("mix");
        var right = Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText()).Compile(layout);
        var wrong = Pca3DSelection.FromJson(kase.GetProperty("selection").GetRawText()).Compile(transposed);
        var rows = RowsOf("d4");
        int differing = 0;
        var a = new byte[8];
        var b = new byte[8];
        for (int i = 0; i < rows.Latents.Length; i++)
        {
            if (!right.IsEligible(rows.Amplitude[i], rows.Half[i], rows.Valid[i])) continue;
            right.Classify(rows.Latents[i], a);
            wrong.Classify(rows.Latents[i], b);
            if (!a.SequenceEqual(b)) differing++;
        }
        Assert.True(differing > 0);
    }

    [Fact]
    public void PlanRowsFollowThePoseModes()
    {
        Span<(int W, int Gate)> rows = stackalloc (int, int)[4];
        bool[] invariant = [false, true];
        // Repose: every owned relabelling, an invariant gate only once; original: the lowest class at w 0.
        Assert.Equal(3, Pca3DSelectionEvaluator.PlanRows([1, 2, 2, 1], invariant, Pca3DPoses.Repose, rows));
        Assert.Equal(new[] { (0, 1), (1, 2), (3, 1) }, rows[..3].ToArray());
        Assert.Equal(1, Pca3DSelectionEvaluator.PlanRows([0, 2, 2, 1], invariant, Pca3DPoses.Original, rows));
        Assert.Equal((0, 1), rows[0]);
        Assert.Equal(0, Pca3DSelectionEvaluator.PlanRows([0, 0, 0, 0], invariant, Pca3DPoses.Repose, rows));
        Assert.Equal(0, Pca3DSelectionEvaluator.PlanRows([0, 0, 0, 0], invariant, Pca3DPoses.Original, rows));
        // An invariant gate whose w 0 belongs to an earlier site gate writes its row at its first own relabelling.
        Assert.Equal(2, Pca3DSelectionEvaluator.PlanRows([1, 2, 2, 2], invariant, Pca3DPoses.Repose, rows));
        Assert.Equal(new[] { (0, 1), (1, 2) }, rows[..2].ToArray());

        var counts = new Pca3DSelectionCounts(2);
        counts.Add(true, 0, rows[..2]);
        counts.Add(true, 1, ReadOnlySpan<(int, int)>.Empty);
        counts.Add(false, 1, ReadOnlySpan<(int, int)>.Empty);
        Assert.Equal((3L, 2L, 2L, 1L, 1L), (counts.Rows, counts.Eligible, counts.Union, counts.UnionParticles, counts.Complement));
        Assert.Equal(new long[] { 1, 1 }, counts.PerGateParticles);
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public void InvalidSelectionIsRefused(string name)
    {
        var golden = Fixture.Value;
        string json = golden.Invalid[name].GetRawText();
        var error = Record.Exception(() => Pca3DSelection.FromJson(json).Compile(golden.ComponentCount));
        Assert.True(error is JsonException or ArgumentException, $"{name}: {error?.GetType().Name ?? "accepted"}");
    }

    [Fact]
    public void SelectionRoundTripsThroughRelayBaseAsTheBrowserModel()
    {
        var golden = Fixture.Value;
        var selection = Pca3DSelection.FromJson(golden.Cases["all"].GetProperty("selection").GetRawText());
        var host = new SelectionHost { Selection = selection };
        JsonNode stored = host.ToJson();

        var restored = new SelectionHost();
        restored.ReadFromJson(JsonNode.Parse(stored.ToJsonString())!);
        Assert.NotSame(selection, restored.Selection);
        Assert.Equal(selection, restored.Selection);
        Assert.Equal(selection.GetHashCode(), restored.Selection!.GetHashCode());

        // Stored as the browser sends it: camelCase names, shape strings, [x, y] points.
        var square = stored["Selection"]!["gates"]![0]!;
        Assert.Equal("polygon", (string?)square["shape"]);
        Assert.Equal(0, (int)square["axisX"]!);
        Assert.Equal(1, (int)square["axisY"]!);
        Assert.Equal(2.0, (double)square["points"]![1]![0]!);
        Assert.False(square.AsObject().ContainsKey("rect"));
        var slab = stored["Selection"]!["gates"]!.AsArray().First(g => (string?)g!["shape"] == "slab")!;
        Assert.False(slab.AsObject().ContainsKey("axisY"));
        Assert.Equal("union", (string?)stored["Selection"]!["combine"]);
        Assert.True((bool)stored["Selection"]!["filters"]!["validOnly"]!);

        Assert.Equal(selection, Pca3DSelection.FromJson(selection.ToJson()));
    }

    [Fact]
    public void AdoptStateSeesOnlyRealChanges()
    {
        string json = Fixture.Value.Cases["filters"].GetProperty("selection").GetRawText();
        var target = new SelectionHost { Selection = Pca3DSelection.FromJson(json) };
        var same = new SelectionHost { Selection = Pca3DSelection.FromJson(json) };
        Assert.False(target.AdoptState(same));

        var changed = new SelectionHost { Selection = same.Selection! with { Filters = new Pca3DFilters { Halves = [0] } } };
        Assert.True(target.AdoptState(changed));
        Assert.Equal(changed.Selection, target.Selection);
    }

    [Fact]
    public void LatentsAreRoundedToFloat32BeforeComparing()
    {
        var evaluator = Selection(
            new Pca3DGate { Shape = Pca3DGateShape.Rect, AxisX = 0, AxisY = 1, Rect = new Pca3DRect { X0 = 0.1, X1 = 0.30000001, Y0 = 0, Y1 = 1 } },
            new Pca3DGate { Shape = Pca3DGateShape.Slab, AxisX = 2, Slab = new Pca3DSlab { Lo = -0.25, Hi = 0.75 } }).Compile(3);
        Assert.True(evaluator.Contains(0, 0.1, 0.5));
        Assert.True(evaluator.Contains(0, 0.0999999999, 0.5));
        Assert.False(evaluator.Contains(0, 0.30000000999, 0.5));
        Assert.False(evaluator.Contains(0, 0.3, 1));
        Assert.True(evaluator.Contains(1, -0.25000001, double.NaN));
        Assert.False(evaluator.Contains(1, 0.75, 0));
    }

    [Fact]
    public void NonFiniteLatentsAreNeverMembers()
    {
        var gates = new[]
        {
            new Pca3DGate { Shape = Pca3DGateShape.Rect, AxisX = 0, AxisY = 1, Invert = true, Rect = new Pca3DRect { X0 = -1, X1 = 1, Y0 = -1, Y1 = 1 } },
            new Pca3DGate { Shape = Pca3DGateShape.Slab, AxisX = 0, Invert = true, Slab = new Pca3DSlab { Lo = -1, Hi = 1 } },
            new Pca3DGate { Shape = Pca3DGateShape.Polygon, AxisX = 0, AxisY = 1, Invert = true, Points = [new(0, 0), new(1, 0), new(0, 1)] },
        };
        var evaluator = Selection(gates).Compile(2);
        for (int g = 0; g < gates.Length; g++)
        {
            foreach (double v in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 3.5e38 })
            {
                Assert.False(evaluator.Contains(g, v, 0));
                if (gates[g].Shape != Pca3DGateShape.Slab)
                    Assert.False(evaluator.Contains(g, 0, v));
            }
            Assert.True(evaluator.Contains(g, 5, 5));
        }
    }

    [Fact]
    public void SymmetryCopiesAndInvalidRowsAreNeitherMembersNorComplement()
    {
        var evaluator = Selection(new Pca3DGate { Shape = Pca3DGateShape.Slab, AxisX = 0, Slab = new Pca3DSlab { Lo = 0, Hi = 1 } }).Compile(1);
        double[] row = [0.5];
        Assert.Equal(1, evaluator.Evaluate(row, 1, 0, valid: true, copy: 0));
        Assert.Equal(0, evaluator.Evaluate(row, 1, 0, valid: true, copy: 1));
        Assert.Equal(0, evaluator.Evaluate(row, 1, 0, valid: false, copy: 0));
        Assert.False(evaluator.IsEligible(1, 0, valid: true, copy: 1));
        Assert.Throws<ArgumentException>(() => evaluator.Evaluate(ReadOnlySpan<double>.Empty, 1, 0, true, 0));
    }

    [Fact]
    public void EdgeTableAndPrefilterNeverChangeAPolygonResult()
    {
        var random = new Random(12345);
        long checked_ = 0, members = 0;
        double[] scales = [1e-30, 1e-6, 1, 1e3, 1e28];
        for (int trial = 0; trial < 120; trial++)
        {
            int n = 3 + random.Next(254);
            double scale = scales[trial % scales.Length];
            double cx = (random.NextDouble() - 0.5) * scale, cy = (random.NextDouble() - 0.5) * scale;
            var points = new double[n][];
            for (int k = 0; k < n; k++)
            {
                if (trial % 3 == 0)
                {
                    points[k] = [cx + (random.NextDouble() - 0.5) * scale, cy + (random.NextDouble() - 0.5) * scale];
                }
                else
                {
                    double a = 2 * Math.PI * k / n, radius = scale * (0.2 + 0.3 * random.NextDouble());
                    points[k] = [cx + radius * Math.Cos(a), cy + radius * Math.Sin(a)];
                }
            }
            if (trial % 7 == 0) points[1][1] = points[0][1]; // a horizontal edge
            if (trial % 11 == 0) points[2] = [points[1][0], points[1][1]]; // a repeated vertex
            if (trial % 13 == 0) points[1][1] = points[0][1] + 1e-120 * scale; // disables the x prefilter

            var evaluator = Selection(new Pca3DGate
            {
                Shape = Pca3DGateShape.Polygon, AxisX = 0, AxisY = 1,
                Points = points.Select(p => new Pca3DPoint(p[0], p[1])).ToArray()
            }).Compile(2);
            double xMin = points.Min(p => p[0]), xMax = points.Max(p => p[0]);
            double yMin = points.Min(p => p[1]), yMax = points.Max(p => p[1]);

            void Probe(double x, double y)
            {
                double fx = (double)(float)x, fy = (double)(float)y;
                bool expected = double.IsFinite(fx) && double.IsFinite(fy) && Brute(points, fx, fy);
                Assert.True(expected == evaluator.Contains(0, fx, fy), $"trial {trial} point ({fx:R}, {fy:R})");
                checked_++;
                if (expected) members++;
            }

            for (int s = 0; s < 400; s++)
            {
                int k = random.Next(n);
                double[] pi = points[k], pj = points[(k + 1) % n];
                double t = random.NextDouble();
                Probe(pi[0] + t * (pj[0] - pi[0]), pi[1] + t * (pj[1] - pi[1]));
                Probe(pi[0], pi[1]);
                Probe(xMin + random.NextDouble() * (xMax - xMin), yMin + random.NextDouble() * (yMax - yMin));
                Probe(xMin - (xMax - xMin) * 1e-12 * random.NextDouble(), yMin + random.NextDouble() * (yMax - yMin));
                Probe(xMax + (xMax - xMin) * 1e-12 * random.NextDouble(), yMin + random.NextDouble() * (yMax - yMin));
                Probe(xMin + random.NextDouble() * (xMax - xMin), s % 2 == 1 ? yMin : yMax);
            }
        }
        Assert.True(checked_ > 250000 && members > 1000, $"{checked_} points checked, {members} inside");
    }

    [Fact]
    public void AZigzagPolygonKeepsASmallEdgeTableAndExactResults()
    {
        // 256 vertices alternating between the bottom and the top: every edge spans the whole y range, which would
        // list each of the 256 edges in all 256 buckets.
        var points = new double[256][];
        for (int k = 0; k < points.Length; k++)
            points[k] = [k * 0.5 + (k % 2 == 0 ? 0 : 0.25), k % 2 == 0 ? -3 : 7];
        var evaluator = Selection(new Pca3DGate
        {
            Shape = Pca3DGateShape.Polygon, AxisX = 0, AxisY = 1,
            Points = points.Select(p => new Pca3DPoint(p[0], p[1])).ToArray()
        }).Compile(2);
        Assert.InRange(evaluator.EdgeTableEntries(0), 256, 4096);

        var random = new Random(7);
        int members = 0;
        for (int s = 0; s < 20000; s++)
        {
            double x = (double)(float)(-1 + random.NextDouble() * 130), y = (double)(float)(-4 + random.NextDouble() * 12);
            bool expected = Brute(points, x, y);
            Assert.True(expected == evaluator.Contains(0, x, y), $"point ({x:R}, {y:R})");
            if (expected) members++;
        }
        Assert.InRange(members, 1000, 19000);
    }

    // Straightforward reference: every edge, no bucket, no prefilter.
    private static bool Brute(double[][] points, double x, double y)
    {
        bool inside = false;
        for (int k = 0; k < points.Length; k++)
        {
            double xi = points[k][0], yi = points[k][1];
            double xj = points[(k + 1) % points.Length][0], yj = points[(k + 1) % points.Length][1];
            if ((yi > y) != (yj > y) && x < xi + (y - yi) * (xj - xi) / (yj - yi))
                inside = !inside;
        }
        return inside;
    }

    private static Pca3DSelection Selection(params Pca3DGate[] gates) => new() { Gates = gates };

    private static long[] Longs(JsonElement array) => array.EnumerateArray().Select(e => e.GetInt64()).ToArray();

    public sealed class SelectionHost : RelayBase
    {
        [RelayProperty] public Pca3DSelection? Selection { get; set; }
    }

    private sealed class Golden
    {
        public required int ComponentCount { get; init; }
        public required double[][] Latents { get; init; }
        public required double[] Amplitude { get; init; }
        public required int[] Half { get; init; }
        public required bool[] Valid { get; init; }
        public required int[] Copy { get; init; }
        public required Dictionary<string, JsonElement> Cases { get; init; }
        public required Dictionary<string, JsonElement> Invalid { get; init; }

        public int RowCount => Latents.Length;

        public static Golden Load()
        {
            string[] relative = ["Refund.Tests", "TestData", "pca3d", "gates-golden.json"];
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine([directory.FullName, .. relative])))
                directory = directory.Parent;
            if (directory == null)
                throw new FileNotFoundException($"{Path.Combine(relative)} not found above {AppContext.BaseDirectory}");

            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine([directory.FullName, .. relative])));
            var root = document.RootElement;
            var rows = root.GetProperty("rows");
            return new Golden
            {
                ComponentCount = root.GetProperty("componentCount").GetInt32(),
                Latents = rows.GetProperty("latents").EnumerateArray().Select(r => r.EnumerateArray().Select(Number).ToArray()).ToArray(),
                Amplitude = rows.GetProperty("amplitude").EnumerateArray().Select(Number).ToArray(),
                Half = rows.GetProperty("half").EnumerateArray().Select(e => e.GetInt32()).ToArray(),
                Valid = rows.GetProperty("valid").EnumerateArray().Select(e => e.GetBoolean()).ToArray(),
                Copy = rows.GetProperty("copy").EnumerateArray().Select(e => e.GetInt32()).ToArray(),
                Cases = root.GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.Clone()),
                Invalid = root.GetProperty("invalid").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("selection").Clone()),
            };
        }

        // Non-finite numbers are written as strings.
        private static double Number(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Number => e.GetDouble(),
            JsonValueKind.String => e.GetString() switch
            {
                "NaN" => double.NaN,
                "Infinity" => double.PositiveInfinity,
                "-Infinity" => double.NegativeInfinity,
                var s => throw new InvalidDataException($"Unexpected number \"{s}\" in the gate fixture."),
            },
            _ => throw new InvalidDataException($"Unexpected {e.ValueKind} in the gate fixture."),
        };
    }
}
