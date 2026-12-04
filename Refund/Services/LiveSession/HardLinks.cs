using System.Runtime.InteropServices;

namespace Refund.Services.LiveSession;

/// <summary>
/// Hard links, for a job to hold its own names for a session's files: a later version of the session's files leaves the
/// job's as they were, without copying them while both are on one file system.
/// </summary>
internal static partial class HardLinks
{
    /// <summary>
    /// Gives every file under <paramref name="source"/> a name at the same place under <paramref name="target"/>: a hard
    /// link, or a copy where the file system cannot link (another device, or no hard links).
    /// </summary>
    public static void Mirror(string source, string target)
    {
        source = Path.GetFullPath(source); target = Path.GetFullPath(target);
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            LinkOrCopy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
    }

    /// <summary>Names <paramref name="file"/> at <paramref name="link"/>, which must not exist: a hard link, else a copy.</summary>
    public static void LinkOrCopy(string file, string link)
    {
        if (!TryLink(file, link)) File.Copy(file, link);
    }

    private static bool TryLink(string file, string link) => OperatingSystem.IsWindows() ? CreateHardLink(link, file, 0) : Link(file, link) == 0;

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string created);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string created, string existing, nint securityAttributes);
}
