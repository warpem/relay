using Refund.DataModel;
using Refund.JobExecution;
using Refund.JobResources;
using Refund.Jobs.Common.Import.ImportParticles;
using Refund.Jobs.Common.Tools.DeduplicateParticles;
using Refund.Jobs.Refinement.Classes2D.BeamClass2D;
using Refund.Jobs.Refinement.Refinement3D.BeamRefine3D;
using Refund.Utils;

namespace Refund.Tests.Jobs;

/// <summary>
/// A running Beam job's maintenance tick must not update the job when its logs are unchanged: each update takes the
/// global lock, saves the space and notifies every viewer. The run's final collection still reads everything.
/// </summary>
[Collection("JobRegistry")]
public class BeamProgressLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay beam logs " + Guid.NewGuid().ToString("N"));

    private T Materialize<T>(T job) where T : Job
    {
        JobRegistry.EnsurePopulated();
        job.Id = 1;
        job.Space = new Space { RootDirectory = _root };
        return job;
    }

    private BeamRefine3D NewRefine()
    {
        var job = Materialize(new BeamRefine3D());
        Connect(job.PortsIn["Particles"], new ParticleSet
            { HasData = true, HasAngles = true, HasShifts = true, ParticlesSingleStarPath = Path.Combine(_root, "input.star") });
        Connect(job.PortsIn["Reference"], new MapList([new Map(averageVolumePath: Path.Combine(_root, "map.mrc"))]));
        return job;
    }

    private static void Connect<T>(PortIn input, T resource) where T : Resource =>
        input.Edges.Add(new Edge { Target = input, Source = new PortOut(input.Job, typeof(T), "source", "Source", _ => resource) });

    [Fact]
    public void UnchangedLogsCauseNoUpdateButGrowingLogsDo()
    {
        var job = NewRefine();
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfirst\n");
        Write(job.PathStdErr, "warning\n");
        job.TrackProgressLogs()!();
        Assert.Equal(1, job.LogsAvailableIteration);
        Assert.Null(job.TrackProgressLogs());

        File.AppendAllText(job.PathStdOut, "more\n");
        job.TrackProgressLogs()!();
        Assert.Contains("more", File.ReadAllText(job.LogFilePath(1)));
        Assert.Null(job.TrackProgressLogs());

        // A new warning alone is an update, and is mirrored.
        File.AppendAllText(job.PathStdErr, "second warning\n");
        job.TrackProgressLogs()!();
        Assert.Equal("warning\nsecond warning\n", File.ReadAllText(job.ErrorFilePath));
        Assert.Null(job.TrackProgressLogs());
    }

    [Fact]
    public void ANewlyCommittedIterationIsAnUpdateEvenWithoutNewOutput()
    {
        var job = NewRefine();
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfirst\n");
        job.TrackProgressLogs()!();
        Assert.Equal(-1, job.LastCommittedIteration);
        Assert.Null(job.TrackProgressLogs());

        // Directory listings on a shared filesystem can show the iteration after the line announcing it.
        foreach (string suffix in new[] { "data.star", "model.star", "class001.mrc", "half1_class001_unfiltered.mrc", "half2_class001_unfiltered.mrc" })
            Write(job.IterationFile(1, suffix), "committed");
        job.TrackProgressLogs()!();
        Assert.Equal(1, job.LastCommittedIteration);
        Assert.Null(job.TrackProgressLogs());
    }

    [Fact]
    public void ARelaunchedRunRewritesItsLogsEvenWithTheSameContent()
    {
        var job = NewRefine();
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfirst\n");
        job.TrackProgressLogs()!();
        // A rerun resets the job folder; the same output must reach the new Relay logs.
        Directory.Delete(job.DirectoryPath, true);
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfirst\n");
        job.TrackProgressLogs()!();
        Assert.Equal("setup", File.ReadAllText(job.LogFilePath(0)));
        Assert.Contains("first", File.ReadAllText(job.LogFilePath(1)));
    }

    [Fact]
    public async Task FinalCollectionReadsLogsWhoseMetadataLooksUnchanged()
    {
        var job = NewRefine();
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nearly\n");
        job.TrackProgressLogs()!();
        // Same length and write time, as a shared filesystem may report a file's last write late.
        var written = File.GetLastWriteTimeUtc(job.PathStdOut);
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfinal\n");
        File.SetLastWriteTimeUtc(job.PathStdOut, written);
        Assert.Null(job.TrackProgressLogs());
        Assert.Contains("early", File.ReadAllText(job.LogFilePath(1)));

        var operations = new RelayExecutionOperations(_ => job, (updated, action) => { action(updated); return Task.CompletedTask; });
        await operations.FinalizeAsync(Attempt(), ExecutionOutcome.Failed, CancellationToken.None);

        Assert.Contains("final", File.ReadAllText(job.LogFilePath(1)));
        await operations.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public void ManualFinalizationReadsLogsWhoseMetadataLooksUnchanged()
    {
        var job = NewRefine();
        foreach (string suffix in new[] { "data.star", "model.star", "class001.mrc", "half1_class001_unfiltered.mrc", "half2_class001_unfiltered.mrc" })
            Write(job.IterationFile(1, suffix), "committed");
        foreach (string path in new[] { job.VisCard(1), job.VisFilteredSlices(1), job.VisFsc(1), job.VisAngularDistribution(1), job.VisFourierSampling(1) })
        {
            Write(path, "visualized");
            foreach (string extension in new[] { ".svg", ".light.svg", ".dark.svg" })
                Write(Path.ChangeExtension(path, extension), "visualized");
        }
        Write(job.VisDiagnostics(1), "{\"version\":2}");
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nearly\n");
        job.TrackProgressLogs()!();
        var written = File.GetLastWriteTimeUtc(job.PathStdOut);
        Write(job.PathStdOut, "setup\n=== Iteration 1 ===\nfinal\n");
        File.SetLastWriteTimeUtc(job.PathStdOut, written);

        job.FinalizeRun((j, action) => action(j));

        Assert.Contains("final", File.ReadAllText(job.LogFilePath(1)));
    }

    [Fact]
    public void Class2DSnapshotsUpdateOnlyWhenTheirLogsChange()
    {
        var job = Materialize(new BeamClass2D());
        Write(job.PathStdOut, "setup\n=== Snapshot 1 ===\nfirst\n");
        job.TrackProgressLogs()!();
        Assert.Equal(1, job.LogsAvailableIteration);
        Assert.Null(job.TrackProgressLogs());
        File.AppendAllText(job.PathStdOut, "=== Snapshot 2 ===\nsecond\n");
        job.TrackProgressLogs()!();
        Assert.Equal(2, job.LogsAvailableIteration);
        Assert.Contains("second", File.ReadAllText(job.LogFilePath(2)));
        Assert.Null(job.TrackProgressLogs());
    }

    [Fact]
    public void SingleLogBeamJobsUpdateOnlyWhenTheirLogsChange()
    {
        foreach (Job job in new Job[] { Materialize(new DeduplicateParticles()), Materialize(new ImportParticles()) })
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            Write(job.PathStdOut, "Reading particles\n");
            job.TrackProgressLogs()!();
            Assert.Equal(0, job.LogsAvailableIteration);
            Assert.Null(job.TrackProgressLogs());
            File.AppendAllText(job.PathStdOut, "Done\n");
            job.TrackProgressLogs()!();
            Assert.Equal("Reading particles\nDone\n", File.ReadAllText(job.LogFilePath(0)));
            Assert.Null(job.TrackProgressLogs());
        }
    }

    [Fact]
    public void TrackerReadsChangedFilesAndWritesChangedLogsOnly()
    {
        var tracker = new ProgressLogTracker();
        string log = Path.Combine(_root, "std.out"), copy = Path.Combine(_root, "copy.txt");
        Assert.False(tracker.TryReadChanged(log, out _, out _));
        Write(log, "first\n");
        Assert.True(tracker.TryReadChanged(log, out string text, out var stamp));
        Assert.Equal("first\n", text);
        // Until accepted, a read is repeated: a collection that failed is retried.
        Assert.True(tracker.TryReadChanged(log, out _, out _));
        tracker.Accept(log, stamp);
        Assert.False(tracker.TryReadChanged(log, out _, out _));
        Assert.True(tracker.TryReadChanged(log, out _, out _, force: true));
        tracker.ForgetReads();
        Assert.True(tracker.TryReadChanged(log, out _, out stamp));
        tracker.Accept(log, stamp);
        File.AppendAllText(log, "second\n");
        Assert.True(tracker.TryReadChanged(log, out text, out _));
        Assert.Equal("first\nsecond\n", text);

        Assert.True(tracker.WriteIfChanged("log", copy));
        Assert.False(tracker.WriteIfChanged("log", copy));
        Assert.True(tracker.WriteIfChanged("log, longer", copy));
        Assert.Equal("log, longer", File.ReadAllText(copy));
        File.Delete(copy);
        Assert.True(tracker.WriteIfChanged("log, longer", copy));
        Assert.Equal("log, longer", File.ReadAllText(copy));
    }

    private static ExecutionAttemptSnapshot Attempt() =>
        new ExecutionCoordinator([new ExecutionQueuePolicy(1, ExecutionBackendKind.Local)])
            .RequestRun(new JobAddress(1, 1, 1), 1, ResourceVector.None, true).CreateSnapshot();

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
