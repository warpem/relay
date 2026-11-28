using System.Diagnostics;
using System.Text.Json;
namespace Refund.Services.Warp;

/// <summary>
/// One catalog/coordinator per session, shared by every authorized viewer. A session is loaded while something uses it
/// (a <see cref="WarpSessionLease"/>: an open Warp view, a run, an export, a command) and, when unloading is on, unloaded
/// once it has been idle for the timeout; loading it again restores its checkpoint in well under a second. Cards read
/// <see cref="GetSummary"/>, which never loads a session.
/// </summary>
public sealed class WarpSessionManager : IDisposable
{
    private sealed class Entry
    {
        public Lazy<WarpSession> Session;
        public int Leases;
        public DateTime LastUsed=DateTime.UtcNow;
        // Under _gate. A load that ends after its entry was removed disposes its session instead of keeping it.
        public bool Started,Removed;
        public string Key,Folder;
    }
    /// <summary>A loaded session as the State page lists it. <paramref name="CheckpointFailing"/>: why it is not unloaded.</summary>
    public sealed record LoadedSession(string Key,WarpSessionIdentity Identity,int Movies,int Leases,bool Running,bool Exporting,DateTime LastUsed,bool CheckpointFailing=false);
    // A session whose saves fail stays loaded this much longer than the idle timeout, so a passing outage loses nothing;
    // a folder gone for good does not keep it (and its retries) forever.
    public static readonly TimeSpan KeepUnsaved=TimeSpan.FromHours(6);

    private readonly object _gate=new();
    private readonly Dictionary<string,Entry> _sessions=[];
    private readonly Dictionary<string,Task> _unloading=[];
    // Keys being cleared or deleted; nothing loads them meanwhile.
    private readonly Dictionary<string,int> _removing=[];
    // Canonical session folder -> the entry loaded from it. Two keys on one folder (a space attached twice) would be two
    // catalogs and two queues on the same files.
    private readonly Dictionary<string,Entry> _folders=[];
    private readonly Dictionary<string,(DateTime Checked,DateTime Written,WarpSessionSummary Summary)> _savedSummaries=[];
    private readonly Dictionary<string,DateTime> _summaryRaised=[];
    private readonly HashSet<string> _summaryPending=[];
    private readonly Serilog.ILogger _logger;
    private readonly TimeSpan? _idleUnload;
    private readonly CancellationTokenSource _lifetime=new();
    private readonly Task _unloadLoop;
    private bool _disposed;

    /// <summary>A session's summary changed (its key); raised at most once a second per session.</summary>
    public event Action<string> SummaryChanged;

    /// <param name="idleUnload">Unload sessions nothing has used for this long; null keeps them loaded.</param>
    public WarpSessionManager(Serilog.ILogger logger=null,TimeSpan? idleUnload=null)
    {
        _logger=logger??Serilog.Log.ForContext<WarpSessionManager>();
        _idleUnload=idleUnload;
        _unloadLoop=idleUnload.HasValue?Task.Run(UnloadLoopAsync):Task.CompletedTask;
    }

    public TimeSpan? IdleUnload=>_idleUnload;

    /// <summary>Loads the session if needed and keeps it loaded until the lease is disposed.</summary>
    public WarpSessionLease Acquire(WarpSessionIdentity identity,WarpSettings initialSettings=null)
    {
        var entry=Resolve(identity,initialSettings,lease:true);
        try { return new(this,identity.Key,entry,Loaded(identity.Key,entry)); }
        catch { Release(entry); throw; }
    }

    /// <summary>Loads the session if needed without keeping it loaded; it may be unloaded once idle.</summary>
    public WarpSession GetOrCreate(WarpSessionIdentity identity,WarpSettings initialSettings=null) => Loaded(identity.Key,Resolve(identity,initialSettings,lease:false));

    // A failed load is not kept: it may have been a passing I/O error, so the next use reads the checkpoint again.
    private WarpSession Loaded(string key,Entry entry)
    {
        try { return entry.Session.Value; }
        catch { lock (_gate) if (_sessions.TryGetValue(key,out var current)&&ReferenceEquals(current,entry)) _sessions.Remove(key); throw; }
    }
    private static InvalidOperationException BeingRemoved() => new("The session is being removed.");

    public Task RunAsync(WarpSessionIdentity identity,WarpSettings settings,CancellationToken token) => RunLeasedAsync(identity,settings,token);
    private async Task RunLeasedAsync(WarpSessionIdentity identity,WarpSettings settings,CancellationToken token)
    {
        using var lease=Acquire(identity,settings);
        await lease.Session.RunAsync(settings,token);
    }

    private Entry Resolve(WarpSessionIdentity identity,WarpSettings initialSettings,bool lease)
    {
        while (true)
        {
            Task unloading;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed,this);
                // Its files are being cleared or deleted; loading them now would bring the old catalog back.
                if (_removing.ContainsKey(identity.Key)) throw BeingRemoved();
                // A session being unloaded is saving its checkpoint; restoring now would read an older one.
                if (!_unloading.TryGetValue(identity.Key,out unloading))
                {
                    if (!_sessions.TryGetValue(identity.Key,out var entry))
                    {
                        var created=new Entry{Key=identity.Key};
                        created.Session=new(()=>Load(identity,initialSettings,created),LazyThreadSafetyMode.ExecutionAndPublication);
                        _sessions[identity.Key]=entry=created;
                    }
                    if (lease) entry.Leases++;
                    entry.LastUsed=DateTime.UtcNow;
                    return entry;
                }
            }
            unloading.GetAwaiter().GetResult();
        }
    }

    private WarpSession Load(WarpSessionIdentity identity,WarpSettings initialSettings,Entry entry)
    {
        string folder=Core.DataManager.DataManager.CanonicalDirectory(identity.SessionDirectory);
        lock (_gate)
        {
            if (entry.Removed) throw BeingRemoved();
            if (_folders.TryGetValue(folder,out var other)&&other.Key!=identity.Key)
                throw new InvalidOperationException($"This session's folder is already open as Warp session {other.Key}; its space is connected twice.");
            _folders[folder]=entry; entry.Folder=folder; entry.Started=true;
        }
        var watch=Stopwatch.StartNew();
        WarpSession session;
        try { session=new WarpSession(identity,_logger,initialSettings); }
        catch { lock (_gate) Forget(entry); throw; }
        bool removed;lock (_gate) removed=entry.Removed;
        if (removed) { session.Dispose(); lock (_gate) Forget(entry); throw BeingRemoved(); }
        _logger.Information("Loaded Warp session {Session}: {Movies:N0} movies in {Milliseconds} ms",identity.Key,session.Movies.Count,watch.ElapsedMilliseconds);
        session.Changed+=()=>RaiseSummaryChanged(identity.Key);
        return session;
    }

    // Caller holds _gate. The entry's session is gone; its folder may be loaded again, under any key.
    private void Forget(Entry entry)
    {
        if (entry.Folder!=null&&_folders.TryGetValue(entry.Folder,out var current)&&ReferenceEquals(current,entry)) _folders.Remove(entry.Folder);
    }

    internal void Release(object entryObject)
    {
        var entry=(Entry)entryObject;
        lock (_gate) { entry.Leases=Math.Max(0,entry.Leases-1); entry.LastUsed=DateTime.UtcNow; }
    }

    /// <summary>
    /// Unloads sessions with no lease that are neither processing nor exporting and were last used before
    /// <paramref name="now"/> minus <paramref name="idle"/> (default: the manager's timeout). Their checkpoints are saved
    /// first. Returns how many were unloaded.
    /// </summary>
    public int UnloadIdle(DateTime now,TimeSpan? idle=null)
    {
        var limit=idle??_idleUnload;
        if (!limit.HasValue) return 0;
        string[] keys;
        lock (_gate) { if (_disposed) return 0; keys=_sessions.Keys.ToArray(); }
        int count=0;
        foreach (var key in keys)
            if (TryUnload(key,now,limit.Value)) count++;
        return count;
    }

    // Starts unloading the session if nothing uses it; true if it did. Called without _gate: the session's state is read
    // under its own lock, which processing can hold for a while, and every Acquire waits for _gate.
    private bool TryUnload(string key,DateTime now,TimeSpan idle)
    {
        Entry entry;DateTime used;
        lock (_gate)
        {
            if (_disposed||!_sessions.TryGetValue(key,out entry)||entry.Leases>0||now-entry.LastUsed<idle) return false;
            // Still loading (failed loads are dropped by Loaded): taking it out would leave its session running outside the
            // manager, and the next use would load a second one on the same folder.
            if (!entry.Session.IsValueCreated) return false;
            used=entry.LastUsed;
        }
        var session=entry.Session.Value;
        // A session whose checkpoint cannot be saved keeps what it has in memory until saving works again (see KeepUnsaved).
        if (session.Running||session.Exporting||session.CheckpointFailing&&now-used<idle+KeepUnsaved) return false;
        // Until the unload has saved the summary file, cards get the session's last live summary.
        var summary=session.Summary;
        lock (_gate)
        {
            // Used, removed or unloaded meanwhile: it stays as it is now.
            if (_disposed||!_sessions.TryGetValue(key,out var current)||!ReferenceEquals(current,entry)||entry.Leases>0||entry.LastUsed!=used) return false;
            _sessions.Remove(key);
            _savedSummaries[key]=(DateTime.UtcNow,default,summary);
            var idleFor=now-used;
            _unloading[key]=Task.Run(()=>Unload(key,entry,session,idleFor));
        }
        return true;
    }

    private void Unload(string key,Entry entry,WarpSession session,TimeSpan idle)
    {
        try
        {
            session.Dispose();
            if (session.CheckpointFailing) _logger.Error("Unloaded idle Warp session {Session}, but its last checkpoint could not be saved: changes since {SavedAt} are lost",key,session.SavedAt);
            else _logger.Information("Unloaded idle Warp session {Session} after {Minutes:N0} min unused",key,idle.TotalMinutes);
        }
        catch (Exception ex) { _logger.Error(ex,"Unloading Warp session {Session} failed",key); }
        finally { lock (_gate) { _unloading.Remove(key); Forget(entry); } RaiseSummaryChanged(key); }
    }

    private async Task UnloadLoopAsync()
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        try { while (await timer.WaitForNextTickAsync(_lifetime.Token)) UnloadIdle(DateTime.UtcNow); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Error(ex,"Warp session unloading stopped"); }
    }

    /// <summary>Whether <paramref name="session"/> is the one loaded for its key (not replaced by a clear or unloaded).</summary>
    public bool IsCurrent(WarpSession session)
    {
        if (session==null) return false;
        lock (_gate) return _sessions.TryGetValue(session.Identity.Key,out var entry)&&entry.Session.IsValueCreated&&ReferenceEquals(entry.Session.Value,session);
    }

    /// <summary>The sessions now in memory.</summary>
    public IReadOnlyList<LoadedSession> LoadedSessions
    {
        get
        {
            List<(string Key,Entry Entry)> entries;
            lock (_gate) entries=_sessions.Where(p=>p.Value.Session.IsValueCreated).Select(p=>(p.Key,p.Value)).ToList();
            return entries.Select(e=>
            {
                var s=e.Entry.Session.Value;
                int leases;DateTime used;lock (_gate) { leases=e.Entry.Leases; used=e.Entry.LastUsed; }
                return new LoadedSession(e.Key,s.Identity,s.Movies.Count,leases,s.Running,s.Exporting,used,s.CheckpointFailing);
            }).ToList();
        }
    }

    /// <summary>
    /// What a session's card shows, without loading it: live while it is loaded, else its saved summary (re-read when the
    /// file changes). Null while there is none yet.
    /// </summary>
    public WarpSessionSummary GetSummary(WarpSessionIdentity identity)
    {
        Entry entry;
        lock (_gate) _sessions.TryGetValue(identity.Key,out entry);
        if (entry is { Session.IsValueCreated: true }) return entry.Session.Value.Summary;
        string path=Path.Combine(identity.SessionDirectory,WarpSession.SummaryFile);
        var now=DateTime.UtcNow;
        lock (_gate)
            if (_savedSummaries.TryGetValue(identity.Key,out var cached)&&now-cached.Checked<TimeSpan.FromSeconds(5)) return cached.Summary;
        WarpSessionSummary summary=null;
        DateTime written=File.Exists(path)?File.GetLastWriteTimeUtc(path):default;
        lock (_gate)
            if (_savedSummaries.TryGetValue(identity.Key,out var cached)&&cached.Written==written&&written!=default) { _savedSummaries[identity.Key]=(now,written,cached.Summary); return cached.Summary; }
        if (written!=default)
            // Only a loaded session processes; a saved one that says otherwise is from a run that ended without its last
            // save (Relay was killed), so it reads as stopped.
            try { summary=JsonSerializer.Deserialize<WarpSessionSummary>(File.ReadAllText(path)) is { } saved ? saved with { Running=false,Training=false,TrainingPercent=0,ProcessingRate=null } : null; }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _logger.Warning(ex,"Cannot read Warp session summary {Session}",identity.Key); }
        lock (_gate) _savedSummaries[identity.Key]=(now,written,summary);
        return summary;
    }

    // At most once a second per session; a change within the second is delivered once at its end, never dropped.
    private void RaiseSummaryChanged(string key)
    {
        var now=DateTime.UtcNow;
        TimeSpan wait;
        lock (_gate)
        {
            if (_summaryPending.Contains(key)) return;
            wait=_summaryRaised.TryGetValue(key,out var last)?TimeSpan.FromSeconds(1)-(now-last):TimeSpan.Zero;
            if (wait>TimeSpan.Zero) _summaryPending.Add(key); else _summaryRaised[key]=now;
        }
        if (wait<=TimeSpan.Zero) { Notify(key); return; }
        _ = Task.Delay(wait).ContinueWith(_ =>
        {
            lock (_gate) { _summaryPending.Remove(key); _summaryRaised[key]=DateTime.UtcNow; }
            Notify(key);
        },TaskScheduler.Default);
    }
    private void Notify(string key)
    {
        try { SummaryChanged?.Invoke(key); }
        catch (Exception ex) { _logger.Warning(ex,"A Warp summary listener failed"); }
    }

    /// <summary>Takes the session out of memory, saving its checkpoint; see <see cref="BeginRemoval"/>.</summary>
    public void Remove(WarpSessionIdentity identity) => BeginRemoval(identity).Dispose();

    /// <summary>
    /// Takes the session out to clear or delete its folder: waits for a load or unload in progress, disposes the session
    /// (saving its checkpoint, which a clear keeps the filter thresholds from), and refuses to load it again until the
    /// returned handle is disposed, once the folder is done with.
    /// </summary>
    public IDisposable BeginRemoval(WarpSessionIdentity identity)
    {
        string key=identity.Key;Entry entry;Task unloading;bool started=false;
        lock (_gate)
        {
            _removing[key]=_removing.GetValueOrDefault(key)+1;
            _sessions.Remove(key,out entry);
            _savedSummaries.Remove(key);
            _unloading.TryGetValue(key,out unloading);
            if (entry!=null) { entry.Removed=true; started=entry.Started; }
        }
        var removal=new Removal(this,key);
        try
        {
            unloading?.GetAwaiter().GetResult();
            // A load still running ends first; one that ends now disposes its session itself (see Load).
            WarpSession session=null;
            if (started) try { session=entry.Session.Value; } catch { }
            if (session!=null) { session.Dispose(); lock (_gate) Forget(entry); }
        }
        catch { removal.Dispose(); throw; }
        return removal;
    }
    private void EndRemoval(string key)
    {
        lock (_gate)
        {
            if (--_removing[key]==0) _removing.Remove(key);
            _savedSummaries.Remove(key);
        }
        RaiseSummaryChanged(key);
    }
    private sealed class Removal(WarpSessionManager manager,string key) : IDisposable
    {
        private WarpSessionManager _manager=manager;
        public void Dispose() => Interlocked.Exchange(ref _manager,null)?.EndRemoval(key);
    }

    public void Dispose()
    {
        List<Entry> entries;Task[] unloading;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed=true;
            entries=_sessions.Values.ToList();_sessions.Clear();
            unloading=_unloading.Values.ToArray();
        }
        _lifetime.Cancel();
        try { _unloadLoop.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        Task.WaitAll(unloading);
        foreach (var entry in entries) if (entry.Session.IsValueCreated) entry.Session.Value.Dispose();
    }
}

/// <summary>Keeps a Warp session loaded until disposed.</summary>
public sealed class WarpSessionLease : IDisposable
{
    private WarpSessionManager _manager;
    private readonly object _entry;
    internal WarpSessionLease(WarpSessionManager manager,string key,object entry,WarpSession session) { _manager=manager; _entry=entry; Key=key; Session=session; }
    public string Key { get; }
    public WarpSession Session { get; }
    public void Dispose() => Interlocked.Exchange(ref _manager,null)?.Release(_entry);
}
