using Refund.Utils;

namespace Refund.Tests.Utils;

public sealed class FileUtilsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-delete-" + Guid.NewGuid());

    public FileUtilsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void DeletionRetriesAndRemovesFilesLeftByAPartialAttempt()
    {
        string directory = Path.Combine(_root, "job");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "old.txt"), "old");
        string keep = Path.Combine(_root, "keep.txt");
        File.WriteAllText(keep, "keep");
        int attempts = 0;
        var delays = new List<TimeSpan>();

        FileUtils.DeleteDirectoryWithRetry(directory, (path, recursive) =>
        {
            if (++attempts == 1)
            {
                File.Delete(Path.Combine(path, "old.txt"));
                // Simulate a file arriving after recursive deletion enumerated the directory.
                File.WriteAllText(Path.Combine(path, "late.txt"), "late");
                throw new IOException("Directory not empty");
            }
            Directory.Delete(path, recursive);
        }, delays.Add);

        Assert.Equal(2, attempts);
        Assert.Single(delays);
        Assert.False(Directory.Exists(directory));
        Assert.Equal("keep", File.ReadAllText(keep));
    }

    [Fact]
    public void PersistentFailureIsPropagatedAfterBoundedRetries()
    {
        var failure = new IOException("Directory not empty");
        int attempts = 0;
        var delays = new List<TimeSpan>();

        var thrown = Assert.Throws<IOException>(() =>
            FileUtils.DeleteDirectoryWithRetry(_root, (_, _) =>
            {
                attempts++;
                throw failure;
            }, delays.Add));

        Assert.Same(failure, thrown);
        Assert.InRange(attempts, 2, 10);
        Assert.Equal(attempts - 1, delays.Count);
        Assert.InRange(delays.Sum(delay => delay.TotalMilliseconds), 1, 5_000);
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public void MissingDirectoryIsAlreadyDeleted()
    {
        FileUtils.DeleteDirectoryWithRetry(Path.Combine(_root, "missing"));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public void MissingChildDoesNotLeaveTheParentUncleared()
    {
        string directory = Path.Combine(_root, "job");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "remaining.txt"), "remaining");
        int attempts = 0;

        FileUtils.DeleteDirectoryWithRetry(directory, (path, recursive) =>
        {
            if (++attempts == 1)
                throw new DirectoryNotFoundException("A child directory disappeared");
            Directory.Delete(path, recursive);
        }, _ => { });

        Assert.Equal(2, attempts);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void PermissionFailureIsPropagatedWithoutRetrying()
    {
        var failure = new UnauthorizedAccessException("Permission denied");
        var delays = new List<TimeSpan>();

        var thrown = Assert.Throws<UnauthorizedAccessException>(() =>
            FileUtils.DeleteDirectoryWithRetry(_root, (_, _) => throw failure, delays.Add));

        Assert.Same(failure, thrown);
        Assert.Empty(delays);
    }

    [Fact]
    public void ReportingDeletionCountsTheFilesFirstAndReportsEachOneDeleted()
    {
        string directory = Path.Combine(_root, "job");
        for (int d = 0; d < 3; d++)
        {
            string sub = Path.Combine(directory, $"d{d}", "deeper");
            Directory.CreateDirectory(sub);
            for (int f = 0; f < 4; f++) File.WriteAllText(Path.Combine(sub, $"{f}.txt"), "x");
        }
        File.WriteAllText(Path.Combine(directory, "top.txt"), "x");
        Directory.CreateDirectory(Path.Combine(directory, "empty"));
        // Links are deleted, never followed: what they point to stays, and each counts as one file, broken or not.
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        Directory.CreateSymbolicLink(Path.Combine(directory, "linked-folder"), outside);
        File.CreateSymbolicLink(Path.Combine(directory, "linked-file"), Path.Combine(outside, "keep.txt"));
        File.CreateSymbolicLink(Path.Combine(directory, "d0", "broken-link"), Path.Combine(_root, "nowhere"));
        var counts = new List<(long? Total, int DeletedBefore, bool Untouched)>();
        int deleted = 0;

        FileUtils.DeleteDirectoryWithRetry(directory,
            total => counts.Add((total, deleted, File.Exists(Path.Combine(directory, "top.txt")) &&
                                                 File.Exists(Path.Combine(directory, "d2", "deeper", "3.txt")))),
            () => deleted++);

        Assert.False(Directory.Exists(directory));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
        // Counted once, before anything was deleted; the folder link's target is not counted.
        Assert.Equal([(16L, 0, true)], counts);
        Assert.Equal(16, deleted);
    }

    [Fact]
    public void ReportingDeletionOfALinkDeletesTheLinkOnly()
    {
        string target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        string link = Path.Combine(_root, "job");
        Directory.CreateSymbolicLink(link, target);
        var counts = new List<long?>();
        int deleted = 0;

        FileUtils.DeleteDirectoryWithRetry(link, counts.Add, () => deleted++);

        Assert.False(Path.Exists(link));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
        Assert.Equal([null], counts);
        Assert.Equal(0, deleted);
    }

    [Fact]
    public void ReportingDeletionOfAMissingDirectoryDeletesNothing()
    {
        var counts = new List<long?>();
        int deleted = 0;

        FileUtils.DeleteDirectoryWithRetry(Path.Combine(_root, "missing"), counts.Add, () => deleted++);

        Assert.True(Directory.Exists(_root));
        Assert.Equal([null], counts);
        Assert.Equal(0, deleted);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
