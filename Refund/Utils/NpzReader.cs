using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Refund.Utils;

/// <summary>Element types of the .npy arrays <see cref="NpzReader"/> reads; all little-endian.</summary>
public enum NpyElementType
{
    Float64,
    Float32,
    Float16,
    Int64,
    Int32,
    Int16,
    Int8,
    UInt64,
    UInt32,
    UInt16,
    UInt8,
    Bool,
}

/// <summary>
/// The header of a .npy array (format versions 1 to 3): its element type, its C-order shape and how its first axis
/// splits into rows. A 0-d array is one row of one element.
/// </summary>
public sealed class NpyHeader
{
    private const int MaxHeaderText = 1 << 20;
    private const string Supported = "<f8, <f4, <f2, <i8, <i4, <i2, <u8, <u4, <u2, |u1, |i1, |b1";
    private static readonly Regex DescrPattern = new(@"['""]descr['""]\s*:\s*(['""])(?<value>.*?)\1", RegexOptions.CultureInvariant);
    private static readonly Regex StructuredPattern = new(@"['""]descr['""]\s*:\s*\[", RegexOptions.CultureInvariant);
    private static readonly Regex FortranPattern = new(@"['""]fortran_order['""]\s*:\s*(?<value>True|False)", RegexOptions.CultureInvariant);
    private static readonly Regex ShapePattern = new(@"['""]shape['""]\s*:\s*\((?<value>[^)]*)\)", RegexOptions.CultureInvariant);

    private static ReadOnlySpan<byte> Magic => new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y' };

    private readonly long[] _shape;

    private NpyHeader(string descr, NpyElementType elementType, int itemSize, long[] shape, bool fortranOrder, int headerLength)
    {
        Descr = descr;
        ElementType = elementType;
        ItemSize = itemSize;
        _shape = shape;
        FortranOrder = fortranOrder;
        HeaderLength = headerLength;
        long count = 1, perRow = 1;
        for (int i = 0; i < shape.Length; i++)
        {
            count = checked(count * shape[i]);
            if (i > 0)
                perRow = checked(perRow * shape[i]);
        }
        if (perRow > int.MaxValue)
            throw new NotSupportedException($"Rows of {perRow} elements are too long to read");
        ElementCount = count;
        DataLength = checked(count * itemSize);
        RowCount = shape.Length == 0 ? 1 : shape[0];
        ElementsPerRow = (int)perRow;
    }

    /// <summary>numpy's dtype string, e.g. "&lt;f8".</summary>
    public string Descr { get; }
    public NpyElementType ElementType { get; }
    public int ItemSize { get; }
    public IReadOnlyList<long> Shape => _shape;
    /// <summary>True when numpy flagged the array as Fortran-ordered; it is then accepted only if its layout equals C order.</summary>
    public bool FortranOrder { get; }
    /// <summary>Bytes before the data: magic, version, header length and the header dict.</summary>
    public int HeaderLength { get; }
    public long ElementCount { get; }
    public long DataLength { get; }
    /// <summary>Extent of the first axis; 1 for a 0-d array.</summary>
    public long RowCount { get; }
    /// <summary>Elements per row: the product of every axis after the first.</summary>
    public int ElementsPerRow { get; }

    /// <summary>Reads the header at the start of a .npy stream, leaving the stream at the first data byte.</summary>
    public static NpyHeader Read(Stream stream, string name = "array")
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> prelude = stackalloc byte[12];
        ReadExactly(stream, prelude[..10], name);
        if (!prelude[..6].SequenceEqual(Magic))
            throw new InvalidDataException($"{name} is not a .npy array");
        int major = prelude[6], textLength, preludeLength;
        if (major == 1)
        {
            textLength = BinaryPrimitives.ReadUInt16LittleEndian(prelude[8..]);
            preludeLength = 10;
        }
        else if (major is 2 or 3)
        {
            ReadExactly(stream, prelude[10..12], name);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(prelude[8..]);
            if (length > MaxHeaderText)
                throw new InvalidDataException($"{name} declares a {length}-byte .npy header");
            textLength = (int)length;
            preludeLength = 12;
        }
        else
        {
            throw new NotSupportedException($"{name} uses .npy format version {major}.{prelude[7]}; versions 1 to 3 can be read");
        }
        byte[] text = new byte[textLength];
        ReadExactly(stream, text, name);
        return Parse((major == 3 ? Encoding.UTF8 : Encoding.Latin1).GetString(text), preludeLength + textLength, name);
    }

    /// <summary>Parses the header dict, e.g. {'descr': '&lt;f8', 'fortran_order': False, 'shape': (3, 4), }.</summary>
    internal static NpyHeader Parse(string header, int headerLength, string name)
    {
        Match descr = DescrPattern.Match(header), fortran = FortranPattern.Match(header), shape = ShapePattern.Match(header);
        if (!descr.Success && StructuredPattern.IsMatch(header))
            throw new NotSupportedException($"{name} has a structured dtype, which cannot be read");
        if (!descr.Success || !fortran.Success || !shape.Success)
            throw new InvalidDataException($"{name} has a malformed .npy header: {header.Trim()}");
        string dims = shape.Groups["value"].Value;
        long[] extents = dims
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(text => long.TryParse(text.EndsWith('L') ? text[..^1] : text, NumberStyles.None, CultureInfo.InvariantCulture, out long extent)
                ? extent
                : throw new InvalidDataException($"{name} has a malformed .npy shape: ({dims})"))
            .ToArray();
        string descrText = descr.Groups["value"].Value;
        (NpyElementType type, int size) = ParseDescr(descrText, name);
        bool fortranOrder = fortran.Groups["value"].Value == "True";
        if (fortranOrder && extents.Count(extent => extent > 1) > 1)
            throw new NotSupportedException($"{name} is stored in Fortran order; only C-order arrays can be read");
        return new NpyHeader(descrText, type, size, extents, fortranOrder, headerLength);
    }

    private static (NpyElementType Type, int Size) ParseDescr(string descr, string name)
    {
        char order = descr.Length == 3 ? descr[0] : '?';
        if (order is not ('<' or '>' or '|' or '=') || !TryElementType(descr[1..], out NpyElementType type, out int size))
            throw new NotSupportedException($"{name} has dtype '{descr}', which cannot be read (supported: {Supported})");
        if (size > 1 && (order == '>' || (order == '=' && !BitConverter.IsLittleEndian)))
            throw new NotSupportedException($"{name} is big-endian ('{descr}'); only little-endian arrays can be read");
        return (type, size);
    }

    private static bool TryElementType(string code, out NpyElementType type, out int size)
    {
        (type, size) = code switch
        {
            "f8" => (NpyElementType.Float64, 8),
            "f4" => (NpyElementType.Float32, 4),
            "f2" => (NpyElementType.Float16, 2),
            "i8" => (NpyElementType.Int64, 8),
            "i4" => (NpyElementType.Int32, 4),
            "i2" => (NpyElementType.Int16, 2),
            "i1" => (NpyElementType.Int8, 1),
            "u8" => (NpyElementType.UInt64, 8),
            "u4" => (NpyElementType.UInt32, 4),
            "u2" => (NpyElementType.UInt16, 2),
            "u1" => (NpyElementType.UInt8, 1),
            "b1" => (NpyElementType.Bool, 1),
            _ => (NpyElementType.Float64, 0),
        };
        return size != 0;
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer, string name)
    {
        try
        {
            stream.ReadExactly(buffer);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException($"{name} ends inside its .npy header", exception);
        }
    }
}

/// <summary>
/// Reads numpy .npz archives (np.savez and np.savez_compressed) from disk without loading their arrays: it lists
/// keys, reads .npy headers, and opens forward-only <see cref="NpyRowReader"/>s that convert as they read, in
/// constant memory. <see cref="ZipArchive"/> handles ZIP64 (archives past 4 GB) and deflated entries. Header reads
/// share one archive handle and are not thread-safe; each row reader opens its own.
/// </summary>
public sealed class NpzReader : IDisposable
{
    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _keys = new();

    private NpzReader(string filePath, ZipArchive archive)
    {
        FilePath = filePath;
        _archive = archive;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string key = KeyOf(entry.FullName);
            if (_entries.TryAdd(key, entry))
                _keys.Add(key);
        }
    }

    public string FilePath { get; }

    /// <summary>Array keys in archive order, without the .npy suffix.</summary>
    public IReadOnlyList<string> Keys => _keys;

    public static NpzReader Open(string filePath)
    {
        ZipArchive archive = OpenArchive(filePath);
        try
        {
            return new NpzReader(filePath, archive);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public bool Contains(string key) => _entries.ContainsKey(KeyOf(key));

    /// <summary>The .npy header of an array; the data is not read.</summary>
    public NpyHeader GetHeader(string key)
    {
        key = KeyOf(key);
        ZipArchiveEntry entry = FindEntry(_archive, key, FilePath);
        using Stream stream = entry.Open();
        return ReadHeader(entry, stream, key, FilePath);
    }

    /// <summary>Opens a row reader on an array with a file stream of its own; dispose it when done.</summary>
    public NpyRowReader OpenRows(string key) => NpyRowReader.Open(FilePath, KeyOf(key));

    /// <summary>The row count shared by readers meant to advance in lockstep; throws if they differ.</summary>
    public static long CommonRowCount(params NpyRowReader[] readers)
    {
        ArgumentNullException.ThrowIfNull(readers);
        if (readers.Length == 0)
            throw new ArgumentException("No readers given", nameof(readers));
        long rows = readers[0].RowCount;
        if (readers.Any(reader => reader.RowCount != rows))
            throw new InvalidDataException("Arrays differ in row count: " + string.Join(", ", readers.Select(reader => $"{reader.Key} has {reader.RowCount}")));
        return rows;
    }

    public void Dispose() => _archive.Dispose();

    internal static ZipArchive OpenArchive(string filePath)
    {
        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        try
        {
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException exception)
        {
            stream.Dispose();
            throw new InvalidDataException($"{filePath} is not a readable .npz archive: {exception.Message}", exception);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static ZipArchiveEntry FindEntry(ZipArchive archive, string key, string filePath) =>
        archive.GetEntry(key + ".npy") ?? archive.GetEntry(key) ?? throw new KeyNotFoundException($"{filePath} has no array '{key}'");

    internal static NpyHeader ReadHeader(ZipArchiveEntry entry, Stream stream, string key, string filePath)
    {
        NpyHeader header = NpyHeader.Read(stream, $"{key} in {filePath}");
        long declared = header.HeaderLength + header.DataLength;
        if (entry.Length != declared)
            throw new InvalidDataException($"{key} in {filePath} holds {entry.Length} bytes, but its .npy header declares {declared}");
        return header;
    }

    private static string KeyOf(string name) => name.EndsWith(".npy", StringComparison.Ordinal) ? name[..^4] : name;
}

/// <summary>
/// Reads one .npy array of an .npz archive forward along its first axis, converting each element to the
/// destination type: 64-bit integers to double must be exact (|v| &lt;= 2^53 - 1), integer narrowing is checked
/// (<see cref="OverflowException"/>), and floating-point data cannot be read as integers or bools
/// (<see cref="InvalidCastException"/>). Memory stays constant, one buffer of at most 1 MiB, whatever the row count.
/// Each reader has its own file stream, so readers of arrays with the same row count can advance in lockstep.
/// After an exception from a read the reader cannot continue. Not thread-safe.
/// </summary>
public sealed class NpyRowReader : IDisposable
{
    private const int BufferBytes = 1 << 20;
    private const long MaxExactInteger = (1L << 53) - 1;

    private readonly byte[] _buffer;
    private ZipArchive _archive;
    private Stream _stream;
    private long _elementsRead;
    private bool _faulted;

    private NpyRowReader(string key, string filePath, NpyHeader header, ZipArchive archive, Stream stream)
    {
        Key = key;
        FilePath = filePath;
        Header = header;
        _archive = archive;
        _stream = stream;
        long bytes = Math.Clamp(header.DataLength, header.ItemSize, BufferBytes);
        _buffer = new byte[(int)(bytes - bytes % header.ItemSize)];
    }

    public string Key { get; }
    public string FilePath { get; }
    public NpyHeader Header { get; }
    public long RowCount => Header.RowCount;
    public int ElementsPerRow => Header.ElementsPerRow;
    public long RowsRead { get; private set; }
    public long RowsRemaining => RowCount - RowsRead;

    internal static NpyRowReader Open(string filePath, string key)
    {
        ZipArchive archive = NpzReader.OpenArchive(filePath);
        Stream stream = null;
        try
        {
            ZipArchiveEntry entry = NpzReader.FindEntry(archive, key, filePath);
            stream = entry.Open();
            NpyHeader header = NpzReader.ReadHeader(entry, stream, key, filePath);
            return new NpyRowReader(key, filePath, header, archive, stream);
        }
        catch
        {
            stream?.Dispose();
            archive.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads as many whole rows as fit in <paramref name="destination"/> (at most the remaining ones) and returns
    /// how many; 0 once every row is read. The destination must hold at least one row.
    /// </summary>
    public int ReadRows(Span<double> destination) => Read<double, ToDouble>(destination);

    /// <inheritdoc cref="ReadRows(Span{double})"/>
    public int ReadRows(Span<float> destination) => Read<float, ToSingle>(destination);

    /// <inheritdoc cref="ReadRows(Span{double})"/>
    public int ReadRows(Span<long> destination) => Read<long, ToInt64>(destination);

    /// <inheritdoc cref="ReadRows(Span{double})"/>
    public int ReadRows(Span<int> destination) => Read<int, ToInt32>(destination);

    /// <inheritdoc cref="ReadRows(Span{double})"/>
    public int ReadRows(Span<bool> destination) => Read<bool, ToBool>(destination);

    /// <summary>Skips rows without converting them.</summary>
    public void SkipRows(long count)
    {
        ThrowIfUnusable();
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > RowsRemaining)
            throw new ArgumentOutOfRangeException(nameof(count), $"Only {RowsRemaining} rows of {Key} remain");
        try
        {
            for (long bytes = count * ElementsPerRow * Header.ItemSize; bytes > 0;)
            {
                int n = (int)Math.Min(bytes, _buffer.Length);
                Fill(_buffer.AsSpan(0, n));
                bytes -= n;
            }
        }
        catch
        {
            _faulted = true;
            throw;
        }
        RowsRead += count;
        _elementsRead += count * ElementsPerRow;
    }

    /// <summary>
    /// The remaining rows as doubles, in blocks of up to <paramref name="rowsPerBlock"/> rows. Every block reuses
    /// the same buffer, so consume it before moving on.
    /// </summary>
    public IEnumerable<ReadOnlyMemory<double>> ReadBlocks(int rowsPerBlock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerBlock);
        return Blocks(new double[checked(rowsPerBlock * Math.Max(1, ElementsPerRow))]);
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _archive?.Dispose();
        _stream = null;
        _archive = null;
    }

    private IEnumerable<ReadOnlyMemory<double>> Blocks(double[] buffer)
    {
        for (int rows; (rows = ReadInto(buffer)) > 0;)
            yield return new ReadOnlyMemory<double>(buffer, 0, rows * ElementsPerRow);
    }

    private int ReadInto(double[] buffer) => ReadRows(buffer);

    private int Read<T, TConverter>(Span<T> destination) where T : unmanaged where TConverter : IConverter<T>
    {
        ThrowIfUnusable();
        if (!TConverter.Accepts(Header.ElementType))
            throw new InvalidCastException($"{Key} in {FilePath} holds floating-point {Header.Descr} values, which cannot be read as {TConverter.TargetName}");
        long remaining = RowsRemaining;
        if (remaining == 0)
            return 0;
        if (ElementsPerRow == 0)
        {
            int empty = (int)Math.Min(remaining, int.MaxValue);
            RowsRead += empty;
            return empty;
        }
        int rows = (int)Math.Min(remaining, destination.Length / ElementsPerRow);
        if (rows == 0)
            throw new ArgumentException($"The destination holds {destination.Length} elements, less than one row of {Key} ({ElementsPerRow})", nameof(destination));
        Span<T> target = destination[..(rows * ElementsPerRow)];
        try
        {
            if (BitConverter.IsLittleEndian && TConverter.Copies(Header.ElementType))
            {
                Fill(MemoryMarshal.AsBytes(target));
            }
            else
            {
                NpyElementType type = Header.ElementType;
                int itemSize = Header.ItemSize;
                for (int done = 0; done < target.Length;)
                {
                    int count = Math.Min(target.Length - done, _buffer.Length / itemSize);
                    Span<byte> raw = _buffer.AsSpan(0, count * itemSize);
                    Fill(raw);
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> element = raw.Slice(i * itemSize, itemSize);
                        target[done + i] = TConverter.Convert(element, type, out bool fits);
                        if (!fits)
                            throw new OverflowException($"{Key}[{_elementsRead + done + i}] in {FilePath} = {Describe(element, type)} does not fit in {TConverter.TargetName}");
                    }
                    done += count;
                }
            }
        }
        catch
        {
            _faulted = true;
            throw;
        }
        RowsRead += rows;
        _elementsRead += target.Length;
        return rows;
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_stream is null, this);
        if (_faulted)
            throw new InvalidOperationException($"An earlier read of {Key} in {FilePath} failed; open a new reader");
    }

    private void Fill(Span<byte> bytes)
    {
        try
        {
            _stream.ReadExactly(bytes);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException($"{Key} in {FilePath} ends before its {RowCount} rows", exception);
        }
    }

    private static bool IsFloating(NpyElementType type) =>
        type is NpyElementType.Float64 or NpyElementType.Float32 or NpyElementType.Float16;

    private static double ReadFloating(ReadOnlySpan<byte> element, NpyElementType type) => type switch
    {
        NpyElementType.Float64 => BinaryPrimitives.ReadDoubleLittleEndian(element),
        NpyElementType.Float32 => BinaryPrimitives.ReadSingleLittleEndian(element),
        _ => (double)BinaryPrimitives.ReadHalfLittleEndian(element),
    };

    /// <summary>The value of an integer or bool element; false for a uint64 past long.MaxValue.</summary>
    private static bool TryReadInteger(ReadOnlySpan<byte> element, NpyElementType type, out long value)
    {
        switch (type)
        {
            case NpyElementType.Int64:
                value = BinaryPrimitives.ReadInt64LittleEndian(element);
                return true;
            case NpyElementType.UInt64:
                ulong unsigned = BinaryPrimitives.ReadUInt64LittleEndian(element);
                value = unchecked((long)unsigned);
                return unsigned <= long.MaxValue;
            case NpyElementType.Int32:
                value = BinaryPrimitives.ReadInt32LittleEndian(element);
                return true;
            case NpyElementType.Int16:
                value = BinaryPrimitives.ReadInt16LittleEndian(element);
                return true;
            case NpyElementType.Int8:
                value = unchecked((sbyte)element[0]);
                return true;
            case NpyElementType.UInt32:
                value = BinaryPrimitives.ReadUInt32LittleEndian(element);
                return true;
            case NpyElementType.UInt16:
                value = BinaryPrimitives.ReadUInt16LittleEndian(element);
                return true;
            case NpyElementType.UInt8:
                value = element[0];
                return true;
            case NpyElementType.Bool:
                value = element[0] != 0 ? 1 : 0;
                return true;
            default:
                throw new InvalidOperationException($"{type} is not an integer type");
        }
    }

    private static string Describe(ReadOnlySpan<byte> element, NpyElementType type)
    {
        if (IsFloating(type))
            return ReadFloating(element, type).ToString(CultureInfo.InvariantCulture);
        if (type == NpyElementType.UInt64)
            return BinaryPrimitives.ReadUInt64LittleEndian(element).ToString(CultureInfo.InvariantCulture);
        TryReadInteger(element, type, out long value);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private interface IConverter<T>
    {
        static abstract string TargetName { get; }

        /// <summary>True when the element bytes already are a little-endian <typeparamref name="T"/>.</summary>
        static abstract bool Copies(NpyElementType type);

        static abstract bool Accepts(NpyElementType type);

        static abstract T Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits);
    }

    private readonly struct ToDouble : IConverter<double>
    {
        public static string TargetName => "double";
        public static bool Copies(NpyElementType type) => type == NpyElementType.Float64;
        public static bool Accepts(NpyElementType type) => true;

        public static double Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits)
        {
            fits = true;
            if (IsFloating(type))
                return ReadFloating(element, type);
            fits = TryReadInteger(element, type, out long value) && value is >= -MaxExactInteger and <= MaxExactInteger;
            return value;
        }
    }

    private readonly struct ToSingle : IConverter<float>
    {
        public static string TargetName => "float";
        public static bool Copies(NpyElementType type) => type == NpyElementType.Float32;
        public static bool Accepts(NpyElementType type) => true;

        public static float Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits)
        {
            fits = true;
            if (IsFloating(type))
                return (float)ReadFloating(element, type);
            return TryReadInteger(element, type, out long value) ? value : (float)BinaryPrimitives.ReadUInt64LittleEndian(element);
        }
    }

    private readonly struct ToInt64 : IConverter<long>
    {
        public static string TargetName => "long";
        public static bool Copies(NpyElementType type) => type == NpyElementType.Int64;
        public static bool Accepts(NpyElementType type) => !IsFloating(type);

        public static long Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits)
        {
            fits = TryReadInteger(element, type, out long value);
            return value;
        }
    }

    private readonly struct ToInt32 : IConverter<int>
    {
        public static string TargetName => "int";
        public static bool Copies(NpyElementType type) => type == NpyElementType.Int32;
        public static bool Accepts(NpyElementType type) => !IsFloating(type);

        public static int Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits)
        {
            fits = TryReadInteger(element, type, out long value) && value is >= int.MinValue and <= int.MaxValue;
            return unchecked((int)value);
        }
    }

    private readonly struct ToBool : IConverter<bool>
    {
        public static string TargetName => "bool";
        public static bool Copies(NpyElementType type) => false;
        public static bool Accepts(NpyElementType type) => !IsFloating(type);

        public static bool Convert(ReadOnlySpan<byte> element, NpyElementType type, out bool fits)
        {
            fits = true;
            return !TryReadInteger(element, type, out long value) || value != 0;
        }
    }
}
