using System.Runtime.ExceptionServices;
using Serilog;

namespace Refund.Utils;

/// <summary>
/// Writes Relay's state files so that a crash or power loss leaves either the old or the new contents, never a
/// truncated file, and reads them back with a fallback to the previous version where one is kept.
/// </summary>
public static class DurableFile
{
    public static string BackupPath(string path) => path + ".bak";

    /// <summary>
    /// Writes <paramref name="bytes"/> to a temporary file beside <paramref name="path"/>, flushes it to disk and
    /// renames it over <paramref name="path"/>. Without the flush, some file systems keep the rename after a power
    /// loss but not the data. With <paramref name="keepBackup"/>, the previous file becomes <see cref="BackupPath"/>.
    /// </summary>
    public static void Write(string path, byte[] bytes, bool keepBackup = false)
    {
        string directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            // One write: small buffers turn a large space save into many round trips on SSHFS.
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                               bufferSize: 1))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            // Between the two renames the file is missing, which ReadWithBackup recovers from.
            if (keepBackup && File.Exists(path))
                File.Move(path, BackupPath(path), overwrite: true);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Whether <paramref name="path"/> or its backup exists.</summary>
    public static bool ExistsWithBackup(string path) => File.Exists(path) || File.Exists(BackupPath(path));

    /// <summary>
    /// Reads and parses <paramref name="path"/>. If it is missing or can't be parsed and its backup can, the unreadable
    /// file is kept aside as <c>path.unreadable-{time}</c>, the backup's contents are written back to
    /// <paramref name="path"/>, and the backup's parsed contents are returned.
    /// </summary>
    /// <exception cref="Exception">What reading <paramref name="path"/> threw, if the backup doesn't help.</exception>
    public static T ReadWithBackup<T>(string path, Func<string, T> parse)
    {
        try
        {
            return parse(File.ReadAllText(path));
        }
        catch (Exception original)
        {
            string backupPath = BackupPath(path);
            if (!File.Exists(backupPath))
                throw;

            byte[] backup;
            T value;
            try
            {
                backup = File.ReadAllBytes(backupPath);
                value = parse(File.ReadAllText(backupPath));
            }
            catch (Exception backupError)
            {
                Log.Error(backupError, "Couldn't read {BackupPath} either", backupPath);
                ExceptionDispatchInfo.Throw(original);
                throw;
            }

            string aside = null;
            if (File.Exists(path))
            {
                aside = $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Move(path, aside);
            }
            Write(path, backup);

            Log.Warning(original,
                "Couldn't read {Path}, so it was restored from {BackupPath}, saved {BackupTime}. Changes after that are lost. " +
                "The unreadable file was kept as {Aside}",
                path, backupPath, File.GetLastWriteTime(backupPath), aside ?? "(it was missing)");
            return value;
        }
    }
}
