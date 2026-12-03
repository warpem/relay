using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Refund.Utils;

namespace Refund.Tests.Utils;

/// <summary>
/// The fixtures come from Refund.Tests/TestData/pca3d/make_fixtures.py (numpy's savez and savez_compressed, the
/// layout beam pca3d writes, every .npy version, and a hand-built full-ZIP64 archive); these tests mirror its
/// formulas.
/// </summary>
public sealed class NpzReaderTests : IDisposable
{
    private static readonly string[] DtypeKeys =
    [
        "f8_2d", "f8_3d", "f4_1d", "f2_1d", "i8_1d", "i8_small", "i8_unsafe", "u8_1d", "i4_1d", "i2_1d", "u4_1d", "u2_1d",
        "u1_1d", "i1_1d", "b1_1d", "empty_f8", "empty_f4_2d", "scalar_f8", "scalar_i8", "rows_f8", "f8_big_endian", "f8_fortran",
    ];

    private static readonly Dictionary<string, (long[] Shape, double[] Values)> Expected = new()
    {
        ["f8_2d"] = (new long[] { 5, 3 }, Range(15, i => i * 0.25 - 1.5)),
        ["f8_3d"] = (new long[] { 2, 3, 4 }, Range(24, i => i * 0.125)),
        ["f4_1d"] = (new long[] { 7 }, Range(7, i => i * 1.5 - 2)),
        ["f2_1d"] = (new long[] { 10 }, new[] { 0, 1, -2, 0.5, 65504, Math.Pow(2, -24), -Math.Pow(2, -14), double.PositiveInfinity, double.NegativeInfinity, double.NaN }),
        ["i8_1d"] = (new long[] { 7 }, new[] { -3, 0, 5, Math.Pow(2, 40), -Math.Pow(2, 40), 9007199254740991, -9007199254740991 }),
        ["i8_small"] = (new long[] { 3, 2 }, new double[] { 0, 1, 2, -3, 4, 5 }),
        ["u8_1d"] = (new long[] { 3 }, new double[] { 0, 7, 9007199254740991 }),
        ["i4_1d"] = (new long[] { 5 }, new double[] { int.MinValue, -1, 0, 1, int.MaxValue }),
        ["i2_1d"] = (new long[] { 4 }, new double[] { -32768, -1, 0, 32767 }),
        ["u4_1d"] = (new long[] { 3 }, new double[] { 0, 1, uint.MaxValue }),
        ["u2_1d"] = (new long[] { 3 }, new double[] { 0, 1, 65535 }),
        ["u1_1d"] = (new long[] { 3 }, new double[] { 0, 1, 255 }),
        ["i1_1d"] = (new long[] { 4 }, new double[] { -128, -1, 0, 127 }),
        ["b1_1d"] = (new long[] { 5 }, new double[] { 1, 0, 1, 1, 0 }),
        ["empty_f8"] = (new long[] { 0 }, Array.Empty<double>()),
        ["empty_f4_2d"] = (new long[] { 0, 3 }, Array.Empty<double>()),
        ["scalar_f8"] = (Array.Empty<long>(), new[] { 2.5 }),
        ["scalar_i8"] = (Array.Empty<long>(), new double[] { 7 }),
        ["rows_f8"] = (new long[] { 1000, 4 }, Range(4000, i => i * 0.5)),
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-npz-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("dtypes_stored.npz")]
    [InlineData("dtypes_compressed.npz")]
    public void ReadsEveryDtypeAsDouble(string name)
    {
        using NpzReader npz = NpzReader.Open(Fixture(name));
        Assert.Equal(DtypeKeys, npz.Keys);
        foreach ((string key, (long[] shape, double[] values)) in Expected)
        {
            NpyHeader header = npz.GetHeader(key);
            Assert.Equal(shape, header.Shape);
            Assert.Equal(values, ReadAll(npz, key));
        }
    }

    [Theory]
    [InlineData("dtypes_stored.npz")]
    [InlineData("dtypes_compressed.npz")]
    public void ReadsOtherTypesAndChecksIntegerRanges(string name)
    {
        using NpzReader npz = NpzReader.Open(Fixture(name));
        using (NpyRowReader reader = npz.OpenRows("f8_2d"))
        {
            var values = new float[15];
            Assert.Equal(5, reader.ReadRows(values));
            Assert.Equal(Range(15, i => i * 0.25 - 1.5).Select(v => (float)v), values);
        }
        Assert.Equal(new[] { 0, 1, 2, -3, 4, 5 }, ReadInts(npz, "i8_small"));
        Assert.Equal(new[] { -3L, 0, 5, 1L << 40, -(1L << 40), (1L << 53) - 1, -((1L << 53) - 1) }, ReadLongs(npz, "i8_1d"));
        Assert.Equal(new[] { 1L, (1L << 53) + 1 }, ReadLongs(npz, "i8_unsafe"));
        Assert.Equal(new[] { 0L, 1, uint.MaxValue }, ReadLongs(npz, "u4_1d"));
        Assert.Equal(new[] { true, false, true, true, false }, ReadBools(npz, "b1_1d"));
        Assert.Equal(new[] { false, true, true }, ReadBools(npz, "u1_1d"));

        using (NpyRowReader reader = npz.OpenRows("i8_1d"))
        {
            var error = Assert.Throws<OverflowException>(() => reader.ReadRows(new int[7]));
            Assert.Contains("i8_1d[3]", error.Message);
            Assert.Contains("1099511627776 does not fit in int", error.Message);
            Assert.Throws<InvalidOperationException>(() => reader.ReadRows(new int[7]));
        }
        using (NpyRowReader reader = npz.OpenRows("i8_unsafe"))
        {
            var error = Assert.Throws<OverflowException>(() => reader.ReadRows(new double[2]));
            Assert.Contains("i8_unsafe[1]", error.Message);
            Assert.Contains("9007199254740993 does not fit in double", error.Message);
        }
        using (NpyRowReader reader = npz.OpenRows("f8_2d"))
        {
            Assert.Throws<InvalidCastException>(() => reader.ReadRows(new int[15]));
            Assert.Throws<InvalidCastException>(() => reader.ReadRows(new long[15]));
            Assert.Throws<InvalidCastException>(() => reader.ReadRows(new bool[15]));
            Assert.Equal(0, reader.RowsRead);
            Assert.Equal(5, reader.ReadRows(new double[15]));
        }
    }

    [Theory]
    [InlineData("dtypes_stored.npz")]
    [InlineData("dtypes_compressed.npz")]
    public void DescribesShapesAndRefusesWhatItCannotRead(string name)
    {
        using NpzReader npz = NpzReader.Open(Fixture(name));
        NpyHeader cube = npz.GetHeader("f8_3d");
        Assert.Equal(("<f8", NpyElementType.Float64, 8), (cube.Descr, cube.ElementType, cube.ItemSize));
        Assert.Equal((2L, 12, 24L, 192L), (cube.RowCount, cube.ElementsPerRow, cube.ElementCount, cube.DataLength));
        NpyHeader scalar = npz.GetHeader("scalar_i8.npy");
        Assert.Equal((1L, 1, NpyElementType.Int64), (scalar.RowCount, scalar.ElementsPerRow, scalar.ElementType));
        NpyHeader empty = npz.GetHeader("empty_f4_2d");
        Assert.Equal((0L, 3, 0L), (empty.RowCount, empty.ElementsPerRow, empty.ElementCount));
        Assert.Equal(NpyElementType.Float16, npz.GetHeader("f2_1d").ElementType);
        Assert.Equal(NpyElementType.Bool, npz.GetHeader("b1_1d").ElementType);

        Assert.Contains("big-endian ('>f8')", Assert.Throws<NotSupportedException>(() => npz.GetHeader("f8_big_endian")).Message);
        Assert.Contains("Fortran order", Assert.Throws<NotSupportedException>(() => npz.OpenRows("f8_fortran")).Message);
        Assert.Throws<KeyNotFoundException>(() => npz.GetHeader("missing"));
        Assert.True(npz.Contains("rows_f8"));
        Assert.True(npz.Contains("rows_f8.npy"));
        Assert.False(npz.Contains("missing"));

        using NpyRowReader rows = npz.OpenRows("rows_f8");
        Assert.Throws<ArgumentException>(() => rows.ReadRows(new double[3]));
        using NpyRowReader none = npz.OpenRows("empty_f8");
        Assert.Equal(0, none.ReadRows(new double[4]));
    }

    [Fact]
    public void SkipsRowsAndReadsTheRestInReusedBlocks()
    {
        using NpzReader npz = NpzReader.Open(Fixture("dtypes_compressed.npz"));
        using NpyRowReader reader = npz.OpenRows("rows_f8");
        reader.SkipRows(100);
        Assert.Equal(900, reader.RowsRemaining);
        var values = new List<double>();
        int blocks = 0;
        foreach (ReadOnlyMemory<double> block in reader.ReadBlocks(64))
        {
            Assert.True(block.Length <= 64 * 4);
            values.AddRange(block.ToArray());
            blocks++;
        }
        Assert.Equal(15, blocks);
        Assert.Equal(Range(3600, i => (400 + i) * 0.5), values);
        Assert.Equal(1000, reader.RowsRead);
        Assert.Equal(0, reader.ReadRows(new double[4]));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.SkipRows(1));
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.ReadRows(new double[4]));
    }

    [Fact]
    public void WalksBeamEmbeddingArraysInLockstep()
    {
        using NpzReader npz = NpzReader.Open(Fixture("beam_embedding.npz"));
        Assert.Equal(new[]
        {
            "rows", "copy", "half", "amplitude", "amplitude_sd", "embedding", "embedding_covariance", "model_embedding",
            "model_embedding_covariance", "data_embedding", "data_embedding_covariance", "noise_inflation", "log_evidence",
            "held_out_log_evidence", "valid", "copy_weight",
        }, npz.Keys);
        Assert.Equal(NpyElementType.Float32, npz.GetHeader("noise_inflation").ElementType);
        using NpyRowReader rows = npz.OpenRows("rows"), copy = npz.OpenRows("copy"), valid = npz.OpenRows("valid"),
            embedding = npz.OpenRows("embedding"), covariance = npz.OpenRows("embedding_covariance");
        Assert.Equal(240, NpzReader.CommonRowCount(rows, copy, valid, embedding, covariance));
        Assert.Equal((3, 9), (embedding.ElementsPerRow, covariance.ElementsPerRow));

        const int block = 7;
        var physical = new long[block];
        var copies = new int[block];
        var flags = new bool[block];
        var z = new double[block * 3];
        var s = new double[block * 9];
        int seen = 0, firstCopies = 0;
        for (int n; (n = rows.ReadRows(physical)) > 0; seen += n)
        {
            Assert.Equal(n, copy.ReadRows(copies.AsSpan(0, n)));
            Assert.Equal(n, valid.ReadRows(flags.AsSpan(0, n)));
            Assert.Equal(n, embedding.ReadRows(z.AsSpan(0, n * 3)));
            Assert.Equal(n, covariance.ReadRows(s.AsSpan(0, n * 9)));
            for (int i = 0; i < n; i++)
            {
                int r = seen + i;
                Assert.Equal((long)(r / 2), physical[i]);
                Assert.Equal(r % 2, copies[i]);
                Assert.Equal(r % 7 != 3, flags[i]);
                for (int k = 0; k < 3; k++)
                    Assert.Equal(0.01 * r - 0.5 * k, z[i * 3 + k]);
                for (int a = 0; a < 3; a++)
                    for (int b = 0; b < 3; b++)
                        Assert.Equal(0.001 * r + (a == b ? 1.0 : 0.0) + (a == b ? 0.0 : 0.1 * (a + b)), s[i * 9 + a * 3 + b]);
                if (copies[i] == 0)
                    firstCopies++;
            }
        }
        Assert.Equal(240, seen);
        Assert.Equal(120, firstCopies);
        Assert.All(new[] { copy, valid, embedding, covariance }, reader => Assert.Equal(0, reader.RowsRemaining));
        // Row readers outlive the archive they came from: each has its own file stream.
        using NpyRowReader weights = OpenDensity("weights");
        Assert.Equal(new[] { 0.5, 0.3, 0.2 }, ReadRemaining(weights));
        Assert.Contains("weights has 3", Assert.Throws<InvalidDataException>(() => NpzReader.CommonRowCount(rows, weights)).Message);
    }

    [Fact]
    public void ReadsBeamDensityScalarsAndMatrices()
    {
        using NpzReader npz = NpzReader.Open(Fixture("beam_density.npz"));
        Assert.Equal(new long[] { 1, 2, 4, 8 }, ReadLongs(npz, "candidates"));
        NpyHeader points = npz.GetHeader("points");
        Assert.Empty(points.Shape);
        Assert.Equal(new[] { 240L }, ReadLongs(npz, "points"));
        Assert.Equal(new[] { 0.5 }, ReadAll(npz, "noise_inflation_power"));
        Assert.Equal(new[] { 0.5, 0.3, 0.2 }, ReadAll(npz, "weights"));
        Assert.Equal(Range(9, i => i * 0.1), ReadAll(npz, "means"));
        Assert.Equal(new long[] { 3, 3, 3 }, npz.GetHeader("covariances").Shape);
        double[] covariances = ReadAll(npz, "covariances");
        Assert.Equal((2 + 1) * 0.01, covariances[2 * 9 + 4]);
        Assert.Equal(0, covariances[1]);
    }

    [Fact]
    public void ReadsEveryNpyVersionAndFullZip64Archives()
    {
        using (NpzReader versions = NpzReader.Open(Fixture("npy_versions.npz")))
            foreach (int major in new[] { 1, 2, 3 })
                Assert.Equal(Range(6, i => i + major), ReadAll(versions, $"v{major}"));
        using NpzReader zip64 = NpzReader.Open(Fixture("zip64_small.npz"));
        Assert.Equal(new[] { "a", "b", "c" }, zip64.Keys);
        Assert.Equal(Range(8, i => i * 1.25), ReadAll(zip64, "a"));
        Assert.Equal(Range(10, i => i - 5), ReadAll(zip64, "b"));
        Assert.Equal(new[] { true, true, false }, ReadBools(zip64, "c"));
    }

    [Theory]
    [InlineData("python_zip64.npz")]
    [InlineData("python_zip64_compressed.npz")]
    public void ReadsArchivesPythonWritesInZip64Form(string name)
    {
        // Central ZIP64 extras on some entries, a ZIP64 end record and locator, and an end record that is not saturated.
        using NpzReader npz = NpzReader.Open(Fixture(name));
        Assert.Equal(new[] { "copy", "embedding", "valid", "small" }, npz.Keys);
        Assert.Equal(Enumerable.Range(0, 300).Select(r => (long)(r % 2)).ToArray(), ReadLongs(npz, "copy"));
        Assert.Equal(new long[] { 300, 3 }, npz.GetHeader("embedding").Shape);
        Assert.Equal(Range(900, i => i * 0.5), ReadAll(npz, "embedding"));
        Assert.Equal(Enumerable.Range(0, 300).Select(r => r % 5 != 1).ToArray(), ReadBools(npz, "valid"));
        Assert.Equal(Range(3, i => i), ReadAll(npz, "small"));

        using NpyRowReader rows = npz.OpenRows("embedding");
        rows.SkipRows(290);
        var tail = new double[30];
        Assert.Equal(10, rows.ReadRows(tail));
        Assert.Equal(Range(30, i => (870 + i) * 0.5), tail);
    }

    [Fact]
    public void ReadsADeflatedEntryLargerThanItsFirstCompressedBlock()
    {
        using NpzReader npz = NpzReader.Open(Fixture("deflated_large.npz"));
        Assert.Equal(new long[] { 8192 }, npz.GetHeader("noise").Shape);
        long[] noise = ReadLongs(npz, "noise");
        for (int i = 0; i < noise.Length; i++)
            Assert.True(noise[i] == (long)(((ulong)i * 2654435761UL + 12345UL) & 0xFFFFFFFFUL), $"noise[{i}] = {noise[i]}");
        Assert.Equal(Range(5, i => i - 2), ReadAll(npz, "after"));
    }

    [Fact]
    public void ParsesHeaderDictsAndRejectsMalformedOnes()
    {
        byte[] python2 = NpyBytes("{'descr': '<i4', 'fortran_order': False, 'shape': (3L, 4L), }", 2);
        using (var stream = new MemoryStream(python2))
        {
            NpyHeader header = NpyHeader.Read(stream);
            Assert.Equal(new long[] { 3, 4 }, header.Shape);
            Assert.Equal(python2.Length, header.HeaderLength);
            Assert.Equal(python2.Length, stream.Position);
        }
        Assert.Throws<NotSupportedException>(() => NpyHeader.Read(new MemoryStream(NpyBytes("{'descr': [('x', '<f4')], 'fortran_order': False, 'shape': (2,), }", 1))));
        Assert.Throws<NotSupportedException>(() => NpyHeader.Read(new MemoryStream(NpyBytes("{'descr': '<c16', 'fortran_order': False, 'shape': (2,), }", 1))));
        Assert.Throws<InvalidDataException>(() => NpyHeader.Read(new MemoryStream(NpyBytes("{'descr': '<f8', 'shape': (2,), }", 1))));
        Assert.Throws<InvalidDataException>(() => NpyHeader.Read(new MemoryStream(NpyBytes("{'descr': '<f8', 'fortran_order': False, 'shape': (-2,), }", 1))));
        byte[] future = NpyBytes("{'descr': '<f8', 'fortran_order': False, 'shape': (2,), }", 2);
        future[6] = 4;
        Assert.Throws<NotSupportedException>(() => NpyHeader.Read(new MemoryStream(future)));
        Assert.Throws<InvalidDataException>(() => NpyHeader.Read(new MemoryStream(new byte[64])));
        Assert.Throws<InvalidDataException>(() => NpyHeader.Read(new MemoryStream(python2, 0, 40)));
    }

    [Fact]
    public void StreamsLargeArraysInConstantMemory()
    {
        // 2.5 million rows per array (20 MB each, deflated), read in lockstep through small buffers.
        const int rows = 2_500_000;
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "large.npz");
        using (var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
        {
            WriteEntry(archive, "values", "<f8", rows, (span, i) => BinaryPrimitives.WriteDoubleLittleEndian(span, i * 0.5));
            WriteEntry(archive, "labels", "<i8", rows, (span, i) => BinaryPrimitives.WriteInt64LittleEndian(span, i % 5));
        }
        using NpzReader npz = NpzReader.Open(path);
        using NpyRowReader values = npz.OpenRows("values"), labels = npz.OpenRows("labels");
        Assert.Equal(rows, NpzReader.CommonRowCount(values, labels));
        var v = new double[4096];
        var l = new int[4096];
        long before = GC.GetAllocatedBytesForCurrentThread(), seen = 0, mismatches = 0;
        for (int n; (n = values.ReadRows(v)) > 0; seen += n)
        {
            labels.ReadRows(l.AsSpan(0, n));
            for (int i = 0; i < n; i++)
                if (v[i] != (seen + i) * 0.5 || l[i] != (seen + i) % 5)
                    mismatches++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(rows, seen);
        Assert.Equal(0, mismatches);
        Assert.True(allocated < 4 << 20, $"Reading 40 MB of arrays allocated {allocated} bytes");
    }

    private delegate void ElementWriter(Span<byte> destination, long index);

    private static double[] ReadRemaining(NpyRowReader reader)
    {
        var values = new double[reader.RowsRemaining * reader.ElementsPerRow];
        reader.ReadRows(values);
        return values;
    }

    private static NpyRowReader OpenDensity(string key)
    {
        using NpzReader density = NpzReader.Open(Fixture("beam_density.npz"));
        return density.OpenRows(key);
    }

    private static void WriteEntry(ZipArchive archive, string key, string descr, int rows, ElementWriter write)
    {
        using Stream stream = archive.CreateEntry(key + ".npy", CompressionLevel.Fastest).Open();
        stream.Write(NpyBytes($"{{'descr': '{descr}', 'fortran_order': False, 'shape': ({rows},), }}", 1));
        var buffer = new byte[8 * 8192];
        for (long i = 0; i < rows;)
        {
            int n = (int)Math.Min(8192, rows - i);
            for (int j = 0; j < n; j++)
                write(buffer.AsSpan(8 * j, 8), i + j);
            stream.Write(buffer, 0, 8 * n);
            i += n;
        }
    }

    private static byte[] NpyBytes(string dict, int version)
    {
        int prelude = version == 1 ? 10 : 12;
        int total = (prelude + dict.Length + 1 + 63) / 64 * 64;
        string text = dict.PadRight(total - prelude - 1) + "\n";
        var bytes = new byte[total];
        new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', (byte)version, 0 }.CopyTo(bytes, 0);
        if (version == 1)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)text.Length);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)text.Length);
        Encoding.Latin1.GetBytes(text).CopyTo(bytes, prelude);
        return bytes;
    }

    private static double[] ReadAll(NpzReader npz, string key)
    {
        using NpyRowReader reader = npz.OpenRows(key);
        var values = new double[reader.Header.ElementCount];
        int rows = reader.ReadRows(values);
        Assert.Equal(reader.RowCount, rows);
        Assert.Equal(0, reader.RowsRemaining);
        return values;
    }

    private static long[] ReadLongs(NpzReader npz, string key)
    {
        using NpyRowReader reader = npz.OpenRows(key);
        var values = new long[reader.Header.ElementCount];
        reader.ReadRows(values);
        return values;
    }

    private static int[] ReadInts(NpzReader npz, string key)
    {
        using NpyRowReader reader = npz.OpenRows(key);
        var values = new int[reader.Header.ElementCount];
        reader.ReadRows(values);
        return values;
    }

    private static bool[] ReadBools(NpzReader npz, string key)
    {
        using NpyRowReader reader = npz.OpenRows(key);
        var values = new bool[reader.Header.ElementCount];
        reader.ReadRows(values);
        return values;
    }

    private static double[] Range(int count, Func<int, double> value) => Enumerable.Range(0, count).Select(value).ToArray();

    private static string Fixture(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Refund.Tests", "TestData", "pca3d", name)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, "Refund.Tests", "TestData", "pca3d", name);
    }
}
