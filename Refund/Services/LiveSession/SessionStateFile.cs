using System.Diagnostics;
using System.Text.Json;

namespace Refund.Services.LiveSession;
/// <summary>What a save did: <see cref="Unchanged"/> when nothing changed since the last; <see cref="Failed"/> starts a run of failures.</summary>
internal enum SaveOutcome{Unchanged,Saved,Recovered,Failed,StillFailing}
/// <summary>
/// A live session's saved state: one JSON file that every save rewrites whole, to a ".writing" file beside it that then
/// replaces it. Changes mark the state unsaved, and the session's save loop writes it once <see cref="Due"/>. Files a
/// finished task leaves behind are deleted only after the next successful save, once the file holds what they recorded.
/// Not thread-safe: the session calls it under its lock, which <see cref="SaveAsync"/> takes itself where it reads or
/// records the session's state. Saves run one at a time.
/// </summary>
internal sealed class SessionStateFile(string path,object sync,JsonSerializerOptions options,Serilog.ILogger logger)
{
    private readonly SemaphoreSlim _gate=new(1,1);
    private readonly Queue<string> _deleteAfterSave=[];
    private bool _dirty;
    private long _version;
    private TimeSpan _interval=MinimumSaveInterval;
    /// <summary>When this session last saved, by the local monotonic clock; null before its first save. <see cref="SavedAt"/>
    /// can come from the shared filesystem's clock (a load), which may run ahead.</summary>
    private long? _lastSave;
    public string Path=>path;
    /// <summary>When this session last saved, else the write time of the file it loaded.</summary>
    public DateTime SavedAt{get;set;}
    /// <summary>Why the last save failed; null once one succeeds.</summary>
    public string Failure{get;private set;}
    /// <summary>Counts changes; a save that took an older count leaves the state unsaved.</summary>
    public long Version=>_version;
    public void MarkChanged(){_dirty=true;_version++;}
    public void DeleteAfterSave(string file)=>_deleteAfterSave.Enqueue(file);
    public bool Due=>_dirty&&(_lastSave is not {} saved||Environment.TickCount64-saved>=(long)_interval.TotalMilliseconds);
    internal static readonly TimeSpan MinimumSaveInterval=TimeSpan.FromSeconds(5),MaximumSaveInterval=TimeSpan.FromMinutes(1);
    /// <summary>
    /// How long the save loop waits after a save before the next: every save rewrites the whole catalog, so a large one is
    /// written less often (about 2 MB/s on average at most, or a tenth of the time). Stopping, unloading and applying
    /// settings still save at once; a crash loses at most this much, and processing redoes it.
    /// </summary>
    internal static TimeSpan SaveInterval(long bytes,TimeSpan duration)
    {
        var wait=TimeSpan.FromSeconds(bytes/2e6);if(wait<duration*10)wait=duration*10;
        return wait<MinimumSaveInterval?MinimumSaveInterval:wait>MaximumSaveInterval?MaximumSaveInterval:wait;
    }
    /// <summary>
    /// Writes the state if anything changed since the last save. <paramref name="capture"/> takes it under the session's
    /// lock, <paramref name="prepare"/> finishes it outside the lock, and <paramref name="written"/> runs once the file is in
    /// place. An I/O failure is kept in <see cref="Failure"/> and returned, not thrown: the save loop tries again.
    /// </summary>
    public async Task<(SaveOutcome Outcome,Exception Error)> SaveAsync<T>(Func<T> capture,Func<T,T> prepare,Action written)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            T state;long version;string[] delete;
            lock(sync)
            {
                if(!_dirty)return (SaveOutcome.Unchanged,null);
                state=capture();version=_version;delete=_deleteAfterSave.ToArray();
            }
            state=prepare(state);
            string temporary=path+".writing";var time=Stopwatch.StartNew();long bytes;
            using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None,65536,true))
            {await JsonSerializer.SerializeAsync(stream,state,options).ConfigureAwait(false);bytes=stream.Position;}
            File.Move(temporary,path,true);
            written();
            // A file that cannot be pruned is no reason to call the save failed.
            foreach(string file in delete)try{File.Delete(file);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){logger.Warning(ex,"Could not prune compiled worker result {Path}",file);}
            bool recovered;
            lock(sync){for(int i=0;i<delete.Length;i++)_deleteAfterSave.Dequeue();SavedAt=DateTime.UtcNow;_lastSave=Environment.TickCount64;recovered=Failure!=null;Failure=null;if(version==_version)_dirty=false;_interval=SaveInterval(bytes,time.Elapsed);}
            return (recovered?SaveOutcome.Recovered:SaveOutcome.Saved,null);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            bool first;lock(sync){first=Failure==null;Failure=ex.Message;}
            return (first?SaveOutcome.Failed:SaveOutcome.StillFailing,ex);
        }
        finally{_gate.Release();}
    }
}
