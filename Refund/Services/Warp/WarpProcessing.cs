using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;
using Refund.Services.LiveSession;

namespace Refund.Services.Warp;
public sealed partial class WarpSession
{
    /// <summary>The movie's stages, in order, each made from the results <see cref="StageInputs"/> names.</summary>
    private readonly StageChain _stages;
    /// <summary>The stage keys of each folder's movies of each kind under the settings, made as first asked for (see <see cref="KeysOf(int,bool)"/>).</summary>
    private readonly Dictionary<(int Folder,bool Eer),Dictionary<string,ulong>> _keys=[];
    private readonly ModelVersions _models;
    private readonly TaskDispatcher<PendingTask> _dispatcher;
    /// <summary>
    /// New movies discovery has seen but not yet added: a movie joins only once a second listing finds it unchanged, which
    /// over a large folder comes many seconds after the first, so this is shown meanwhile.
    /// </summary>
    public WarpDiscoveryProgress DiscoveryProgress=>Volatile.Read(ref _discoveryProgress);
    private WarpDiscoveryProgress _discoveryProgress=WarpDiscoveryProgress.None;
    private string _runId="";
    private bool _trainRequested,_processingChanged;
    private string _trainingOutput="";
    /// <summary>
    /// The average key each movie was last asked for training halves under, and its result revision then: once its task
    /// records results (the revision moves on), a movie that gave none for that key is not asked again.
    /// </summary>
    private readonly Dictionary<int,(ulong Key,long Revision)> _halvesTried=[];
    private string _halvesProblem="";
    /// <summary>Worker processes the pool runs; the task window grows with it so none of them waits for work.</summary>
    public Func<int> WorkerProcesses {get;set;}
    /// <summary>No-pick extractions finish without a worker; a tick does at most this many, so it never holds the lock long.</summary>
    internal const int InlineExtractionsPerTick=64;
    /// <summary>
    /// How long a worker may spend on a task before it fails the task and ends itself: a GPU or mount that hangs would hold
    /// it forever. Generous, since a timeout is charged to no host and a retry runs the task again. A movie task has a base
    /// and a share for each stage it batches; a training covers its wait of up to 10 minutes for the GPU's other workers,
    /// preparing its sample, and a second for each patch it trains on (4 per movie and epoch), far slower than any GPU.
    /// </summary>
    internal static int MovieTaskSeconds(int stages)=>1800+900*stages;
    internal static int TrainingTaskSeconds(int movies,int epochs)=>ModelVersions.TrainingTaskSeconds(4L*movies*epochs);
    /// <summary>A stage in a movie's task; End is the number of task commands that finish it.</summary>
    private sealed record StageCompletion(string Stage,ulong Fingerprint,int End=int.MaxValue);
    /// <summary>Model is the denoiser version the task uses; TrainingPair marks tasks that export odd/even halves.</summary>
    private sealed record PendingTask(int MovieIndex,string Stage,ulong Fingerprint,string OutputModel="",long SourceLength=0,long SourceWriteTicks=0,StageCompletion[] Completions=null,int Model=0,bool TrainingPair=false);
    /// <summary>After the initial training sample, one movie in this many exports odd/even halves for fine-tuning.</summary>
    internal const int TrainingPairInterval=100;
    /// <summary>Previews let the browser show a micrograph at once; the MRC loads only when the view changes.</summary>
    internal const int PreviewSize=1024;
    public static string PreviewPath(string micrograph)=>Path.Combine(Path.GetDirectoryName(micrograph)??"","previews",Path.GetFileNameWithoutExtension(micrograph)+".png");
    /// <summary>The preview when the worker wrote one; movies processed before previews existed have none.</summary>
    public static string ExistingPreview(string micrograph)=>string.IsNullOrEmpty(micrograph)?null:PreviewPath(micrograph) is var path&&File.Exists(path)?path:null;
    private static string StageLabel(string s)=>s switch{"average"=>"averages","junk"=>"junk detection","ctf"=>"CTF","denoise"=>"denoising","pick"=>"picking","extract"=>"extraction",_=>s};
    // Junk detection has no result flag of its own: a mask alone must not mark the micrograph enhanced (before the first
    // denoiser it is found long before denoising). An outdated mask does outdate the enhanced micrograph (StaleFlag).
    private static WarpStage StageFlag(string stage)=>stage switch{"motion" or "average"=>WarpStage.Motion,"ctf"=>WarpStage.Ctf,"denoise"=>WarpStage.Enhance,"pick"=>WarpStage.Pick,"extract"=>WarpStage.Extract,_=>0};
    private static WarpStage StaleFlag(string stage)=>stage=="junk"?WarpStage.Enhance:StageFlag(stage);
    /// <summary>Whether the denoiser's inputs have their junk erased: it needs the junk found first.</summary>
    internal static bool ErasesJunk(WarpSettings s)=>s.EraseObjects&&s.DetectJunk;
    /// <summary>Each folder's gain reference, by folder number, and the defect map, as the stage keys hold them.</summary>
    private Dictionary<int,ReferenceRevision> _gainRevisions=[];
    private ReferenceRevision _defectsRevision;
    /// <summary>An enabled reference Relay cannot read: every worker would fail to load it, so processing does not start.</summary>
    internal static string UnreadableReference(WarpSettings s)=>(s.Folders??[]).Select(f=>MovieCommands.UnreadableReference(s.CorrectGain,f.GainPath,false,"")).FirstOrDefault(problem=>problem!=null)
        ??MovieCommands.UnreadableReference(false,"",s.CorrectDefects&&MayHoldNonEer(s),s.DefectsPath);
    private static readonly WarpSettings Defaults=new();
    // The denoiser model is not part of any key: a newer model applies to movies not yet denoised,
    // and RedoDenoising is the explicit way to bring older results up to date.
    /// <param name="eer">Keys of EER movies, which are rendered in frame groups and without the defect map; other movies
    /// key the default groups, so that the group count changes nothing for them.</param>
    private static Dictionary<string,ulong> StageKeys(WarpSettings s,bool eer,string gain,string defects)
    {
        ulong raw=StageKey.Fingerprint(new{s.Pixel,s.TargetPixelSize,EerGrouping=eer?s.EerGrouping:Defaults.EerGrouping,Gain=s.CorrectGain?gain??"":"",
            Defects=s.CorrectDefects&&!eer?defects??"":"",s.GainFlipX,s.GainFlipY,s.GainTranspose});
        ulong motion=StageKey.Fingerprint(new{raw,AutoDose=s.MotionGridAuto?s.TotalDose:0,s.MotionMin,s.MotionMax,s.MotionBfactor,s.MotionGridAuto,X=s.MotionGridAuto?0:s.MotionGrid,Y=s.MotionGridAuto?0:s.MotionGridY,Z=s.MotionGridAuto?0:s.MotionGridZ});
        ulong average=StageKey.Fingerprint(new{motion,s.TotalDose,s.SkipFirst,s.SkipLast});
        // Spectra come from aligned exposure groups, so CTF follows the motion fit and the dose that sizes the groups.
        // Warp's CTF fit takes no chromatic aberration.
        ulong fit=StageKey.Fingerprint(new{raw,motion,s.TotalDose,global::Warp.Tools.CtfExposureGroups.DefaultExposure,s.CtfMin,s.CtfMax,s.CtfWindow,s.Voltage,s.Cs,s.Amplitude,s.DefocusMin,s.DefocusMax,s.FitPhase,s.FitThickness,s.CtfGridAuto,X=s.CtfGridAuto?0:s.CtfGridX,Y=s.CtfGridAuto?0:s.CtfGridY});
        // The CTF stage also scores its signal; a new score revision redoes CTF alone, since later stages use only the fit.
        ulong ctf=StageKey.Fingerprint(new{fit,global::Warp.Tools.CtfSignal.Revision});
        // JunkNet reads only the average.
        ulong junk=StageKey.Fingerprint(new{average,s.DetectJunk,Revision=s.DetectJunk?global::Warp.JunkNetTorch.Revision:0});
        // The denoiser deconvolves each average on the fly with the movie's current CTF; without denoising, picking uses the average.
        // Erasing junk follows its mask and how junk is erased and restored.
        ulong denoise=!s.Denoise?StageKey.Fingerprint(new{average,s.Denoise})
            :StageKey.Fingerprint(new{average,ctf=fit,s.Denoise,DeconvolutionStrength,DeconvolutionFalloff,global::Warp.MovieDenoising.PreparationRevision,
                Erasure=ErasesJunk(s)?StageKey.Fingerprint(new{junk,global::Warp.MovieDenoising.JunkRevision}):0UL});
        // Picks near junk are dropped.
        ulong pick=StageKey.Fingerprint(new{denoise,s.Diameter,s.MinSeparation,global::Warp.Tools.BlobPicker.Revision,junk,JunkDistance=s.DetectJunk?s.JunkDistance:0});
        // Keep the saved key for solid blobs so existing sessions can reuse their picks.
        if(s.InnerDiameter>0)pick=StageKey.Fingerprint(new{pick,s.InnerDiameter});
        // Extraction keeps only the picks within the score bounds, so new bounds redo extraction but not picking.
        ulong extract=StageKey.Fingerprint(new{raw,motion,ctf=fit,pick,s.Box,s.TotalDose,s.SkipFirst,s.SkipLast,s.ParticleBounds,global::Warp.Tools.PickSelection.Revision,
            s.RescaleParticles,RescaledBox=s.RescaleParticles?s.RescaledBox:0});
        return new(){["motion"]=motion,["average"]=average,["junk"]=junk,["ctf"]=ctf,["denoise"]=denoise,["pick"]=pick,["extract"]=extract};
    }
    /// <summary>
    /// Forgets the keys, so they are made anew from the settings; with <paramref name="revise"/>, the gain references and
    /// the defect map are measured again first. Workers load the references as a task names them, so a reference changed
    /// on disk is taken at the next Start or Apply, which redoes what it changed.
    /// </summary>
    private void RecomputeStageKeys(bool revise)
    {
        if(revise)(_gainRevisions,_defectsRevision)=RevisedReferences(Settings);
        _keys.Clear();
    }
    // A reference not in use keeps its revision, so that turning its correction on again keeps the results made with it.
    private (Dictionary<int,ReferenceRevision> Gains,ReferenceRevision Defects) RevisedReferences(WarpSettings s)=>
        (s.CorrectGain?s.Folders.ToDictionary(f=>f.Number,f=>ReferenceRevision.Revise(_gainRevisions.GetValueOrDefault(f.Number),f.GainPath)):new(_gainRevisions),
         s.CorrectDefects?ReferenceRevision.Revise(_defectsRevision,s.DefectsPath):_defectsRevision);
    /// <summary>Outside the lock: measures the references of <paramref name="settings"/>, so that applying them reads no file under the lock.</summary>
    public void ReviseReferences(WarpSettings settings)
    {
        Dictionary<int,ReferenceRevision> gains;ReferenceRevision defects;
        lock(_sync)(gains,defects)=(new(_gainRevisions),_defectsRevision);
        if(settings.CorrectGain)foreach(var f in settings.Folders)ReferenceRevision.Revise(gains.GetValueOrDefault(f.Number),f.GainPath);
        if(settings.CorrectDefects)ReferenceRevision.Revise(defects,settings.DefectsPath);
    }
    private Dictionary<string,ulong> KeysOf(WarpMovie m)=>KeysOf(m.Folder,IsEerFile(m.InputPath));
    private Dictionary<string,ulong> KeysOf(int folder,bool eer)
    {
        if(!_keys.TryGetValue((folder,eer),out var keys))_keys[(folder,eer)]=keys=StageKeys(Settings,eer,_gainRevisions.GetValueOrDefault(folder)?.Token,_defectsRevision?.Token);
        return keys;
    }
    /// <summary>The folder a movie was found in; one no longer in the settings has none of its own references.</summary>
    private WarpInputFolder FolderOf(WarpMovie m)=>Settings.Folders.FirstOrDefault(f=>f.Number==m.Folder)??new WarpInputFolder{Number=m.Folder,GainPath=""};
    private bool Current(WarpMovie movie,string stage)=>StageChain.Current(movie.Completed,stage,KeysOf(movie)[stage])&&!RedoneByModel(movie,stage);
    /// <summary>Denoising, and the picks and particles that follow from it, made with a model older than the redo floor.</summary>
    private bool RedoneByModel(WarpMovie movie,string stage)=>Settings.Denoise&&stage is "denoise" or "pick" or "extract"&&_models.Outdates(movie.DenoiseModel);

    /// <summary>
    /// What a session's first denoiser training starts from: the pretrained model (a token workers resolve in their own
    /// installation), the chosen file, or null to train from scratch.
    /// </summary>
    internal static string StartingModel(WarpSettings s)=>s.PretrainedDenoiser?Noise2MicTorch.PretrainedModel:string.IsNullOrWhiteSpace(s.DenoiserStart)?null:s.DenoiserStart;
    public async Task RunAsync(WarpSettings settings,CancellationToken cancellationToken)
    {
        lock(_sync)
        {
            if(_disposed)throw new ObjectDisposedException(nameof(WarpSession));
            if(Running)throw new InvalidOperationException("This Warp session is already running.");
            string error=ValidateSettings(settings)??UnreadableReference(settings);if(error!=null)throw new ArgumentException(error);
            var next=NormalizeSettings(settings) with{OutputPath=Path.Combine(Identity.SessionDirectory,"processing")};
            // Folders first: settings taken without their stage keys would compare results against the old settings' keys.
            Directory.CreateDirectory(next.OutputPath);Directory.CreateDirectory(Path.Combine(next.OutputPath,"input"));
            Settings=next;RecomputeStageKeys(true);StartedAt=DateTime.UtcNow;_completions.Clear();Training=false;_models.ClearTrainingFailure();
            _runId=Guid.NewGuid().ToString("N");_dispatcher.Clear();ResumeTraining();_models.Prune();RefreshStates();_runCancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Running last: whatever fails after it goes through the cleanup below.
            foreach(var d in _discovery.Values){d.Listing.NextPass=DateTime.MinValue;d.Problem="";}_runProblem=_halvesProblem=_discoveryProblem="";Running=true;Save();
        }
        Publish();
        var token=_runCancellation.Token;string[] unclaimed;
        try
        {
            // A queue that cannot be made (permissions, NFS, a file in its place) must not leave the session running.
            _dispatcher.Start(_runCancellation);
            var queueFailures=new QueueFailures(Identity.Key,_logger);
            while(true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    DiscoverBatch(token);
                    CollectCompletions(token);
                    Dispatch(token);
                    var claimed=_dispatcher.Claimed();
                    lock(_sync)
                    {
                        token.ThrowIfCancellationRequested();
                        UpdateTrainingProgress();
                        bool claims=!claimed.SetEquals(_claimed);_claimed=claimed;
                        if(_changedRows.Count>0||_processingChanged){RefreshStates();Save();_processingChanged=false;}
                        // A task a worker took runs now: only the movies' stages change, which are not saved.
                        else if(claims){RefreshStates();PublishRows();}
                    }
                    queueFailures.Reached(true);
                }
                // The queue lives on a shared filesystem that workers on other hosts change all the time; over NFS, reading a
                // folder while it changes can fail ("Stale file handle"). Every step above can be repeated, so the next tick
                // tries again; only a queue that stays unreadable stops processing.
                catch(IOException ex) when(!token.IsCancellationRequested){if(queueFailures.TooLong(ex))throw;}
                UpdateHistogramBatch();
                Publish();
                await Task.Delay(1000,token);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested&&_dispatcher.HeartbeatFailure==null) { }
        catch(Exception caught)
        {
            // A queue the heartbeat could not reach for too long cancels the run; it is the reason processing stopped.
            var ex=_dispatcher.HeartbeatFailure??caught;
            lock(_sync)_runProblem="Processing stopped: "+ex.Message;_logger.Error(ex,"Warp session coordinator failed for {Session}",Identity.Key);
            ExceptionDispatchInfo.Throw(ex);
        }
        finally
        {
            _dispatcher.Stop();
            lock(_sync)
            {
                Running=false;Training=false;_claimed=[];foreach(var d in _discovery.Values)d.Listing.EndPass();_discoveryProgress=WarpDiscoveryProgress.None;
                foreach(var item in _dispatcher.InFlight.Values)if(item.MovieIndex>=0){_movies[item.MovieIndex].ActiveStage="";_changedRows.Add(item.MovieIndex);}
                unclaimed=_dispatcher.Clear();_runCancellation.Dispose();_runCancellation=null;RefreshStates();Save();
            }
            _dispatcher.WithdrawUnclaimed(unclaimed);
            await SaveAsync();Publish();
        }
    }

    /// <summary>
    /// Discovery in one folder: its listing, the problem of its last pass, and the movies it found whose names were already
    /// in the session (each file name is in the session once, whichever folder holds it), which are not added.
    /// </summary>
    private sealed class FolderDiscovery(FileListing<WarpMovie> listing)
    {
        public FileListing<WarpMovie> Listing{get;}=listing;
        /// <summary>What kept the last pass from reading the folder, or what it found there instead of movies; "" when nothing.</summary>
        public string Problem="";
        public string BatchProblem="";
        public bool BatchPending;
        /// <summary>Movies not added for their names, and the first few of those names.</summary>
        public int Duplicates;
        public readonly List<string> DuplicateNames=[];
        public void Duplicate(string name){Duplicates++;if(DuplicateNames.Count<DuplicateNamesShown)DuplicateNames.Add(name);}
    }
    internal const int DuplicateNamesShown=5;
    /// <summary>Discovery in each folder the settings look in, by folder number.</summary>
    private readonly Dictionary<int,FolderDiscovery> _discovery=[];
    /// <summary>The rows by file name: a file whose name is here already is not added.</summary>
    private readonly Dictionary<string,WarpMovie> _byName=new(StringComparer.Ordinal);
    /// <summary>
    /// Points discovery at the folders <paramref name="s"/> looks in: a folder whose location changed is listed anew, and
    /// a folder no longer looked in stops being listed. Its rows stay.
    /// </summary>
    private void ListFolders(WarpSettings s)
    {
        var watched=s.Folders.Where(f=>!f.Removed).ToDictionary(f=>f.Number);
        foreach(int gone in _discovery.Keys.Where(n=>!watched.ContainsKey(n)).ToArray()){_discovery[gone].Listing.EndPass();_discovery.Remove(gone);}
        foreach(var (number,folder) in watched)
        {
            if(!_discovery.TryGetValue(number,out var d))
                _discovery[number]=d=new(new(_sync,_movies.Where(m=>m.Folder==number),_byInput,Listed,Acquired,SourceChanged,InputSettled,()=>_ids=_movies.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal)));
            var listed=new ListedFolder(folder.Path,folder.Pattern,folder.Subfolders,(long)(s.MinimumFileSizeMb*1000000),s.OutputPath);
            if(d.Listing.Folder!=listed){d.Listing.Folder=listed;d.Problem="";d.Duplicates=0;d.DuplicateNames.Clear();if(Running)d.Listing.NextPass=DateTime.MinValue;}
        }
        _discoveryProblem=DiscoveryProblem();
    }
    /// <summary>The folders' discovery problems, one line per folder; "" when there are none.</summary>
    private string DiscoveryProblem()
    {
        var lines=new List<string>();
        foreach(var (number,d) in _discovery.OrderBy(d=>d.Key))
        {
            string where=_discovery.Count==1?"the movie folder":$"folder {number}";
            if(d.Problem.Length>0)lines.Add(d.Problem.Replace("{folder}",where));
            if(d.Duplicates>0)lines.Add($"{d.Duplicates:N0} {(d.Duplicates==1?"movie":"movies")} in {where} not added: {(d.Duplicates==1?"its name is":"their names are")} already in the session ({string.Join(", ",d.DuplicateNames)}{(d.Duplicates>d.DuplicateNames.Count?", …":"")}).");
        }
        return string.Join(" ",lines);
    }

    private void DiscoverBatch(CancellationToken token)
    {
        // Movies a stopped run had still to add are found again (they stay settled), in order with that pass's; a folder
        // listed anew drops what its old location found.
        if(_foundRun!=_runId){_toAdd.Clear();_foundRun=_runId;foreach(var d in _discovery.Values){d.BatchPending=false;d.Listing.ClearRecheck();}}
        foreach(var (number,d) in _discovery)
            if(d.Listing.FolderChanged)
            {
                var kept=_toAdd.Where(f=>f.Folder!=number).ToArray();_toAdd.Clear();foreach(var f in kept)_toAdd.Enqueue(f);
                d.BatchPending=false;d.Listing.ClearRecheck();
            }
        foreach(var (number,d) in _discovery)
        {
            // A folder's pass starts once its last pass's movies are all added.
            if(!_toAdd.Any(f=>f.Folder==number)&&d.Listing.PassDue)ListBatch(number,d,token);
            else if(d.Listing.RecheckDue)try{d.Listing.Recheck(token);}finally{QueueFound(number,d);}
        }
        AddFound(token);
        PublishDiscoveryProgress();
    }
    private void ListBatch(int number,FolderDiscovery d,CancellationToken token)
    {
        if(d.Listing.List(token) is not {} pass)return;
        QueueFound(number,d);
        if(pass.Failure is {} ex){d.Problem="Can't read {folder}: "+ex.Message;_logger.Warning(ex,"Warp input discovery failed in folder {Folder}",number);return;}
        // A listing's problems are shown once its movies are added, with theirs. Every match another session's: the folder
        // is, or holds only, another session's processing folder.
        d.BatchProblem=pass.OnlySessionFiles?"Only another Warp session's files match in {folder}; choose the folder the movies themselves are in.":"";d.BatchPending=true;
    }
    private static KnownFile Listed(WarpMovie m)=>new(m.InputPath,m.Name,new(m.SourceLength,m.SourceWriteTicks),m.InputReady);
    /// <summary>Under the lock: a movie found with another size or time starts over.</summary>
    private void SourceChanged(WarpMovie m,FileStats source)
    {
        RemoveHistogramMovie(m);
        m.SourceLength=source.Length;m.SourceWriteTicks=source.WriteTicks;
        m.Completed.Clear();m.Done=0;m.Failed=false;m.InputReady=false;_changedRows.Add(m.Index);
    }
    private void InputSettled(WarpMovie m){m.InputReady=true;_changedRows.Add(m.Index);}
    private readonly Queue<(int Folder,string Path,string Name,FileStats Source,WarpMovie Moved)> _toAdd=new();
    private string _foundRun="";
    /// <summary>Queues the movies a folder's discovery confirmed to be added, in the order they were recorded (see <see cref="Acquired"/>).</summary>
    private void QueueFound(int number,FolderDiscovery d){foreach(var (path,name,source,moved) in d.Listing.TakeFound())_toAdd.Enqueue((number,path,name,source,moved));}
    /// <summary>
    /// Adds the queued movies in order, each as soon as its link and metadata are written. Writing those is a dozen round
    /// trips to a shared filesystem per movie, so a backlog is written in batches, <see cref="AddConcurrency"/> movies at a
    /// time and outside the lock, for most of each tick; its first movies are processed while the rest are still written.
    /// Rows already in the catalog keep their place: indices key their results. A new movie whose name is already in the
    /// session is not added.
    /// </summary>
    private void AddFound(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        while(_toAdd.Count>0&&time.ElapsedMilliseconds<750)
        {
            token.ThrowIfCancellationRequested();
            var batch=new List<(int Folder,string Path,string Name,FileStats Source,WarpMovie Moved,string Id)>();
            var names=new HashSet<string>(StringComparer.Ordinal);
            var later=new List<(int Folder,string Path,string Name,FileStats Source,WarpMovie Moved)>();
            while(_toAdd.Count>0&&batch.Count<4*AddConcurrency)
            {
                var found=_toAdd.Dequeue();var (folder,path,name,source,moved)=found;
                if(!_discovery.TryGetValue(folder,out var d))continue;
                // Only discovery adds rows, on this thread, so the names are read here without the lock.
                if(moved==null&&_byName.ContainsKey(name))
                {
                    d.Listing.Ignore(path);
                    // A link to a movie found as itself is that movie, not a second one by its name.
                    if(d.Listing.FoundWithoutLinks(path,source))continue;
                    d.Duplicate(name);
                    if(d.Duplicates<=DuplicateNamesShown)_logger.Warning("Warp movie {Path} not added: a movie named {Name} is already in the session",path,name);
                    continue;
                }
                // A second file by a name waits for the first to be added, or left out as a link to a movie found as itself.
                if(moved==null&&!names.Add(name)){later.Add(found);continue;}
                // A row moved away from a path keeps the id, and so the files, made for it there: a movie found there anew
                // gets its own.
                string id=null;
                if(moved==null){id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();for(int n=1;_ids.Contains(id);n++)id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\n{n}"))).ToLowerInvariant();_ids.Add(id);}
                batch.Add((folder,path,name,source,moved,id));
            }
            var written=new (Movie Metadata,Exception Error,bool Duplicate,bool Relinked)[batch.Count];
            try{Parallel.For(0,batch.Count,new ParallelOptions{MaxDegreeOfParallelism=AddConcurrency,CancellationToken=token},i=>written[i]=WriteFound(batch[i].Folder,batch[i].Path,batch[i].Name,batch[i].Source,batch[i].Moved,batch[i].Id));}
            catch(AggregateException ex){ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);}
            for(int i=0;i<batch.Count;i++)
            {
                var (folder,path,name,source,moved,id)=batch[i];var (metadata,error,duplicate,relinked)=written[i];var d=_discovery[folder];
                if(duplicate){_ids.Remove(id??"");d.Listing.Ignore(path);continue;}
                // One movie that cannot be added (a name too long for its link, a job folder without links) is tried again
                // next pass, rather than stopping every pass at it.
                if(error!=null)
                {
                    _ids.Remove(id??"");d.Problem=$"Couldn't add {name} from {{folder}}: {error.Message}";if(d.BatchPending)d.BatchProblem=d.Problem;
                    if(_unregistered.Add(path))_logger.Warning(error,"Warp could not add movie {Path}",path);
                    continue;
                }
                // A row found to have moved here is still where it was: while processing runs, only discovery adds or moves rows.
                if(moved!=null){if(relinked)lock(_sync){_byInput.Remove(moved.InputPath);moved.InputPath=path;moved.SourceWriteTicks=source.WriteTicks;_byInput[path]=moved;d.Listing.Forget(path);_changedRows.Add(moved.Index);}continue;}
                // A backlog takes a while to add: a movie that changed since it settled, or while its batch was written, waits
                // to settle again.
                if(metadata==null||FileStats.Of(new FileInfo(path))!=source){_ids.Remove(id);continue;}
                var m=new WarpMovie{Id=id,Name=name,Folder=folder,InputPath=path,ProcessingPath=metadata.Path,MetadataPath=metadata.XMLPath,
                    AveragePath=metadata.AveragePath,EnhancedPath=EnhancedPath(metadata),ThumbnailPath=metadata.ThumbnailsPath,
                    ParticleStarPath=PicksPath(metadata),
                    ParticleStackPath=Path.Combine(metadata.ParticlesDir,metadata.RootName+"_warp.mrcs"),PixelSize=(double)Settings.TargetPixelSize,EnhancedPixelSize=EnhancedPixelSize,EnhancedPixelSizeY=EnhancedPixelSize,
                    SourceLength=source.Length,SourceWriteTicks=source.WriteTicks,DiscoveredAt=DateTime.UtcNow};
                lock(_sync)if(_byInput.TryAdd(path,m)){m.Index=_movies.Count;_movies.Add(m);_byName.TryAdd(name,m);_changedRows.Add(m.Index);d.Listing.Forget(path);LastInputAt=DateTime.UtcNow;CatalogVersion++;}
            }
            if(later.Count>0){var rest=_toAdd.ToArray();_toAdd.Clear();foreach(var f in later.Concat(rest))_toAdd.Enqueue(f);}
        }
        foreach(var d in _discovery.Values)
            if(d.BatchPending&&!_toAdd.Any(f=>_discovery.GetValueOrDefault(f.Folder)==d)){d.Problem=d.BatchProblem;d.BatchPending=false;}
        _discoveryProblem=DiscoveryProblem();
    }
    /// <summary>When a movie was recorded: by the time in EPU's names, else by its write time.</summary>
    private static long Acquired(string name,FileStats source)=>WarpEpu.Acquired(name)?.Ticks??source.WriteTicks;
    private void PublishDiscoveryProgress()
    {
        int waiting=0;bool listing=false,checking=false;DateTime? next=null;
        foreach(var d in _discovery.Values)
        {
            var p=d.Listing.Progress;waiting+=p.Waiting;listing|=p.Listing;checking|=p.Checking;
            if(p.NextCheck is {} at&&(next==null||at<next))next=at;
        }
        Volatile.Write(ref _discoveryProgress,waiting+_toAdd.Count==0&&!listing?WarpDiscoveryProgress.None:new(waiting,_toAdd.Count,checking,checking?null:next));
    }
    /// <summary>Movies whose link and metadata <see cref="AddFound"/> writes at once: the filesystem's latency, not its bandwidth, limits it.</summary>
    internal const int AddConcurrency=16;
    /// <summary>
    /// Writes a found movie's link and metadata, or a moved row's link anew; touches no session state. A moved row whose movie
    /// changed since it settled is not relinked; a new movie is checked for that when it joins.
    /// </summary>
    private (Movie Metadata,Exception Error,bool Duplicate,bool Relinked) WriteFound(int folder,string path,string name,FileStats source,WarpMovie moved,string id)
    {
        try
        {
            // The same file found twice would be processed and exported twice.
            if(_discovery.TryGetValue(folder,out var d)&&d.Listing.FoundWithoutLinks(path,source))return (null,null,true,false);
            if(moved!=null)
            {
                if(FileStats.Of(new FileInfo(path))!=source)return (null,null,false,false);
                string relink=Path.Combine(Settings.OutputPath,"input",Path.GetFileName(moved.ProcessingPath));
                File.Delete(relink);File.CreateSymbolicLink(relink,path);return (null,null,false,true);
            }
            string inputAlias=Path.Combine(Settings.OutputPath,"input",id+"_"+name);
            if(!File.Exists(inputAlias))File.CreateSymbolicLink(inputAlias,path);
            // The metadata names its raw movie by the link's folder, relative to the space as WarpTools reads it
            // (from the directory jobs run in), so it still leads there after the space moves.
            var metadata=new Movie(Path.Combine(Settings.OutputPath,id+"_"+name),WarpPaths.Relative(Identity.SpaceDirectory,Path.Combine(Settings.OutputPath,"input")),Array.Empty<string>());
            metadata.SaveMeta();
            return (metadata,null,false,false);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return (null,ex,false,false);}
    }
    private readonly HashSet<string> _unregistered=new(StringComparer.Ordinal);
    /// <summary>The ids of the rows and of the movies being added, taken anew as each pass starts: a new movie gets one of its own.</summary>
    private HashSet<string> _ids=[];

    private void Dispatch(CancellationToken token)
    {
        lock(_sync){token.ThrowIfCancellationRequested();IssueTasks(token);}
    }
    /// <summary>Each task is written before anything is marked for it, so one that cannot be written leaves its movie waiting.</summary>
    private void IssueTasks(CancellationToken token)
    {
        int pairs=_movies.Count(TrainingReady);
        if(Settings.Denoise&&!Training&&!_models.TrainingHeld(DateTime.UtcNow)&&pairs>=Settings.TrainAfter)
        {
            // Fine-tuning follows processed movies: only a few of them export training halves.
            int prepared=_movies.Count(m=>!m.Failed&&Current(m,"average")&&Current(m,"ctf"));
            if(_trainRequested||!HasModel||Settings.FineTune&&prepared-_models.LastTrainingCount>=Settings.FineTuneEvery)
            {
                var sample=_movies.Where(TrainingReady).TakeLast(Settings.TrainCount).Select(m=>m.ProcessingPath).ToArray();
                string previous=HasModel?_models.CurrentFile:StartingModel(Settings);
                _trainingOutput=Path.Combine(_models.Folder,$"model-{Guid.NewGuid():N}.pt");Directory.CreateDirectory(Path.GetDirectoryName(_trainingOutput));
                var task=MakeTrainingTask([WorkerCommands.TrainMovieDenoiser(sample,_trainingOutput,previous,Settings.TrainingEpochs,Noise2MicTorch.DeconvolutionStrength,Noise2MicTorch.DeconvolutionFalloff,(float)Settings.TargetPixelSize,ErasesJunk(Settings))]);
                // Training shares a GPU badly (about 3x slower beside three processing workers), so it takes its GPU alone.
                task.Priority=true;task.Exclusive=true;task.MaxRuntimeSeconds=TrainingTaskSeconds(sample.Length,Settings.TrainingEpochs);
                _dispatcher.Enqueue(task,new(-1,"train",ModelKey,_trainingOutput));
                // The fine-tuning schedule and a request are settled only by the model: a training that fails or is cut short
                // is still owed, and one that finishes while Relay is away is taken up at the next start (ResumeTraining).
                _models.RecordTraining(_trainingOutput,ModelKey,StartingModel(Settings),prepared,_trainRequested);
                Training=true;TrainingPercent=0;TrainingProgress=null;_trainRequested=false;_processingChanged=true;
            }
        }
        // Before the first model, movies can only reach CTF estimation and would read their raw stacks again for
        // extraction, so the first training gets the GPU: waiting movie tasks are taken back and none are issued.
        if(Training&&!HasModel){_halvesProblem="";WithdrawWaitingTasks();return;}
        // Each worker holds one task: twice as many keep its read-ahead busy, and one more slot is for a training.
        int window=Math.Max(64,2*(WorkerProcesses?.Invoke()??0)+1),perTick=Math.Max(16,window/4);
        if(_dispatcher.InFlight.Count>=window)return;
        // Halves count once: for a movie whose average is current, or for the task exporting them. The flag of an average
        // being made again counts for nothing; its new average decides.
        int plannedPairs=_movies.Count(m=>!m.Failed&&m.TrainingPairReady&&Current(m,"average"))+_dispatcher.InFlight.Values.Count(p=>p.TrainingPair);
        int submitted=0,inline=0;var clock=Stopwatch.StartNew();bool reachedEnd=true;
        foreach(var m in _movies)
        {
            if(_dispatcher.InFlight.Count>=window||submitted>=perTick||inline>=InlineExtractionsPerTick||inline>0&&clock.ElapsedMilliseconds>=200){reachedEnd=false;break;}
            token.ThrowIfCancellationRequested();
            if(m.Failed||!m.InputReady||m.ActiveStage.Length>0)continue;
            string[] stages=PendingStages(m);if(stages.Length==0)continue;
            // With no picks within the bounds there is nothing to extract, and no reason to read the raw movie again.
            if(stages is ["extract"]&&!HasPicksWithinBounds(m)){ClearExtraction(m);m.Completed["extract"]=KeysOf(m)["extract"];m.Done|=WarpStage.Extract;m.ExtractionRevision++;_changedRows.Add(m.Index);inline++;continue;}
            // Everything the movie still needs runs in one task, so the raw movie is decoded once.
            bool averaging=stages.Contains("average");
            bool pair=averaging&&Settings.Denoise&&(plannedPairs<Settings.TrainCount||m.Index%TrainingPairInterval==0);
            if(averaging&&!pair){DeleteTrainingHalves(m);m.TrainingPairReady=false;_halvesTried.Remove(m.Index);}
            if(Issue(m,stages,pair))submitted++;
        }
        bool Tried(WarpMovie m)=>_halvesTried.TryGetValue(m.Index,out var asked)&&asked.Key==KeysOf(m)["average"]&&m.ResultRevision>asked.Revision;
        // Halves come only with an average. Before the first model, once no movie still to be averaged can add them, movies
        // whose average is current but has none (denoising turned on later, or a sample cut short) export it again with
        // them, latest first as the sample takes them. A movie that gave none for its average is not asked again.
        bool scanned=true;
        if(reachedEnd&&Settings.Denoise&&!HasModel&&!_models.TrainingHeld(DateTime.UtcNow))
            for(int i=_movies.Count-1;i>=0&&plannedPairs<Settings.TrainCount;i--)
            {
                if(_dispatcher.InFlight.Count>=window||submitted>=perTick){scanned=false;break;}
                var m=_movies[i];
                if(m.Failed||!m.InputReady||m.ActiveStage.Length>0||m.TrainingPairReady||!Current(m,"average")||Tried(m))continue;
                var pending=PendingStages(m);
                if(Issue(m,_stages.Order.Where(s=>s=="average"||pending.Contains(s)).ToArray(),true))submitted++;
            }
        // A movie asked for halves whose average came back without them has fewer than two frames to split. That blocks
        // the first training only once no more halves can come: none are being exported, and no movie is left to ask.
        if(_dispatcher.InFlight.Values.Any(p=>p.TrainingPair))_halvesProblem="";
        else if(reachedEnd&&scanned)
        {
            int halvesless=Settings.Denoise&&!HasModel&&plannedPairs<Settings.TrainAfter?_movies.Count(m=>!m.Failed&&m.ActiveStage.Length==0&&!m.TrainingPairReady&&Current(m,"average")&&Tried(m)):0;
            _halvesProblem=halvesless==0?"":$"{halvesless:N0} {(halvesless==1?"movie gave":"movies gave")} no training halves: the denoiser trains on movies with at least two frames left after the frame skips. Skip fewer frames, or turn denoising off.";
        }

        bool Issue(WarpMovie m,string[] stages,bool pair)
        {
            var (commands,ends)=BuildCommandBatch(m,stages,pair);if(commands.Length==0)return false;
            // An average exported again under its key keeps its junk mask: its preview leaves the junk out again, as the junk stage
            // drew it. The preview finishes the average, so one that fails does not leave every stage recorded and the movie failed.
            if(stages.Contains("average")&&!stages.Contains("junk")&&Settings.DetectJunk&&Current(m,"junk"))
            {
                int average=Array.IndexOf(stages,"average"),end=ends[average];
                commands=[..commands[..end],WorkerCommands.MicrographCreatePreview(m.AveragePath,PreviewPath(m.AveragePath),PreviewSize,new Movie(m.ProcessingPath).MaskPath),WorkerCommands.WaitAsyncTasks(),..commands[end..]];
                for(int i=average;i<ends.Length;i++)ends[i]+=2;
            }
            var task=MakeTask(stages[0],m,commands);var keys=KeysOf(m);
            // Workers take tasks in random order; the first model waits on every movie in its sample, so those go first:
            // movies exporting half-averages now, and those that have them and need their CTF (or average) again.
            task.Priority=Settings.Denoise&&!HasModel&&(pair||m.TrainingPairReady&&(stages.Contains("ctf")||stages.Contains("average")));
            task.MaxRuntimeSeconds=MovieTaskSeconds(stages.Length);
            _dispatcher.Enqueue(task,new(m.Index,stages[0],keys[stages[0]],SourceLength:m.SourceLength,SourceWriteTicks:m.SourceWriteTicks,
                Completions:stages.Select((value,i)=>new StageCompletion(value,keys[value],ends[i])).ToArray(),Model:Model,TrainingPair:pair));
            if(pair){plannedPairs++;_halvesTried[m.Index]=(keys["average"],m.ResultRevision);}
            // A movie asked for halves whose task recorded nothing (cut short by a stop, taken back, failed first) was not asked.
            else if(_halvesTried.TryGetValue(m.Index,out var asked)&&asked.Revision==m.ResultRevision)_halvesTried.Remove(m.Index);
            // The task makes anew the micrograph picking reads, or the picks extraction reads: what came from the old ones is
            // outdated from now on, so a task that fails after that stage, or stops before picking, leaves them to be redone.
            foreach(string later in stages.Contains("denoise")?["pick","extract"]:stages.Contains("pick")?new[]{"extract"}:[])
                if(m.Completed.ContainsKey(later))m.Completed[later]=0;
            m.ActiveStage=string.Join(" → ",stages.Select(StageLabel));_changedRows.Add(m.Index);return true;
        }
    }
    /// <summary>
    /// Stages the movie still needs, in order, up to the first one that cannot run yet: denoising before the first model,
    /// picking and extraction with picking off.
    /// </summary>
    private string[] PendingStages(WarpMovie m)=>_stages.Pending(stage=>Current(m,stage),stage=>stage=="denoise"&&Settings.Denoise&&!HasModel||stage is "pick" or "extract"&&!Settings.PickingEnabled);
    /// <summary>
    /// A movie trains the denoiser once its half-averages and its CTF are current: training deconvolves the halves on
    /// the fly with that CTF. When junk is erased, its mask must be current too.
    /// </summary>
    private bool TrainingReady(WarpMovie m)=>!m.Failed&&m.TrainingPairReady&&Current(m,"average")&&Current(m,"ctf")&&(!ErasesJunk(Settings)||Current(m,"junk"));
    /// <summary>What picking reads: the denoised micrograph, or the average without denoising.</summary>
    private string EnhancedPath(Movie metadata)=>Settings.Denoise?metadata.AverageDenoisedPath:metadata.AveragePath;
    private double EnhancedPixelSize=>Settings.Denoise?MovieDenoising.Sampling((float)Settings.TargetPixelSize):(double)Settings.TargetPixelSize;
    /// <summary>
    /// The enhanced micrograph's exact pixel size along each axis: a denoised one is close to <see cref="EnhancedPixelSize"/>
    /// but not equal, since its sides were rounded to even pixels.
    /// </summary>
    private (double X,double Y) EnhancedPixelSizes(Movie metadata)
    {
        if(!Settings.Denoise)return ((double)Settings.TargetPixelSize,(double)Settings.TargetPixelSize);
        var dims=global::Warp.Headers.MapHeader.ReadFromFile(metadata.AveragePath).Dimensions;
        var size=MovieDenoising.DenoisedPixelSize(new int2(dims.X,dims.Y),(float)Settings.TargetPixelSize);
        // A header of no pixels would put every exported and drawn pick at the origin.
        if(!float.IsFinite(size.X)||!float.IsFinite(size.Y)||size.X<=0||size.Y<=0)throw new InvalidDataException("Aligned average has no pixels.");
        return (size.X,size.Y);
    }
    /// <summary>Where picking <see cref="EnhancedPath"/> writes its picks.</summary>
    private string PicksPath(Movie metadata)=>Path.Combine(Path.GetDirectoryName(EnhancedPath(metadata)),"matching",metadata.RootName+"_blob.star");
    /// <summary>Halves left from an earlier export would otherwise train the denoiser again.</summary>
    private static void DeleteTrainingHalves(WarpMovie m){var metadata=new Movie(m.ProcessingPath);DeleteQuietly(metadata.AverageOddPath,metadata.AverageEvenPath);}
    /// <summary>Deletes what it can: a file left behind is overwritten or pruned later.</summary>
    private static void DeleteQuietly(params string[] paths)
    {
        foreach(string path in paths)if(!string.IsNullOrEmpty(path))try{File.Delete(path);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
    }
    /// <summary>Whether any pick lies within the score bounds; an unreadable pick list counts, so the worker reports it.</summary>
    private bool HasPicksWithinBounds(WarpMovie m)
    {
        if(m.Picks==0)return false;
        try{return GetParticles(m).Any(Settings.ParticleBounds.Contains);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException){return true;}
    }
    /// <summary>An extraction that keeps nothing: no particles, and no stack or list left from an earlier extraction.</summary>
    private static void ClearExtraction(WarpMovie m){m.Particles=0;DeleteQuietly(m.ParticleStackPath,m.ExtractedStarPath);}
    /// <summary>A training reads no raw movie, so its workers load no reference for it.</summary>
    private TaskItem MakeTrainingTask(NamedSerializableObject[] commands)=>
        MovieCommands.Task($"{_runId}-{-1:D8}-train-{Guid.NewGuid():N}","train",Processing(Settings with{CorrectGain=false,CorrectDefects=false},new WarpInputFolder{Number=0},true),null,null,commands);
    private TaskItem MakeTask(string stage,WarpMovie m,NamedSerializableObject[] commands)=>
        MovieCommands.Task($"{_runId}-{m.Index:D8}-{stage}-{Guid.NewGuid():N}",stage,Processing(Settings,m),_gainRevisions.GetValueOrDefault(m.Folder)?.Token,_defectsRevision?.Token,commands);
    private (NamedSerializableObject[] Commands,int[] Ends) BuildCommandBatch(WarpMovie movie,string[] stages,bool trainingPair)=>
        MovieCommands.Batch(stages.Select(stage=>BuildCommands(movie,stage,trainingPair)).ToArray());
    private NamedSerializableObject[] BuildCommands(WarpMovie m,string stage,bool trainingPair)
    {
        var processing=Processing(Settings,m);var options=WorkerOptions(processing);
        switch(stage)
        {
            case "motion":return MovieCommands.Motion(m.InputPath,m.ProcessingPath,processing,options);
            case "average":return MovieCommands.Average(m.InputPath,m.ProcessingPath,m.AveragePath,PreviewPath(m.AveragePath),PreviewSize,trainingPair,processing,options);
            case "ctf":return MovieCommands.Ctf(m.InputPath,m.ProcessingPath,processing,options);
        }
        var load=MovieCommands.Load(m.InputPath,processing);
        var commands=new List<NamedSerializableObject>();
        switch(stage)
        {
            // JunkNet reads the exported average; the raw movie is not needed.
            // The average's preview is drawn again with the junk left out of its contrast, as the viewer stretches it.
            case "junk":if(Settings.DetectJunk){commands.Add(WorkerCommands.MovieSegmentJunk(m.ProcessingPath,(float)Settings.TargetPixelSize));commands.Add(WorkerCommands.MicrographCreatePreview(m.AveragePath,PreviewPath(m.AveragePath),PreviewSize,new Movie(m.ProcessingPath).MaskPath));}break;
            case "denoise":
            {
                // Without denoising, picking reads the average, whose preview the average stage made.
                if(!Settings.Denoise)break;
                string output=new Movie(m.ProcessingPath).AverageDenoisedPath;
                commands.Add(WorkerCommands.MovieDenoise(m.ProcessingPath,_models.CurrentFile,(float)Settings.TargetPixelSize,Noise2MicTorch.DeconvolutionStrength,Noise2MicTorch.DeconvolutionFalloff,ErasesJunk(Settings)));
                commands.Add(WorkerCommands.MicrographCreatePreview(output,PreviewPath(output),PreviewSize,Settings.DetectJunk?new Movie(m.ProcessingPath).MaskPath:null));break;
            }
            case "pick":
            {
                // The micrograph the settings make, at its pixel size: a task that makes it anew (denoising again, averaging at
                // another pixel size) picks the new one, while the movie records the old one until the task finishes.
                var metadata=new Movie(m.ProcessingPath);string enhanced=EnhancedPath(metadata);decimal pixel=(decimal)EnhancedPixelSize;
                commands.Add(WorkerCommands.MicrographPickBlobs(enhanced,(float)(Settings.Diameter/pixel/2),(float)(Settings.InnerDiameter/pixel/2),
                    (float)(Settings.Diameter*Settings.MinSeparation/pixel),
                    Settings.DetectJunk?metadata.MaskPath:null,Settings.DetectJunk?(float)(Settings.JunkDistance/pixel):0));break;
            }
            case "extract":commands.Add(load);var particle=options.GetProcessingParticleExport();particle.Suffix="_warp";particle.BoxSize=Settings.Box;particle.BoxSizeResample=Settings.RescaleParticles?Settings.RescaledBox:-1;particle.BinTimes=Settings.BinTimes;var bounds=Settings.ParticleBounds;
                // Picks made by this task are where its picking writes them, at that micrograph's pixel size; earlier picks are
                // extracted as recorded. A denoised micrograph is named too, so that the worker converts along each axis by its
                // exact size (the average is at the nominal one).
                var current=new Movie(m.ProcessingPath);
                var (picks,picked,micrograph)=Current(m,"pick")?(m.ParticleStarPath,m.EnhancedPixelSize,m.EnhancedPath):(PicksPath(current),EnhancedPixelSize,EnhancedPath(current));
                commands.Add(WorkerCommands.MovieExportParticlesFromStar(m.ProcessingPath,particle,picks,(float)picked,
                    bounds.MinCorrelation,bounds.MaxCorrelation,bounds.MinPower,bounds.MaxPower??double.MaxValue,m.ExtractedStarPath,Settings.Denoise?micrograph:null));break;
        }
        commands.Add(WorkerCommands.WaitAsyncTasks());return commands.ToArray();
    }
    private MovieProcessing Processing(WarpSettings s,WarpMovie m)=>Processing(s,FolderOf(m),IsEerFile(m.InputPath));
    /// <summary>
    /// What the movie commands take of <paramref name="s"/> for a movie of <paramref name="folder"/>; a grid Warp sizes
    /// itself is 0. EER movies are rendered without the defect map, so workers need not load it.
    /// </summary>
    private static MovieProcessing Processing(WarpSettings s,WarpInputFolder folder,bool eer)=>new()
    {
        PixelSizeAngstrom=s.Pixel,TargetPixelSizeAngstrom=s.TargetPixelSize,BinTimes=s.BinTimes,EerGroups=s.EerGrouping,DosePerMovie=s.TotalDose,
        CorrectGain=s.CorrectGain,GainPath=folder.GainPath,CorrectDefects=s.CorrectDefects&&!eer,DefectsPath=s.DefectsPath,GainFlipX=s.GainFlipX,GainFlipY=s.GainFlipY,GainTranspose=s.GainTranspose,
        MotionMinAngstrom=s.MotionMin,MotionMaxAngstrom=s.MotionMax,MotionBfactor=s.MotionBfactor,
        MotionGridX=s.MotionGridAuto?0:s.MotionGrid,MotionGridY=s.MotionGridAuto?0:s.MotionGridY,MotionGridZ=s.MotionGridAuto?0:s.MotionGridZ,
        SkipFirst=s.SkipFirst,SkipLast=s.SkipLast,
        CtfWindowPx=s.CtfWindow,CtfMinAngstrom=s.CtfMin,CtfMaxAngstrom=s.CtfMax,DefocusMinMicrometer=s.DefocusMin,DefocusMaxMicrometer=s.DefocusMax,
        VoltageKv=s.Voltage,CsMillimeter=s.Cs,Amplitude=s.Amplitude,FitPhase=s.FitPhase,FitThickness=s.FitThickness,
        CtfGridX=s.CtfGridAuto?0:s.CtfGridX,CtfGridY=s.CtfGridAuto?0:s.CtfGridY,
    };
    private OptionsWarp WorkerOptions(MovieProcessing processing)
    {
        var o=processing.Options();
        o.Picking.BoxSize=Settings.Box;o.Picking.Diameter=(int)Settings.Diameter;o.Tasks.Export2DPixel=Settings.TargetPixelSize;
        return o;
    }

    private void CollectCompletions(CancellationToken token)
    {
        KeyValuePair<string,PendingTask>[] pending;Dictionary<string,string> inputs;
        lock(_sync){pending=_dispatcher.InFlight.ToArray();inputs=pending.ToDictionary(p=>p.Key,p=>p.Value.MovieIndex>=0?_movies[p.Value.MovieIndex].InputPath:null);}
        bool adopted=false;
        // Read before taking the lock: a failed task's record (read by the dispatcher), the raw movie's size and time
        // (discovery, which alone moves a row to another path, runs on this thread), and a training's model.
        foreach(var (id,task,success,record,unreadable,recordFile) in _dispatcher.Collect(pending,16,token))
        {
            var found=inputs[id] is {} input?FileStats.Of(new FileInfo(input)):null;
            long? modelLength=null;
            if(task.MovieIndex<0&&success)try{var model=new FileInfo(task.OutputModel);if(model.Exists)modelLength=model.Length;}catch(IOException){}
            lock(_sync)
            {
                if(!_dispatcher.InFlight.ContainsKey(id))continue;
                bool failed=false;
                try
                {
                    if(task.MovieIndex<0)
                    {
                        if(unreadable!=null)ExceptionDispatchInfo.Throw(unreadable);
                        if(!success)throw new IOException(record?.Error??"Worker task exhausted retries.");
                        if(modelLength is not {} length)throw new IOException("Training finished without its model file.");
                        // A model whose write failed late (a full or failing share) can be left empty; workers could not load it.
                        if(length==0)throw new IOException("Training finished with an empty model file.");
                        // Settings applied while it trained may have dropped what it fine-tuned or the inputs it learned from.
                        if(_models.Pending?.OutputModel!=task.OutputModel){Training=false;TrainingProgress=null;_logger.Information("Warp session {Session}: a training of earlier settings finished and is left out",Identity.Key);}
                        else{AdoptModel(task.OutputModel,task.Fingerprint);adopted=true;}
                    }
                    else
                    {
                        var m=_movies[task.MovieIndex];
                        // Only a movie that is there with other contents outdates what the task made. One that cannot be found or
                        // read just now (an NFS hiccup, a file being moved back) keeps it; discovery notices if it returns changed.
                        if(found is {} source&&(source.Length!=task.SourceLength||source.WriteTicks!=task.SourceWriteTicks)||m.SourceLength!=task.SourceLength||m.SourceWriteTicks!=task.SourceWriteTicks)
                        {
                            RemoveHistogramMovie(m);m.Completed.Clear();m.Done=0;m.InputReady=false;m.ActiveStage="";
                            if(found is {} now){m.SourceLength=now.Length;m.SourceWriteTicks=now.WriteTicks;_discovery.GetValueOrDefault(m.Folder)?.Listing.Unsettled(m.InputPath,now);}
                            _changedRows.Add(m.Index);continue;
                        }
                        if(unreadable!=null)ExceptionDispatchInfo.Throw(unreadable);
                        // A failed task keeps the stages it finished: a picking error must not cost the movie its motion and CTF.
                        int finished=int.MaxValue;string error=null;
                        if(!success){finished=record?.CompletedCommands??0;error=record?.Error??"Worker task exhausted retries.";}
                        int recorded=0;bool averaged=false;
                        foreach(var completion in task.Completions??[])
                        {
                            if(completion.End>finished)break;
                            ReadResult(m,completion.Stage);
                            m.Completed[completion.Stage]=completion.Fingerprint;m.Done|=StageFlag(completion.Stage);recorded++;
                            if(completion.Stage=="denoise"){m.DenoiseModel=Settings.Denoise?task.Model:0;m.DenoiseRevision++;}
                            // The average's views go by MotionRevision: averaging again (other frame skips) and junk detection
                            // (which draws its preview again) make it anew without motion.
                            averaged|=completion.Stage is "motion" or "average" or "junk";
                            if(completion.Stage=="ctf")m.CtfRevision++;
                            if(completion.Stage=="pick")m.PickingRevision++;
                            if(completion.Stage=="extract")m.ExtractionRevision++;
                        }
                        if(averaged)m.MotionRevision++;
                        if(recorded>0)m.ResultRevision++;
                        if(error!=null)throw new IOException(error);
                        m.ActiveStage="";m.Failed=false;m.Error="";_changedRows.Add(m.Index);
                    }
                    LastResultAt=DateTime.UtcNow;
                }
                catch(Exception ex) when(ex is not OperationCanceledException){failed=true;FailTask(task,ex.Message);_logger.Warning(ex,"Warp task {Task} failed",id);}
                // A finished task's log is not needed any more; a failed one's tells why.
                // The checkpoint writer prunes compiled terminal records (and models no task in flight may use) after its next flush.
                finally{_dispatcher.Remove(id);_stateFile.DeleteAfterSave(recordFile);if(success&&!failed)_stateFile.DeleteAfterSave(_dispatcher.LogFile(id));_models.Release();_processingChanged=true;}
            }
        }
        // After the lock: a new model changes what waiting tasks should do (see WithdrawWaitingTasks).
        if(adopted)WithdrawWaitingTasks();
    }
    private void UpdateTrainingProgress()
    {
        if(!Training||string.IsNullOrEmpty(_trainingOutput))return;
        var progress=global::Warp.Tools.TrainingProgress.TryRead(global::Warp.Tools.TrainingProgress.PathFor(_trainingOutput));
        if(progress==null||progress==TrainingProgress)return;
        TrainingProgress=progress;TrainingPercent=progress.Percent;_plotDirty=true;
    }
    /// <summary>
    /// A new model changes what waiting tasks should do: before the first model they stop after CTF estimation,
    /// afterwards they should denoise with the newest one. Tasks a worker already holds finish as issued.
    /// </summary>
    private void WithdrawWaitingTasks()
    {
        // A movie task that cannot be taken back runs as issued, and an adopted model is not mistaken for a failed training.
        lock(_sync)foreach(var task in _dispatcher.Withdraw(task=>task.MovieIndex>=0)){var m=_movies[task.MovieIndex];m.ActiveStage="";_changedRows.Add(m.Index);}
    }
    /// <summary>Fails a task's movie, or the training.</summary>
    private void FailTask(PendingTask task,string error)
    {
        if(task.MovieIndex<0){Training=false;_models.FailTraining(error);}
        else{var m=_movies[task.MovieIndex];m.ActiveStage="";m.Failed=true;m.Error=error;_changedRows.Add(m.Index);}
    }
    /// <summary>Takes a finished training's model; only now is the training it was dispatched for settled.</summary>
    private void AdoptModel(string path,ulong key)
    {
        _models.Adopt(path,key);
        Training=false;TrainingPercent=100;TrainingProgress=null;
    }
    /// <summary>
    /// A training still running when the last run ended is taken if its worker finished it and it is what the session
    /// would train now (see <see cref="ModelVersions.Resume"/>); a requested one that is not is requested again.
    /// </summary>
    private void ResumeTraining()
    {
        var (finished,dropped)=_models.Resume(ModelKey,StartingModel(Settings));
        if(finished!=null)AdoptModel(finished.OutputModel,finished.Fingerprint);
        else if(dropped is {Requested:true})_trainRequested=true;
    }
    /// <summary>
    /// Warp's CTF resolution estimate, NaN without one: Warp's 0 means no fit over a full CTF oscillation (spectra without
    /// Thon rings), not a perfect fit, so the CTF-fit filter rejects it and the table shows no value.
    /// </summary>
    internal static double CtfFit(decimal estimate)=>estimate>0?(double)estimate:double.NaN;
    /// <summary>
    /// The stages whose results are gone or cannot be read. Looks at files only, so that it runs outside the lock; a
    /// processing folder that cannot be reached just now (a mount down) has nothing gone.
    /// </summary>
    private HashSet<string> MissingResults(WarpMovie m)
    {
        if(!Directory.Exists(Path.GetDirectoryName(m.MetadataPath)))return [];
        var metadata=File.Exists(m.MetadataPath)?new Movie(m.ProcessingPath):null;
        return _stages.Order.Where(stage=>!(stage switch
        {
            "motion"=>metadata is {MetaLoadError:null,OptionsMovement:not null},
            "average"=>File.Exists(m.AveragePath),
            "junk"=>string.IsNullOrEmpty(m.MaskPath)||File.Exists(m.MaskPath),
            "ctf"=>metadata?.OptionsCTF!=null,
            "denoise"=>File.Exists(m.EnhancedPath),
            "pick"=>File.Exists(m.ParticleStarPath),
            // An extraction with nothing within the bounds leaves no files.
            "extract"=>m.Particles==0||File.Exists(m.ExtractedStarPath)&&File.Exists(m.ParticleStackPath),
            _=>true
        })).ToHashSet();
    }
    /// <summary>The stages whose results a stage's are made from, as the stage keys follow them.</summary>
    private string[] StageInputs(string stage)=>stage switch
    {
        "average" or "ctf"=>["motion"],
        "junk"=>["average"],
        "denoise"=>!Settings.Denoise?["average"]:ErasesJunk(Settings)?["average","ctf","junk"]:["average","ctf"],
        "pick"=>["denoise","junk"],
        "extract"=>["motion","ctf","pick"],
        _=>[]
    };
    /// <summary>
    /// Outdates the stages whose results are <paramref name="missing"/>, and those made from them, so that the movie makes
    /// them anew: retried alone, a later stage would fail on them again, or read a lost XML as Warp's defaults.
    /// </summary>
    private void RedoMissingResults(WarpMovie m,IReadOnlySet<string> missing)
    {
        var redo=_stages.Redo(m.Completed,missing);
        if(redo.Count==0)return;
        foreach(string stage in redo)m.Completed.Remove(stage);
        // Motion and averaging share a flag: motion kept keeps its values shown.
        foreach(string stage in redo)if(!m.Completed.Keys.Any(kept=>StageFlag(kept)==StageFlag(stage)))m.Done&=~StageFlag(stage);
        if(redo.Contains("pick")){RemoveHistogramMovie(m);_particleCache.Remove(m.Index);}
        _changedRows.Add(m.Index);
    }
    private void ReadResult(WarpMovie m,string stage)
    {
        if(!File.Exists(m.MetadataPath))throw new IOException("Worker did not produce movie metadata.");
        var metadata=new Movie(m.ProcessingPath);
        // These stages' results are in the metadata itself; an unreadable XML would leave its defaults to be recorded.
        if(stage is "motion" or "junk" or "ctf"&&metadata.MetaLoadError!=null)throw new InvalidDataException("Movie metadata cannot be read: "+metadata.MetaLoadError.Message);
        // Later stages save the metadata again. Saved from a read that lost the motion and CTF fits (a half-written XML
        // reads as an empty movie), it would be exported with Warp's default CTF.
        if(stage is "denoise" or "pick" or "extract"&&(metadata.OptionsMovement==null||metadata.OptionsCTF==null))throw new InvalidDataException("Motion or CTF metadata is missing.");
        switch(stage)
        {
            case "motion":if(metadata.OptionsMovement==null)throw new InvalidDataException("Motion metadata is missing.");m.Motion=(double)metadata.MeanFrameMovement;break;
            case "average":if(!File.Exists(m.AveragePath))throw new IOException("Aligned average is missing.");m.PixelSize=(double)Settings.TargetPixelSize;m.TrainingPairReady=File.Exists(metadata.AverageOddPath)&&File.Exists(metadata.AverageEvenPath);break;
            case "junk":
                if(!Settings.DetectJunk){m.Junk=double.NaN;m.MaskPath="";break;}
                if(!File.Exists(metadata.MaskPath))throw new IOException("Junk mask is missing.");
                m.MaskPath=metadata.MaskPath;m.Junk=metadata.MaskPercentage<0?double.NaN:(double)metadata.MaskPercentage;break;
            case "ctf":if(metadata.OptionsCTF==null)throw new InvalidDataException("CTF metadata is missing.");m.Ctf=CtfFit(metadata.CTFResolutionEstimate);m.CtfSignal=metadata.CTFSignal;m.Defocus=(double)metadata.CTF.Defocus;m.Astigmatism=(double)metadata.CTF.DefocusDelta;m.AstigmatismAngle=(double)metadata.CTF.DefocusAngle;m.Ice=Settings.FitThickness&&metadata.CTFSpecimenThicknessAngstrom>0?(double)metadata.CTFSpecimenThicknessAngstrom:double.NaN;break;
            case "denoise":m.EnhancedPath=EnhancedPath(metadata);if(!File.Exists(m.EnhancedPath))throw new IOException("Enhanced micrograph is missing.");(m.EnhancedPixelSize,m.EnhancedPixelSizeY)=EnhancedPixelSizes(metadata);m.ParticleStarPath=PicksPath(metadata);break;
            case "pick":if(!File.Exists(m.ParticleStarPath))throw new IOException("Particle STAR is missing.");_particleCache.Remove(m.Index);m.Picks=ReadParticles(m.ParticleStarPath).Length;break;
            case "extract":
                if(!File.Exists(m.ExtractedStarPath))throw new IOException("Extracted particle list is missing.");
                m.Particles=ReadParticles(m.ExtractedStarPath).Length;
                if(m.Particles>0&&!File.Exists(m.ParticleStackPath))throw new IOException("Extracted particle stack is missing.");break;
        }
    }
}
/// <summary>
/// What discovery has seen and not yet added: movies still changing or waiting for a second look to confirm them, movies
/// being added, whether they are being looked at now, and when the next look starts if not.
/// </summary>
public sealed record WarpDiscoveryProgress(int Waiting,int Adding,bool Checking,DateTime? NextCheck)
{
    public static readonly WarpDiscoveryProgress None=new(0,0,false,null);
}
