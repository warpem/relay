namespace Refund.Services.LiveSession;

/// <param name="SpaceDirectory">The root of the session's space, which jobs run in; the session's metadata names its data
/// folder relative to it. Null keeps that folder absolute.</param>
public sealed record LiveSessionIdentity(int ProjectId,int SpaceId,int JobId,string SessionDirectory,string QueueDirectory,string SpaceDirectory=null)
{
    public string Key => $"{ProjectId}/{SpaceId}/{JobId}";
    /// <summary>The task queue of the worker lane whose folder is <paramref name="folder"/> ("" is the queue folder itself).</summary>
    public string LaneQueue(string folder) => Path.Combine(QueueDirectory, folder);
    /// <summary>Where the workers of the lane whose folder is <paramref name="folder"/> write their task logs.</summary>
    public string LaneLogs(string folder) => Path.Combine(SessionDirectory, "logs", folder);
}

/// <summary>What <see cref="LiveSessionManager{TSession,TSettings,TSummary}"/> and DataManager's lifecycle commands use of a loaded session.</summary>
public interface ILiveSession : IDisposable
{
    LiveSessionIdentity Identity {get;}
    event Action Changed;
    bool Running {get;}
    /// <summary>An export job is writing this session's selection.</summary>
    bool Exporting {get;}
    /// <summary>The last save failed; what changed since <see cref="SavedAt"/> exists only in memory.</summary>
    bool SavesFailing {get;}
    DateTime SavedAt {get;}
    /// <summary>The latest problem with the session that needs attention (a failed save, a run that stopped, unreadable input), or "".</summary>
    string Problem {get;}
    /// <summary>The items in the session's catalog.</summary>
    int ItemCount {get;}
    /// <summary>The job's progress: items in the catalog, failed, and processed (failed ones included), from one refresh.</summary>
    (int Total,int Failed,int Processed) Progress {get;}
    /// <summary>Saves what changed; commands that change the session under DataManager's lock call this once they have left it.</summary>
    Task FlushAsync();
}

/// <typeparam name="TSummary">What a session's card shows, saved beside its state for cards of unloaded sessions.</typeparam>
public interface ILiveSession<TSelf,TSettings,TSummary> : ILiveSession
    where TSelf : class,ILiveSession<TSelf,TSettings,TSummary> where TSettings : class where TSummary : class
{
    /// <summary>What the card and header show, as of now.</summary>
    TSummary Summary {get;}
    Task RunAsync(TSettings settings,CancellationToken token);
    /// <summary>Loads the session saved in the identity's folder, or makes a new one there with <paramref name="initialSettings"/> (null: the defaults).</summary>
    static abstract TSelf Create(LiveSessionIdentity identity,Serilog.ILogger logger,TSettings initialSettings);
    /// <summary>The file in the session's folder that holds its <see cref="Summary"/>.</summary>
    static abstract string SummaryFile {get;}
    /// <summary>A saved summary as cards show it while the session is not loaded, so not processing.</summary>
    static abstract TSummary Stopped(TSummary saved);
    /// <summary>The kind of session, as log messages and errors name it ("Warp session").</summary>
    static abstract string Name {get;}
    /// <summary>What its catalog holds, as log messages count it ("movies").</summary>
    static abstract string ItemsName {get;}
}

/// <summary>A loaded session as the State page lists it. <paramref name="SavesFailing"/>: why it is not unloaded.</summary>
public sealed record LoadedSession(string Key,LiveSessionIdentity Identity,int Items,int Leases,bool Running,bool Exporting,DateTime LastUsed,bool SavesFailing=false);

/// <summary>Keeps a session loaded until disposed.</summary>
public interface ILiveSessionLease<out TSession> : IDisposable where TSession : ILiveSession
{
    string Key {get;}
    TSession Session {get;}
}
