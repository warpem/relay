using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Refund.Utils;

/// <summary>
/// What a job's progress collection last read from its log files and last wrote to Relay's own copies, so that a
/// maintenance tick finding nothing new reads and writes nothing and returns no job update. Every job update takes the
/// global lock, saves the space and notifies every viewer of the job.
/// </summary>
/// <remarks>
/// A log counts as changed when its length or last-write time differs. Both are taken from an opened handle: opening
/// revalidates a shared filesystem's cached attributes (close-to-open consistency), so a log is seen to grow as soon
/// as reading it would show the new text. File metadata can still lag behind a process's last write, so the
/// collection after a run ends forgets what was read (<see cref="ForgetReads"/>) and reads every log in full.
/// </remarks>
internal sealed class ProgressLogTracker
{
    internal readonly record struct Stamp(long Length, long LastWriteTicks)
    {
        public static readonly Stamp Missing = new(-1, 0);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Stamp> _read = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (byte[] Hash, Stamp File)> _written = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads <paramref name="path"/> unless it is unchanged since the read last accepted with <see cref="Accept"/>;
    /// <paramref name="force"/> reads it regardless. False if it is unchanged or missing.
    /// </summary>
    /// <param name="stamp">What to <see cref="Accept"/> once the text has been collected, taken before reading so that
    /// text written during the read is read again next time.</param>
    public bool TryReadChanged(string path, out string text, out Stamp stamp, bool force = false)
    {
        text = null;
        stamp = Stamp.Missing;
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        using (stream)
        {
            stamp = new Stamp(stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks);
            if (!force)
                lock (_gate)
                    if (_read.TryGetValue(path, out var previous) && previous == stamp)
                        return false;
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            return true;
        }
    }

    /// <summary>Records that the text read at <paramref name="stamp"/> has been collected, after collecting it, so a
    /// collection that fails is retried on the next tick.</summary>
    public void Accept(string path, Stamp stamp)
    {
        lock (_gate)
            _read[path] = stamp;
    }

    /// <summary>Makes the next read of every log return its full text.</summary>
    public void ForgetReads()
    {
        lock (_gate)
            _read.Clear();
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/> atomically unless this tracker wrote the same text
    /// there and the file has not changed since, as when a job folder was reset. True if it wrote.
    /// </summary>
    public bool WriteIfChanged(string content, string path)
    {
        // A digest rather than the text: finished jobs stay in memory, and their logs need not.
        byte[] hash = SHA256.HashData(MemoryMarshal.AsBytes(content.AsSpan()));
        lock (_gate)
            if (_written.TryGetValue(path, out var previous) && previous.Hash.AsSpan().SequenceEqual(hash) &&
                StampOf(path) == previous.File)
                return false;
        JobTools.WriteLogFile(content, path);
        var written = StampOf(path);
        lock (_gate)
            _written[path] = (hash, written);
        return true;
    }

    private static Stamp StampOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new Stamp(info.Length, info.LastWriteTimeUtc.Ticks) : Stamp.Missing;
    }
}
