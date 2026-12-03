#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Refund.Utils;

// Latent-space gates of a pca3d explorer selection, and their membership rules.
//
// The browser counts members with Refund/wwwroot/js/pca3d-gates.js; exports select rows with
// Pca3DSelectionEvaluator. Both implement the rules below exactly, and
// Refund.Tests/TestData/pca3d/gates-golden.json pins them (xUnit and node:test read it).
//
// - Latents and amplitudes are float64 values rounded to float32 ((double)(float)x) before
//   any comparison. Gate geometry stays float64. All arithmetic is float64, in the order
//   written, with no fused multiply-add.
// - A row is eligible when it is valid, is copy 0 (symmetry copies are never members and
//   never in the complement), satisfies amplitudeMin <= amplitude < amplitudeMax for the
//   bounds that are set, and its half (0-based, as in the npz) is listed in halves when set.
// - A gate contains nothing whose rounded coordinate on one of its axes is NaN or infinite,
//   inverted or not.
// - rect: x0 <= x < x1 && y0 <= y < y1, with each pair of bounds sorted.
// - slab: lo <= v < hi on axisX, bounds sorted.
// - polygon: even-odd crossings. Edge k runs from vertex k (i) to vertex (k + 1) mod n (j);
//   it is crossed when (yi > y) != (yj > y) && x < xi + (y - yi) * (xj - xi) / (yj - yi).
// - invert flips containment.
// - The class of an eligible row is 1 + the index of the first gate containing it, else 0.
//
// With symmetry (round 3, generator-closure results; Pca3DSymmetry.cs and pca3d-layout.js) a particle is one row of
// G·K site-major latents, axes a < D are latent columns and a = D + k the sum axes, and every eligible particle has a
// class per site relabelling w (classes[w]): a site axis reads column table[g][w]·K + k, a sum axis χ_k(w)·u_k. Gates
// must be canonical (their first site axis reads site 1). A gate on sum axes with trivial characters only is
// invariant (one row per particle). PlanRows turns a particle's classes into its Selected rows for either pose mode
// (contract §2.4), and Pca3DSelectionCounts counts rows and particles. Closure-gates-golden.json pins these rules.
//
// Gate numbers (bounds, vertices, amplitude bounds) must be finite with magnitude <= 1e30.
// Polygons have 3 to 256 vertices; a selection has at most 255 gates.
//
// The model is plain System.Text.Json records, not RelayBase. RelayBase serializes a property
// of any other type with JsonSerializer and default options, which honour the attributes
// here, so a [RelayProperty] Pca3DSelection is stored in exactly the camelCase JSON the
// browser sends (a RelayBase model could not hold the gate list: RelayBase has no list-of-
// RelayBase case). The records are immutable, so AdoptState's reference copy and ReadOnly
// wrappers share them safely, and they compare by value, so AdoptState sees real changes only.

/// <summary>Gate shape; serialized as "rect", "polygon" or "slab".</summary>
[JsonConverter(typeof(Pca3DGateShapeJsonConverter))]
public enum Pca3DGateShape
{
    Rect = 1,
    Polygon = 2,
    Slab = 3,
}

/// <summary>Reads and writes gate shapes as the browser's strings only (no numbers, no other casing).</summary>
public sealed class Pca3DGateShapeJsonConverter : JsonConverter<Pca3DGateShape>
{
    public override Pca3DGateShape Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("A selection shape must be \"rect\", \"polygon\" or \"slab\".");
        return reader.GetString() switch
        {
            "rect" => Pca3DGateShape.Rect,
            "polygon" => Pca3DGateShape.Polygon,
            "slab" => Pca3DGateShape.Slab,
            var other => throw new JsonException($"Unknown selection shape \"{other}\"."),
        };
    }

    public override void Write(Utf8JsonWriter writer, Pca3DGateShape value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch
        {
            Pca3DGateShape.Rect => "rect",
            Pca3DGateShape.Polygon => "polygon",
            Pca3DGateShape.Slab => "slab",
            _ => throw new JsonException($"Selection shape {(int)value} has no name."),
        });
}

/// <summary>A polygon vertex, serialized as [x, y].</summary>
[JsonConverter(typeof(Pca3DPointJsonConverter))]
public readonly record struct Pca3DPoint(double X, double Y);

public sealed class Pca3DPointJsonConverter : JsonConverter<Pca3DPoint>
{
    public override Pca3DPoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("A polygon point must be [x, y].");
        double x = ReadNumber(ref reader);
        double y = ReadNumber(ref reader);
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("A polygon point must be [x, y].");
        return new Pca3DPoint(x, y);
    }

    private static double ReadNumber(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number)
            throw new JsonException("A polygon point must be [x, y].");
        return reader.GetDouble();
    }

    public override void Write(Utf8JsonWriter writer, Pca3DPoint value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.X);
        writer.WriteNumberValue(value.Y);
        writer.WriteEndArray();
    }
}

/// <summary>Rectangle bounds; x0 and x1 (and y0 and y1) may come in either order.</summary>
public sealed record Pca3DRect
{
    [JsonPropertyName("x0"), JsonRequired] public double X0 { get; init; }
    [JsonPropertyName("x1"), JsonRequired] public double X1 { get; init; }
    [JsonPropertyName("y0"), JsonRequired] public double Y0 { get; init; }
    [JsonPropertyName("y1"), JsonRequired] public double Y1 { get; init; }
}

/// <summary>Slab bounds on one component; lo and hi may come in either order.</summary>
public sealed record Pca3DSlab
{
    [JsonPropertyName("lo"), JsonRequired] public double Lo { get; init; }
    [JsonPropertyName("hi"), JsonRequired] public double Hi { get; init; }
}

/// <summary>One gate on a pair of components (rect, polygon) or one component (slab).</summary>
public sealed record Pca3DGate
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("shape"), JsonRequired] public Pca3DGateShape Shape { get; init; }

    /// <summary>0-based component index of the horizontal axis (the slab's only axis).</summary>
    [JsonPropertyName("axisX"), JsonRequired] public int AxisX { get; init; }

    /// <summary>0-based component index of the vertical axis; unused by slabs.</summary>
    [JsonPropertyName("axisY"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AxisY { get; init; }

    /// <summary>Polygon vertices; the polygon closes implicitly.</summary>
    [JsonPropertyName("points"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Pca3DPoint>? Points { get; init; }

    [JsonPropertyName("rect"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pca3DRect? Rect { get; init; }

    [JsonPropertyName("slab"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Pca3DSlab? Slab { get; init; }

    [JsonPropertyName("invert")] public bool Invert { get; init; }

    public bool Equals(Pca3DGate? other) =>
        other is not null &&
        Id == other.Id && Name == other.Name && Color == other.Color &&
        Shape == other.Shape && AxisX == other.AxisX && AxisY == other.AxisY &&
        Pca3DSequence.Equal(Points, other.Points) &&
        Equals(Rect, other.Rect) && Equals(Slab, other.Slab) && Invert == other.Invert;

    public override int GetHashCode() =>
        HashCode.Combine(Id, Shape, AxisX, AxisY, Pca3DSequence.Hash(Points), Rect, Slab, Invert);
}

/// <summary>Row filters. Invalid rows are always excluded; validOnly cannot be turned off.</summary>
public sealed record Pca3DFilters
{
    [JsonPropertyName("validOnly")] public bool ValidOnly { get; init; } = true;

    [JsonPropertyName("amplitudeMin"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AmplitudeMin { get; init; }

    [JsonPropertyName("amplitudeMax"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AmplitudeMax { get; init; }

    /// <summary>Allowed 0-based halves (npz 'half', STAR rlnRandomSubset - 1); null allows all.</summary>
    [JsonPropertyName("halves"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? Halves { get; init; }

    public bool Equals(Pca3DFilters? other) =>
        other is not null &&
        ValidOnly == other.ValidOnly && AmplitudeMin == other.AmplitudeMin && AmplitudeMax == other.AmplitudeMax &&
        Pca3DSequence.Equal(Halves, other.Halves);

    public override int GetHashCode() => HashCode.Combine(ValidOnly, AmplitudeMin, AmplitudeMax, Pca3DSequence.Hash(Halves));
}

/// <summary>Gates combined by union; a row's class is its first containing gate.</summary>
public sealed record Pca3DSelection
{
    public const int MaxGates = 255;
    public const int MaxPolygonVertices = 256;
    public const double CoordinateLimit = 1e30;

    [JsonPropertyName("gates")] public IReadOnlyList<Pca3DGate> Gates { get; init; } = [];

    /// <summary>Only "union" is defined.</summary>
    [JsonPropertyName("combine")] public string Combine { get; init; } = "union";

    [JsonPropertyName("filters")] public Pca3DFilters Filters { get; init; } = new();

    public static Pca3DSelection FromJson(string json) =>
        JsonSerializer.Deserialize<Pca3DSelection>(json) ?? throw new JsonException("A pca3d selection must be a JSON object.");

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Validates the selection against a one-site layout of that many latent columns and builds its evaluator.</summary>
    public Pca3DSelectionEvaluator Compile(int componentCount) =>
        componentCount < 0
            ? throw Pca3DSelectionEvaluator.Invalid("the component count must not be negative")
            : new(this, componentCount == 0 ? null : Pca3DLatentLayout.Single(componentCount), componentCount);

    /// <summary>
    /// Validates the selection against a layout (axes below its axis count; with G > 1 every gate canonical) and
    /// builds its evaluator.
    /// </summary>
    public Pca3DSelectionEvaluator Compile(Pca3DLatentLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return new(this, layout, layout.Dimension);
    }

    public bool Equals(Pca3DSelection? other) =>
        other is not null && Combine == other.Combine && Equals(Filters, other.Filters) && Pca3DSequence.Equal(Gates, other.Gates);

    public override int GetHashCode() => HashCode.Combine(Combine, Filters, Pca3DSequence.Hash(Gates));
}

/// <summary>
/// Compiled selection, immutable and safe to share between threads. Use it row by row in a
/// streaming loop: <see cref="Evaluate"/>, or <see cref="IsEligible(double, int, bool)"/> and <see cref="ClassOf"/>
/// separately to tell the complement (eligible, class 0) from ineligible rows; with symmetry,
/// <see cref="Classify"/> gives a particle's class under every site relabelling and <see cref="PlanRows"/> its rows.
/// </summary>
public sealed class Pca3DSelectionEvaluator
{
    private readonly CompiledGate[] _gates;
    private readonly bool[] _invariant;
    private readonly double _amplitudeMin, _amplitudeMax;
    private readonly bool _hasAmplitudeMin, _hasAmplitudeMax;
    private readonly int[]? _halves;
    private readonly Pca3DLatentLayout? _layout;
    // With symmetry and a group table: the column site axis a reads under relabelling w ([a·G + w]), and the
    // characters ([k·G + w]).
    private readonly int[]? _columns;
    private readonly sbyte[]? _characters;

    public Pca3DSelection Selection { get; }

    /// <summary>The latent columns of a row, D (K for a one-site layout).</summary>
    public int ComponentCount { get; }

    /// <summary>One more than the highest latent column any gate reads at relabelling 0 (D when a gate reads a sum axis).</summary>
    public int ComponentsUsed { get; }

    public int GateCount => _gates.Length;

    /// <summary>The layout the selection was compiled against.</summary>
    public Pca3DLatentLayout Layout => _layout ?? throw new InvalidOperationException("The selection was compiled for no latent columns.");

    /// <summary>Per gate, whether it is invariant (sum axes with trivial characters only: one row per particle).</summary>
    public IReadOnlyList<bool> Invariant => _invariant;

    /// <summary>Whether gate <paramref name="gate"/> (0-based) is invariant.</summary>
    public bool IsInvariant(int gate) => _invariant[gate];

    /// <summary>Entries of a polygon gate's edge table (0 for other shapes), for tests.</summary>
    internal int EdgeTableEntries(int gate) => _gates[gate] is PolygonGate polygon ? polygon.EdgeEntries : 0;

    internal Pca3DSelectionEvaluator(Pca3DSelection selection, Pca3DLatentLayout? layout, int componentCount)
    {
        ArgumentNullException.ThrowIfNull(selection);
        Selection = selection;
        _layout = layout;
        ComponentCount = componentCount;
        if (layout is { Sites: > 1, HasTable: true })
        {
            int G = layout.Sites;
            _columns = new int[layout.Dimension * G];
            for (int a = 0; a < layout.Dimension; a++)
                for (int w = 0; w < G; w++)
                    _columns[a * G + w] = layout.RelabelColumn(a, w);
            _characters = layout.Characters.ToArray();
        }

        if (selection.Combine is not null && selection.Combine != "union")
            throw Invalid($"unsupported combine \"{selection.Combine}\"; only \"union\" is defined");

        var filters = selection.Filters ?? new Pca3DFilters();
        if (!filters.ValidOnly)
            throw Invalid("validOnly is always true: invalid rows are never selected");
        if (filters.AmplitudeMin is { } min)
        {
            _amplitudeMin = Bound(min, "amplitudeMin");
            _hasAmplitudeMin = true;
        }
        if (filters.AmplitudeMax is { } max)
        {
            _amplitudeMax = Bound(max, "amplitudeMax");
            _hasAmplitudeMax = true;
        }
        _halves = filters.Halves?.ToArray();

        var gates = selection.Gates ?? Array.Empty<Pca3DGate>();
        if (gates.Count > Pca3DSelection.MaxGates)
            throw Invalid($"at most {Pca3DSelection.MaxGates} selections");
        int axes = layout?.AxisCount ?? 0;
        string unit = layout is { Sites: > 1 } ? "axes" : "components";
        _gates = new CompiledGate[gates.Count];
        _invariant = new bool[gates.Count];
        for (int g = 0; g < gates.Count; g++)
        {
            var gate = gates[g] ?? throw Invalid($"selection {g} is null");
            _gates[g] = CompiledGate.Create(gate, axes, unit);
            if (layout is { Sites: > 1 } && layout.FirstSite(gate) is { } site && site != 0)
                throw Invalid($"Selection {g + 1} reads site {site + 1} first; a selection must read site 1 first (or only sum axes).");
            _invariant[g] = layout?.IsInvariant(gate) ?? false;
            foreach (int axis in new[] { _gates[g].AxisX, _gates[g].AxisY })
                if (axis >= 0)
                    ComponentsUsed = Math.Max(ComponentsUsed, axis >= componentCount ? componentCount : axis + 1);
        }
    }

    /// <summary>
    /// 1 + the index of the first gate containing the row, or 0 when no gate does or the row
    /// is not eligible. <paramref name="half"/> and <paramref name="copy"/> are 0-based (npz
    /// 'half' and 'copy'; STAR rlnRandomSubset - 1 and bmPca3dSymmetryCopy - 1, or 0 without
    /// that column). With symmetry, the class at relabelling 0.
    /// </summary>
    public int Evaluate(ReadOnlySpan<double> latentRow, double amplitude, int half, bool valid, int copy) =>
        IsEligible(amplitude, half, valid, copy) ? ClassOf(latentRow) : 0;

    /// <summary>Valid, copy 0 (the legacy copy rule), and inside the amplitude and half filters.</summary>
    public bool IsEligible(double amplitude, int half, bool valid, int copy) =>
        copy == 0 && IsEligible(amplitude, half, valid);

    /// <summary>Valid, and inside the amplitude and half filters.</summary>
    public bool IsEligible(double amplitude, int half, bool valid)
    {
        if (!valid)
            return false;
        if (_hasAmplitudeMin || _hasAmplitudeMax)
        {
            double a = (double)(float)amplitude;
            if (_hasAmplitudeMin && !(a >= _amplitudeMin))
                return false;
            if (_hasAmplitudeMax && !(a < _amplitudeMax))
                return false;
        }
        return _halves is null || Array.IndexOf(_halves, half) >= 0;
    }

    /// <summary>1 + the index of the first gate containing the latents at relabelling 0, or 0; ignores the filters.</summary>
    public int ClassOf(ReadOnlySpan<double> latentRow)
    {
        CheckRow(latentRow);
        Span<double> sums = stackalloc double[SumCount];
        FillSums(latentRow, sums);
        for (int g = 0; g < _gates.Length; g++)
            if (Contains(_gates[g], latentRow, sums, 0))
                return g + 1;
        return 0;
    }

    /// <summary>
    /// A particle's class under every site relabelling w (<paramref name="classes"/>[w], G of them): 1 + the first gate
    /// containing its point under w, else 0. Ignores the filters (an ineligible particle has class 0 everywhere).
    /// </summary>
    public void Classify(ReadOnlySpan<double> latents, Span<byte> classes)
    {
        CheckRow(latents);
        int sites = _layout?.Sites ?? 1;
        if (classes.Length != sites)
            throw new ArgumentException($"A particle has {sites} relabelling classes.", nameof(classes));
        Span<double> sums = stackalloc double[SumCount];
        FillSums(latents, sums);
        for (int w = 0; w < sites; w++)
        {
            byte cls = 0;
            for (int g = 0; g < _gates.Length; g++)
                if (Contains(_gates[g], latents, sums, w))
                {
                    cls = (byte)(g + 1);
                    break;
                }
            classes[w] = cls;
        }
    }

    /// <summary>
    /// A particle's Selected rows (relabelling, 1-based gate) in output order, from its classes (contract §2.4), into
    /// <paramref name="rows"/> (at least G entries); returns how many. Repose: every relabelling with a class, in order,
    /// but an invariant gate only at the first relabelling it owns. Original: one row (0, the lowest class), when any.
    /// </summary>
    public static int PlanRows(ReadOnlySpan<byte> classes, ReadOnlySpan<bool> invariant, Pca3DPoses poses,
        Span<(int W, int Gate)> rows)
    {
        if (poses == Pca3DPoses.Original)
        {
            int lowest = 0;
            foreach (byte c in classes)
                if (c > 0 && (lowest == 0 || c < lowest))
                    lowest = c;
            if (lowest == 0)
                return 0;
            rows[0] = (0, lowest);
            return 1;
        }
        int count = 0;
        for (int w = 0; w < classes.Length; w++)
        {
            int c = classes[w];
            if (c == 0)
                continue;
            if (invariant[c - 1])
            {
                bool seen = false;
                for (int r = 0; r < count; r++)
                    if (rows[r].Gate == c)
                    {
                        seen = true;
                        break;
                    }
                if (seen)
                    continue;
            }
            rows[count++] = (w, c);
        }
        return count;
    }

    /// <summary>Whether gate <paramref name="gate"/> contains the latents at relabelling 0, ignoring other gates and the filters.</summary>
    public bool Contains(int gate, ReadOnlySpan<double> latentRow) => Contains(gate, latentRow, 0);

    /// <summary>Whether gate <paramref name="gate"/> contains the latents under relabelling <paramref name="w"/>.</summary>
    public bool Contains(int gate, ReadOnlySpan<double> latentRow, int w)
    {
        CheckRow(latentRow);
        Span<double> sums = stackalloc double[SumCount];
        FillSums(latentRow, sums);
        return Contains(_gates[gate], latentRow, sums, w);
    }

    /// <summary>Whether gate <paramref name="gate"/> contains the point (x on axisX, y on axisY; slabs ignore y).</summary>
    public bool Contains(int gate, double x, double y) => _gates[gate].ContainsPoint(x, y);

    private int SumCount => _layout is { Sites: > 1 } layout ? layout.Generators : 0;

    private void CheckRow(ReadOnlySpan<double> latentRow)
    {
        int needed = _layout is { Sites: > 1 } layout ? layout.Dimension : ComponentsUsed;
        if (latentRow.Length < needed)
            throw new ArgumentException($"A latent row needs at least {needed} components.", nameof(latentRow));
    }

    private void FillSums(ReadOnlySpan<double> latents, Span<double> sums)
    {
        for (int k = 0; k < sums.Length; k++)
            sums[k] = _layout!.SiteSum(latents, k);
    }

    private bool Contains(CompiledGate gate, ReadOnlySpan<double> latents, ReadOnlySpan<double> sums, int w) =>
        gate.ContainsPoint(Value(gate.AxisX, latents, sums, w), gate.AxisY >= 0 ? Value(gate.AxisY, latents, sums, w) : 0);

    /// <summary>
    /// A gate coordinate under relabelling w: a site axis reads its relabelled column, a sum axis χ_k(w)·u_k (an exact
    /// negation of a float32 value where χ_k(w) = −1).
    /// </summary>
    private double Value(int axis, ReadOnlySpan<double> latents, ReadOnlySpan<double> sums, int w)
    {
        if (_layout is not { Sites: > 1 } layout)
            return latents[axis];
        if (_columns == null)
            throw new InvalidOperationException("This pca3d layout was built without the symmetry operators; it can validate selections but not evaluate them.");
        int G = layout.Sites;
        if (axis >= layout.Dimension)
        {
            int k = axis - layout.Dimension;
            return _characters![k * G + w] * sums[k];
        }
        return latents[_columns[axis * G + w]];
    }

    internal static ArgumentException Invalid(string message) => new($"pca3d selection: {message}");

    internal static double Bound(double value, string what) =>
        double.IsFinite(value) && Math.Abs(value) <= Pca3DSelection.CoordinateLimit
            ? value
            : throw Invalid($"{what} must be a finite number with magnitude at most 1e30");

    private abstract class CompiledGate(int gateAxisX, int gateAxisY, bool gateInvert)
    {
        public int AxisX { get; } = gateAxisX;

        /// <summary>-1 for slabs.</summary>
        public int AxisY { get; } = gateAxisY;

        public static CompiledGate Create(Pca3DGate gate, int axisCount, string unit)
        {
            int axisX = Axis(gate.AxisX, "axisX", axisCount, unit);
            switch (gate.Shape)
            {
                case Pca3DGateShape.Slab:
                {
                    var slab = gate.Slab ?? throw Invalid("a slab selection needs slab: {lo, hi}");
                    return new SlabGate(axisX, gate.Invert, Bound(slab.Lo, "slab.lo"), Bound(slab.Hi, "slab.hi"));
                }
                case Pca3DGateShape.Rect:
                {
                    int axisY = AxisYOf(gate, axisCount, unit);
                    var rect = gate.Rect ?? throw Invalid("a rect selection needs rect: {x0, x1, y0, y1}");
                    return new RectGate(axisX, axisY, gate.Invert,
                        Bound(rect.X0, "rect.x0"), Bound(rect.X1, "rect.x1"), Bound(rect.Y0, "rect.y0"), Bound(rect.Y1, "rect.y1"));
                }
                case Pca3DGateShape.Polygon:
                {
                    int axisY = AxisYOf(gate, axisCount, unit);
                    return new PolygonGate(axisX, axisY, gate.Invert, gate.Points ?? throw Invalid("a polygon selection needs points"));
                }
                default:
                    throw Invalid($"unknown selection shape {(int)gate.Shape}");
            }
        }

        private static int AxisYOf(Pca3DGate gate, int axisCount, string unit) =>
            Axis(gate.AxisY ?? throw Invalid("axisY must be a component index >= 0"), "axisY", axisCount, unit);

        private static int Axis(int value, string what, int axisCount, string unit)
        {
            if (value < 0)
                throw Invalid($"{what} must be a component index >= 0");
            if (value >= axisCount)
                throw Invalid($"{what} {value} is out of range for {axisCount} {unit}");
            return value;
        }

        public bool ContainsPoint(double x, double y)
        {
            double fx = (double)(float)x;
            if (!double.IsFinite(fx))
                return false;
            if (AxisY < 0)
                return Inside(fx, 0) != gateInvert;
            double fy = (double)(float)y;
            if (!double.IsFinite(fy))
                return false;
            return Inside(fx, fy) != gateInvert;
        }

        /// <summary>Containment of a rounded, finite point, before inversion.</summary>
        protected abstract bool Inside(double x, double y);
    }

    private sealed class SlabGate(int axisX, bool invert, double a, double b) : CompiledGate(axisX, -1, invert)
    {
        private readonly double _lo = Math.Min(a, b), _hi = Math.Max(a, b);

        protected override bool Inside(double x, double y) => _lo <= x && x < _hi;
    }

    private sealed class RectGate(int axisX, int axisY, bool invert, double x0, double x1, double y0, double y1)
        : CompiledGate(axisX, axisY, invert)
    {
        private readonly double _x0 = Math.Min(x0, x1), _x1 = Math.Max(x0, x1);
        private readonly double _y0 = Math.Min(y0, y1), _y1 = Math.Max(y0, y1);

        protected override bool Inside(double x, double y) => _x0 <= x && x < _x1 && _y0 <= y && y < _y1;
    }

    /// <summary>
    /// Even-odd polygon with a y-bucketed edge table and a bounding-box prefilter. Neither
    /// changes a result: a row's bucket is found with the same monotone function that placed
    /// every edge, so all edges spanning its y are in it; rows outside the y range cross no
    /// edge; rows farther than the x margin left or right of the x range cross every edge at
    /// their y (an even number) or none. The margin exceeds the rounding error of the crossing
    /// formula many times over; it is disabled (infinite) when an edge is so flat that dividing
    /// by its height could amplify underflow.
    /// </summary>
    private sealed class PolygonGate : CompiledGate
    {
        private const int MaxBuckets = 256;
        // About 160 KB of edge table per gate at most, whatever the polygon's shape.
        private const int MaxEdgeEntries = 4096;
        private const double XMarginRelative = 9.094947017729282e-13; // 2^-40
        private const double XMarginAbsolute = 1e-200;
        private const double MinEdgeHeight = 1e-100;

        private readonly double _xLow, _xHigh, _yLow, _yHigh, _scale;
        private readonly int _buckets;
        private readonly int[] _start;
        private readonly double[] _xi, _yi, _yj, _dx, _dy;

        public PolygonGate(int axisX, int axisY, bool invert, IReadOnlyList<Pca3DPoint> points) : base(axisX, axisY, invert)
        {
            if (points.Count < 3 || points.Count > Pca3DSelection.MaxPolygonVertices)
                throw Invalid($"a polygon needs 3 to {Pca3DSelection.MaxPolygonVertices} points");
            int n = points.Count;
            var xs = new double[n];
            var ys = new double[n];
            double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
            double yMin = double.PositiveInfinity, yMax = double.NegativeInfinity;
            for (int k = 0; k < n; k++)
            {
                double x = Bound(points[k].X, $"polygon point {k} x"), y = Bound(points[k].Y, $"polygon point {k} y");
                xs[k] = x;
                ys[k] = y;
                if (x < xMin) xMin = x;
                if (x > xMax) xMax = x;
                if (y < yMin) yMin = y;
                if (y > yMax) yMax = y;
            }

            // Horizontal edges are never crossed: (yi > y) == (yj > y) when yi == yj.
            var edges = new List<int>(n);
            double minHeight = double.PositiveInfinity;
            for (int k = 0; k < n; k++)
            {
                int j = k + 1 == n ? 0 : k + 1;
                if (ys[k] == ys[j])
                    continue;
                edges.Add(k);
                double height = Math.Abs(ys[j] - ys[k]);
                if (height < minHeight)
                    minHeight = height;
            }

            double xMargin = minHeight >= MinEdgeHeight
                ? XMarginRelative * (Math.Max(Math.Abs(xMin), Math.Abs(xMax)) + (xMax - xMin)) + XMarginAbsolute
                : double.PositiveInfinity;
            _xLow = xMin - xMargin;
            _xHigh = xMax + xMargin;
            _yLow = yMin;
            _yHigh = yMax;

            int buckets = Math.Min(MaxBuckets, Math.Max(1, edges.Count));
            double scale = buckets / (yMax - yMin);
            if (!(yMax > yMin) || !double.IsFinite(scale))
            {
                buckets = 1;
                scale = 0;
            }

            // Each edge is listed in every bucket its y span touches, so edges spanning many buckets (in a zigzag
            // every edge can span all of them) halve the bucket count until the table holds at most MaxEdgeEntries.
            // That changes no result: edges and rows are bucketed by the same function for any count.
            var first = new int[edges.Count];
            var last = new int[edges.Count];
            for (;;)
            {
                long spans = 0;
                for (int e = 0; e < edges.Count; e++)
                {
                    int k = edges[e], j = k + 1 == n ? 0 : k + 1;
                    first[e] = BucketIndex(Math.Min(ys[k], ys[j]), yMin, scale, buckets);
                    last[e] = BucketIndex(Math.Max(ys[k], ys[j]), yMin, scale, buckets);
                    spans += last[e] - first[e] + 1;
                }
                if (spans <= MaxEdgeEntries || buckets == 1)
                    break;
                buckets /= 2;
                scale = buckets / (yMax - yMin);
            }
            _buckets = buckets;
            _scale = scale;

            _start = new int[buckets + 1];
            for (int e = 0; e < edges.Count; e++)
                for (int b = first[e]; b <= last[e]; b++)
                    _start[b + 1]++;
            for (int b = 0; b < buckets; b++)
                _start[b + 1] += _start[b];

            int entries = _start[buckets];
            _xi = new double[entries];
            _yi = new double[entries];
            _yj = new double[entries];
            _dx = new double[entries];
            _dy = new double[entries];
            var cursor = _start[..buckets];
            for (int e = 0; e < edges.Count; e++)
            {
                int k = edges[e], j = k + 1 == n ? 0 : k + 1;
                for (int b = first[e]; b <= last[e]; b++)
                {
                    int at = cursor[b]++;
                    _xi[at] = xs[k];
                    _yi[at] = ys[k];
                    _yj[at] = ys[j];
                    _dx[at] = xs[j] - xs[k];
                    _dy[at] = ys[j] - ys[k];
                }
            }
        }

        private static int BucketIndex(double v, double low, double scale, int buckets)
        {
            double b = Math.Floor((v - low) * scale);
            return b >= 0 ? (b < buckets ? (int)b : buckets - 1) : 0;
        }

        /// <summary>Entries of the edge table, for tests.</summary>
        internal int EdgeEntries => _start[_buckets];

        protected override bool Inside(double x, double y)
        {
            if (y < _yLow || y >= _yHigh || x < _xLow || x > _xHigh)
                return false;
            int b = BucketIndex(y, _yLow, _scale, _buckets);
            bool inside = false;
            for (int e = _start[b], end = _start[b + 1]; e < end; e++)
            {
                double yi = _yi[e];
                if ((yi > y) != (_yj[e] > y) && x < _xi[e] + (y - yi) * _dx[e] / _dy[e])
                    inside = !inside;
            }
            return inside;
        }
    }
}

/// <summary>
/// Counts of a selection, accumulated particle by particle; the same numbers the browser shows
/// (countRows / evaluateSelection's counts in pca3d-gates.js). Per-half counts cover halves 0 and 1: rows for
/// <see cref="UnionByHalf"/> and <see cref="PerGateByHalf"/>, particles for the others. With one site, rows are
/// particles.
/// </summary>
public sealed class Pca3DSelectionCounts
{
    public Pca3DSelectionCounts(int gateCount)
    {
        PerGate = new long[gateCount];
        PerGateParticles = new long[gateCount];
        PerGateByHalf = new long[gateCount][];
        for (int g = 0; g < gateCount; g++)
            PerGateByHalf[g] = new long[2];
    }

    /// <summary>Particles in the file (legacy copy-format results: copy-0 rows).</summary>
    [JsonPropertyName("rows")] public long Rows { get; private set; }

    /// <summary>Valid particles inside the filters: UnionParticles + Complement.</summary>
    [JsonPropertyName("eligible")] public long Eligible { get; private set; }

    /// <summary>Selected rows; sums PerGate.</summary>
    [JsonPropertyName("union")] public long Union { get; private set; }

    /// <summary>Distinct particles in Selected.</summary>
    [JsonPropertyName("unionParticles")] public long UnionParticles { get; private set; }

    /// <summary>Eligible particles with no row in Selected (one Complement row each).</summary>
    [JsonPropertyName("complement")] public long Complement { get; private set; }

    /// <summary>Rows of gate g + 1; sums to Union.</summary>
    [JsonPropertyName("perGate")] public long[] PerGate { get; }

    /// <summary>Distinct particles among gate g + 1's rows.</summary>
    [JsonPropertyName("perGateParticles")] public long[] PerGateParticles { get; }

    [JsonPropertyName("unionByHalf")] public long[] UnionByHalf { get; } = new long[2];

    [JsonPropertyName("unionParticlesByHalf")] public long[] UnionParticlesByHalf { get; } = new long[2];

    [JsonPropertyName("complementByHalf")] public long[] ComplementByHalf { get; } = new long[2];

    [JsonPropertyName("perGateByHalf")] public long[][] PerGateByHalf { get; }

    /// <summary>Adds one particle with at most one row, at relabelling 0: its class (0 for none) and 0-based half.</summary>
    public void Add(bool eligible, int classIndex, int half)
    {
        Span<(int W, int Gate)> rows = stackalloc (int W, int Gate)[1];
        rows[0] = (0, classIndex);
        Add(eligible, half, classIndex > 0 ? rows : Span<(int W, int Gate)>.Empty);
    }

    /// <summary>
    /// Adds one particle: whether it is eligible, its 0-based half and its Selected rows (relabelling, 1-based gate) as
    /// <see cref="Pca3DSelectionEvaluator.PlanRows"/> made them; none puts an eligible particle in the complement.
    /// </summary>
    public void Add(bool eligible, int half, ReadOnlySpan<(int W, int Gate)> rows)
    {
        Rows++;
        if (!eligible)
            return;
        Eligible++;
        bool counted = half is 0 or 1;
        if (rows.Length == 0)
        {
            Complement++;
            if (counted)
                ComplementByHalf[half]++;
            return;
        }
        Union += rows.Length;
        UnionParticles++;
        if (counted)
        {
            UnionByHalf[half] += rows.Length;
            UnionParticlesByHalf[half]++;
        }
        for (int r = 0; r < rows.Length; r++)
        {
            int g = rows[r].Gate - 1;
            PerGate[g]++;
            if (counted)
                PerGateByHalf[g][half]++;
            bool first = true;
            for (int earlier = 0; earlier < r; earlier++)
                if (rows[earlier].Gate == rows[r].Gate)
                {
                    first = false;
                    break;
                }
            if (first)
                PerGateParticles[g]++;
        }
    }
}

/// <summary>
/// Gate means and reference latents (contract §2.5), accumulated particle by particle in constant memory: per gate
/// and relabelling w, the float32 latents (unpermuted, as float64) of the rows with that w, in row order; a gate's sum
/// is then Σ_w P[w][p_w[j]] (w ascending) and its mean that over its rows. The browser's gateMeans computes the same
/// numbers bit for bit.
/// </summary>
public sealed class Pca3DGateMeans
{
    private readonly Pca3DLatentLayout _layout;
    private readonly Pca3DPoses _poses;
    private readonly double[][][] _partial;

    public Pca3DGateMeans(Pca3DLatentLayout layout, int gateCount, Pca3DPoses poses)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _poses = layout.Sites > 1 ? poses : Pca3DPoses.Original;
        _partial = new double[gateCount][][];
        for (int c = 0; c < gateCount; c++)
        {
            _partial[c] = new double[layout.Sites][];
            for (int w = 0; w < layout.Sites; w++)
                _partial[c][w] = new double[layout.Dimension];
        }
    }

    /// <summary>Adds a particle's latents (D values) for each of its Selected rows (relabelling, 1-based gate).</summary>
    public void Add(ReadOnlySpan<double> latents, ReadOnlySpan<(int W, int Gate)> rows)
    {
        int D = _layout.Dimension;
        foreach (var (w, gate) in rows)
        {
            var sum = _partial[gate - 1][w];
            for (int j = 0; j < D; j++)
                sum[j] += (double)(float)latents[j];
        }
    }

    /// <summary>Per gate, the mean latent of its rows as written (relabelled to their sites), null without rows.</summary>
    public double[]?[] Means(IReadOnlyList<long> rowsPerGate)
    {
        ArgumentNullException.ThrowIfNull(rowsPerGate);
        int D = _layout.Dimension, sites = _poses == Pca3DPoses.Original ? 1 : _layout.Sites;
        var p = Enumerable.Range(0, sites).Select(_layout.RelabelIndex).ToArray();
        var means = new double[]?[_partial.Length];
        for (int c = 0; c < _partial.Length; c++)
        {
            long rows = rowsPerGate[c];
            if (rows == 0) continue;
            var sum = new double[D];
            for (int w = 0; w < sites; w++)
                for (int j = 0; j < D; j++)
                    sum[j] += _partial[c][w][p[w][j]];
            var mean = new double[D];
            for (int j = 0; j < D; j++)
                mean[j] = sum[j] / rows;
            means[c] = mean;
        }
        return means;
    }

    /// <summary>
    /// Per gate, the latent its reference map shows: re-posed rows → their mean (the canonical state); original poses
    /// → sym(mean), whose structure is the group average a symmetric refinement of those particles converges to.
    /// </summary>
    public double[]?[] References(double[]?[] means)
    {
        ArgumentNullException.ThrowIfNull(means);
        return means.Select(mean => mean == null ? null : _poses == Pca3DPoses.Original ? _layout.Symmetrize(mean) : mean).ToArray();
    }
}

file static class Pca3DSequence
{
    public static bool Equal<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < a.Count; i++)
            if (!comparer.Equals(a[i], b[i]))
                return false;
        return true;
    }

    public static int Hash<T>(IReadOnlyList<T>? a)
    {
        if (a is null)
            return 0;
        var hash = new HashCode();
        hash.Add(a.Count);
        foreach (var item in a)
            hash.Add(item);
        return hash.ToHashCode();
    }
}
