using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace Refund.Utils;

public static class FileUtils
{
    /// <summary>
    /// Deletes a directory recursively, allowing transient I/O conflicts to settle.
    /// Each attempt enumerates the remaining contents again. Persistent failures
    /// are propagated after a bounded retry period; permission errors fail immediately.
    /// </summary>
    internal static void DeleteDirectoryWithRetry(string path) =>
        DeleteDirectoryWithRetry(path, Directory.Delete, Thread.Sleep);

    /// <summary>
    /// Deletes a directory as <see cref="DeleteDirectoryWithRetry(string)"/> does, reporting its progress: it counts the
    /// files (and links) first and passes the count to <paramref name="counted"/> before deleting anything (null when
    /// <paramref name="path"/> is itself a link, which is only unlinked, or the tree cannot be read), then calls
    /// <paramref name="deleted"/> for each one deleted.
    /// </summary>
    internal static void DeleteDirectoryWithRetry(string path, Action<long?> counted, Action deleted)
    {
        if (new DirectoryInfo(path).LinkTarget != null)
        {
            counted(null);
            DeleteDirectoryWithRetry(path);
            return;
        }
        counted(CountFiles(path));
        DeleteDirectoryWithRetry(path, (directory, _) => DeleteTree(directory, deleted), Thread.Sleep);
    }

    // A directory DeleteTree descends into; links to directories are deleted like files.
    private static bool IsRealDirectory(ref FileSystemEntry entry) =>
        entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0;

    /// <summary>The entries <see cref="DeleteTree"/> deletes one by one under <paramref name="path"/>; null if it cannot be read.</summary>
    private static long? CountFiles(string path)
    {
        try
        {
            return new FileSystemEnumerable<bool>(path, static (ref FileSystemEntry _) => true,
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => !IsRealDirectory(ref entry),
                ShouldRecursePredicate = static (ref FileSystemEntry entry) => IsRealDirectory(ref entry)
            }.LongCount();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes a directory tree as Directory.Delete(path, recursive: true) does on Unix: links are deleted, never
    /// followed; every entry is tried, and the first failure is thrown once the rest have been.
    /// </summary>
    private static void DeleteTree(string path, Action deleted)
    {
        Exception first = null;
        try
        {
            var entries = new FileSystemEnumerable<(string Path, bool Directory, bool Descend)>(path,
                static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory, IsRealDirectory(ref entry)),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            foreach (var entry in entries)
            {
                try
                {
                    if (entry.Descend) DeleteTree(entry.Path, deleted);
                    else
                    {
                        // A file, or a link to a directory, which Directory.Delete unlinks.
                        if (entry.Directory) Directory.Delete(entry.Path);
                        else File.Delete(entry.Path);
                        deleted();
                    }
                }
                catch (Exception ex) { first ??= ex; }
            }
        }
        catch (Exception ex) { first ??= ex; }
        if (first != null) ExceptionDispatchInfo.Throw(first);
        Directory.Delete(path);
    }

    internal static void DeleteDirectoryWithRetry(
        string path, Action<string, bool> deleteDirectory, Action<TimeSpan> delay)
    {
        const int maxAttempts = 6;

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                deleteDirectory(path, true);
                return;
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(path))
            {
                // Already removed, including by a concurrent cleanup.
                return;
            }
            catch (IOException) when (attempt < maxAttempts - 1)
            {
                // Wait 100, 200, 400, 800, then 1600 ms (3.1 seconds total).
                delay(TimeSpan.FromMilliseconds(100 * (1 << attempt)));
            }
        }
    }

    public static void CopyDirectoryContents(string sourceDir, string destDir, IEnumerable<string> excludedFiles = null, IEnumerable<string> excludeFolders = null)
    {
        if (excludedFiles == null)
            excludedFiles = Enumerable.Empty<string>();
        
        if (excludeFolders == null)
            excludeFolders = Enumerable.Empty<string>();

        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");

        if (!Directory.Exists(destDir))
            Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            if (excludedFiles.Any(f => string.Equals(f, 
                                                     Path.GetFileName(file), 
                                                     StringComparison.OrdinalIgnoreCase)))
                continue;

            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, true);
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            if (excludeFolders.Any(f => string.Equals(f, 
                                                      Path.GetFileName(subDir), 
                                                      StringComparison.OrdinalIgnoreCase)))
                continue;
            
            var destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryContents(subDir, destSubDir);
        }
    }
}
