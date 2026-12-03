namespace Refund.Services.LiveSession;
/// <summary>
/// A dispatched training of a session's model: its model file and key, the version it fine-tunes (BaseModel, 0 for none) or
/// the starting model it trains from, the prepared-item count the session's training schedule moves to, and whether it was
/// requested.
/// </summary>
internal sealed record PendingTraining(string OutputModel,ulong Fingerprint,int BaseModel,string Start,int Prepared,bool Requested);
/// <summary>
/// The models a live session trains, apart from its stage keys: a newer model applies to items not yet processed with one,
/// and the redo floor is the explicit way to bring older results up to date. A model replaced or dropped is retired with the
/// tasks in flight at that moment, which may still use it, and deleted after the next save (which no longer names it) once
/// none of them is in flight. Models are some 200 MB each and a session fine-tunes many times. Not thread-safe: the session
/// calls it under its lock.
/// </summary>
/// <param name="folder">The session's own models folder: only models in it are ever deleted, never a starting model or one from elsewhere.</param>
/// <param name="tasksInFlight">The ids of the session's tasks in flight.</param>
/// <param name="session">The session's key, as log messages name it.</param>
internal sealed class ModelVersions(string folder,SessionStateFile stateFile,Func<IEnumerable<string>> tasksInFlight,Serilog.ILogger logger,string session)
{
    private readonly List<(string Path,HashSet<string> Tasks)> _retired=[];
    public string Folder=>folder;
    /// <summary>Version of the newest model; it keeps counting when a model is dropped or its file goes missing.</summary>
    public int Version{get;set;}
    /// <summary>The current model's file; "" when it was dropped or went missing.</summary>
    public string CurrentFile{get;set;}="";
    /// <summary>A trained model is on disk, so items can be processed with it.</summary>
    public bool HasModel=>Version>0&&CurrentFile.Length>0;
    /// <summary>Results made with a model older than this are outdated; set by <see cref="Forget"/> and <see cref="RedoOlder"/>.</summary>
    public int RedoFloor{get;set;}
    /// <summary>The training in flight, saved so a later start can settle it (see <see cref="Resume"/>).</summary>
    public PendingTraining Pending{get;set;}
    /// <summary>Whether a result made with model <paramref name="version"/> is below the redo floor.</summary>
    public bool Outdates(int version)=>RedoFloor>0&&version<RedoFloor;
    /// <summary>Outdates whatever a model older than the current one made.</summary>
    public void RedoOlder()=>RedoFloor=Version;
    /// <summary>
    /// Drops the current model; false when there is none. The version count goes on: whatever was made with the dropped model
    /// is redone once the next one exists, rather than passing as that model's work.
    /// </summary>
    public bool Forget(){if(Version==0)return false;Retire(CurrentFile);CurrentFile="";RedoFloor=Version+1;return true;}
    /// <summary>
    /// Records a training dispatched to make the next model: it fine-tunes the current model if there is one, else trains
    /// from <paramref name="start"/> (null for from scratch).
    /// </summary>
    public void RecordTraining(string output,ulong key,string start,int prepared,bool requested)=>Pending=new(output,key,HasModel?Version:0,HasModel?"":start??"",prepared,requested);
    /// <summary>
    /// Takes a finished training's model as the next version. Returns the training it settles, the one recorded for this
    /// file; null for another.
    /// </summary>
    public PendingTraining Adopt(string file)
    {
        if(CurrentFile!=file)Retire(CurrentFile);
        CurrentFile=file;Version++;
        var settled=Pending is {} t&&t.OutputModel==file?t:null;
        Pending=null;return settled;
    }
    private bool IsOwnModel(string path)=>path.Length>0&&string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),Path.GetFullPath(folder),StringComparison.Ordinal);
    private void Retire(string path){if(IsOwnModel(path))_retired.Add((path,tasksInFlight().ToHashSet(StringComparer.Ordinal)));}
    /// <summary>Deletes, after the next save, each retired model none of whose tasks is in flight any more.</summary>
    public void Release()
    {
        var inFlight=tasksInFlight();
        for(int i=_retired.Count-1;i>=0;i--)
            if(!_retired[i].Tasks.Overlaps(inFlight)){if(_retired[i].Path!=CurrentFile)stateFile.DeleteAfterSave(_retired[i].Path);_retired.RemoveAt(i);}
    }
    /// <summary>
    /// At the start, with no task of an earlier run left: removes the model files in <see cref="Folder"/> that are neither the
    /// current model nor the training still owed, also those retired by a run that ended, or by a Relay that stopped, before
    /// they were deleted.
    /// </summary>
    public void Prune()
    {
        _retired.Clear();
        string[] files;
        try{files=Directory.Exists(folder)?Directory.GetFiles(folder):[];}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return;}
        string pending=Pending?.OutputModel??"";
        foreach(string file in files)
        {
            string model=file.EndsWith(".progress.json",StringComparison.Ordinal)?file[..^".progress.json".Length]:file;
            if(!model.EndsWith(".pt",StringComparison.Ordinal)||PathsEqual(model,CurrentFile)||PathsEqual(model,pending))continue;
            try{File.Delete(file);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){logger.Debug(ex,"Warp session {Session}: unused model {Model} could not be removed",session,file);}
        }
    }
    private static bool PathsEqual(string a,string b)=>a.Length>0&&b.Length>0&&string.Equals(Path.GetFullPath(a),Path.GetFullPath(b),StringComparison.Ordinal);
    /// <summary>
    /// Settles a training still running when the last run ended. Its worker may have finished it since (it saves the model,
    /// then deletes its progress file): it is returned as Finished, for the session to adopt, if it is what the session would
    /// train now, under <paramref name="key"/> and from <paramref name="start"/> (null for from scratch). Otherwise it is
    /// dropped with its files and returned as Dropped: it is owed again, a fine-tune by the session's schedule (which only a
    /// model moves on) and a requested one by its request.
    /// </summary>
    public (PendingTraining Finished,PendingTraining Dropped) Resume(ulong key,string start)
    {
        if(Pending is not {} t)return (null,null);
        string progress=global::Warp.Tools.TrainingProgress.PathFor(t.OutputModel);
        bool sameStart=t.BaseModel>0?HasModel&&Version==t.BaseModel:!HasModel&&(start??"")==t.Start;
        if(sameStart&&t.Fingerprint==key&&File.Exists(t.OutputModel)&&!File.Exists(progress))return (t,null);
        Pending=null;
        // Deletes what it can: a file left behind is pruned at a later start.
        foreach(string path in new[]{t.OutputModel,progress})if(!string.IsNullOrEmpty(path))try{File.Delete(path);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        return (null,t);
    }
}
