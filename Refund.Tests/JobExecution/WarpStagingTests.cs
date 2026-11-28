using Refund.DataModel;
using Refund.Jobs.Fs.Warp;
using Xunit;

namespace Refund.Tests.JobExecution;

/// <summary>
/// Staging a Warp run replaces the queue folder: a previous run's worker that still holds a claim, or recreates its
/// folder meanwhile, must not make that fail or leave its claim in the new queue; another manager's live queue stays.
/// </summary>
public sealed class WarpStagingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "warp-staging-" + Guid.NewGuid());
    readonly WarpJob _job;

    public WarpStagingTests() => _job = new WarpJob { Id = 3, Space = new Space { Id = 2, RootDirectory = _root, Project = new Project { Id = 1 } } };
    public void Dispose()
    {
        foreach (string dir in Directory.Exists(_root) ? Directory.GetDirectories(_root, "*", SearchOption.AllDirectories) : [])
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        try { Directory.Delete(_root, true); } catch { }
    }

    // A tree that cannot be deleted for now stands in for a worker making its folder again during the delete
    // ("Directory not empty"), which made staging fail.
    [Fact]
    public void AQueueThatCannotBeDeletedNowDoesNotStopTheNextRun()
    {
        if (OperatingSystem.IsWindows()) return;
        string tasks = _job.Identity.QueueDirectory, wdir = Path.Combine(tasks, "running", "old-worker");
        Directory.CreateDirectory(wdir); File.WriteAllText(Path.Combine(wdir, "task.json"), "claim");
        File.SetUnixFileMode(wdir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        if (IsRoot(wdir)) return;

        _job.Stage();

        // The old claim went with the old queue, and the new one starts empty.
        Assert.Empty(Directory.EnumerateFileSystemEntries(tasks));
        string old = Assert.Single(Directory.GetDirectories(_job.DirectoryPath, "tasks.old-*"));
        Assert.True(File.Exists(Path.Combine(old, "running", "old-worker", "task.json")));

        // The next staging deletes what is left once it can.
        File.SetUnixFileMode(Path.Combine(old, "running", "old-worker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _job.Stage();
        Assert.Empty(Directory.GetDirectories(_job.DirectoryPath, "tasks.old-*"));
        Assert.True(Directory.Exists(tasks));
    }

    // A second session object on the same folder (its space attached twice) deleted the live queue, lock included.
    [Fact]
    public void StagingRefusesAQueueAnotherManagerHolds()
    {
        string pending = Path.Combine(_job.Identity.QueueDirectory, "pending", "task.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pending)!); File.WriteAllText(pending, "work");
        using (File.Open(Path.Combine(_job.Identity.QueueDirectory, "pool.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(_job.Stage);
            Assert.True(File.Exists(pending));
        }
        _job.Stage(); // the normal restart: the previous run's manager has let go
        Assert.Empty(Directory.EnumerateFileSystemEntries(_job.Identity.QueueDirectory));
    }

    // The first run of a job whose folder is not made yet: staging makes it.
    [Fact]
    public void StagingMakesTheJobFolder()
    {
        Assert.False(Directory.Exists(_job.DirectoryPath));
        _job.Stage();
        Assert.True(Directory.Exists(_job.Identity.QueueDirectory));
        Assert.True(Directory.Exists(Path.Combine(_job.DirectoryPath, "logs")));
    }

    static bool IsRoot(string readOnlyDir)
    {
        try { File.WriteAllText(Path.Combine(readOnlyDir, "probe"), ""); File.Delete(Path.Combine(readOnlyDir, "probe")); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
