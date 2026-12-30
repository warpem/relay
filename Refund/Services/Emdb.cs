using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Warp.Headers;

namespace Refund.Services;

/// <summary>An EMDB entry as its metadata describes it; a value the entry does not give is null.</summary>
public sealed record EmdbEntry(int Id, string Title, decimal? ResolutionAngstrom, decimal? PixelSizeAngstrom, string Symmetry)
{
    public string PreviewUrl => Emdb.PreviewUrl(Id);
}

/// <summary>What Relay's server fetches from EMDB: an entry's metadata, and its map.</summary>
public interface IEmdbClient
{
    Task<EmdbEntry> EntryAsync(int id, CancellationToken token);
    /// <summary>The entry's primary map as EMDB serves it, gzip-compressed; <see cref="EmdbEntryMissingException"/> when EMDB has no such entry.</summary>
    Task<Stream> OpenMapAsync(int id, CancellationToken token);
}

/// <summary>EMDB has no entry with the ID asked for.</summary>
public sealed class EmdbEntryMissingException(int id) : Exception($"EMDB has no entry {Emdb.Name(id)}.");

/// <summary>EMDB's addresses for an entry. IDs are written with at least 4 digits.</summary>
public static class Emdb
{
    public static string Padded(int id) => id.ToString("D4", CultureInfo.InvariantCulture);
    public static string Name(int id) => "EMD-" + Padded(id);
    public static string EntryUrl(int id) => $"https://www.ebi.ac.uk/emdb/api/entry/{Name(id)}";
    /// <summary>The entry's 400 px image, in a folder named by the ID's hundreds: their first 2 digits, then the rest if any.</summary>
    public static string PreviewUrl(int id)
    {
        string hundreds = (id / 100).ToString("D2", CultureInfo.InvariantCulture), padded = Padded(id);
        string folder = hundreds.Length > 2 ? $"{hundreds[..2]}/{hundreds[2..]}" : hundreds;
        return $"https://www.ebi.ac.uk/emdb/static/em/{folder}/{padded}/images/400_{padded}.gif";
    }
    public static string MapUrl(int id) => $"https://ftp.ebi.ac.uk/pub/databases/emdb/structures/{Name(id)}/map/emd_{Padded(id)}.map.gz";

    /// <summary>The entry described by EMDB's metadata JSON.</summary>
    public static EmdbEntry ParseEntry(int id, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        JsonElement? At(JsonElement e, params string[] path)
        {
            foreach (string name in path)
            {
                if (e.ValueKind == JsonValueKind.Array) { if (e.GetArrayLength() == 0) return null; e = e[0]; }
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return null;
            }
            return e;
        }
        string Text(JsonElement? e) => e is { ValueKind: JsonValueKind.String } s ? s.GetString() : e is { ValueKind: JsonValueKind.Number } n ? n.GetRawText() : null;
        decimal? Number(JsonElement? e) => decimal.TryParse(Text(e), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal v) ? v : null;
        var processing = At(root, "structure_determination_list", "structure_determination", "image_processing", "final_reconstruction");
        return new(id, Text(At(root, "admin", "title")) ?? "", processing is { } p ? Number(At(p, "resolution", "valueOf_")) : null,
            Number(At(root, "map", "pixel_spacing", "x", "valueOf_")), processing is { } q ? Text(At(q, "applied_symmetry", "point_group")) : null);
    }

    /// <summary>
    /// Writes the map in <paramref name="compressed"/> to <paramref name="path"/>, decompressed, once all of it came and it
    /// is the size its MRC header gives; a stream that sends nothing for <paramref name="stall"/> fails. Nothing is left at
    /// <paramref name="path"/> otherwise.
    /// </summary>
    public static async Task SaveMapAsync(Stream compressed, string path, TimeSpan stall, CancellationToken token)
    {
        string partial = $"{path}.{Guid.NewGuid():N}.downloading";
        try
        {
            using (var stalled = CancellationTokenSource.CreateLinkedTokenSource(token))
            await using (var map = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true))
            await using (var file = File.Create(partial))
            {
                var buffer = new byte[1 << 16];
                while (true)
                {
                    stalled.CancelAfter(stall);
                    int read;
                    try { read = await map.ReadAsync(buffer, stalled.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException($"EMDB sent nothing for {stall.TotalSeconds:0} s."); }
                    if (read == 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
            if (MrcProblem(partial) is { } problem) throw new InvalidDataException("The downloaded map is incomplete: " + problem);
            File.Move(partial, path, true);
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Why the file is not a whole MRC map: its header unreadable, or its size other than the header gives; null when it is.
    /// With <paramref name="allowTrailing"/>, bytes after the data are accepted, as MRC readers ignore them.
    /// </summary>
    internal static string MrcProblem(string path, bool allowTrailing = false)
    {
        HeaderMRC header;
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            header = new HeaderMRC(reader);
        }
        catch (Exception) { return "its header cannot be read."; }
        long voxel = header.Mode switch
        {
            MRCDataType.Byte => 1, MRCDataType.Short or MRCDataType.UnsignedShort or MRCDataType.Half => 2, MRCDataType.Float => 4,
            _ => 0
        };
        if (voxel == 0) return $"its MRC mode {(int)header.Mode} is not a density map's.";
        var d = header.Dimensions;
        if (d.X < 1 || d.Y < 1 || d.Z < 1 || header.ExtendedBytes < 0) return "its header gives no dimensions.";
        long expected = 1024L + header.ExtendedBytes + (long)d.X * d.Y * d.Z * voxel, length = new FileInfo(path).Length;
        return length == expected || allowTrailing && length > expected ? null : $"it is {length} bytes, and its header gives {expected}.";
    }
}

/// <summary>Fetches from EMDB over HTTPS.</summary>
public sealed class EmdbClient(HttpClient http) : IEmdbClient
{
    public async Task<EmdbEntry> EntryAsync(int id, CancellationToken token) =>
        Emdb.ParseEntry(id, await http.GetStringAsync(Emdb.EntryUrl(id), token).ConfigureAwait(false));

    public async Task<Stream> OpenMapAsync(int id, CancellationToken token)
    {
        var response = await http.GetAsync(Emdb.MapUrl(id), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.NotFound) throw new EmdbEntryMissingException(id);
            response.EnsureSuccessStatusCode();
            return new ResponseStream(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), response);
        }
        catch { response.Dispose(); throw; }
    }

    /// <summary>A response's body, which disposes the response with it.</summary>
    private sealed class ResponseStream(Stream body, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => body.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => body.ReadAsync(buffer, token);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => body.ReadAsync(buffer, offset, count, token);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { body.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
