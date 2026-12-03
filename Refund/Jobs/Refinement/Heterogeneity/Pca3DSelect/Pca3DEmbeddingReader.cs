using Refund.Utils;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

/// <summary>
/// Reads <c>pca3d_embedding.npz</c> row by row in constant memory: each row's symmetry copy, validity, half,
/// amplitude and latents, refilled in blocks of <see cref="BlockRows"/> rows from one reader per array. <c>valid</c>
/// and <c>embedding</c> ([rows, D]) are required; without <c>copy</c> every row is copy 0, without <c>half</c> the
/// half is -1, and without <c>amplitude</c> it is NaN (so amplitude filters exclude the row).
/// </summary>
/// <remarks>
/// Formats (contract §2.1): <c>closure</c> (the current Beam: <c>operators</c> [G, 3, 3] f8 and <c>latent_site</c> /
/// <c>latent_generator</c> [D], one row per particle, D = G·K site-major latents), <c>copies</c> (an older Beam: a
/// <c>copy</c> array, a row per symmetry copy) and <c>plain</c> (neither). The small layout arrays are read in full
/// when the reader opens; their consistency with the component maps is the caller's to check.
/// </remarks>
internal sealed class Pca3DEmbeddingReader : IDisposable
{
    public const int BlockRows = 4096;

    private readonly NpyRowReader _copy, _valid, _half, _amplitude, _embedding;
    private readonly long[] _copies;
    private readonly bool[] _valids;
    private readonly int[] _halves;
    private readonly double[] _amplitudes, _latents;
    private int _blockLength, _index = -1;

    private Pca3DEmbeddingReader(string path, NpyRowReader copy, NpyRowReader valid, NpyRowReader half,
        NpyRowReader amplitude, NpyRowReader embedding, double[][] operators, long[] latentSite, long[] latentGenerator)
    {
        Path = path;
        _copy = copy;
        _valid = valid;
        _half = half;
        _amplitude = amplitude;
        _embedding = embedding;
        Operators = operators;
        LatentSite = latentSite;
        LatentGenerator = latentGenerator;
        Format = copy != null ? "copies" : operators != null || latentSite != null ? "closure" : "plain";
        if (embedding.Header.Shape.Count != 2)
            throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: 'embedding' must be a [rows, components] array.");
        ComponentCount = embedding.ElementsPerRow;
        if (ComponentCount < 1)
            throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: 'embedding' has no components.");
        foreach (var scalar in new[] { copy, valid, half, amplitude })
            if (scalar != null && scalar.ElementsPerRow != 1)
                throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: '{scalar.Key}' must hold one value per row.");
        RowCount = NpzReader.CommonRowCount(new[] { copy, valid, half, amplitude, embedding }.Where(r => r != null).ToArray());
        _copies = new long[BlockRows];
        _valids = new bool[BlockRows];
        _halves = new int[BlockRows];
        _amplitudes = new double[BlockRows];
        _latents = new double[BlockRows * ComponentCount];
    }

    public string Path { get; }
    public long RowCount { get; }

    /// <summary>Latent columns per row, D (K for one site; the round-2 name).</summary>
    public int ComponentCount { get; }

    /// <summary>Latent columns per row, D.</summary>
    public int LatentCount => ComponentCount;

    /// <summary>"closure", "copies" or "plain" (contract §2.1).</summary>
    public string Format { get; }

    /// <summary>The symmetry operators, G of them, 9 values each (row-major); null without an 'operators' array.</summary>
    public double[][] Operators { get; }

    /// <summary>Each latent column's 0-based site and generator; null without those arrays.</summary>
    public long[] LatentSite { get; }
    public long[] LatentGenerator { get; }
    public bool HasCopy => _copy != null;
    public bool HasHalf => _half != null;
    public bool HasAmplitude => _amplitude != null;

    /// <summary>Rows consumed by <see cref="Next"/> so far.</summary>
    public long RowsRead { get; private set; }

    public static Pca3DEmbeddingReader Open(string path)
    {
        var opened = new List<NpyRowReader>();
        try
        {
            using var archive = NpzReader.Open(path);
            NpyRowReader Rows(string key, bool required)
            {
                if (!archive.Contains(key))
                    return required
                        ? throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} has no '{key}' array.")
                        : null;
                var reader = archive.OpenRows(key);
                opened.Add(reader);
                return reader;
            }
            string name = System.IO.Path.GetFileName(path);
            double[][] operators = null;
            if (archive.Contains("operators"))
            {
                using var reader = archive.OpenRows("operators");
                var shape = reader.Header.Shape;
                if (shape.Count != 3 || shape[1] != 3 || shape[2] != 3 || shape[0] < 1 || shape[0] > 1000)
                    throw new InvalidDataException($"{name}: 'operators' must be a [sites, 3, 3] array.");
                var values = new double[reader.RowCount * 9];
                if (reader.ReadRows(values.AsSpan()) != reader.RowCount)
                    throw new InvalidDataException($"'operators' in {name} ended early.");
                operators = Enumerable.Range(0, (int)reader.RowCount).Select(g => values.AsSpan(g * 9, 9).ToArray()).ToArray();
            }
            long[] Column(string key)
            {
                if (!archive.Contains(key)) return null;
                using var reader = archive.OpenRows(key);
                if (reader.Header.Shape.Count != 1 || reader.RowCount > 1 << 20)
                    throw new InvalidDataException($"{name}: '{key}' must be a one-dimensional array.");
                var values = new long[reader.RowCount];
                if (values.Length > 0 && reader.ReadRows(values.AsSpan()) != values.Length)
                    throw new InvalidDataException($"'{key}' in {name} ended early.");
                return values;
            }
            var latentSite = Column("latent_site");
            var latentGenerator = Column("latent_generator");
            var copy = Rows("copy", false);
            var valid = Rows("valid", true);
            var half = Rows("half", false);
            var amplitude = Rows("amplitude", false);
            var embedding = Rows("embedding", true);
            return new Pca3DEmbeddingReader(path, copy, valid, half, amplitude, embedding, operators, latentSite, latentGenerator);
        }
        catch
        {
            foreach (var reader in opened)
                reader.Dispose();
            throw;
        }
    }

    /// <summary>Advances to the next row; false after the last.</summary>
    public bool Next()
    {
        if (++_index < _blockLength)
        {
            RowsRead++;
            return true;
        }
        int rows = _embedding.ReadRows(_latents.AsSpan());
        if (rows == 0)
        {
            _index = _blockLength = 0;
            return false;
        }
        Fill(_valid, _valids.AsSpan(0, rows));
        if (_copy != null) Fill(_copy, _copies.AsSpan(0, rows));
        if (_half != null) Fill(_half, _halves.AsSpan(0, rows));
        if (_amplitude != null) Fill(_amplitude, _amplitudes.AsSpan(0, rows));
        _blockLength = rows;
        _index = 0;
        RowsRead++;
        return true;
    }

    private static void Fill(NpyRowReader reader, Span<bool> destination) => Check(reader, reader.ReadRows(destination), destination.Length);
    private static void Fill(NpyRowReader reader, Span<long> destination) => Check(reader, reader.ReadRows(destination), destination.Length);
    private static void Fill(NpyRowReader reader, Span<int> destination) => Check(reader, reader.ReadRows(destination), destination.Length);
    private static void Fill(NpyRowReader reader, Span<double> destination) => Check(reader, reader.ReadRows(destination), destination.Length);

    private static void Check(NpyRowReader reader, int read, int expected)
    {
        if (read != expected)
            throw new InvalidDataException($"'{reader.Key}' in {System.IO.Path.GetFileName(reader.FilePath)} ended early.");
    }

    /// <summary>The current row's 0-based symmetry copy; 0 without a 'copy' array.</summary>
    public long Copy => _copy != null ? _copies[_index] : 0;

    public bool Valid => _valids[_index];

    /// <summary>The current row's 0-based half; -1 without a 'half' array.</summary>
    public int Half => _half != null ? _halves[_index] : -1;

    /// <summary>The current row's amplitude; NaN without an 'amplitude' array.</summary>
    public double Amplitude => _amplitude != null ? _amplitudes[_index] : double.NaN;

    public ReadOnlySpan<double> Latents => _latents.AsSpan(_index * ComponentCount, ComponentCount);

    public void Dispose()
    {
        _copy?.Dispose();
        _valid.Dispose();
        _half?.Dispose();
        _amplitude?.Dispose();
        _embedding.Dispose();
    }
}
