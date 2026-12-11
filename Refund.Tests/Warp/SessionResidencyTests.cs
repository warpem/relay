using System.Text.Json;
using Refund.Jobs.Fs.Warp;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using static Refund.Tests.Warp.WarpReflection;

namespace Refund.Tests.Warp;

/// <summary>Sessions stay loaded while something uses them, unload once idle, and cards read summaries without loading.</summary>
public sealed class SessionResidencyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "warp-residency-" + Guid.NewGuid().ToString("N"));
    private readonly LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> _manager = new(idleUnload: TimeSpan.FromMinutes(10));
    private LiveSessionIdentity Identity(int job = 1) => new(1, 1, job, Path.Combine(_root, job.ToString()), Path.Combine(_root, job.ToString(), "tasks"));

    private WarpSession Populate(WarpSession session, int movies)
    {
        session.Apply(new WarpSettings().In(path: _root));
        var list = Field<List<WarpMovie>>(session, "_movies");
        var keys = WarpTestSettings.StageKeysOf(session);
        for (int i = 0; i < movies; i++)
            list.Add(new WarpMovie { Index = i, Id = i.ToString(), Name = $"{i}.eer", InputPath = Path.Combine(_root, $"{i}.eer"), Ctf = 3, Motion = 1, Done = WarpStage.Motion | WarpStage.Ctf, Completed = new(keys) });
        session.SetDisposition(Enumerable.Range(0, movies), WarpDisposition.Auto);
        return session;
    }

    private static void WaitUntil(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++) Thread.Sleep(10);
        Assert.True(condition(), what);
    }

    [Fact]
    public void LeasedSessionsStayAndIdleOnesUnloadWithTheirResults()
    {
        var identity = Identity();
        var lease = _manager.Acquire(identity);
        Populate(lease.Session, 3).FilterMetric("ctf-max", 3.5);
        var now = DateTime.UtcNow;
        Assert.Equal(0, _manager.UnloadIdle(now + TimeSpan.FromDays(1)));
        Assert.Equal(1, Assert.Single(_manager.LoadedSessions).Leases);
        lease.Dispose(); lease.Dispose(); // Disposing twice releases once.
        Assert.Equal(0, Assert.Single(_manager.LoadedSessions).Leases);
        Assert.Equal(0, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromMinutes(5)));
        Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromMinutes(11)));
        // Loading again waits for the unload to save, and restores what the session had.
        var restored = _manager.GetOrCreate(identity);
        Assert.NotSame(lease.Session, restored);
        Assert.Equal(3, restored.Movies.Count);
        Assert.Equal(3.5, restored.MaxCtf);
        Assert.False(_manager.IsCurrent(lease.Session)); Assert.True(_manager.IsCurrent(restored));
    }

    [Fact]
    public void UnloadingWaitsForABusySessionWithoutHoldingTheManager()
    {
        // Whether a session is exporting, and its summary, are read under its lock, which a processing pass can hold for a
        // while; every view opening a session waits for the manager meanwhile.
        var busy = Populate(_manager.GetOrCreate(Identity(1)), 1);
        var sync = Field<object>(busy, "_sync");
        var held = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (sync) { held.Set(); release.Wait(); } }) { IsBackground = true };
        holder.Start(); held.Wait();
        var unloading = new Thread(() => _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1))) { IsBackground = true };
        try
        {
            unloading.Start();
            WaitUntil(() => unloading.ThreadState.HasFlag(ThreadState.WaitSleepJoin), "the unload waits for the busy session");
            var open = Task.Run(() => _manager.Acquire(Identity(2)));
            Assert.True(open.Wait(TimeSpan.FromSeconds(5)), "Opening a session waited for another session's lock.");
            open.Result.Dispose();
        }
        finally { release.Set(); holder.Join(); }
        Assert.True(unloading.Join(TimeSpan.FromSeconds(10)), "the unload finished");
        Assert.False(_manager.IsCurrent(busy));
        WaitUntil(() => File.Exists(Path.Combine(Identity(1).SessionDirectory, WarpSession.SummaryFile)), "the unload saved its summary");
        Assert.Equal(1, _manager.GetSummary(Identity(1))!.Received);
    }

    [Fact]
    public void ApplyingTheSameSettingsAgainWritesNoCheckpoint()
    {
        // Every start applies the job's settings again; each save writes the whole catalog.
        var identity = Identity();
        var session = _manager.GetOrCreate(identity);
        string checkpoint = Path.Combine(identity.SessionDirectory, "warp-mini.json");
        session.Apply(new WarpSettings().In(path: _root));
        Assert.True(File.Exists(checkpoint));
        File.Delete(checkpoint);
        session.Apply(new WarpSettings().In(path: _root));
        Assert.False(File.Exists(checkpoint), "Applying unchanged settings wrote the checkpoint.");
        session.Apply(new WarpSettings { Pixel = 2, TargetPixelSize = 2 }.In(path: _root));
        Assert.True(File.Exists(checkpoint));
    }

    [Fact]
    public void ExportingSessionsStayLoaded()
    {
        var session = Populate(_manager.GetOrCreate(Identity()), 1);
        var operation = session.BeginExportOperation();
        Assert.Equal(0, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
        operation.Dispose();
        Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
    }

    [Fact]
    public void WithoutATimeoutNothingUnloads()
    {
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>();
        manager.GetOrCreate(Identity());
        Assert.Equal(0, manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
        Assert.Single(manager.LoadedSessions);
    }

    [Fact]
    public void SummariesAreLiveWhileLoadedAndReadFromFileWithoutLoading()
    {
        var identity = Identity();
        var session = Populate(_manager.GetOrCreate(identity), 4);
        var live = _manager.GetSummary(identity)!;
        Assert.Equal(4, live.Received);
        Assert.Equal(session.Movies.Count(m => session.Status(m) == "Ready" || session.Status(m) == "Partial"),
            live.StatusCounts[Array.IndexOf(WarpSession.StatusNames, "Ready")] + live.StatusCounts[Array.IndexOf(WarpSession.StatusNames, "Partial")]);
        Assert.Equal(4, live.StatusCounts.Sum());
        Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
        WaitUntil(() => File.Exists(Path.Combine(identity.SessionDirectory, WarpSession.SummaryFile)) && _manager.LoadedSessions.Count == 0, "the unload saved a summary");
        var saved = _manager.GetSummary(identity)!;
        Assert.Equal(live.StatusCounts, saved.StatusCounts);
        Assert.Equal(live.Received, saved.Received);
        Assert.Empty(_manager.LoadedSessions); // Reading the summary loaded nothing.
    }

    private static SemaphoreSlim SaveGate(WarpSession session) => Field<SemaphoreSlim>(Field<SessionStateFile>(session, "_stateFile"), "_gate");
    private static string Checkpoint(LiveSessionIdentity identity) => Path.Combine(identity.SessionDirectory, "warp-mini.json");
    // What clearing does to the folder once the session is gone (WarpJob.Clear).
    private static void ClearFolder(LiveSessionIdentity identity)
    {
        Directory.Delete(identity.SessionDirectory, true); Directory.CreateDirectory(identity.SessionDirectory);
        WarpSession.KeepFilters(identity.SessionDirectory, new());
    }
    private static void UntilQuiet(LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> manager) =>
        WaitUntil(() => Field<System.Collections.ICollection>(manager, "_unloading").Count == 0, "the unload finished");
    // A session saved by an earlier run of Relay (another manager).
    private LiveSessionIdentity Saved(int movies)
    {
        var identity = Identity();
        using (var earlier = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>()) Populate(earlier.GetOrCreate(identity), movies);
        return identity;
    }
    // The checkpoint becomes a pipe: a load blocks reading it until release is set, then reads what was saved.
    private static Task BlockLoad(LiveSessionIdentity identity, ManualResetEventSlim opened, ManualResetEventSlim release)
    {
        byte[] saved = File.ReadAllBytes(Checkpoint(identity));
        File.Delete(Checkpoint(identity));
        Assert.Equal(0, mkfifo(Checkpoint(identity), Convert.ToUInt32("644", 8)));
        return Task.Run(() => { using var pipe = new FileStream(Checkpoint(identity), FileMode.Open, FileAccess.Write, FileShare.ReadWrite); opened.Set(); release.Wait(); pipe.Write(saved); });
    }
    private void UntilLoading(Task load, ManualResetEventSlim opened)
    {
        Assert.True(opened.Wait(TimeSpan.FromSeconds(10)), "the load started reading the checkpoint");
        WaitUntil(() => Field<System.Collections.ICollection>(_manager, "_sessions").Count == 1 && !load.IsCompleted, "the load is under way");
    }

    [Fact]
    public void AcquireDuringRemovalCannotResurrectTheCatalog()
    {
        // Removal saves the session first, which takes a while; a view opening meanwhile loaded that checkpoint again
        // and kept it as the current session after the folder was cleared.
        var identity = Identity();
        var lease = _manager.Acquire(identity);
        var removed = Populate(lease.Session, 3);
        removed.Apply(removed.Settings);
        lease.Dispose();
        var gate = SaveGate(removed); gate.Wait();
        var removal = Task.Run(() => _manager.Remove(identity));
        try
        {
            WaitUntil(() => !_manager.IsCurrent(removed), "the removal took the session out");
            Assert.Throws<InvalidOperationException>(() => _manager.Acquire(identity).Dispose());
        }
        finally { gate.Release(); }
        removal.Wait();
        ClearFolder(identity);
        Assert.Empty(_manager.GetOrCreate(identity).Movies);
    }

    [Fact]
    public void RemoveWaitsForAnUnloadInProgress()
    {
        // Otherwise the unload's final save writes the old catalog into the folder the clear has just emptied.
        var identity = Identity();
        var session = Populate(_manager.GetOrCreate(identity), 3);
        session.Apply(session.Settings);
        var gate = SaveGate(session); gate.Wait();
        Task removal;
        try
        {
            Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
            removal = Task.Run(() => _manager.Remove(identity));
            Assert.False(removal.Wait(200), "Remove returned while the unload was still saving.");
        }
        finally { gate.Release(); }
        removal.Wait();
        ClearFolder(identity);
        UntilQuiet(_manager);
        Assert.False(File.Exists(Checkpoint(identity)));
        Assert.Empty(_manager.GetOrCreate(identity).Movies);
    }

    [Fact]
    public void RemoveDisposesASessionThatIsStillLoading()
    {
        if (OperatingSystem.IsWindows()) return;
        var identity = Saved(2);
        using var opened = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var writer = BlockLoad(identity, opened, release);
        var acquire = Task.Run(() => _manager.Acquire(identity));
        UntilLoading(acquire, opened);
        var removal = Task.Run(() => _manager.Remove(identity));
        WaitUntil(() => Field<System.Collections.ICollection>(_manager, "_sessions").Count == 0, "the removal took the entry out");
        release.Set();
        Assert.Null(Record.Exception(() => writer.Wait()));
        removal.Wait();
        // The load ended after the removal began: its session must not live on, restored from the removed checkpoint.
        var error = Record.Exception(() => acquire.GetAwaiter().GetResult());
        Assert.True(error is InvalidOperationException, error?.ToString() ?? "The load ended with a session.");
        Assert.Empty(_manager.LoadedSessions);
    }

    [Fact]
    public void AFailedLoadIsTriedAgainOnTheNextUse()
    {
        var identity = Saved(2);
        string good = File.ReadAllText(Checkpoint(identity));
        File.WriteAllText(Checkpoint(identity), "{"); // unreadable for a moment, as during an I/O error
        Assert.Throws<InvalidDataException>(() => _manager.Acquire(identity));
        Assert.Throws<InvalidDataException>(() => _manager.GetOrCreate(identity));
        File.WriteAllText(Checkpoint(identity), good);
        using var lease = _manager.Acquire(identity);
        Assert.Equal(2, lease.Session.Movies.Count);
        Assert.Single(_manager.LoadedSessions);
        Assert.Same(lease.Session, _manager.GetOrCreate(identity));
    }

    [Fact]
    public void SummariesLeftRunningByACrashReadAsStopped()
    {
        var identity = Saved(2);
        string path = Path.Combine(identity.SessionDirectory, WarpSession.SummaryFile);
        var saved = JsonSerializer.Deserialize<WarpSessionSummary>(File.ReadAllText(path))!;
        // What the last checkpoint of a run Relay never finished (a kill, a crash) left behind.
        File.WriteAllText(path, JsonSerializer.Serialize(saved with { Running = true, Training = true, TrainingPercent = 37, ProcessingRate = 1234, Denoise = true }));
        var summary = _manager.GetSummary(identity)!;
        Assert.False(summary.Running);
        Assert.False(summary.Training);
        Assert.Null(summary.ProcessingRate);
        Assert.Null(SessionText.Rate(summary.ProcessingRate));
        Assert.DoesNotContain("Training", WarpSessionText.Denoiser(summary));
        Assert.Equal(2, summary.Received);
        Assert.Empty(_manager.LoadedSessions);
    }

    [Fact]
    public void ASessionWhoseCheckpointCannotBeSavedStaysLoadedWithItsChanges()
    {
        var identity = Identity();
        var lease = _manager.Acquire(identity);
        var session = Populate(lease.Session, 3);
        session.Apply(session.Settings);
        // Saves fail from now on (a full fileset, a read-only remount): the checkpoint's temporary file is a directory.
        string blocker = Checkpoint(identity) + ".writing";
        Directory.CreateDirectory(blocker);
        session.FilterMetric("ctf-max", 3.5);
        session.Apply(session.Settings);
        Assert.StartsWith("Checkpoint could not be saved", session.Problem);
        lease.Dispose();
        Assert.Equal(0, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromHours(1)));
        Assert.True(Assert.Single(_manager.LoadedSessions).SavesFailing);
        Assert.True(_manager.IsCurrent(session));
        Assert.Equal(3.5, _manager.GetOrCreate(identity).MaxCtf);
        // Once saving works again it unloads, and nothing is lost.
        Directory.Delete(blocker);
        session.Apply(session.Settings);
        Assert.Equal("", session.Problem);
        Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
        Assert.Equal(3.5, _manager.GetOrCreate(identity).MaxCtf);
    }

    private sealed class Errors : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Messages = [];
        public void Emit(Serilog.Events.LogEvent e) { if (e.Level >= Serilog.Events.LogEventLevel.Warning) lock (Messages) Messages.Add(e.MessageTemplate.Text); }
    }

    [Fact]
    public void ASessionWhoseCheckpointNeverSavesAgainIsUnloadedInTheEnd()
    {
        // A folder gone for good (deleted outside Relay, a read-only remount) kept the session, and its retries, forever.
        var errors = new Errors();
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(new Serilog.LoggerConfiguration().WriteTo.Sink(errors).CreateLogger(), TimeSpan.FromMinutes(10));
        var identity = Identity();
        var session = Populate(manager.GetOrCreate(identity), 3);
        session.Apply(session.Settings);
        Directory.CreateDirectory(Checkpoint(identity) + ".writing");
        session.FilterMetric("ctf-max", 3.5);
        session.Apply(session.Settings);
        Assert.Equal(0, manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromMinutes(10) + LiveSessionManager.KeepUnsaved - TimeSpan.FromMinutes(1)));
        Assert.Equal(1, manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromMinutes(10) + LiveSessionManager.KeepUnsaved + TimeSpan.FromMinutes(1)));
        UntilQuiet(manager);
        Assert.Empty(manager.LoadedSessions);
        lock (errors.Messages) Assert.Contains(errors.Messages, m => m.Contains("are lost"));
    }

    [Fact]
    public void UnloadingIdleSessionsLeavesALoadInProgressAlone()
    {
        // "Unload idle now" while a view was loading took the entry out: the session it loaded ran
        // outside the manager, never disposed, and the next use loaded a second one on the same folder.
        if (OperatingSystem.IsWindows()) return;
        var identity = Saved(2);
        using var opened = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var writer = BlockLoad(identity, opened, release);
        var load = Task.Run(() => _manager.GetOrCreate(identity));
        try
        {
            UntilLoading(load, opened);
            Assert.Equal(0, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1), TimeSpan.Zero));
        }
        finally { release.Set(); }
        writer.Wait();
        var session = load.Result;
        Assert.True(_manager.IsCurrent(session), "The session that was loading is not the manager's.");
        Assert.Same(session, _manager.GetOrCreate(identity));
        Assert.Equal(2, session.Movies.Count);
    }

    [Fact]
    public void AFolderOpenUnderAnotherKeyIsNotLoadedTwice()
    {
        // A space attached twice (before attaching checked for it) gave one folder two keys: two catalogs and two queues
        // on the same files, which the queue's file lock does not stop within one process on every file system.
        if (OperatingSystem.IsWindows()) return;
        var identity = Identity();
        Directory.CreateDirectory(_root);
        string alias = _root + "-alias";
        Directory.CreateSymbolicLink(alias, _root);
        try
        {
            var twin = new LiveSessionIdentity(1, 2, 1, Path.Combine(alias, "1"), Path.Combine(alias, "1", "tasks"));
            var lease = _manager.Acquire(identity);
            Populate(lease.Session, 2);
            Assert.Throws<InvalidOperationException>(() => _manager.Acquire(twin));
            Assert.Single(_manager.LoadedSessions);
            lease.Dispose();
            Assert.Equal(1, _manager.UnloadIdle(DateTime.UtcNow + TimeSpan.FromDays(1)));
            UntilQuiet(_manager);
            using var other = _manager.Acquire(twin);
            Assert.Equal(2, other.Session.Movies.Count);
            Assert.Throws<InvalidOperationException>(() => _manager.Acquire(identity));
        }
        finally { File.Delete(alias); }
    }

    [Fact]
    public void ACheckpointThatCannotBeCheckedFailsTheLoadInsteadOfStartingEmpty()
    {
        // File.Exists reads a stat error as "missing": the session started empty, and its next save replaced the catalog.
        if (OperatingSystem.IsWindows()) return;
        var identity = Saved(2);
        var mode = File.GetUnixFileMode(identity.SessionDirectory);
        File.SetUnixFileMode(identity.SessionDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            if (File.Exists(Checkpoint(identity))) return; // permissions are not enforced (running as root)
            Assert.ThrowsAny<Exception>(() => _manager.Acquire(identity).Dispose());
            Assert.Empty(_manager.LoadedSessions);
        }
        finally { File.SetUnixFileMode(identity.SessionDirectory, mode); }
        using var lease = _manager.Acquire(identity);
        Assert.Equal(2, lease.Session.Movies.Count);
    }

    public void Dispose()
    {
        _manager.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
