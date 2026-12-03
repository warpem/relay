using System.Text.Json;
using Refund.Utils;

namespace Refund.Tests.Jobs;

/// <summary>
/// The round-3 test data in TestData/pca3d: closure-vectors.json (Beam's groups, re-pose vectors, rotations, sign
/// characters), closure-gates-golden.json (membership, rows, counts, means and exports of the closure fixtures) and the
/// fixtures closure/d4 and closure/c2, all written by make_closure_fixtures.py.
/// </summary>
internal static class Pca3DClosureTestData
{
    private static readonly Lazy<JsonElement> VectorsDocument = new(() => Load("closure-vectors.json"));
    private static readonly Lazy<JsonElement> GoldenDocument = new(() => Load("closure-gates-golden.json"));

    private static JsonElement Load(string name) =>
        JsonDocument.Parse(File.ReadAllText(Pca3DTestData.Path(name))).RootElement.Clone();

    public static JsonElement Vectors => VectorsDocument.Value;
    public static JsonElement Golden => GoldenDocument.Value;

    /// <summary>A golden fixture entry ("d4" or "c2").</summary>
    public static JsonElement Fixture(string name) =>
        Golden.GetProperty("fixtures").EnumerateArray().Single(f => f.GetProperty("name").GetString() == name);

    public static string[] FixtureNames => Golden.GetProperty("fixtures").EnumerateArray().Select(f => f.GetProperty("name").GetString()!).ToArray();

    /// <summary>A group's operators, 9 values each.</summary>
    public static double[][] Operators(string group) =>
        Vectors.GetProperty("groups").GetProperty(group).GetProperty("operators").EnumerateArray()
            .Select(h => h.EnumerateArray().SelectMany(row => row.EnumerateArray().Select(v => v.GetDouble())).ToArray()).ToArray();

    public static int[] Ints(JsonElement array) => array.EnumerateArray().Select(e => e.GetInt32()).ToArray();
    public static double[] Doubles(JsonElement array) => array.EnumerateArray().Select(Pca3DTestData.Number).ToArray();

    /// <summary>The layout of a golden fixture, with the fixture's characters.</summary>
    public static Pca3DLatentLayout Layout(JsonElement fixture) =>
        Pca3DLatentLayout.FromOperators(Operators(fixture.GetProperty("group").GetString()!), fixture.GetProperty("generators").GetInt32(),
            "closure", Ints(fixture.GetProperty("characters")), fixture.GetProperty("group").GetString(),
            fixture.GetProperty("characterStatus").EnumerateArray().Select(s => s.GetString()!).ToArray());

    /// <summary>The folder of a committed closure fixture.</summary>
    public static string Folder(string name) => Pca3DTestData.Path("closure", name);

    /// <summary>A fixture embedding's rows, as the export reads them.</summary>
    public sealed record Rows(double[][] Latents, bool[] Valid, int[] Half, double[] Amplitude);

    public static Rows ReadRows(string name)
    {
        using var reader = Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect.Pca3DEmbeddingReader.Open(
            Path.Combine(Folder(name), Refund.JobResources.Pca3DModel.EmbeddingName));
        var latents = new List<double[]>();
        var valid = new List<bool>();
        var half = new List<int>();
        var amplitude = new List<double>();
        while (reader.Next())
        {
            latents.Add(reader.Latents.ToArray());
            valid.Add(reader.Valid);
            half.Add(reader.Half);
            amplitude.Add(reader.Amplitude);
        }
        return new Rows(latents.ToArray(), valid.ToArray(), half.ToArray(), amplitude.ToArray());
    }

    /// <summary>A selection of the golden, with gate ids Relay's request limits accept (letters, digits, '-', '_').</summary>
    public static Pca3DSelection Selection(JsonElement selection, bool requestIds = false)
    {
        var parsed = Pca3DSelection.FromJson(selection.GetRawText());
        if (!requestIds) return parsed;
        return parsed with
        {
            Gates = parsed.Gates.Select((gate, g) => gate with { Id = $"g{g + 1:D8}" }).ToArray()
        };
    }

    /// <summary>The degrees between two angles modulo 360.</summary>
    public static double AngleDistance(double a, double b)
    {
        double d = ((a - b) % 360 + 360) % 360;
        return Math.Min(d, 360 - d);
    }
}
