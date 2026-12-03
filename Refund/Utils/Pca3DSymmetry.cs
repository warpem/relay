#nullable enable
using System.Globalization;

namespace Refund.Utils;

// The latent layout of a Beam pca3d run and the symmetry arithmetic its export needs. The browser implements the same
// rules in Refund/wwwroot/js/pca3d-layout.js; Refund.Tests/TestData/pca3d/closure-vectors.json and
// closure-gates-golden.json pin both.
//
// - G symmetry sites (the point group's operators h_0 = I, ..., h_{G-1}, row-major, acting on (x, y, z) column vectors),
//   K generators, D = G*K latent columns, site-major: column g*K + k is generator k at site g.
// - table[a][b] = the index c with max|h_c - h_a h_b| < 1e-4 (exactly one); inverse[a]: table[a][inverse[a]] = 0.
// - Relabelling w (re-posing a particle so that its site w becomes site 1): z'[j] = z[p_w[j]], p_w[g*K + k] =
//   table[g][w]*K + k. Never table[w][g].
// - Sign characters (lead decision L1): chi_k(g) = sign(closure_gram_k[g]) (+1 for 0) when closure_rank_k == 1 and these
//   signs are a character of the group (chi(0) = +1, chi(table[a][b]) = chi(a) chi(b)); otherwise chi_k = +1 everywhere.
// - Axes a < D are latent columns; with G > 1, a = D + k is the sum axis of generator k, u_k = float32((sum over g
//   ascending of chi_k(g) * float32 latent, in float64) / sqrt(G)); under relabelling w it reads chi_k(w) * u_k.
// - A gate is canonical when its first site axis reads site 1 (or it has none); its canonical form renumbers sites by
//   table[s][inverse[g*]] and negates a signed sum axis' geometry where chi_k(g*) = -1.

/// <summary>Rows of an export: one per matching relabelling, re-posed (symmetry expansion), or one per particle.</summary>
public enum Pca3DPoses
{
    /// <summary>One row per matching site relabelling, re-posed so that site becomes site 1.</summary>
    Repose = 1,

    /// <summary>One row per particle, at its original pose.</summary>
    Original = 2,
}

/// <summary>
/// The latent layout of a pca3d run: sites, generators, the point group's operators and table, the generators' sign
/// characters, and the explorer's axes. Immutable.
/// </summary>
public sealed class Pca3DLatentLayout
{
    private static readonly double[] Identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    private readonly double[][] _operators;
    private readonly int[]? _table;
    private readonly int[]? _inverse;
    private readonly bool[] _exact;
    private readonly sbyte[] _characters;
    private readonly bool[] _signed;
    private readonly string[] _status;

    private Pca3DLatentLayout(string format, string? group, double[][] operators, int[]? table, int[]? inverse, int generators,
        sbyte[] characters, string[]? status)
    {
        Format = format;
        Group = group;
        _operators = operators;
        _table = table;
        _inverse = inverse;
        Sites = operators.Length;
        Generators = generators;
        Dimension = Sites * generators;
        AxisCount = Dimension + (Sites > 1 ? generators : 0);
        _exact = operators.Select(Pca3DSymmetry.IsSignedPermutation).ToArray();
        _characters = characters;
        _signed = new bool[generators];
        for (int k = 0; k < generators; k++)
            for (int g = 0; g < Sites; g++)
                if (characters[k * Sites + g] != 1)
                    _signed[k] = true;
        _status = status ?? Enumerable.Range(0, generators)
            .Select(k => Sites == 1 ? "none" : _signed[k] ? "signed" : "none").ToArray();
    }

    /// <summary>"closure" (one row per particle, G·K latents), "copies" (an older Beam: a row per symmetry copy, shown
    /// by copy 0 with G = 1 here) or "plain" (no symmetry information).</summary>
    public string Format { get; }

    /// <summary>The point group's name, when known (for logs).</summary>
    public string? Group { get; }

    /// <summary>G.</summary>
    public int Sites { get; }

    /// <summary>K.</summary>
    public int Generators { get; }

    /// <summary>D = G·K.</summary>
    public int Dimension { get; }

    /// <summary>A = D + (G > 1 ? K : 0): latent columns, then one sum axis per generator.</summary>
    public int AxisCount { get; }

    /// <summary>The operators, G of them, 9 values each (row-major).</summary>
    public IReadOnlyList<double[]> Operators => _operators;

    /// <summary>Whether the group table is known (false for a layout built for validation only).</summary>
    public bool HasTable => _table != null;

    /// <summary>table[a·G + b] = index of h_a·h_b.</summary>
    public ReadOnlySpan<int> Table => _table ?? throw NoTable();

    /// <summary>inverse[a]: table[a][inverse[a]] = 0.</summary>
    public ReadOnlySpan<int> Inverse => _inverse ?? throw NoTable();

    /// <summary>Whether operator g is a signed permutation (rotated exactly, voxel by voxel).</summary>
    public IReadOnlyList<bool> Exact => _exact;

    /// <summary>characters[k·G + g] = χ_k(g), ±1 (generator-major, like BeamPca3D.ClosureGram).</summary>
    public ReadOnlySpan<sbyte> Characters => _characters;

    /// <summary>Per generator "none", "trivial", "signed" or "invalid" (the browser's characterStatus).</summary>
    public IReadOnlyList<string> CharacterStatus => _status;

    /// <summary>Whether generator k's character is not trivial: its sum axis changes sign under some relabellings.</summary>
    public bool IsSigned(int k) => _signed[k];

    /// <summary>χ_k(g).</summary>
    public int Character(int k, int g) => _characters[k * Sites + g];

    private static InvalidOperationException NoTable() =>
        new("This pca3d layout was built without the symmetry operators; it can validate gates but not evaluate them.");

    /// <summary>
    /// The layout of a run from its operators (G of them, 9 values each, row-major; the identity first) and K. Throws
    /// unless the operators are a group, or when a generator's characters (K·G values of ±1, null for all +1) are not
    /// a character of that group.
    /// </summary>
    public static Pca3DLatentLayout FromOperators(IReadOnlyList<double[]> operators, int generators, string format = "closure",
        IReadOnlyList<int>? characters = null, string? group = null, IReadOnlyList<string>? status = null)
    {
        ArgumentNullException.ThrowIfNull(operators);
        if (generators < 1)
            throw new ArgumentException("A pca3d layout needs at least one generator.", nameof(generators));
        if (format is not ("closure" or "copies" or "plain"))
            throw new ArgumentException($"Unknown pca3d result format \"{format}\".", nameof(format));
        double[][] ops = format == "closure" ? operators.Select(Checked).ToArray() : [Identity];
        if (ops.Length == 0)
            throw new ArgumentException("A pca3d layout needs at least one operator.", nameof(operators));
        var (table, inverse) = Pca3DSymmetry.GroupTable(ops);
        int G = ops.Length;
        var chi = CheckedCharacters(characters, G, generators);
        for (int k = 0; k < generators; k++)
            if (!Pca3DSymmetry.IsCharacter(table, G, chi.AsSpan(k * G, G)))
                throw new InvalidDataException(
                    $"The site-sum signs of PC{k + 1} are not a character of the {group ?? "symmetry"} operators.");
        if (status != null && status.Count != generators)
            throw new ArgumentException($"Character statuses must list {generators} generators.", nameof(status));
        return new Pca3DLatentLayout(format, group, ops, table, inverse, generators, chi, status?.ToArray());
    }

    /// <summary>A one-site layout of <paramref name="components"/> latent columns (C1, an older copy-format run, tests).</summary>
    public static Pca3DLatentLayout Single(int components, string format = "plain") =>
        FromOperators([Identity], components, format);

    /// <summary>
    /// A layout of <paramref name="sites"/> sites without operators, enough to check gates against (axis ranges,
    /// canonical site order, invariance) but not to evaluate them. Characters are checked for ±1 and χ(0) = +1 only.
    /// </summary>
    public static Pca3DLatentLayout Structure(int sites, int generators, IReadOnlyList<int>? characters = null)
    {
        if (sites < 1)
            throw new ArgumentException("A pca3d layout needs at least one site.", nameof(sites));
        if (generators < 1)
            throw new ArgumentException("A pca3d layout needs at least one generator.", nameof(generators));
        var chi = CheckedCharacters(characters, sites, generators);
        for (int k = 0; k < generators; k++)
            if (chi[k * sites] != 1)
                throw new InvalidDataException($"The site-sum signs of PC{k + 1} must be + at site 1.");
        var ops = Enumerable.Range(0, sites).Select(_ => Identity).ToArray();
        return new Pca3DLatentLayout(sites > 1 ? "closure" : "plain", null, ops, sites == 1 ? [0] : null,
            sites == 1 ? [0] : null, generators, chi, null);
    }

    private static double[] Checked(double[] h)
    {
        if (h == null || h.Length != 9)
            throw new ArgumentException("Every operator must be a 3×3 matrix (9 values).");
        if (h.Any(v => !double.IsFinite(v)))
            throw new InvalidDataException("A symmetry operator holds a value that is not a finite number.");
        return (double[])h.Clone();
    }

    private static sbyte[] CheckedCharacters(IReadOnlyList<int>? characters, int sites, int generators)
    {
        var chi = new sbyte[sites * generators];
        if (characters == null)
        {
            Array.Fill(chi, (sbyte)1);
            return chi;
        }
        if (characters.Count != chi.Length)
            throw new InvalidDataException(
                $"The site-sum signs list {characters.Count} values, but {sites} sites × {generators} generators need {chi.Length}.");
        for (int i = 0; i < chi.Length; i++)
            chi[i] = characters[i] switch
            {
                1 => 1,
                -1 => -1,
                var other => throw new InvalidDataException($"A site-sum sign must be +1 or -1, not {other}."),
            };
        return chi;
    }

    // ---- Axes ----

    public bool IsSumAxis(int a) => a >= Dimension;

    /// <summary>The generator an axis belongs to.</summary>
    public int AxisGenerator(int a) => a < Dimension ? a % Generators : a - Dimension;

    /// <summary>The site of a site axis (0-based), null for a sum axis.</summary>
    public int? AxisSite(int a) => a < Dimension ? a / Generators : null;

    /// <summary>Latent column that site axis a reads under relabelling w: table[g][w]·K + k; -1 for a sum axis.</summary>
    public int AxisColumn(int a, int w)
    {
        CheckAxis(a);
        if (a >= Dimension) return -1;
        return RelabelColumn(a, w);
    }

    /// <summary>The factor a sum axis' value takes under relabelling w, χ_k(w); 1 for site axes.</summary>
    public int AxisSign(int a, int w)
    {
        CheckAxis(a);
        return a >= Dimension ? _characters[(a - Dimension) * Sites + w] : 1;
    }

    private void CheckAxis(int a)
    {
        if (a < 0 || a >= AxisCount)
            throw new ArgumentOutOfRangeException(nameof(a), $"Axis {a} is out of range for {AxisCount} axes.");
    }

    /// <summary>"PC1" (G = 1), "s2PC1", "ΣPC1" (plain site sum) or "Σ±PC2" (signed by a non-trivial character).</summary>
    public string AxisLabel(int a)
    {
        CheckAxis(a);
        int k = AxisGenerator(a);
        if (a >= Dimension) return $"{(_signed[k] ? "Σ±" : "Σ")}PC{k + 1}";
        return Sites == 1 ? $"PC{k + 1}" : $"s{a / Generators + 1}PC{k + 1}";
    }

    /// <summary>1-based sites where generator k's character is + and −.</summary>
    public (int[] Plus, int[] Minus) CharacterSites(int k)
    {
        var plus = new List<int>();
        var minus = new List<int>();
        for (int g = 0; g < Sites; g++)
            (_characters[k * Sites + g] == 1 ? plus : minus).Add(g + 1);
        return (plus.ToArray(), minus.ToArray());
    }

    /// <summary>"D4: 8 sites × 2 components; PC2 signed (+ at sites 1, 2, 4, 7)" or "C2: 2 sites × 3 components".</summary>
    public string Describe()
    {
        string group = Group ?? (Sites == 1 ? "C1" : $"{Sites} operators");
        string text = Sites == 1
            ? $"{group}: {Generators} component{(Generators == 1 ? "" : "s")}"
            : $"{group}: {Sites} sites × {Generators} component{(Generators == 1 ? "" : "s")}";
        var signed = Enumerable.Range(0, Generators).Where(k => _signed[k])
            .Select(k => $"PC{k + 1} signed (+ at sites {Pca3DSymmetry.SiteList(CharacterSites(k).Plus)})").ToArray();
        return signed.Length == 0 ? text : text + "; " + string.Join("; ", signed);
    }

    // ---- Relabelling ----

    /// <summary>p_w[j]: the column latent column j reads under relabelling w.</summary>
    public int RelabelColumn(int j, int w)
    {
        if ((uint)w >= (uint)Sites)
            throw new ArgumentOutOfRangeException(nameof(w), $"Relabelling {w} is out of range for {Sites} sites.");
        if (Sites == 1) return j;
        return Table[(j / Generators) * Sites + w] * Generators + j % Generators;
    }

    /// <summary>p_w with z'[j] = z[p_w[j]].</summary>
    public int[] RelabelIndex(int w)
    {
        var p = new int[Dimension];
        for (int j = 0; j < Dimension; j++)
            p[j] = RelabelColumn(j, w);
        return p;
    }

    /// <summary>
    /// The sum axis value u_k of a latent row (at relabelling 0) exactly as gates compare it: the float64 sum of
    /// χ_k(g)·float32(row[g·K + k]) for g ascending, from 0, divided by √G, rounded to float32.
    /// </summary>
    public double SiteSum(ReadOnlySpan<double> row, int k)
    {
        double sum = 0;
        for (int g = 0; g < Sites; g++)
            sum += _characters[k * Sites + g] * (double)(float)row[g * Generators + k];
        return (double)(float)(sum / Math.Sqrt(Sites));
    }

    /// <summary>sym(z)[g·K + k] = (Σ_g' z[g'·K + k]) / G (float64, g' ascending): the group-averaged structure's latent.</summary>
    public double[] Symmetrize(ReadOnlySpan<double> z)
    {
        var output = new double[Dimension];
        for (int k = 0; k < Generators; k++)
        {
            double sum = 0;
            for (int g = 0; g < Sites; g++)
                sum += z[g * Generators + k];
            double mean = sum / Sites;
            for (int g = 0; g < Sites; g++)
                output[g * Generators + k] = mean;
        }
        return output;
    }

    // ---- Gates ----

    // As the browser's usedAxes: axisX, and axisY when it is there (whatever the shape).
    private static IEnumerable<int> UsedAxes(Pca3DGate gate)
    {
        if (gate.AxisX >= 0)
            yield return gate.AxisX;
        if (gate.AxisY is { } y && y >= 0)
            yield return y;
    }

    /// <summary>Whether a gate is invariant: G > 1 and every axis it uses is a sum axis with a trivial character.</summary>
    public bool IsInvariant(Pca3DGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        if (Sites == 1) return false;
        return UsedAxes(gate).All(a => a >= Dimension && a < AxisCount && !_signed[a - Dimension]);
    }

    /// <summary>The site (0-based) of a gate's first site axis, or null when it uses sum axes only.</summary>
    public int? FirstSite(Pca3DGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        foreach (int a in UsedAxes(gate))
            if (a >= 0 && a < Dimension)
                return a / Generators;
        return null;
    }

    /// <summary>Whether a gate reads site 1 first, or only sum axes. Always true when G = 1.</summary>
    public bool IsCanonical(Pca3DGate gate) => Sites == 1 || (FirstSite(gate) ?? 0) == 0;

    /// <summary>
    /// The canonical form of a gate: with g* its first site axis' site, every site axis' site s becomes
    /// table[s][inverse[g*]]; a signed sum axis of generator k with χ_k(g*) = −1 has its geometry negated. Membership is
    /// kept (except points on a negated bound or edge); relabelling w of the original is relabellingMap[w] =
    /// table[g*][w] of the canonical form. Mirrored lists "axisX" / "axisY" for the negated axes.
    /// </summary>
    public (Pca3DGate Gate, int[] RelabellingMap, string[] Mirrored) Canonicalize(Pca3DGate gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        int star = Sites == 1 ? 0 : FirstSite(gate) ?? 0;
        var map = new int[Sites];
        for (int w = 0; w < Sites; w++)
            map[w] = Sites == 1 ? 0 : Table[star * Sites + w];
        if (star == 0)
            return (gate, map, []);
        int inv = Inverse[star];
        var mirrored = new List<string>();
        int Map(int a, string key)
        {
            if (a < 0 || a >= AxisCount) return a;
            if (a < Dimension) return Table[(a / Generators) * Sites + inv] * Generators + a % Generators;
            if (_characters[(a - Dimension) * Sites + star] == -1) mirrored.Add(key);
            return a;
        }
        var output = gate with { AxisX = Map(gate.AxisX, "axisX") };
        if (gate.AxisY is { } y)
            output = output with { AxisY = Map(y, "axisY") };
        bool mx = mirrored.Contains("axisX"), my = mirrored.Contains("axisY");
        if (mx || my)
            output = output.Shape switch
            {
                Pca3DGateShape.Slab when mx && output.Slab is { } slab => output with { Slab = new Pca3DSlab { Lo = -slab.Hi, Hi = -slab.Lo } },
                Pca3DGateShape.Rect when output.Rect is { } r => output with
                {
                    Rect = new Pca3DRect
                    {
                        X0 = mx ? -r.X1 : r.X0, X1 = mx ? -r.X0 : r.X1,
                        Y0 = my ? -r.Y1 : r.Y0, Y1 = my ? -r.Y0 : r.Y1,
                    }
                },
                Pca3DGateShape.Polygon when output.Points is { } points => output with
                {
                    Points = points.Select(p => new Pca3DPoint(mx ? -p.X : p.X, my ? -p.Y : p.Y)).ToArray()
                },
                _ => output,
            };
        return (output, map, mirrored.ToArray());
    }
}

/// <summary>Group tables, sign characters, RELION's Euler conventions and the map rotations of a pca3d run.</summary>
public static class Pca3DSymmetry
{
    /// <summary>Two operators are the same when every entry differs by less than this (Beam's rule).</summary>
    public const double OperatorTolerance = 1e-4;

    /// <summary>Entries within this of 0 or ±1 make an operator a signed permutation (rotated exactly).</summary>
    public const double PermutationTolerance = 1e-5;

    /// <summary>RELION's FLT_EPSILON.</summary>
    private const double FltEpsilon = 1.192092896e-07;

    // ---- Groups ----

    /// <summary>Whether every entry is within 1e-5 of 0 or ±1 with one nonzero per row and column.</summary>
    public static bool IsSignedPermutation(double[] h)
    {
        ArgumentNullException.ThrowIfNull(h);
        Span<int> rows = stackalloc int[3], cols = stackalloc int[3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                double a = Math.Abs(h[i * 3 + j]);
                if (a <= PermutationTolerance) continue;
                if (Math.Abs(a - 1) > PermutationTolerance) return false;
                rows[i]++;
                cols[j]++;
            }
        for (int i = 0; i < 3; i++)
            if (rows[i] != 1 || cols[i] != 1)
                return false;
        return true;
    }

    /// <summary>
    /// table[a·G + b] = the index c with max|h_c − h_a·h_b| &lt; 1e-4 (exactly one) and inverse[a] (table[a][inverse[a]] =
    /// 0). Throws unless the operators are a group with the identity first.
    /// </summary>
    public static (int[] Table, int[] Inverse) GroupTable(IReadOnlyList<double[]> operators)
    {
        ArgumentNullException.ThrowIfNull(operators);
        int G = operators.Count;
        if (G == 0)
            throw new InvalidDataException("The symmetry has no operators.");
        double[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        if (Distance(operators[0], identity) >= 1e-6)
            throw new InvalidDataException("The first symmetry operator must be the identity.");
        var table = new int[G * G];
        var product = new double[9];
        for (int a = 0; a < G; a++)
            for (int b = 0; b < G; b++)
            {
                Multiply(operators[a], operators[b], product);
                int found = -1;
                for (int c = 0; c < G; c++)
                {
                    if (Distance(operators[c], product) < OperatorTolerance)
                    {
                        if (found >= 0)
                            throw new InvalidDataException($"Symmetry operators {found} and {c} coincide.");
                        found = c;
                    }
                }
                if (found < 0)
                    throw new InvalidDataException($"h_{a}·h_{b} is not one of the symmetry operators: they are not a group.");
                table[a * G + b] = found;
            }
        var inverse = new int[G];
        for (int a = 0; a < G; a++)
        {
            int b = 0;
            while (table[a * G + b] != 0) b++;
            inverse[a] = b;
        }
        return (table, inverse);
    }

    private static void Multiply(double[] a, double[] b, double[] output)
    {
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                output[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
    }

    private static double Distance(double[] a, double[] b)
    {
        double d = 0;
        for (int i = 0; i < 9; i++)
            d = Math.Max(d, Math.Abs(a[i] - b[i]));
        return d;
    }

    /// <summary>Whether χ (G values of ±1) is a character: χ(0) = +1 and χ(table[a][b]) = χ(a)·χ(b) for all a, b.</summary>
    public static bool IsCharacter(ReadOnlySpan<int> table, int G, ReadOnlySpan<sbyte> chi)
    {
        if (chi.Length != G || chi[0] != 1)
            return false;
        for (int g = 0; g < G; g++)
            if (chi[g] is not (1 or -1))
                return false;
        for (int a = 0; a < G; a++)
            for (int b = 0; b < G; b++)
                if (chi[table[a * G + b]] != chi[a] * chi[b])
                    return false;
        return true;
    }

    /// <summary>
    /// One generator's sign character from Beam's closure statistics, as the browser's closureCharacter: χ(g) =
    /// sign(gram[g]) (+1 for 0) when the rank is 1 and those signs are a character of the group; otherwise +1
    /// everywhere. Status "none" (G = 1, rank other than 1, or statistics unknown, non-finite or of another length),
    /// "trivial", "signed" or "invalid" (rank 1, not a character).
    /// </summary>
    public static (sbyte[] Character, string Status) ClosureCharacter(ReadOnlySpan<int> table, int G, int? rank,
        IReadOnlyList<double?>? gram)
    {
        var ones = new sbyte[G];
        Array.Fill(ones, (sbyte)1);
        if (G == 1 || rank != 1 || gram == null || gram.Count != G)
            return (ones, "none");
        var chi = new sbyte[G];
        for (int g = 0; g < G; g++)
        {
            if (gram[g] is not { } v || !double.IsFinite(v))
                return (ones, "none");
            chi[g] = v >= 0 ? (sbyte)1 : (sbyte)-1;
        }
        if (!IsCharacter(table, G, chi))
            return (ones, "invalid");
        return (chi, chi.All(c => c == 1) ? "trivial" : "signed");
    }

    /// <summary>
    /// Every generator's sign character (characters[k·G + g]) and status from BeamPca3D's ClosureRank (K values, -1
    /// unknown) and ClosureGram (K·G values, generator-major; null entries unknown). Missing statistics give "none".
    /// </summary>
    public static (sbyte[] Characters, string[] Status) ClosureCharacters(ReadOnlySpan<int> table, int G, int K,
        IReadOnlyList<int>? closureRank, IReadOnlyList<double?>? closureGram)
    {
        var characters = new sbyte[K * G];
        var status = new string[K];
        for (int k = 0; k < K; k++)
        {
            int? rank = closureRank != null && k < closureRank.Count && closureRank[k] >= 0 ? closureRank[k] : null;
            IReadOnlyList<double?>? gram = closureGram != null && closureGram.Count == K * G
                ? closureGram.Skip(k * G).Take(G).ToArray()
                : null;
            var (chi, s) = ClosureCharacter(table, G, rank, gram);
            chi.CopyTo(characters, k * G);
            status[k] = s;
        }
        return (characters, status);
    }

    /// <summary>"1–4, 7, 9" from sorted 1-based site numbers (runs of three or more as ranges).</summary>
    public static string SiteList(IReadOnlyList<int> sites)
    {
        var parts = new List<string>();
        for (int i = 0; i < sites.Count;)
        {
            int j = i;
            while (j + 1 < sites.Count && sites[j + 1] == sites[j] + 1) j++;
            if (j - i >= 2) parts.Add($"{sites[i]}–{sites[j]}");
            else
                for (int t = i; t <= j; t++)
                    parts.Add(sites[t].ToString(CultureInfo.InvariantCulture));
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// The order G of a point group named as Beam and RELION name it: Cn n, Dn 2n, T 12, O 24, I and I1–I4 60; null for
    /// anything else (improper groups, typos).
    /// </summary>
    public static int? GroupOrder(string? symmetry)
    {
        string s = (symmetry ?? "").Trim().ToUpperInvariant();
        if (s.Length == 0) return null;
        static int? Number(string text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 ? n : null;
        return s[0] switch
        {
            'C' => Number(s[1..]),
            'D' => Number(s[1..]) is { } n ? 2 * n : null,
            'T' when s.Length == 1 => 12,
            'O' when s.Length == 1 => 24,
            'I' when s.Length == 1 || (s.Length == 2 && s[1] is >= '1' and <= '4') => 60,
            _ => null,
        };
    }

    // ---- RELION Euler conventions (euler.cpp, double precision) and re-posing ----

    private static double Sgn(double x) => x >= 0 ? 1 : -1;

    /// <summary>RELION's Euler_angles2matrix (degrees in; row-major, reference → particle).</summary>
    public static double[] EulerToMatrix(double rot, double tilt, double psi)
    {
        var A = new double[9];
        EulerToMatrix(rot, tilt, psi, A);
        return A;
    }

    /// <summary><see cref="EulerToMatrix(double, double, double)"/> into 9 values.</summary>
    public static void EulerToMatrix(double rot, double tilt, double psi, Span<double> A)
    {
        const double toRadians = Math.PI / 180.0;
        double alpha = rot * toRadians, beta = tilt * toRadians, gamma = psi * toRadians;
        double ca = Math.Cos(alpha), sa = Math.Sin(alpha), cb = Math.Cos(beta), sb = Math.Sin(beta);
        double cg = Math.Cos(gamma), sg = Math.Sin(gamma);
        double cc = cb * ca, cs = cb * sa, sc = sb * ca, ss = sb * sa;
        A[0] = cg * cc - sg * sa;
        A[1] = cg * cs + sg * ca;
        A[2] = -cg * sb;
        A[3] = -sg * cc - cg * sa;
        A[4] = -sg * cs + cg * ca;
        A[5] = sg * sb;
        A[6] = sc;
        A[7] = ss;
        A[8] = cb;
    }

    /// <summary>RELION's Euler_matrix2angles (row-major in; degrees out).</summary>
    public static (double Rot, double Tilt, double Psi) MatrixToEuler(ReadOnlySpan<double> A)
    {
        const double toDegrees = 180.0 / Math.PI;
        double alpha, beta, gamma;
        double absSb = Math.Sqrt(A[2] * A[2] + A[5] * A[5]);
        if (absSb > 16 * FltEpsilon)
        {
            gamma = Math.Atan2(A[5], -A[2]);
            alpha = Math.Atan2(A[7], A[6]);
            double signSb = Math.Abs(Math.Sin(gamma)) < FltEpsilon
                ? Sgn(-A[2] / Math.Cos(gamma))
                : Math.Sin(gamma) > 0 ? Sgn(A[5]) : -Sgn(A[5]);
            beta = Math.Atan2(signSb * absSb, A[8]);
        }
        else if (Sgn(A[8]) > 0)
        {
            alpha = 0;
            beta = 0;
            gamma = Math.Atan2(-A[3], A[0]);
        }
        else
        {
            alpha = 0;
            beta = Math.PI;
            gamma = Math.Atan2(A[3], -A[0]);
        }
        return (alpha * toDegrees, beta * toDegrees, gamma * toDegrees);
    }

    /// <summary>
    /// Re-poses a particle so that its site w becomes site 1: A' = A·h_wᵀ (B[i,j] = Σ_k A[i,k]·h[j,k]) with A =
    /// EulerToMatrix(rot, tilt, psi), then RELION's Euler_matrix2angles.
    /// </summary>
    public static (double Rot, double Tilt, double Psi) Repose(double rot, double tilt, double psi, ReadOnlySpan<double> h)
    {
        Span<double> A = stackalloc double[9];
        EulerToMatrix(rot, tilt, psi, A);
        return Repose(A, h);
    }

    /// <summary><see cref="Repose(double, double, double, ReadOnlySpan{double})"/> of a pose's matrix A (EulerToMatrix).</summary>
    public static (double Rot, double Tilt, double Psi) Repose(ReadOnlySpan<double> A, ReadOnlySpan<double> h)
    {
        Span<double> B = stackalloc double[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                double sum = 0;
                for (int k = 0; k < 3; k++)
                    sum += A[i * 3 + k] * h[j * 3 + k];
                B[i * 3 + j] = sum;
            }
        return MatrixToEuler(B);
    }

    /// <summary>A re-posed angle as STAR text: 12 decimals at most, no exponent, "0" for |v| &lt; 5e-13 (never "-0").</summary>
    public static string FormatAngle(double value) =>
        Math.Abs(value) < 5e-13 ? "0" : value.ToString("0.############", CultureInfo.InvariantCulture);

    /// <summary><see cref="FormatAngle"/> into UTF-8 bytes; the number of bytes written.</summary>
    public static int FormatAngle(double value, Span<byte> destination)
    {
        if (Math.Abs(value) < 5e-13)
        {
            destination[0] = (byte)'0';
            return 1;
        }
        if (!value.TryFormat(destination, out int written, "0.############", CultureInfo.InvariantCulture))
            throw new ArgumentException("The destination is too short for an angle.", nameof(destination));
        return written;
    }

    // ---- Map rotation (h·V)(x) = V(h x) about voxel N / 2, maps flat [z][y][x] ----

    /// <summary>
    /// How to read h·V for one operator on an N³ map: exact gather tables for a signed permutation (indices modulo N,
    /// bit-identical to Beam), otherwise trilinear interpolation reading zero outside the box.
    /// </summary>
    public sealed class RotationPlan
    {
        internal RotationPlan(int n, bool exact, double[] h)
        {
            N = n;
            Exact = exact;
            H = (double[])h.Clone();
        }

        public int N { get; }
        public bool Exact { get; }
        internal double[] H { get; }

        // Exact: source slice (z) and in-slice offset (y·N + x) contributed by each output coordinate.
        internal int[] SliceX = [], SliceY = [], SliceZ = [], OffsetX = [], OffsetY = [], OffsetZ = [];
    }

    /// <summary>The rotation plan of operator <paramref name="h"/> (9 values, row-major) on N³ maps.</summary>
    public static RotationPlan PrepareRotation(double[] h, int n, bool? exact = null)
    {
        ArgumentNullException.ThrowIfNull(h);
        if (h.Length != 9)
            throw new ArgumentException("An operator needs 9 values.", nameof(h));
        if (n < 1)
            throw new ArgumentOutOfRangeException(nameof(n));
        bool isExact = exact ?? IsSignedPermutation(h);
        var plan = new RotationPlan(n, isExact, h);
        if (!isExact)
            return plan;
        int c = n / 2;
        var slices = new int[3][];
        var offsets = new int[3][];
        for (int axis = 0; axis < 3; axis++)
        {
            slices[axis] = new int[n];
            offsets[axis] = new int[n];
        }
        // Source coordinate i reads output coordinate j(i), where row i of h has its one nonzero, with that sign.
        for (int i = 0; i < 3; i++)
        {
            int j = -1;
            int sign = 0;
            for (int column = 0; column < 3; column++)
            {
                double v = Math.Round(h[i * 3 + column]);
                if (v != 0)
                {
                    j = column;
                    sign = v > 0 ? 1 : -1;
                }
            }
            for (int t = 0; t < n; t++)
            {
                int q = ((sign * (t - c) + c) % n + n) % n;
                if (i == 2) slices[j][t] = q;
                else offsets[j][t] = i == 1 ? q * n : q;
            }
        }
        plan.SliceX = slices[0];
        plan.SliceY = slices[1];
        plan.SliceZ = slices[2];
        plan.OffsetX = offsets[0];
        plan.OffsetY = offsets[1];
        plan.OffsetZ = offsets[2];
        return plan;
    }

    /// <summary>output += scale·(h·source), flat [z][y][x] N³ maps in double precision.</summary>
    public static void GatherAdd(double[] output, ReadOnlySpan<double> source, RotationPlan plan, double scale)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(plan);
        int n = plan.N;
        long voxels = (long)n * n * n;
        if (output.Length != voxels || source.Length != voxels)
            throw new ArgumentException($"Both maps must hold {voxels} voxels.");
        int slice = n * n;
        if (plan.Exact)
        {
            for (int iz = 0; iz < n; iz++)
                for (int iy = 0; iy < n; iy++)
                {
                    int sz = plan.SliceZ[iz] + plan.SliceY[iy], oz = plan.OffsetZ[iz] + plan.OffsetY[iy];
                    int row = (iz * n + iy) * n;
                    for (int ix = 0; ix < n; ix++)
                        output[row + ix] += scale * source[(sz + plan.SliceX[ix]) * slice + oz + plan.OffsetX[ix]];
                }
            return;
        }
        var flat = new FlatVoxels(source.ToArray(), n);
        for (int iz = 0; iz < n; iz++)
            for (int iy = 0; iy < n; iy++)
            {
                int row = (iz * n + iy) * n;
                for (int ix = 0; ix < n; ix++)
                    output[row + ix] += scale * Trilinear(plan, ix, iy, iz, in flat);
            }
    }

    /// <summary>output += (float)(scale·(h·source)), N³ maps as N slices of N·N floats (Warp's layout).</summary>
    public static void GatherAdd(float[][] output, float[][] source, RotationPlan plan, double scale)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(plan);
        int n = plan.N;
        if (output.Length != n || source.Length != n || output.Any(s => s.Length != n * n) || source.Any(s => s.Length != n * n))
            throw new ArgumentException($"Both maps must be {n}×{n}×{n}.");
        if (plan.Exact)
        {
            for (int iz = 0; iz < n; iz++)
            {
                float[] target = output[iz];
                for (int iy = 0; iy < n; iy++)
                {
                    int sz = plan.SliceZ[iz] + plan.SliceY[iy], oz = plan.OffsetZ[iz] + plan.OffsetY[iy];
                    int row = iy * n;
                    for (int ix = 0; ix < n; ix++)
                        target[row + ix] += (float)(scale * source[sz + plan.SliceX[ix]][oz + plan.OffsetX[ix]]);
                }
            }
            return;
        }
        var slices = new SliceVoxels(source, n);
        for (int iz = 0; iz < n; iz++)
        {
            float[] target = output[iz];
            for (int iy = 0; iy < n; iy++)
            {
                int row = iy * n;
                for (int ix = 0; ix < n; ix++)
                    target[row + ix] += (float)(scale * Trilinear(plan, ix, iy, iz, in slices));
            }
        }
    }

    private interface IVoxels
    {
        double Read(int z, int y, int x);
    }

    private readonly struct FlatVoxels(double[] values, int n) : IVoxels
    {
        public double Read(int z, int y, int x) => values[(z * n + y) * n + x];
    }

    private readonly struct SliceVoxels(float[][] slices, int n) : IVoxels
    {
        public double Read(int z, int y, int x) => slices[z][y * n + x];
    }

    /// <summary>Trilinear value of the source at h·p + c, p = (ix − c, iy − c, iz − c), reading zero outside the box.</summary>
    private static double Trilinear<TVoxels>(RotationPlan plan, int ix, int iy, int iz, in TVoxels voxels)
        where TVoxels : struct, IVoxels
    {
        int n = plan.N, c = n / 2;
        double[] h = plan.H;
        double px = ix - c, py = iy - c, pz = iz - c;
        double qx = h[0] * px + h[1] * py + h[2] * pz + c;
        double qy = h[3] * px + h[4] * py + h[5] * pz + c;
        double qz = h[6] * px + h[7] * py + h[8] * pz + c;
        double fx = Math.Floor(qx), fy = Math.Floor(qy), fz = Math.Floor(qz);
        double tx = qx - fx, ty = qy - fy, tz = qz - fz;
        int x0 = (int)fx, y0 = (int)fy, z0 = (int)fz, x1 = x0 + 1, y1 = y0 + 1, z1 = z0 + 1;
        var read = voxels;
        double At(int z, int y, int x) =>
            x >= 0 && y >= 0 && z >= 0 && x < n && y < n && z < n ? read.Read(z, y, x) : 0;
        double c00 = At(z0, y0, x0) + tx * (At(z0, y0, x1) - At(z0, y0, x0));
        double c01 = At(z0, y1, x0) + tx * (At(z0, y1, x1) - At(z0, y1, x0));
        double c10 = At(z1, y0, x0) + tx * (At(z1, y0, x1) - At(z1, y0, x0));
        double c11 = At(z1, y1, x0) + tx * (At(z1, y1, x1) - At(z1, y1, x0));
        double c0 = c00 + ty * (c01 - c00);
        double c1 = c10 + ty * (c11 - c10);
        return c0 + tz * (c1 - c0);
    }
}
