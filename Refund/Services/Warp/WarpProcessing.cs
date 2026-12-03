using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;
using Warp.Workers.Scheduling;
using Refund.Services.LiveSession;

namespace Refund.Services.Warp;
public sealed partial class WarpSession
{
    private static readonly string[] StageOrder=["motion","average","junk","ctf","denoise","pick","extract"];
    private Dictionary<string,ulong> _stageKeys=[];
    private readonly Dictionary<string,PendingTask> _inflight=[];
    private readonly Dictionary<string,(long Length,long WriteTicks,DateTime Observed)> _candidates=new(StringComparer.Ordinal);
    private IEnumerator<string> _discovery;
    private DateTime _nextDiscovery;
    /// <summary>
    /// New movies discovery has seen but not yet added: a movie joins only once a second listing finds it unchanged, which
    /// over a large folder comes many seconds after the first, so this is shown meanwhile.
    /// </summary>
    public WarpDiscoveryProgress DiscoveryProgress=>Volatile.Read(ref _discoveryProgress);
    private WarpDiscoveryProgress _discoveryProgress=WarpDiscoveryProgress.None;
    /// <summary>New files the listing under way saw still changing, and how many the last one left waiting.</summary>
    private readonly List<(string Path,long Acquired)> _passWaiting=[];
    private int _waiting;
    /// <summary>
    /// New files the last listing saw still changing, earliest recorded first. Each is looked at again on its own from 2 s
    /// after that listing (<see cref="Recheck"/>), rather than at the next one, which over a large tree comes up to a minute
    /// later.
    /// </summary>
    private readonly Queue<string> _recheck=new();
    private DateTime _recheckAfter;
    private string _runId="";
    private bool _trainRequested,_trainingFailed,_processingChanged;
    private string _trainingOutput="";
    /// <summary>
    /// The average key each movie was last asked for training halves under, and its result revision then: once its task
    /// records results (the revision moves on), a movie that gave none for that key is not asked again.
    /// </summary>
    private readonly Dictionary<int,(ulong Key,long Revision)> _halvesTried=[];
    /// <summary>Tasks that could not be taken back, logged once each: a withdrawal is tried again every tick.</summary>
    private readonly HashSet<string> _unwithdrawn=[];
    private string _trainingProblem="",_halvesProblem="";
    /// <summary>The training in flight, saved so a later start can settle it (see <see cref="ResumeTraining"/>).</summary>
    private WarpPendingTraining _pendingTraining;
    /// <summary>Worker processes the pool runs; the task window grows with it so none of them waits for work.</summary>
    internal Func<int> WorkerProcesses {get;set;}
    /// <summary>No-pick extractions finish without a worker; a tick does at most this many, so it never holds the lock long.</summary>
    internal const int InlineExtractionsPerTick=64;
    /// <summary>
    /// How long a worker may spend on a task before it fails the task and ends itself: a GPU or mount that hangs would hold
    /// it forever. Generous, since a timeout is charged to no host and a retry runs the task again. A movie task has a base
    /// and a share for each stage it batches; a training covers its wait of up to 10 minutes for the GPU's other workers,
    /// preparing its sample, and a second for each patch it trains on (4 per movie and epoch), far slower than any GPU.
    /// </summary>
    internal static int MovieTaskSeconds(int stages)=>1800+900*stages;
    internal static int TrainingTaskSeconds(int movies,int epochs)=>(int)Math.Min(7*24*3600L,4*3600+4L*movies*epochs);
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
    /// <summary>
    /// The gain reference or defect map the stage keys hold (<see cref="Token"/>), measured through links. Saved with the
    /// session, and taken anew only while stopped: a file that cannot be read just now (moved, archived, a mount down)
    /// keeps it, and so does one with the same contents (<see cref="Hash"/>) touched, or copied with the path pointed there.
    /// </summary>
    internal sealed record ReferenceRevision(string Path,string Token,long Length,long WriteTicks,string Hash);
    private ReferenceRevision _gainRevision,_defectsRevision;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string,long,long),string> ContentHashes=new();
    private static ReferenceRevision Revise(ReferenceRevision previous,string path)
    {
        if(string.IsNullOrEmpty(path))return previous;
        // A path that cannot be read keeps the revision results were made with: Start refuses it, and pointing back at that
        // file again (touched meanwhile) still finds its contents.
        if(SourceStats(new FileInfo(path)) is not {} s)return previous??new(path,path+"|missing",0,0,null);
        if(previous?.Path==path&&previous.Length==s.Length&&previous.WriteTicks==s.WriteTicks)return previous;
        string hash=ContentHash(path,s);
        if(hash!=null&&previous?.Hash==hash)return previous with{Path=path,Length=s.Length,WriteTicks=s.WriteTicks};
        return new(path,$"{path}|{s.Length}|{s.WriteTicks}",s.Length,s.WriteTicks,hash);
    }
    // Hashed once per size and time; null when unreadable, so that a new time then counts as new contents.
    private static string ContentHash(string path,FileStats s)
    {
        if(ContentHashes.TryGetValue((path,s.Length,s.WriteTicks),out string known))return known;
        try{using var stream=File.OpenRead(path);return ContentHashes[(path,s.Length,s.WriteTicks)]=Convert.ToHexString(SHA256.HashData(stream));}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }
    /// <summary>An enabled reference Relay cannot read: every worker would fail to load it, so processing does not start.</summary>
    internal static string UnreadableReference(WarpSettings s)=>
        s.CorrectGain&&SourceStats(new FileInfo(s.GainPath))==null?"The gain reference cannot be read on Relay: "+s.GainPath:
        s.CorrectDefects&&!IsEer(s)&&SourceStats(new FileInfo(s.DefectsPath))==null?"The defect map cannot be read on Relay: "+s.DefectsPath:null;
    private static readonly WarpSettings Defaults=new();
    // The denoiser model is not part of any key: a newer model applies to movies not yet denoised,
    // and RedoDenoising is the explicit way to bring older results up to date.
    private static Dictionary<string,ulong> StageKeys(WarpSettings s,string gain,string defects)
    {
        // EER movies are rendered without the defect map, and only EER movies have frame groups; patterns that may match
        // either kind keep both. Other patterns take the default groups, so that with those a pattern change redoes nothing.
        ulong raw=StageKey.Fingerprint(new{s.Pixel,s.TargetPixelSize,EerGrouping=IsNotEer(s)?Defaults.EerGrouping:s.EerGrouping,Gain=s.CorrectGain?gain??"":"",
            Defects=s.CorrectDefects&&!IsEer(s)?defects??"":"",s.GainFlipX,s.GainFlipY,s.GainTranspose});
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
        // Extraction keeps only the picks within the score bounds, so new bounds redo extraction but not picking.
        ulong extract=StageKey.Fingerprint(new{raw,motion,ctf=fit,pick,s.Box,s.TotalDose,s.SkipFirst,s.SkipLast,s.ParticleBounds,global::Warp.Tools.PickSelection.Revision,
            s.RescaleParticles,RescaledBox=s.RescaleParticles?s.RescaledBox:0});
        return new(){["motion"]=motion,["average"]=average,["junk"]=junk,["ctf"]=ctf,["denoise"]=denoise,["pick"]=pick,["extract"]=extract};
    }
    /// <summary>
    /// The keys, with the references taken anew unless running: workers load them once a run, so a file changed during one
    /// is taken at the next Start, which redoes what it changed.
    /// </summary>
    private void RecomputeStageKeys()
    {
        if(!Running)(_gainRevision,_defectsRevision)=RevisedReferences(Settings);
        _stageKeys=StageKeys(Settings,_gainRevision?.Token,_defectsRevision?.Token);
    }
    // A reference not in use keeps its revision, so that turning its correction on again keeps the results made with it.
    private (ReferenceRevision Gain,ReferenceRevision Defects) RevisedReferences(WarpSettings s)=>
        (s.CorrectGain?Revise(_gainRevision,s.GainPath):_gainRevision,s.CorrectDefects?Revise(_defectsRevision,s.DefectsPath):_defectsRevision);
    /// <summary>The keys <paramref name="s"/> would give, with the references taken anew; changes nothing.</summary>
    private Dictionary<string,ulong> KeysFor(WarpSettings s){var (gain,defects)=RevisedReferences(s);return StageKeys(s,gain?.Token,defects?.Token);}
    /// <summary>
    /// Results made under another input pattern that keys their kind of movie the same way (<see cref="KindKeys"/>) take the
    /// current keys instead of being redone; saved, so this happens once.
    /// </summary>
    private void AdoptKeysOfLinkedFiles()
    {
        var byKind=KindPatterns.ToDictionary(kind=>kind,kind=>KindKeys(Settings,_gainRevision?.Token,_defectsRevision?.Token,kind));
        bool adopted=false;
        foreach(var m in _movies)
            if(KindPattern(m.InputPath) is {} kind)
                foreach(string stage in StageOrder)
                    if(m.Completed.TryGetValue(stage,out ulong key)&&key!=_stageKeys[stage]&&byKind[kind].Any(keys=>keys[stage]==key)){m.Completed[stage]=_stageKeys[stage];_changedRows.Add(m.Index);adopted=true;}
        if(adopted)Save();
    }
    /// <summary>
    /// A pattern naming movies of one kind keys them without what does not apply to that kind (<see cref="StageKeys"/>), and
    /// a generic one with it: the keys a movie of <paramref name="kind"/> made the same way takes under either, while the
    /// pattern <paramref name="s"/> has finds that kind. Changing between them redoes nothing.
    /// </summary>
    private static Dictionary<string,ulong>[] KindKeys(WarpSettings s,string gain,string defects,string kind)=>
        kind!=null&&(IsEer(s)?kind=="*.eer":!IsNotEer(s)||kind=="*.tif")?[StageKeys(s with{InputPattern=kind},gain,defects),StageKeys(s with{InputPattern="*"},gain,defects)]:[];
    private static readonly string[] KindPatterns=["*.eer","*.tif"];
    /// <summary>The pattern naming only movies of this file's kind; null for a file of neither.</summary>
    private static string KindPattern(string file)=>Path.GetExtension(file).ToLowerInvariant() switch{".eer"=>"*.eer",".tif" or ".tiff" or ".mrc" or ".mrcs"=>"*.tif",_=>null};
    private bool Current(WarpMovie movie,string stage)=>movie.Completed.TryGetValue(stage,out ulong value)&&value==_stageKeys[stage]&&!RedoneByModel(movie,stage);
    /// <summary>Denoising, and the picks and particles that follow from it, made with a model older than the redo floor.</summary>
    private bool RedoneByModel(WarpMovie movie,string stage)=>Settings.Denoise&&_minDenoiseModel>0&&stage is "denoise" or "pick" or "extract"&&movie.DenoiseModel<_minDenoiseModel;

    /// <summary>
    /// What a session's first denoiser training starts from: the pretrained model (a token workers resolve in their own
    /// installation), the chosen file, or null to train from scratch.
    /// </summary>
    internal static string StartingModel(WarpSettings s)=>s.PretrainedDenoiser?Noise2MicTorch.PretrainedModel:string.IsNullOrWhiteSpace(s.DenoiserStart)?null:s.DenoiserStart;
    /// <summary>How long the task queue may stay unreadable before processing stops; workers give up on a silent coordinator after 2 minutes.</summary>
    internal static readonly TimeSpan QueueFailureTolerance=TimeSpan.FromMinutes(5);
    /// <summary>How long a stop waits for the manager heartbeat's current queue call; one hung on the filesystem is left behind.</summary>
    internal static readonly TimeSpan HeartbeatStopTimeout=TimeSpan.FromSeconds(10);
    internal async Task RunAsync(WarpSettings settings,CancellationToken cancellationToken)
    {
        lock(_sync)
        {
            if(_disposed)throw new ObjectDisposedException(nameof(WarpSession));
            if(Running)throw new InvalidOperationException("This Warp session is already running.");
            string error=ValidateSettings(settings)??UnreadableReference(settings);if(error!=null)throw new ArgumentException(error);
            var next=NormalizeSettings(settings) with{OutputPath=Path.Combine(Identity.SessionDirectory,"processing")};
            // Folders first: settings taken without their stage keys would compare results against the old settings' keys.
            Directory.CreateDirectory(next.OutputPath);Directory.CreateDirectory(Path.Combine(next.OutputPath,"input"));
            Settings=next;RecomputeStageKeys();AdoptKeysOfLinkedFiles();StartedAt=DateTime.UtcNow;_completions.Clear();Training=false;_trainingFailed=false;
            _runId=Guid.NewGuid().ToString("N");_inflight.Clear();ResumeTraining();PruneModels();RefreshStates();_runCancellation=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Running last: whatever fails after it goes through the cleanup below.
            _nextDiscovery=DateTime.MinValue;_runProblem=_discoveryProblem=_trainingProblem=_halvesProblem="";Running=true;Save();
        }
        Publish();
        var token=_runCancellation.Token;Exception tickFailure=null;Scheduler scheduler=null;Thread ticker=null;TaskQueue queue=null;string[] unclaimed;
        var stopTicking=CancellationTokenSource.CreateLinkedTokenSource(token);var stop=stopTicking.Token;
        try
        {
            // A queue that cannot be made (permissions, NFS, a file in its place) must not leave the session running.
            var layout=new QueueLayout(Identity.QueueDirectory);layout.EnsureDirectories();
            queue=new TaskQueue(layout);
            // Relay's scheduler places the workers, and replacements land on the same nodes again: excluding a node only
            // makes its workers quit while the pool's submissions run out. A failing task still gives up after its retries.
            scheduler=new Scheduler(layout,queue,new ExternalProvisioner(),1,logDir:Path.Combine(Identity.SessionDirectory,"logs"),hostBlacklistEnabled:false);
            // The manager heartbeat ticks on its own thread: the loop below can block on the movie folder (a hung mount), and
            // workers give up on a silent manager after 2 minutes. Only that thread uses the scheduler until it is joined.
            var run=_runCancellation;
            ticker=new Thread(()=>
            {
                DateTime? failingSince=null,lastWarning=null;
                while(!stop.IsCancellationRequested)
                {
                    // A queue call that fails while the run stops is no failure of the run: the stop was asked for.
                    try{scheduler.Tick();failingSince=lastWarning=null;}
                    catch(Exception ex)
                    {
                        if(stop.IsCancellationRequested)return;
                        if(ex is not IOException io||QueueFailedTooLong(io,ref failingSince,ref lastWarning)){Volatile.Write(ref tickFailure,ex);run.Cancel();return;}
                    }
                    stop.WaitHandle.WaitOne(1000);
                }
            }){IsBackground=true,Name="Warp manager heartbeat"};
            ticker.Start();
            DateTime? queueFailingSince=null,lastQueueWarning=null;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    DiscoverBatch(token);
                    CollectCompletions(layout,token);
                    Dispatch(queue,token);
                    lock(_sync)
                    {
                        token.ThrowIfCancellationRequested();
                        UpdateTrainingProgress();
                        if(_changedRows.Count>0||_processingChanged){RefreshStates();Save();_processingChanged=false;}
                    }
                    if(queueFailingSince is {} since)_logger.Information("Warp session {Session}: the task queue is readable again after {Seconds:N0} s",Identity.Key,(DateTime.UtcNow-since).TotalSeconds);
                    queueFailingSince=lastQueueWarning=null;
                }
                // The queue lives on a shared filesystem that workers on other hosts change all the time; over NFS, reading a
                // folder while it changes can fail ("Stale file handle"). Every step above can be repeated, so the next tick
                // tries again; only a queue that stays unreadable stops processing.
                catch(IOException ex) when(!token.IsCancellationRequested){if(QueueFailedTooLong(ex,ref queueFailingSince,ref lastQueueWarning))throw;}
                UpdateHistogramBatch();
                Publish();
                await Task.Delay(1000,token);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested&&Volatile.Read(ref tickFailure)==null) { }
        catch(Exception caught)
        {
            // A queue the heartbeat could not reach for too long cancels the run; it is the reason processing stopped.
            var ex=Volatile.Read(ref tickFailure)??caught;
            lock(_sync)_runProblem="Processing stopped: "+ex.Message;_logger.Error(ex,"Warp session coordinator failed for {Session}",Identity.Key);
            ExceptionDispatchInfo.Throw(ex);
        }
        finally
        {
            // A heartbeat hung in a queue call must not hold up the stop. It returns as soon as that call does, so its token is
            // kept for it. The scheduler is released anyway: that only frees its queue lock, which Tick never uses, and the
            // next start needs it.
            stopTicking.Cancel();
            if(ticker==null||ticker.Join(HeartbeatStopTimeout))stopTicking.Dispose();
            else _logger.Warning("Warp session {Session}: the manager heartbeat is still in a task queue call; processing stops without it",Identity.Key);
            scheduler?.Dispose();
            lock(_sync)
            {
                Running=false;Training=false;_discovery?.Dispose();_discovery=null;_discoveryProgress=WarpDiscoveryProgress.None;
                foreach(var item in _inflight.Values)if(item.MovieIndex>=0){_movies[item.MovieIndex].ActiveStage="";_changedRows.Add(item.MovieIndex);}
                unclaimed=_inflight.Keys.ToArray();_inflight.Clear();_runCancellation.Dispose();_runCancellation=null;RefreshStates();Save();
            }
            // Tasks no worker has claimed would run with nobody to collect them; those a worker holds finish as issued.
            int kept=0;
            if(queue!=null)foreach(string id in unclaimed)try{queue.TryWithdraw(id);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){kept++;}
            if(kept>0)_logger.Warning("Warp session {Session}: {Count} waiting tasks could not be taken back at the stop",Identity.Key,kept);
            await SaveAsync();Publish();
        }
    }
    /// <summary>Warns of a failed queue access every 30 s at most; true once the queue has failed for longer than <see cref="QueueFailureTolerance"/>.</summary>
    private bool QueueFailedTooLong(IOException ex,ref DateTime? since,ref DateTime? warned)
    {
        var now=DateTime.UtcNow;since??=now;
        if(now-since>QueueFailureTolerance)return true;
        if(warned==null||now-warned>TimeSpan.FromSeconds(30)){_logger.Warning(ex,"Warp session {Session}: task queue access failed, trying again: {Message}",Identity.Key,ex.Message);warned=now;}
        return false;
    }

    private void DiscoverBatch(CancellationToken token)
    {
        // Movies a stopped run had still to add are found again (they stay settled), in order with that pass's; other settings' go.
        if(_foundRun!=_runId||!ReferenceEquals(_discoverySettings,Settings)){_toAdd.Clear();_foundRun=_runId;_batchPending=false;_recheck.Clear();}
        // A pass starts once the last one's movies are all added.
        if(_toAdd.Count==0&&(_discovery!=null||DateTime.UtcNow>=_nextDiscovery))ListBatch(token);
        else if(_discovery==null&&_recheck.Count>0&&DateTime.UtcNow>=_recheckAfter)Recheck(token);
        AddFound(token);
        PublishDiscoveryProgress();
    }
    private void ListBatch(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        try
        {
            if(_discovery==null)
            {
                // Movies a pass cut off by a stop had confirmed are found again (they stay settled), in order with this pass's.
                _found.Clear();
                // Subfolders that cannot be read (lost+found, a share's system folders) are passed over rather than stopping
                // every pass there; the input folder itself still has to be readable, rather than looking empty.
                using(var root=Directory.EnumerateFileSystemEntries(Settings.InputPath).GetEnumerator())root.MoveNext();
                _discovery=Directory.EnumerateFiles(Settings.InputPath,Settings.InputPattern,new EnumerationOptions{RecurseSubdirectories=Settings.Recursive,IgnoreInaccessible=true,MaxRecursionDepth=32}).GetEnumerator();
                if(!ReferenceEquals(_discoverySettings,Settings)){_discoverySettings=Settings;_duplicates.Clear();_nextVerification=DateTime.MinValue;}
                // Movies found before are looked at again once a minute, not every pass, to notice one made anew; on a tree that
                // takes long to list, every other listing at most.
                _verifyKnown=DateTime.UtcNow>=_nextVerification;
                if(_verifyKnown)_nextVerification=DateTime.UtcNow+TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMinute,2*_rescan.Ticks));
                lock(_sync){_moved=MovedMovies();_ids=_movies.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);}
                _passProblem="";_passFound=false;_passSessionFiles=0;_passTime=TimeSpan.Zero;
                // The listing looks at the files still waiting itself.
                _passWaiting.Clear();_waiting=_recheck.Count;_recheck.Clear();
            }
            int count=0;
            while(count<ListingEntriesPerTick&&time.ElapsedMilliseconds<250)
            {
                token.ThrowIfCancellationRequested();
                if(!_discovery.MoveNext())
                {
                    // Every match another session's: the input folder is, or holds only, another session's processing folder.
                    if(_passProblem.Length==0&&!_passFound&&_passSessionFiles>0)_passProblem="Only another Warp session's files match in the movie folder; choose the folder the movies themselves are in.";
                    _discovery.Dispose();_discovery=null;QueueFound();
                    foreach(var (waiting,_) in _passWaiting.OrderBy(w=>w.Acquired).ThenBy(w=>w.Path,StringComparer.Ordinal))_recheck.Enqueue(waiting);
                    _passWaiting.Clear();_recheckAfter=DateTime.UtcNow.AddSeconds(2);
                    // A listing's problems are shown once its movies are added, with theirs.
                    _batchProblem=_passProblem;_batchPending=true;_nextDiscovery=DateTime.UtcNow+(_rescan=RescanInterval(_passTime+time.Elapsed));
                    _passProblem="";break;
                }
                string path=Path.GetFullPath(_discovery.Current);
                if(path.StartsWith(Path.GetFullPath(Settings.OutputPath)+Path.DirectorySeparatorChar,StringComparison.Ordinal))continue;
                // Another Warp session's files (its movies' links, averages, particles) when the input folder holds its job, and
                // movies found already without links.
                if(IsSessionFile(Path.GetFileName(path))){_passSessionFiles++;continue;}
                _passFound=true;if(_duplicates.Contains(path)||_found.ContainsKey(path))continue;
                lock(_sync)if(!_verifyKnown&&_byInput.TryGetValue(path,out var known)&&known.InputReady)continue;
                count++;
                // A link is measured by the movie it leads to; one whose movie is missing waits like a movie not there yet.
                var info=new FileInfo(path);
                if(SourceStats(info) is not {} source)continue;
                bool largeEnough=source.Length>0&&source.Length>=(long)(Settings.MinimumFileSizeMb*1000000);
                WarpMovie moved;
                lock(_sync)
                {
                    if(_byInput.TryGetValue(path,out var existing))
                    {
                        if(existing.SourceLength!=source.Length||existing.SourceWriteTicks!=source.WriteTicks)
                        {
                            RemoveHistogramMovie(existing);
                            existing.SourceLength=source.Length;existing.SourceWriteTicks=source.WriteTicks;
                            existing.Completed.Clear();existing.Done=0;existing.Failed=false;existing.InputReady=false;_changedRows.Add(existing.Index);
                            _candidates[path]=(source.Length,source.WriteTicks,DateTime.UtcNow);
                        }
                        // Waits for a movie to settle are not saved: a row restored while waiting starts its wait again.
                        else if(largeEnough&&!existing.InputReady)
                        {
                            if(!_candidates.TryGetValue(path,out var stable))_candidates[path]=(source.Length,source.WriteTicks,DateTime.UtcNow);
                            else if(DateTime.UtcNow-stable.Observed>=TimeSpan.FromSeconds(2)){existing.InputReady=true;_candidates.Remove(path);_changedRows.Add(existing.Index);}
                        }
                        continue;
                    }
                    if(!largeEnough)continue;
                    if(!_candidates.TryGetValue(path,out var observed)||observed.Length!=source.Length||observed.WriteTicks!=source.WriteTicks)
                    {_candidates[path]=(source.Length,source.WriteTicks,DateTime.UtcNow);_passWaiting.Add((path,Acquired(info.Name,source)));continue;}
                    if(DateTime.UtcNow-observed.Observed<TimeSpan.FromSeconds(2)){_passWaiting.Add((path,Acquired(info.Name,source)));continue;}
                    // A movie in the folder its data moved to (the input folder pointed there) keeps its row and results.
                    moved=_moved.TryGetValue(info.Name,out var row)&&row!=null&&row.SourceLength==source.Length&&Math.Abs(row.SourceWriteTicks-source.WriteTicks)<TimeSpan.TicksPerSecond?row:null;
                }
                if(moved!=null)_moved.Remove(info.Name);
                _found[path]=(info.Name,source,Acquired(info.Name,source),moved);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_discovery?.Dispose();_discovery=null;QueueFound();_nextDiscovery=DateTime.UtcNow.AddSeconds(10);_discoveryProblem="Can't read the movie folder: "+ex.Message;_logger.Warning(ex,"Warp input discovery failed");}
        finally{_passTime+=time.Elapsed;}
    }
    /// <summary>
    /// Movies a pass confirmed, by path, with when they were recorded and the row of one that moved here. They are added when
    /// the pass ends, in that order (<see cref="QueueFound"/>): a pass takes many ticks over a large folder.
    /// </summary>
    private readonly Dictionary<string,(string Name,FileStats Source,long Acquired,WarpMovie Moved)> _found=new(StringComparer.Ordinal);
    private readonly Queue<(string Path,string Name,FileStats Source,WarpMovie Moved)> _toAdd=new();
    private string _foundRun="",_batchProblem="";
    private bool _batchPending;
    /// <summary>Time spent in the pass so far, not counting the waits between ticks.</summary>
    private TimeSpan _passTime;
    /// <summary>The wait after the last listing.</summary>
    private TimeSpan _rescan;
    /// <summary>
    /// The wait before the next pass. Each pass lists the whole input tree (and measures its new files) on a shared filesystem,
    /// so a large tree waits ten times as long as its last pass took; a small one is listed again after 3 s, which finds new
    /// movies promptly.
    /// </summary>
    /// <summary>A listing looks at this many files a tick at most, and for 250 ms at most.</summary>
    internal const int ListingEntriesPerTick=16384;
    internal static TimeSpan RescanInterval(TimeSpan pass)=>TimeSpan.FromTicks(Math.Clamp(pass.Ticks*10,3*TimeSpan.TicksPerSecond,60*TimeSpan.TicksPerSecond));
    /// <summary>
    /// Queues the movies the pass found to be added. Folder listings are in no particular order (hashed directories, subfolders
    /// in turn), so a batch found together (a collection already there, a backlog) is put in the order it was recorded: by the
    /// time in EPU's names, else by write time, then by path.
    /// </summary>
    private void QueueFound()
    {
        foreach(var (path,(name,source,_,moved)) in _found.OrderBy(f=>f.Value.Acquired).ThenBy(f=>f.Value.Source.WriteTicks).ThenBy(f=>f.Key,StringComparer.Ordinal))
            _toAdd.Enqueue((path,name,source,moved));
        _found.Clear();
    }
    /// <summary>
    /// Adds the queued movies in order, each as soon as its link and metadata are written. Writing those is a dozen round
    /// trips to a shared filesystem per movie, so a backlog is written in batches, <see cref="AddConcurrency"/> movies at a
    /// time and outside the lock, for most of each tick; its first movies are processed while the rest are still written.
    /// Rows already in the catalog keep their place: indices key their results.
    /// </summary>
    private void AddFound(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        while(_toAdd.Count>0&&time.ElapsedMilliseconds<750)
        {
            token.ThrowIfCancellationRequested();
            var batch=new List<(string Path,string Name,FileStats Source,WarpMovie Moved,string Id)>();
            while(_toAdd.Count>0&&batch.Count<4*AddConcurrency)
            {
                var (path,name,source,moved)=_toAdd.Dequeue();
                // A row moved away from a path keeps the id, and so the files, made for it there: a movie found there anew
                // gets its own.
                string id=null;
                if(moved==null){id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();for(int n=1;_ids.Contains(id);n++)id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\n{n}"))).ToLowerInvariant();_ids.Add(id);}
                batch.Add((path,name,source,moved,id));
            }
            var written=new (Movie Metadata,Exception Error,bool Duplicate,bool Relinked)[batch.Count];
            try{Parallel.For(0,batch.Count,new ParallelOptions{MaxDegreeOfParallelism=AddConcurrency,CancellationToken=token},i=>written[i]=WriteFound(batch[i].Path,batch[i].Name,batch[i].Source,batch[i].Moved,batch[i].Id));}
            catch(AggregateException ex){ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);}
            for(int i=0;i<batch.Count;i++)
            {
                var (path,name,source,moved,id)=batch[i];var (metadata,error,duplicate,relinked)=written[i];
                if(duplicate){_ids.Remove(id??"");_duplicates.Add(path);lock(_sync)_candidates.Remove(path);continue;}
                // One movie that cannot be added (a name too long for its link, a job folder without links) is tried again
                // next pass, rather than stopping every pass at it.
                if(error!=null)
                {
                    _ids.Remove(id??"");_discoveryProblem=$"Couldn't add {name} to the session: {error.Message}";if(_batchPending)_batchProblem=_discoveryProblem;
                    if(_unregistered.Add(path))_logger.Warning(error,"Warp could not add movie {Path}",path);
                    continue;
                }
                // A row found to have moved here is still where it was: while processing runs, only discovery adds or moves rows.
                if(moved!=null){if(relinked)lock(_sync){_byInput.Remove(moved.InputPath);moved.InputPath=path;moved.SourceWriteTicks=source.WriteTicks;_byInput[path]=moved;_candidates.Remove(path);_changedRows.Add(moved.Index);}continue;}
                // A backlog takes a while to add: a movie that changed since it settled, or while its batch was written, waits
                // to settle again.
                if(metadata==null||SourceStats(new FileInfo(path))!=source){_ids.Remove(id);continue;}
                var m=new WarpMovie{Id=id,Name=name,InputPath=path,ProcessingPath=metadata.Path,MetadataPath=metadata.XMLPath,
                    AveragePath=metadata.AveragePath,EnhancedPath=EnhancedPath(metadata),ThumbnailPath=metadata.ThumbnailsPath,
                    ParticleStarPath=PicksPath(metadata),
                    ParticleStackPath=Path.Combine(metadata.ParticlesDir,metadata.RootName+"_warp.mrcs"),PixelSize=(double)Settings.TargetPixelSize,EnhancedPixelSize=EnhancedPixelSize,EnhancedPixelSizeY=EnhancedPixelSize,
                    SourceLength=source.Length,SourceWriteTicks=source.WriteTicks,DiscoveredAt=DateTime.UtcNow};
                lock(_sync)if(_byInput.TryAdd(path,m)){m.Index=_movies.Count;_movies.Add(m);_changedRows.Add(m.Index);_candidates.Remove(path);LastInputAt=DateTime.UtcNow;CatalogVersion++;}
            }
        }
        if(_batchPending&&_toAdd.Count==0){_discoveryProblem=_batchProblem;_batchPending=false;}
    }
    private static long Acquired(string name,FileStats source)=>WarpEpu.Acquired(name)?.Ticks??source.WriteTicks;
    /// <summary>
    /// Looks again at the new files the last listing saw still changing, for 250 ms a tick, and queues those unchanged for 2 s
    /// to be added, as a listing would. One still changing waits its turn again; one gone or made a row meanwhile is dropped
    /// (the next listing finds it if it comes back).
    /// </summary>
    private void Recheck(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        try
        {
            for(int i=_recheck.Count;i>0&&time.ElapsedMilliseconds<250;i--)
            {
                token.ThrowIfCancellationRequested();
                string path=_recheck.Dequeue();
                (long Length,long WriteTicks,DateTime Observed) observed;
                lock(_sync)if(_byInput.ContainsKey(path)||!_candidates.TryGetValue(path,out observed))continue;
                if(DateTime.UtcNow-observed.Observed<TimeSpan.FromSeconds(2)){_recheck.Enqueue(path);continue;}
                var info=new FileInfo(path);
                if(SourceStats(info) is not {} source||source.Length==0||source.Length<(long)(Settings.MinimumFileSizeMb*1000000)){lock(_sync)_candidates.Remove(path);continue;}
                WarpMovie moved;
                lock(_sync)
                {
                    if(source.Length!=observed.Length||source.WriteTicks!=observed.WriteTicks){_candidates[path]=(source.Length,source.WriteTicks,DateTime.UtcNow);_recheck.Enqueue(path);continue;}
                    moved=_moved.TryGetValue(info.Name,out var row)&&row!=null&&row.SourceLength==source.Length&&Math.Abs(row.SourceWriteTicks-source.WriteTicks)<TimeSpan.TicksPerSecond?row:null;
                }
                if(moved!=null)_moved.Remove(info.Name);
                _found[path]=(info.Name,source,Acquired(info.Name,source),moved);
            }
        }
        // The next listing looks at what is left.
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_recheck.Clear();}
        finally{QueueFound();}
    }
    private void PublishDiscoveryProgress()
    {
        bool listing=_discovery!=null,checking=listing||_recheck.Count>0&&DateTime.UtcNow>=_recheckAfter;
        // A listing confirms what the last one left waiting: until it has seen as many, that count stands.
        int waiting=listing?Math.Max(_passWaiting.Count+_found.Count,_waiting):_recheck.Count;
        Volatile.Write(ref _discoveryProgress,waiting+_toAdd.Count==0&&!listing?WarpDiscoveryProgress.None
            :new(waiting,_toAdd.Count,checking,checking?null:_recheck.Count>0?_recheckAfter:_nextDiscovery));
    }
    /// <summary>Movies whose link and metadata <see cref="AddFound"/> writes at once: the filesystem's latency, not its bandwidth, limits it.</summary>
    internal const int AddConcurrency=16;
    /// <summary>
    /// Writes a found movie's link and metadata, or a moved row's link anew; touches no session state. A moved row whose movie
    /// changed since it settled is not relinked; a new movie is checked for that when it joins.
    /// </summary>
    private (Movie Metadata,Exception Error,bool Duplicate,bool Relinked) WriteFound(string path,string name,FileStats source,WarpMovie moved,string id)
    {
        try
        {
            // The same file found twice would be processed and exported twice.
            if(FoundWithoutLinks(path,source))return (null,null,true,false);
            if(moved!=null)
            {
                if(SourceStats(new FileInfo(path))!=source)return (null,null,false,false);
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
    private bool _verifyKnown;
    private DateTime _nextVerification;
    private WarpSettings _discoverySettings;
    private Dictionary<string,WarpMovie> _moved=[];
    private readonly HashSet<string> _duplicates=new(StringComparer.Ordinal),_unregistered=new(StringComparer.Ordinal);
    private string _passProblem="";
    private bool _passFound;
    private int _passSessionFiles;
    private HashSet<string> _ids=[];
    /// <summary>A file a Warp session made for a movie: its name starts with the movie's 64-digit id.</summary>
    private static bool IsSessionFile(string name)=>name.Length>65&&name[64]=='_'&&name.AsSpan(0,64).IndexOfAnyExcept("0123456789abcdef")<0;
    /// <summary>Rows by name whose movie is outside the input folder, as after it moved; null for a name used twice.</summary>
    private Dictionary<string,WarpMovie> MovedMovies()
    {
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Settings.InputPath))+Path.DirectorySeparatorChar;
        var moved=new Dictionary<string,WarpMovie>(StringComparer.Ordinal);
        foreach(var m in _movies)if(!m.InputPath.StartsWith(root,StringComparison.Ordinal))moved[m.Name]=moved.ContainsKey(m.Name)?null:m;
        return moved;
    }
    /// <summary>
    /// The path <paramref name="path"/> leads to through the links on its way from the input folder (the file, or folders
    /// below the input folder); null when there are none, or one cannot be followed.
    /// </summary>
    private static string Unlinked(string path,string root)
    {
        try
        {
            string resolved=root;bool linked=false;
            foreach(string part in Path.GetRelativePath(root,path).Split(Path.DirectorySeparatorChar))
            {
                resolved=Path.Combine(resolved,part);
                if(new FileInfo(resolved).LinkTarget==null)continue;
                linked=true;resolved=new FileInfo(resolved).ResolveLinkTarget(true)?.FullName;if(resolved==null)return null;
            }
            return linked?Path.GetFullPath(resolved):null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }
    /// <summary>Whether a movie found through links is also found without any, as the same file (a folder of links beside the movies, a linked subfolder).</summary>
    private bool FoundWithoutLinks(string path,FileStats source)
    {
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Settings.InputPath));
        if(Unlinked(path,root) is not {} target||!target.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal)||Unlinked(target,root)!=null)return false;
        if(!Settings.Recursive&&Path.GetDirectoryName(target)!=root||target.StartsWith(Path.GetFullPath(Settings.OutputPath)+Path.DirectorySeparatorChar,StringComparison.Ordinal))return false;
        if(!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(Settings.InputPattern,Path.GetFileName(target),OperatingSystem.IsWindows()))return false;
        return SourceStats(new FileInfo(target))==source;
    }
    private readonly record struct FileStats(long Length,long WriteTicks);
    /// <summary>
    /// The size and time of the file holding a movie: a link's final target (the link's own size and time stay put when
    /// the movie changes), else <paramref name="entry"/>'s. Null when the file, or a link's target, is missing, a folder,
    /// or cannot be read.
    /// </summary>
    private static FileStats? SourceStats(FileInfo entry)
    {
        try
        {
            if(entry.LinkTarget==null)return entry.Exists?new FileStats(entry.Length,entry.LastWriteTimeUtc.Ticks):null;
            // Targets are joined to their link's path as text, which drops "..", without asking the filesystem: through a
            // linked folder (ln -sr links reached via a linked InputPath) that path is missing, or another file.
            FileSystemInfo hop=entry;bool joinedAsText=true;
            for(int hops=0;hop.LinkTarget is string target;hops++)
            {
                if(hops==40)throw new IOException($"Too many levels of links at {entry.FullName}.");
                joinedAsText&=!target.Split('/','\\').Contains("..");hop=hop.ResolveLinkTarget(false)!;
            }
            if(joinedAsText&&hop is FileInfo {Exists:true} file)return new FileStats(file.Length,file.LastWriteTimeUtc.Ticks);
            // The kernel follows the links; opening costs a lock round trip on NFS, so only when the text can't be trusted.
            // A broken link, a loop or a folder throws.
            using var handle=File.OpenHandle(entry.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            return new FileStats(RandomAccess.GetLength(handle),File.GetLastWriteTimeUtc(handle).Ticks);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }

    private void Dispatch(TaskQueue queue,CancellationToken token)
    {
        lock(_sync){token.ThrowIfCancellationRequested();IssueTasks(queue,token);}
    }
    /// <summary>Each task is written before anything is marked for it, so one that cannot be written leaves its movie waiting.</summary>
    private void IssueTasks(TaskQueue queue,CancellationToken token)
    {
        int pairs=_movies.Count(TrainingReady);
        if(Settings.Denoise&&!Training&&!_trainingFailed&&pairs>=Settings.TrainAfter)
        {
            // Fine-tuning follows processed movies: only a few of them export training halves.
            int prepared=_movies.Count(m=>!m.Failed&&Current(m,"average")&&Current(m,"ctf"));
            if(_trainRequested||!HasModel||Settings.FineTune&&prepared-_lastTrainingCount>=Settings.FineTuneEvery)
            {
                var sample=_movies.Where(TrainingReady).TakeLast(Settings.TrainCount).Select(m=>m.ProcessingPath).ToArray();
                string previous=HasModel?_modelPath:StartingModel(Settings);
                _trainingOutput=Path.Combine(Identity.SessionDirectory,"models",$"model-{Guid.NewGuid():N}.pt");Directory.CreateDirectory(Path.GetDirectoryName(_trainingOutput));
                var task=MakeTask("train",-1,[WorkerCommands.TrainMovieDenoiser(sample,_trainingOutput,previous,Settings.TrainingEpochs,Noise2MicTorch.DeconvolutionStrength,Noise2MicTorch.DeconvolutionFalloff,(float)Settings.TargetPixelSize,ErasesJunk(Settings))]);
                // Training shares a GPU badly (about 3x slower beside three processing workers), so it takes its GPU alone.
                task.Priority=true;task.Exclusive=true;task.MaxRuntimeSeconds=TrainingTaskSeconds(sample.Length,Settings.TrainingEpochs);
                queue.Enqueue(task);
                // The fine-tuning schedule and a request are settled only by the model: a training that fails or is cut short
                // is still owed, and one that finishes while Relay is away is taken up at the next start (ResumeTraining).
                _pendingTraining=new(_trainingOutput,ModelKey,HasModel?Model:0,HasModel?"":previous??"",prepared,_trainRequested);
                _inflight[task.TaskId]=new(-1,"train",ModelKey,_trainingOutput);Training=true;TrainingPercent=0;TrainingProgress=null;_trainRequested=false;_processingChanged=true;
            }
        }
        // Before the first model, movies can only reach CTF estimation and would read their raw stacks again for
        // extraction, so the first training gets the GPU: waiting movie tasks are taken back and none are issued.
        if(Training&&!HasModel){_halvesProblem="";WithdrawWaitingTasks(queue);return;}
        // Each worker holds one task: twice as many keep its read-ahead busy, and one more slot is for a training.
        int window=Math.Max(64,2*(WorkerProcesses?.Invoke()??0)+1),perTick=Math.Max(16,window/4);
        if(_inflight.Count>=window)return;
        // Halves count once: for a movie whose average is current, or for the task exporting them. The flag of an average
        // being made again counts for nothing; its new average decides.
        int plannedPairs=_movies.Count(m=>!m.Failed&&m.TrainingPairReady&&Current(m,"average"))+_inflight.Values.Count(p=>p.TrainingPair);
        int submitted=0,inline=0;var clock=Stopwatch.StartNew();bool reachedEnd=true;
        foreach(var m in _movies)
        {
            if(_inflight.Count>=window||submitted>=perTick||inline>=InlineExtractionsPerTick||inline>0&&clock.ElapsedMilliseconds>=200){reachedEnd=false;break;}
            token.ThrowIfCancellationRequested();
            if(m.Failed||!m.InputReady||m.ActiveStage.Length>0)continue;
            string[] stages=PendingStages(m);if(stages.Length==0)continue;
            // With no picks within the bounds there is nothing to extract, and no reason to read the raw movie again.
            if(stages is ["extract"]&&!HasPicksWithinBounds(m)){ClearExtraction(m);m.Completed["extract"]=_stageKeys["extract"];m.Done|=WarpStage.Extract;m.ExtractionRevision++;_changedRows.Add(m.Index);inline++;continue;}
            // Everything the movie still needs runs in one task, so the raw movie is decoded once.
            bool averaging=stages.Contains("average");
            bool pair=averaging&&Settings.Denoise&&(plannedPairs<Settings.TrainCount||m.Index%TrainingPairInterval==0);
            if(averaging&&!pair){DeleteTrainingHalves(m);m.TrainingPairReady=false;_halvesTried.Remove(m.Index);}
            if(Issue(m,stages,pair))submitted++;
        }
        bool Tried(WarpMovie m)=>_halvesTried.TryGetValue(m.Index,out var asked)&&asked.Key==_stageKeys["average"]&&m.ResultRevision>asked.Revision;
        // Halves come only with an average. Before the first model, once no movie still to be averaged can add them, movies
        // whose average is current but has none (denoising turned on later, or a sample cut short) export it again with
        // them, latest first as the sample takes them. A movie that gave none for its average is not asked again.
        bool scanned=true;
        if(reachedEnd&&Settings.Denoise&&!HasModel&&!_trainingFailed)
            for(int i=_movies.Count-1;i>=0&&plannedPairs<Settings.TrainCount;i--)
            {
                if(_inflight.Count>=window||submitted>=perTick){scanned=false;break;}
                var m=_movies[i];
                if(m.Failed||!m.InputReady||m.ActiveStage.Length>0||m.TrainingPairReady||!Current(m,"average")||Tried(m))continue;
                var pending=PendingStages(m);
                if(Issue(m,StageOrder.Where(s=>s=="average"||pending.Contains(s)).ToArray(),true))submitted++;
            }
        // A movie asked for halves whose average came back without them has fewer than two frames to split. That blocks
        // the first training only once no more halves can come: none are being exported, and no movie is left to ask.
        if(_inflight.Values.Any(p=>p.TrainingPair))_halvesProblem="";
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
            var task=MakeTask(stages[0],m.Index,commands);
            // Workers take tasks in random order; the first model waits on every movie in its sample, so those go first:
            // movies exporting half-averages now, and those that have them and need their CTF (or average) again.
            task.Priority=Settings.Denoise&&!HasModel&&(pair||m.TrainingPairReady&&(stages.Contains("ctf")||stages.Contains("average")));
            task.MaxRuntimeSeconds=MovieTaskSeconds(stages.Length);
            queue.Enqueue(task);
            if(pair){plannedPairs++;_halvesTried[m.Index]=(_stageKeys["average"],m.ResultRevision);}
            // A movie asked for halves whose task recorded nothing (cut short by a stop, taken back, failed first) was not asked.
            else if(_halvesTried.TryGetValue(m.Index,out var asked)&&asked.Revision==m.ResultRevision)_halvesTried.Remove(m.Index);
            // The task makes anew the micrograph picking reads, or the picks extraction reads: what came from the old ones is
            // outdated from now on, so a task that fails after that stage, or stops before picking, leaves them to be redone.
            foreach(string later in stages.Contains("denoise")?["pick","extract"]:stages.Contains("pick")?new[]{"extract"}:[])
                if(m.Completed.ContainsKey(later))m.Completed[later]=0;
            _inflight[task.TaskId]=new(m.Index,stages[0],_stageKeys[stages[0]],SourceLength:m.SourceLength,SourceWriteTicks:m.SourceWriteTicks,
                Completions:stages.Select((value,i)=>new StageCompletion(value,_stageKeys[value],ends[i])).ToArray(),Model:Model,TrainingPair:pair);
            m.ActiveStage=string.Join(" → ",stages.Select(StageLabel));_changedRows.Add(m.Index);return true;
        }
    }
    /// <summary>Stages the movie still needs, in order, up to the first one that cannot run yet.</summary>
    private string[] PendingStages(WarpMovie m)
    {
        var stages=new List<string>();
        foreach(string stage in StageOrder)
        {
            if(Current(m,stage))continue;
            if(stage=="denoise"&&Settings.Denoise&&!HasModel)break;
            if(stage is "pick" or "extract"&&!Settings.PickingEnabled)break;
            stages.Add(stage);
        }
        return stages.ToArray();
    }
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
    /// <summary>Whether movies are defect-corrected: EER movies are rendered without the map, so workers need not load it.</summary>
    private bool CorrectsDefects=>Settings.CorrectDefects&&!IsEer(Settings);
    private TaskItem MakeTask(string stage,int index,NamedSerializableObject[] commands)
    {
        var item=new TaskItem{TaskId=$"{_runId}-{index:D8}-{stage}-{Guid.NewGuid():N}",Stage=stage,RequiresGpu=true,
            Init=[WorkerCommands.LoadGainRef(Settings.CorrectGain?Settings.GainPath:"",Settings.GainFlipX,Settings.GainFlipY,Settings.GainTranspose,CorrectsDefects?Settings.DefectsPath:"")],Main=commands};
        // A worker keeps its references while the fingerprint stays the same: a new revision of the same file loads anew.
        item.ComputeInitFingerprint();
        item.InitFingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{item.InitFingerprint}|{(Settings.CorrectGain?_gainRevision?.Token:"")}|{(CorrectsDefects?_defectsRevision?.Token:"")}")));
        return item;
    }
    private (NamedSerializableObject[] Commands,int[] Ends) BuildCommandBatch(WarpMovie movie,string[] stages,bool trainingPair)
    {
        var commands=new List<NamedSerializableObject>();string loadedPath=null;var ends=new int[stages.Length];
        for(int i=0;i<stages.Length;i++)
        {
            foreach(var command in BuildCommands(movie,stages[i],trainingPair))
            {
                if(command.Name==WorkerCommandNames.LoadStack)
                {
                    string path=(string)command.Content[0];
                    if(path==loadedPath)continue;
                    loadedPath=path;
                }
                commands.Add(command);
            }
            ends[i]=commands.Count;
        }
        return (commands.ToArray(),ends);
    }
    private NamedSerializableObject[] BuildCommands(WarpMovie m,string stage,bool trainingPair)
    {
        var options=WorkerOptions();
        decimal scale=Settings.Pixel/Settings.TargetPixelSize;
        var load=WorkerCommands.LoadStack(m.InputPath,scale,-Settings.EerGrouping);
        var commands=new List<NamedSerializableObject>();
        switch(stage)
        {
            case "motion":commands.Add(load);commands.Add(WorkerCommands.MovieProcessMovement(m.ProcessingPath,options.GetProcessingMovieMovement()));break;
            case "average":commands.Add(load);var export=options.GetProcessingMovieExport();export.DoAverage=true;export.DoDenoise=trainingPair;export.DoDenoiseDeconv=false;export.DoDeconv=false;commands.Add(WorkerCommands.MovieExportMovie(m.ProcessingPath,export));commands.Add(WorkerCommands.WaitAsyncTasks());commands.Add(WorkerCommands.MovieCreateThumbnail(m.ProcessingPath,384,3));commands.Add(WorkerCommands.MicrographCreatePreview(m.AveragePath,PreviewPath(m.AveragePath),PreviewSize));break;
            // JunkNet reads the exported average; the raw movie is not needed.
            // The average's preview is drawn again with the junk left out of its contrast, as the viewer stretches it.
            case "junk":if(Settings.DetectJunk){commands.Add(WorkerCommands.MovieSegmentJunk(m.ProcessingPath,(float)Settings.TargetPixelSize));commands.Add(WorkerCommands.MicrographCreatePreview(m.AveragePath,PreviewPath(m.AveragePath),PreviewSize,new Movie(m.ProcessingPath).MaskPath));}break;
            case "ctf":commands.Add(load);commands.Add(WorkerCommands.MovieProcessCTF(m.ProcessingPath,options.GetProcessingMovieCTF()));break;
            case "denoise":
            {
                // Without denoising, picking reads the average, whose preview the average stage made.
                if(!Settings.Denoise)break;
                string output=new Movie(m.ProcessingPath).AverageDenoisedPath;
                commands.Add(WorkerCommands.MovieDenoise(m.ProcessingPath,_modelPath,(float)Settings.TargetPixelSize,Noise2MicTorch.DeconvolutionStrength,Noise2MicTorch.DeconvolutionFalloff,ErasesJunk(Settings)));
                commands.Add(WorkerCommands.MicrographCreatePreview(output,PreviewPath(output),PreviewSize,Settings.DetectJunk?new Movie(m.ProcessingPath).MaskPath:null));break;
            }
            case "pick":
            {
                // The micrograph the settings make, at its pixel size: a task that makes it anew (denoising again, averaging at
                // another pixel size) picks the new one, while the movie records the old one until the task finishes.
                var metadata=new Movie(m.ProcessingPath);string enhanced=EnhancedPath(metadata);decimal pixel=(decimal)EnhancedPixelSize;
                commands.Add(WorkerCommands.MicrographPickBlobs(enhanced,(float)(Settings.Diameter/pixel/2),0,(float)(Settings.Diameter*Settings.MinSeparation/pixel),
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
    private OptionsWarp WorkerOptions()
    {
        var o=new OptionsWarp();o.Import.PixelSize=Settings.Pixel;o.Import.BinTimes=Settings.BinTimes;o.Import.BinnedPixelSize=Settings.TargetPixelSize;
        o.Import.EERGroupFrames=-Settings.EerGrouping;o.Import.DosePerAngstromFrame=-Settings.TotalDose;
        o.Import.GainPath=Settings.CorrectGain?Settings.GainPath:"";o.Import.CorrectGain=Settings.CorrectGain;o.Import.DefectsPath=CorrectsDefects?Settings.DefectsPath:"";o.Import.CorrectDefects=CorrectsDefects;
        o.Import.GainFlipX=Settings.GainFlipX;o.Import.GainFlipY=Settings.GainFlipY;o.Import.GainTranspose=Settings.GainTranspose;
        o.Movement.RangeMin=Settings.MotionMin;o.Movement.RangeMax=Settings.MotionMax;o.Movement.Bfactor=Settings.MotionBfactor;
        o.Grids.MovementX=Settings.MotionGridAuto?0:Settings.MotionGrid;o.Grids.MovementY=Settings.MotionGridAuto?0:Settings.MotionGridY;o.Grids.MovementZ=Settings.MotionGridAuto?0:Settings.MotionGridZ;
        o.CTF.Window=Settings.CtfWindow;o.CTF.RangeMin=Settings.CtfMin;o.CTF.RangeMax=Settings.CtfMax;o.CTF.ZMin=Settings.DefocusMin;o.CTF.ZMax=Settings.DefocusMax;
        o.CTF.Voltage=Settings.Voltage;o.CTF.Cs=Settings.Cs;o.CTF.Cc=Settings.Cc;o.CTF.Amplitude=Settings.Amplitude;o.CTF.DoPhase=Settings.FitPhase;o.CTF.FitThickness=Settings.FitThickness;
        o.Grids.CTFX=Settings.CtfGridAuto?0:Settings.CtfGridX;o.Grids.CTFY=Settings.CtfGridAuto?0:Settings.CtfGridY;
        o.Export.DoAverage=true;o.Export.DoStack=false;o.Export.SkipFirstN=Settings.SkipFirst;o.Export.SkipLastN=Settings.SkipLast;
        o.Picking.BoxSize=Settings.Box;o.Picking.Diameter=(int)Settings.Diameter;o.Tasks.Export2DPixel=Settings.TargetPixelSize;
        return o;
    }

    private void CollectCompletions(QueueLayout layout,CancellationToken token)
    {
        KeyValuePair<string,PendingTask>[] pending;string[] inputs;
        lock(_sync){pending=_inflight.ToArray();inputs=pending.Select(p=>p.Value.MovieIndex>=0?_movies[p.Value.MovieIndex].InputPath:null).ToArray();}
        int count=0;bool adopted=false;
        for(int n=0;n<pending.Length;n++)
        {
            var pair=pending[n];
            token.ThrowIfCancellationRequested();if(count>=16)break;
            string done=Path.Combine(layout.Done,pair.Key+".json"),poison=Path.Combine(layout.Poisoned,pair.Key+".json");
            bool success=File.Exists(done);if(!success&&!File.Exists(poison))continue;count++;
            // Read before taking the lock: a failed task's record, the raw movie's size and time (discovery, which alone moves
            // a row to another path, runs on this thread), and a training's model.
            TaskItem record=null;Exception unreadable=null;
            if(!success)try{record=TaskItem.FromJson(File.ReadAllText(poison));}catch(Exception ex) when(ex is not OperationCanceledException){unreadable=ex;}
            var found=inputs[n] is {} input?SourceStats(new FileInfo(input)):null;
            long? modelLength=null;
            if(pair.Value.MovieIndex<0&&success)try{var model=new FileInfo(pair.Value.OutputModel);if(model.Exists)modelLength=model.Length;}catch(IOException){}
            lock(_sync)
            {
                if(!_inflight.ContainsKey(pair.Key))continue;
                bool failed=false;
                try
                {
                    if(pair.Value.MovieIndex<0)
                    {
                        if(unreadable!=null)ExceptionDispatchInfo.Throw(unreadable);
                        if(!success)throw new IOException(record?.Error??"Worker task exhausted retries.");
                        if(modelLength is not {} length)throw new IOException("Training finished without its model file.");
                        // A model whose write failed late (a full or failing share) can be left empty; workers could not load it.
                        if(length==0)throw new IOException("Training finished with an empty model file.");
                        AdoptModel(pair.Value.OutputModel,pair.Value.Fingerprint);adopted=true;
                    }
                    else
                    {
                        var m=_movies[pair.Value.MovieIndex];
                        // Only a movie that is there with other contents outdates what the task made. One that cannot be found or
                        // read just now (an NFS hiccup, a file being moved back) keeps it; discovery notices if it returns changed.
                        if(found is {} source&&(source.Length!=pair.Value.SourceLength||source.WriteTicks!=pair.Value.SourceWriteTicks)||m.SourceLength!=pair.Value.SourceLength||m.SourceWriteTicks!=pair.Value.SourceWriteTicks)
                        {
                            RemoveHistogramMovie(m);m.Completed.Clear();m.Done=0;m.InputReady=false;m.ActiveStage="";
                            if(found is {} now){m.SourceLength=now.Length;m.SourceWriteTicks=now.WriteTicks;_candidates[m.InputPath]=(now.Length,now.WriteTicks,DateTime.UtcNow);}
                            _changedRows.Add(m.Index);continue;
                        }
                        if(unreadable!=null)ExceptionDispatchInfo.Throw(unreadable);
                        // A failed task keeps the stages it finished: a picking error must not cost the movie its motion and CTF.
                        int finished=int.MaxValue;string error=null;
                        if(!success){finished=record?.CompletedCommands??0;error=record?.Error??"Worker task exhausted retries.";}
                        int recorded=0;bool averaged=false;
                        foreach(var completion in pair.Value.Completions??[])
                        {
                            if(completion.End>finished)break;
                            ReadResult(m,completion.Stage);
                            m.Completed[completion.Stage]=completion.Fingerprint;m.Done|=StageFlag(completion.Stage);recorded++;
                            if(completion.Stage=="denoise"){m.DenoiseModel=Settings.Denoise?pair.Value.Model:0;m.DenoiseRevision++;}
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
                catch(Exception ex) when(ex is not OperationCanceledException){failed=true;FailTask(pair.Value,ex.Message);_logger.Warning(ex,"Warp task {Task} failed",pair.Key);}
                // A finished task's log is not needed any more; a failed one's tells why.
                // The checkpoint writer prunes compiled terminal records (and models no task in flight may use) after its next flush.
                finally{_inflight.Remove(pair.Key);_stateFile.DeleteAfterSave(success?done:poison);if(success&&!failed)_stateFile.DeleteAfterSave(Path.Combine(Identity.SessionDirectory,"logs",pair.Key+".log"));ReleaseRetiredModels();_processingChanged=true;}
            }
        }
        // After the lock: a new model changes what waiting tasks should do (see WithdrawWaitingTasks).
        if(adopted)WithdrawWaitingTasks(new TaskQueue(layout));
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
    private void WithdrawWaitingTasks(TaskQueue queue)
    {
        lock(_sync)foreach(var (id,task) in _inflight.ToArray())
        {
            if(task.MovieIndex<0)continue;
            // A task that cannot be taken back (a filesystem error) runs as issued; the others still are, and an adopted
            // model is not mistaken for a failed training.
            try{if(!queue.TryWithdraw(id))continue;}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){if(_unwithdrawn.Add(id))_logger.Warning(ex,"Warp task {Task} could not be taken back",id);continue;}
            _inflight.Remove(id);var m=_movies[task.MovieIndex];m.ActiveStage="";_changedRows.Add(m.Index);
        }
    }
    /// <summary>Fails a task's movie, or the training.</summary>
    private void FailTask(PendingTask task,string error)
    {
        if(task.MovieIndex<0){Training=false;_trainingFailed=true;_pendingTraining=null;_trainingProblem="Denoiser training failed: "+error;}
        else{var m=_movies[task.MovieIndex];m.ActiveStage="";m.Failed=true;m.Error=error;_changedRows.Add(m.Index);}
    }
    /// <summary>
    /// Models replaced or forgotten, each with the tasks in flight when it was: those may still denoise with it, so it is
    /// deleted (after the next checkpoint, which no longer names it) once none of them is in flight. Models are some 200 MB
    /// each and a session fine-tunes many times.
    /// </summary>
    private readonly List<(string Path,HashSet<string> Tasks)> _retiredModels=[];
    private string ModelsDirectory=>Path.Combine(Identity.SessionDirectory,"models");
    /// <summary>Only the session's own trained models are deleted, never a starting model or one from elsewhere.</summary>
    private bool IsOwnModel(string path)=>path.Length>0&&string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),Path.GetFullPath(ModelsDirectory),StringComparison.Ordinal);
    private void RetireModel(string path){if(IsOwnModel(path))_retiredModels.Add((path,_inflight.Keys.ToHashSet(StringComparer.Ordinal)));}
    private void ReleaseRetiredModels()
    {
        for(int i=_retiredModels.Count-1;i>=0;i--)
            if(!_retiredModels[i].Tasks.Any(_inflight.ContainsKey)){if(_retiredModels[i].Path!=_modelPath)_stateFile.DeleteAfterSave(_retiredModels[i].Path);_retiredModels.RemoveAt(i);}
    }
    /// <summary>
    /// At the start, with no task of an earlier run left: removes the session's model files that are neither its model nor
    /// the training still owed, also those retired by a run that ended, or by a Relay that stopped, before they were deleted.
    /// </summary>
    private void PruneModels()
    {
        _retiredModels.Clear();
        string[] files;
        try{files=Directory.Exists(ModelsDirectory)?Directory.GetFiles(ModelsDirectory):[];}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return;}
        string pending=_pendingTraining?.OutputModel??"";
        foreach(string file in files)
        {
            string model=file.EndsWith(".progress.json",StringComparison.Ordinal)?file[..^".progress.json".Length]:file;
            if(!model.EndsWith(".pt",StringComparison.Ordinal)||PathsEqual(model,_modelPath)||PathsEqual(model,pending))continue;
            try{File.Delete(file);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_logger.Debug(ex,"Warp session {Session}: unused model {Model} could not be removed",Identity.Key,file);}
        }
    }
    private static bool PathsEqual(string a,string b)=>a.Length>0&&b.Length>0&&string.Equals(Path.GetFullPath(a),Path.GetFullPath(b),StringComparison.Ordinal);
    /// <summary>Takes a finished training's model; only now is the training it was dispatched for settled.</summary>
    private void AdoptModel(string path,ulong key)
    {
        if(_modelPath!=path)RetireModel(_modelPath);
        _modelPath=path;_modelPreparationKey=key;Model++;Training=false;TrainingPercent=100;TrainingProgress=null;_trainingProblem="";
        if(_pendingTraining is {} t&&t.OutputModel==path)_lastTrainingCount=t.Prepared;
        _pendingTraining=null;RecomputeStageKeys();
    }
    /// <summary>
    /// A training still running when the last run ended. Its worker may have finished it since (it saves the model, then
    /// deletes its progress file): the model is taken if it is what the session would train now. Otherwise the training is
    /// owed again, a fine-tune by the schedule (which only a model moves on) and a requested one by its request.
    /// </summary>
    private void ResumeTraining()
    {
        if(_pendingTraining is not {} t)return;
        string progress=global::Warp.Tools.TrainingProgress.PathFor(t.OutputModel);
        bool sameStart=t.BaseModel>0?HasModel&&Model==t.BaseModel:!HasModel&&(StartingModel(Settings)??"")==t.Start;
        if(sameStart&&t.Fingerprint==ModelKey&&File.Exists(t.OutputModel)&&!File.Exists(progress)){AdoptModel(t.OutputModel,t.Fingerprint);return;}
        _pendingTraining=null;if(t.Requested)_trainRequested=true;
        DeleteQuietly(t.OutputModel,progress);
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
    private static HashSet<string> MissingResults(WarpMovie m)
    {
        if(!Directory.Exists(Path.GetDirectoryName(m.MetadataPath)))return [];
        var metadata=File.Exists(m.MetadataPath)?new Movie(m.ProcessingPath):null;
        return StageOrder.Where(stage=>!(stage switch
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
        var redo=new HashSet<string>();
        foreach(string stage in StageOrder)if(m.Completed.ContainsKey(stage)&&(missing.Contains(stage)||StageInputs(stage).Any(redo.Contains)))redo.Add(stage);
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
