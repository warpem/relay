using Warp.Workers.Queue;
using Warp.Workers.Scheduling;

namespace Refund.Services.LiveSession;
/// <summary>
/// A live session's tasks in one WarpWorker2 task queue folder: writing them for workers, the tasks in flight with the
/// session's record of each, taking back those no worker has claimed, finding the ones workers finished, and the scheduler's
/// manager heartbeat while the session runs. What to issue, and what a result means, is the session's.
/// Not thread-safe: the session calls it under its lock, except where a member says otherwise.
/// </summary>
internal sealed class TaskDispatcher<TTask>
{
    private readonly QueueLayout _layout;
    private readonly TaskQueue _queue;
    private readonly string _logDirectory,_session;
    private readonly Serilog.ILogger _logger;
    private readonly Dictionary<string,TTask> _inflight=[];
    /// <summary>Tasks that could not be taken back, logged once each: a withdrawal is tried again every tick.</summary>
    private readonly HashSet<string> _unwithdrawn=[];
    private Scheduler _scheduler;
    private Thread _heartbeat;
    private CancellationTokenSource _stopHeartbeat;
    private Exception _heartbeatFailure;
    /// <summary>How long a stop waits for the manager heartbeat's current queue call; one hung on the filesystem is left behind.</summary>
    private static readonly TimeSpan HeartbeatStopTimeout=TimeSpan.FromSeconds(10);
    /// <param name="logDirectory">Where the scheduler writes each task's log, as {task id}.log.</param>
    /// <param name="session">The session's key, as log messages name it.</param>
    public TaskDispatcher(string queueDirectory,string logDirectory,string session,Serilog.ILogger logger)
    {
        _layout=new(queueDirectory);_queue=new(_layout);_logDirectory=logDirectory;_session=session;_logger=logger;
    }
    public IReadOnlyDictionary<string,TTask> InFlight=>_inflight;
    public string LogFile(string id)=>Path.Combine(_logDirectory,id+".log");
    /// <summary>
    /// The ids of the tasks workers have claimed and not yet finished, as the queue's running folder lists them now; it
    /// reads the queue, so outside the session's lock. A queue it cannot read lists none.
    /// </summary>
    public HashSet<string> Claimed()
    {
        var ids=new HashSet<string>(StringComparer.Ordinal);
        try{foreach(string file in Directory.EnumerateFiles(_layout.Running,"*.json",SearchOption.AllDirectories))ids.Add(Path.GetFileNameWithoutExtension(file));}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        return ids;
    }
    /// <summary>
    /// How many of a claimed task's main commands its worker has finished, as the worker's log of the task shows them: a
    /// "{yyyy-MM-dd HH:mm:ss.fff} [time] {command} {ms} ms" line after each, "[time] init:" for its init commands. It reads the log, so outside
    /// the session's lock; 0 for a log that is not there or cannot be read. The worker writes the whole log anew with each
    /// line, so a read can find fewer lines than the one before.
    /// </summary>
    public int FinishedCommands(string id)
    {
        const string Stamp="yyyy-MM-dd HH:mm:ss.fff ";
        try
        {
            using var stream=new FileStream(LogFile(id),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(stream);
            int finished=0;
            for(string line;(line=reader.ReadLine())!=null;)
                if(line.Length>Stamp.Length&&line.AsSpan(Stamp.Length).StartsWith("[time] ")&&!line.AsSpan(Stamp.Length+7).StartsWith("init:"))finished++;
            return finished;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return 0;}
    }
    /// <summary>Writes the task for workers, then records it as in flight: one that cannot be written is not.</summary>
    public void Enqueue(TaskItem task,TTask record){_queue.Enqueue(task);_inflight[task.TaskId]=record;}
    /// <summary>A collected task is no longer in flight.</summary>
    public void Remove(string id)=>_inflight.Remove(id);
    /// <summary>Forgets every task in flight and returns their ids, for <see cref="WithdrawUnclaimed"/>.</summary>
    public string[] Clear(){var ids=_inflight.Keys.ToArray();_inflight.Clear();return ids;}
    /// <summary>
    /// Takes back the waiting tasks <paramref name="which"/> picks and returns their records; tasks a worker already holds
    /// finish as issued. A task that cannot be taken back (a filesystem error) runs as issued; the others still are.
    /// </summary>
    public List<TTask> Withdraw(Func<TTask,bool> which)
    {
        var withdrawn=new List<TTask>();
        foreach(var (id,task) in _inflight.ToArray())
        {
            if(!which(task))continue;
            try{if(!_queue.TryWithdraw(id))continue;}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){if(_unwithdrawn.Add(id))_logger.Warning(ex,"Live session {Session}: task {Task} could not be taken back",_session,id);continue;}
            _inflight.Remove(id);withdrawn.Add(task);
        }
        return withdrawn;
    }
    /// <summary>
    /// Outside the session's lock, at the stop, with the ids <see cref="Clear"/> gave: tasks no worker has claimed would run
    /// with nobody to collect them; those a worker holds finish as issued.
    /// </summary>
    public void WithdrawUnclaimed(string[] ids)
    {
        int kept=0;
        foreach(string id in ids)try{_queue.TryWithdraw(id);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){kept++;}
        if(kept>0)_logger.Warning("Live session {Session}: {Count} waiting tasks could not be taken back at the stop",_session,kept);
    }
    /// <summary>
    /// A task a worker finished (<see cref="Succeeded"/>) or gave up on. <see cref="Record"/> is the worker's record of a
    /// task given up on, with its <see cref="TaskItem.CompletedCommands"/> and <see cref="TaskItem.Error"/>; null for a
    /// finished task, or with <see cref="Unreadable"/> when it could not be read. <see cref="RecordFile"/> is where it lies.
    /// </summary>
    internal sealed record FinishedTask(string Id,TTask Task,bool Succeeded,TaskItem Record,Exception Unreadable,string RecordFile);
    /// <summary>
    /// Outside the session's lock: the tasks of <paramref name="pending"/>, taken under it, that workers finished or gave up
    /// on, at most <paramref name="max"/>, each read as it is found. The session takes its lock for each to apply the result,
    /// once it finds the task still in flight.
    /// </summary>
    public IEnumerable<FinishedTask> Collect(KeyValuePair<string,TTask>[] pending,int max,CancellationToken token)
    {
        int count=0;
        foreach(var (id,task) in pending)
        {
            token.ThrowIfCancellationRequested();if(count>=max)yield break;
            string done=Path.Combine(_layout.Done,id+".json"),poison=Path.Combine(_layout.Poisoned,id+".json");
            bool success=File.Exists(done);if(!success&&!File.Exists(poison))continue;count++;
            TaskItem record=null;Exception unreadable=null;
            if(!success)try{record=TaskItem.FromJson(File.ReadAllText(poison));}catch(Exception ex) when(ex is not OperationCanceledException){unreadable=ex;}
            yield return new(id,task,success,record,unreadable,success?done:poison);
        }
    }
    /// <summary>Why the manager heartbeat cancelled the run; null while it has not.</summary>
    public Exception HeartbeatFailure=>Volatile.Read(ref _heartbeatFailure);
    /// <summary>
    /// Outside the session's lock, at the start of a run: makes the queue's folders, then takes the queue for the scheduler and
    /// starts its manager heartbeat. A heartbeat that cannot reach the queue for too long (<see cref="QueueFailures"/>), or
    /// fails otherwise, cancels <paramref name="run"/> and leaves why in <see cref="HeartbeatFailure"/>.
    /// </summary>
    public void Start(CancellationTokenSource run)
    {
        _heartbeatFailure=null;_stopHeartbeat=CancellationTokenSource.CreateLinkedTokenSource(run.Token);var stop=_stopHeartbeat.Token;
        _layout.EnsureDirectories();
        // Relay's scheduler places the workers, and replacements land on the same nodes again: excluding a node only
        // makes its workers quit while the pool's submissions run out. A failing task still gives up after its retries.
        var scheduler=_scheduler=new Scheduler(_layout,_queue,new ExternalProvisioner(),1,logDir:_logDirectory,hostBlacklistEnabled:false);
        // The manager heartbeat ticks on its own thread: the session's loop can block on its input folder (a hung mount), and
        // workers give up on a silent manager after 2 minutes. Only that thread uses the scheduler until it is joined.
        _heartbeat=new Thread(()=>
        {
            var failures=new QueueFailures(_session,_logger);
            while(!stop.IsCancellationRequested)
            {
                // A queue call that fails while the run stops is no failure of the run: the stop was asked for.
                try{scheduler.Tick();failures.Reached(false);}
                catch(Exception ex)
                {
                    if(stop.IsCancellationRequested)return;
                    if(ex is not IOException io||failures.TooLong(io)){Volatile.Write(ref _heartbeatFailure,ex);run.Cancel();return;}
                }
                stop.WaitHandle.WaitOne(1000);
            }
        }){IsBackground=true,Name="Live session manager heartbeat"};
        _heartbeat.Start();
    }
    /// <summary>Outside the session's lock, at the end of a run, also one whose <see cref="Start"/> failed.</summary>
    public void Stop()
    {
        // A heartbeat hung in a queue call must not hold up the stop. It returns as soon as that call does, so its token is
        // kept for it. The scheduler is released anyway: that only frees its queue lock, which Tick never uses, and the
        // next start needs it.
        _stopHeartbeat?.Cancel();
        if(_heartbeat==null||_heartbeat.Join(HeartbeatStopTimeout))_stopHeartbeat?.Dispose();
        else _logger.Warning("Live session {Session}: the manager heartbeat is still in a task queue call; processing stops without it",_session);
        _scheduler?.Dispose();_scheduler=null;_heartbeat=null;_stopHeartbeat=null;
    }
}
/// <summary>
/// A run of failed task queue accesses, as one loop meets them: the queue lives on a shared filesystem, where an access can
/// fail for a moment, so the loop tries again, and only a queue that stays unreadable stops processing.
/// </summary>
internal sealed class QueueFailures(string session,Serilog.ILogger logger)
{
    /// <summary>How long the task queue may stay unreadable before processing stops; workers give up on a silent coordinator after 2 minutes.</summary>
    internal static readonly TimeSpan Tolerance=TimeSpan.FromMinutes(5);
    private DateTime? _since,_warned;
    /// <summary>Warns of a failed queue access every 30 s at most; true once the queue has failed for longer than <see cref="Tolerance"/>.</summary>
    public bool TooLong(IOException ex)
    {
        var now=DateTime.UtcNow;_since??=now;
        if(now-_since>Tolerance)return true;
        if(_warned==null||now-_warned>TimeSpan.FromSeconds(30)){logger.Warning(ex,"Live session {Session}: task queue access failed, trying again: {Message}",session,ex.Message);_warned=now;}
        return false;
    }
    /// <summary>The queue was reached, which ends a run of failures; <paramref name="report"/> logs how long it lasted.</summary>
    public void Reached(bool report)
    {
        if(report&&_since is {} since)logger.Information("Live session {Session}: the task queue is readable again after {Seconds:N0} s",session,(DateTime.UtcNow-since).TotalSeconds);
        _since=_warned=null;
    }
}
