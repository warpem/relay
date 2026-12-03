using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Refund.Tests.Jobs;

/// <summary>Fixture lookup and small writers for the pca3d export tests.</summary>
internal static class Pca3DTestData
{
    /// <summary>A path under Refund.Tests/TestData/pca3d, found above the test binaries.</summary>
    public static string Path(params string[] relative)
    {
        string[] parts = ["Refund.Tests", "TestData", "pca3d", .. relative];
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !System.IO.Path.Exists(System.IO.Path.Combine([directory.FullName, .. parts])))
            directory = directory.Parent;
        if (directory == null)
            throw new FileNotFoundException($"{System.IO.Path.Combine(parts)} not found above {AppContext.BaseDirectory}");
        return System.IO.Path.Combine([directory.FullName, .. parts]);
    }

    public static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)), true);
    }

    /// <summary>A JSON number, or the strings NaN, Infinity and -Infinity.</summary>
    public static double Number(JsonElement element) => element.ValueKind == JsonValueKind.String
        ? element.GetString() switch
        {
            "NaN" => double.NaN,
            "Infinity" => double.PositiveInfinity,
            "-Infinity" => double.NegativeInfinity,
            var other => throw new FormatException(other),
        }
        : element.GetDouble();

    public sealed record NpyArray(string Descr, long[] Shape, byte[] Data);

    public static NpyArray Float64(double[] values, params long[] shape) =>
        new("<f8", shape.Length == 0 ? [values.Length] : shape, Bytes(values.Length * 8, (span, i) => BinaryPrimitives.WriteDoubleLittleEndian(span, values[i]), 8));

    public static NpyArray Int64(long[] values) =>
        new("<i8", [values.Length], Bytes(values.Length * 8, (span, i) => BinaryPrimitives.WriteInt64LittleEndian(span, values[i]), 8));

    public static NpyArray Bool(bool[] values) => new("|b1", [values.Length], values.Select(v => v ? (byte)1 : (byte)0).ToArray());

    private static byte[] Bytes(int length, SpanWriter write, int itemSize)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length / itemSize; i++)
            write(bytes.AsSpan(i * itemSize, itemSize), i);
        return bytes;
    }

    private delegate void SpanWriter(Span<byte> span, int index);

    /// <summary>Writes an .npz as numpy's savez does (stored .npy entries, version 1 headers).</summary>
    public static void WriteNpz(string path, IReadOnlyDictionary<string, NpyArray> arrays)
    {
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (key, array) in arrays)
        {
            var entry = zip.CreateEntry(key + ".npy", CompressionLevel.NoCompression);
            using var output = entry.Open();
            string shape = array.Shape.Length == 1
                ? $"({array.Shape[0].ToString(CultureInfo.InvariantCulture)},)"
                : "(" + string.Join(", ", array.Shape.Select(s => s.ToString(CultureInfo.InvariantCulture))) + ")";
            string dict = $"{{'descr': '{array.Descr}', 'fortran_order': False, 'shape': {shape}, }}";
            int padding = (64 - (10 + dict.Length + 1) % 64) % 64;
            byte[] header = Encoding.ASCII.GetBytes(dict + new string(' ', padding) + "\n");
            output.Write([0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0]);
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(length, (ushort)header.Length);
            output.Write(length);
            output.Write(header);
            output.Write(array.Data);
        }
    }

    /// <summary>A STAR number as beam writes it: shortest round trip, nan and inf as numpy prints them.</summary>
    public static string StarNumber(double value) =>
        double.IsNaN(value) ? "nan" : double.IsPositiveInfinity(value) ? "inf" : double.IsNegativeInfinity(value) ? "-inf"
            : value.ToString("R", CultureInfo.InvariantCulture);
}
