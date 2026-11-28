using System.Text.Json;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using Refund.Components.ThumbnailPanel;

namespace Refund.Services.Warp;

internal sealed record WarpCheckpoint(int Schema,WarpSettings Settings,IReadOnlyList<WarpMovie> Movies,
    string ModelPath,int Model,int LastTrainingCount,DateTime? LastInputAt,DateTime? LastResultAt,
    WarpFilters Filters,WarpHistogramCheckpoint Histogram,ulong ModelPreparationKey,int MinDenoiseModel,
    WarpSession.ReferenceRevision GainRevision,WarpSession.ReferenceRevision DefectsRevision,WarpPendingTraining PendingTraining);
/// <summary>
/// A dispatched denoiser training: its model file and key, the model it fine-tunes (BaseModel, 0 for none) or the starting
/// model it trains from, the prepared-movie count the fine-tuning schedule moves to, and whether it was requested.
/// </summary>
internal sealed record WarpPendingTraining(string OutputModel,ulong Fingerprint,int BaseModel,string Start,int Prepared,bool Requested);
/// <summary>
/// The histogram and the movies it counts, with the picking revision of each and the length and write time of the pick
/// list counted, so a histogram still being built is kept too and a movie that left can still be subtracted.
/// </summary>
internal sealed record WarpHistogramCheckpoint(WarpParticleHistogram Histogram,WarpHistogramMember[] Members);
internal sealed record WarpHistogramMember(int Index,long Revision,long Length,long WriteTicks);
public sealed record WarpFilters(double MinCtf=0,double MaxCtf=5,double MinMotion=0,double MaxMotion=2.5,
    double MinIce=0,double MaxIce=2000,int MinParticles=0,int MaxParticles=int.MaxValue,double MaxAstigmatismSigma=3,
    double MinCtfSignal=global::Warp.Tools.CtfSignal.DefaultThreshold,double? MaxCtfSignal=null);
/// <summary>
/// What one refresh counted, published as a whole: readers outside the session's lock never see a count half done. The
/// export counts are <see cref="WarpSession.ExportCounts"/> for micrographs and for particles, for views to render.
/// </summary>
public sealed record WarpCounts(int Accepted,int Complete,int Pending,int Failed,int Outdated,long ParticleCount,ImmutableArray<int> StageCounts,
    ImmutableArray<int> StatusCounts,int TrainingReady,int AwaitingDenoiser,int OlderModel,
    (int Movies,long Particles) MicrographExport=default,(int Movies,long Particles) ParticleExport=default)
{
    public static readonly WarpCounts Empty=new(0,0,0,0,0,0,ImmutableArray.Create(new int[5]),ImmutableArray.Create(new int[WarpSession.StatusNames.Length]),0,0,0);
}

public sealed partial class WarpSession : IDisposable
{
    private readonly object _sync=new();
    private readonly Serilog.ILogger _logger;
    public WarpSessionIdentity Identity {get;}
    private readonly List<WarpMovie> _movies=[];
    private ImmutableList<WarpMovie> _view=ImmutableList<WarpMovie>.Empty;
    private readonly HashSet<int> _changedRows=[];
    private readonly Queue<string> _terminalFiles=[];
    private readonly SemaphoreSlim _saveGate=new(1,1);
    private readonly CancellationTokenSource _lifetime=new();
    private Task _checkpointLoop;
    private long _mutationVersion;
    private readonly Dictionary<string,WarpMovie> _byInput=new(StringComparer.Ordinal);
    private CancellationTokenSource _runCancellation;
    private bool _disposed,_dirty,_plotDirty;
    private string _modelPath="";
    private int _lastTrainingCount;
    /// <summary>Denoising from a model older than this is outdated; set by <see cref="RedoDenoising"/>.</summary>
    private int _minDenoiseModel;
    private ulong _modelPreparationKey;
    private WarpFilters _filters=new();
    private WarpParticleHistogram _histogram;
    private readonly Dictionary<int,(long Revision,WarpParticle[] Particles)> _particleCache=[];
    private readonly Queue<int> _particleCacheOrder=[];
    private static readonly JsonSerializerOptions JsonOptions=new(){NumberHandling=JsonNumberHandling.AllowNamedFloatingPointLiterals};
    public event Action Changed;
    public WarpSettings Settings {get;private set;}=new();
    public IReadOnlyList<WarpMovie> Movies=>_view;
    /// <summary>
    /// One past the last movie with any result, partial or outdated; 0 before the first. Movies discovered after it
    /// have nothing to show yet.
    /// </summary>
    public int ProcessedEnd{get{var view=_view;for(int i=view.Count-1;i>=0;i--)if(view[i].Done!=0)return i+1;return 0;}}
    public bool Running {get;private set;}
    public bool Training {get;private set;}
    public int TrainingPercent {get;private set;}
    /// <summary>The running training's last reported step, from the progress file its worker writes; null until the first report.</summary>
    public global::Warp.Tools.TrainingProgress TrainingProgress {get;private set;}
    /// <summary>Version of the newest denoiser; it keeps counting when a model file goes missing.</summary>
    public int Model {get;private set;}
    /// <summary>A trained model is on disk, so movies can be denoised.</summary>
    public bool HasModel=>Model>0&&_modelPath.Length>0;
    private int _exportOperations;
    /// <summary>An export job is writing this session's selection.</summary>
    public bool Exporting {get{lock(_sync)return _exportOperations>0;}}
    /// <summary>The latest problem that needs attention (a failed run, training or checkpoint), or "".</summary>
    public string Problem=>_checkpointProblem.Length>0?_checkpointProblem:_runProblem.Length>0?_runProblem:_trainingProblem.Length>0?_trainingProblem:_discoveryProblem.Length>0?_discoveryProblem:_halvesProblem;
    private string _runProblem="",_checkpointProblem="",_discoveryProblem="";
    /// <summary>The last checkpoint save failed; what changed since <see cref="SavedAt"/> exists only in memory.</summary>
    internal bool CheckpointFailing=>_checkpointProblem.Length>0;
    public DateTime? StartedAt {get;private set;}
    public DateTime? LastInputAt {get;private set;}
    public DateTime? LastResultAt {get;private set;}
    public DateTime SavedAt {get;private set;}
    public int CatalogVersion {get;private set;}
    public int PlotVersion {get;private set;}
    private volatile WarpCounts _counts=WarpCounts.Empty;
    /// <summary>The counts of the latest refresh, all from the same one.</summary>
    public WarpCounts Counts=>_counts;
    public int Accepted=>_counts.Accepted;
    /// <summary>Movies with current results from every stage the settings require; accepted movies are a subset.</summary>
    public int Complete=>_counts.Complete;
    public int Pending=>_counts.Pending;
    public int Failed=>_counts.Failed;
    public int Outdated=>_counts.Outdated;
    /// <summary>Particles of the accepted movies' current extractions, as a particle export would take them.</summary>
    public long ParticleCount=>_counts.ParticleCount;
    /// <summary>Movies counted as processed at the last refresh, to tell when one newly becomes so.</summary>
    private readonly HashSet<int> _completeMovies=[];
    /// <summary>When movies became processed during the current run, oldest first (see <see cref="ProcessingRate"/>).</summary>
    private readonly Queue<DateTime> _completions=new();
    internal static readonly TimeSpan RateWindow=TimeSpan.FromMinutes(10);
    /// <summary>
    /// Movies newly processed per hour over the last 10 minutes of the current run, or since it started if that is more
    /// recent; null while stopped and during a run's first minute. Once caught up, it is the rate movies arrive at.
    /// </summary>
    public double? ProcessingRate{get{lock(_sync)return Rate(_completions,DateTime.UtcNow,Running?StartedAt:null);}}
    internal static double? Rate(Queue<DateTime> completions,DateTime now,DateTime? startedAt)
    {
        while(completions.Count>0&&now-completions.Peek()>RateWindow)completions.Dequeue();
        if(startedAt is not {} start)return null;
        var span=now-(start>now-RateWindow?start:now-RateWindow);
        return span<TimeSpan.FromMinutes(1)?null:completions.Count/span.TotalHours;
    }
    public ImmutableArray<int> StageCounts=>_counts.StageCounts;
    /// <summary>Movies with a current CTF that wait for the next model to denoise them, also those a forgotten model denoised.</summary>
    public int AwaitingDenoiser=>_counts.AwaitingDenoiser;
    /// <summary>Movies whose half-averages can train the denoiser; the first training starts once there are <see cref="WarpSettings.TrainAfter"/>.</summary>
    public int TrainingMoviesReady=>_counts.TrainingReady;
    public string DenoiserStatus=>!Settings.Denoise?"Off":Training?"Training denoiser":HasModel?$"Model v{Model}":$"Collecting movies to train the denoiser: {Math.Min(TrainingMoviesReady,Settings.TrainAfter):N0} of {Settings.TrainAfter:N0}";
    public static readonly string[] StatusNames=["Unprocessed","Partial","Ready","Outdated","Filtered","Kept","Excluded","Failed"];
    private string CheckpointPath=>Path.Combine(Identity.SessionDirectory,"warp-mini.json");
    /// <summary>The session's <see cref="WarpSessionSummary"/>, saved beside its checkpoint for cards of unloaded sessions.</summary>
    public const string SummaryFile="warp-summary.json";
    /// <summary>What the card and header show, as of now.</summary>
    public WarpSessionSummary Summary
    {
        get
        {
            // The counts come from the latest refresh, so reading them visits no movie.
            lock(_sync)
            {
                var c=_counts;
                return new(c.StatusCounts.ToArray(),LastInputAt,_view.Count,c.Pending,c.Outdated,c.Complete,c.Accepted,c.Failed,c.ParticleCount,
                    Rate(_completions,DateTime.UtcNow,Running?StartedAt:null),Running,Settings.Denoise,Training,TrainingPercent,HasModel,Model,
                    c.TrainingReady,Settings.TrainAfter);
            }
        }
    }
    /// <summary>Writes <see cref="Summary"/> to <see cref="SummaryFile"/>, replacing the previous one in one step.</summary>
    private void WriteSummary()
    {
        string path=Path.Combine(Identity.SessionDirectory,SummaryFile),temporary=path+".writing";
        File.WriteAllText(temporary,JsonSerializer.Serialize(Summary,JsonOptions));
        File.Move(temporary,path,true);
    }
    private WarpStage RequiredStages=>Settings.PickingEnabled?WarpStage.All:WarpStage.Motion|WarpStage.Ctf|WarpStage.Enhance;

    internal WarpSession(WarpSessionIdentity identity,Serilog.ILogger logger,WarpSettings initialSettings=null)
    {
        Identity=identity;_logger=logger;
        Directory.CreateDirectory(identity.SessionDirectory);
        // Only a checkpoint that is not there makes a new session: File.Exists says false on any error (a stat that failed
        // just now), and the empty session's first save would replace the real checkpoint.
        bool restore=true;try{File.GetAttributes(CheckpointPath);}catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException){restore=false;}
        if(restore)
        {
            try
            {
                var saved=JsonSerializer.Deserialize<WarpCheckpoint>(File.ReadAllText(CheckpointPath),JsonOptions);
                if(saved?.Schema!=1)throw new InvalidDataException("Unsupported Warp session checkpoint schema.");
                // Paths are saved relative to the session's folder, so they move with it.
                string root=identity.SessionDirectory;
                string Restore(string path)=>WarpPaths.Resolve(root,path);
                Settings=NormalizeSettings(saved.Settings) with{OutputPath=Path.Combine(root,"processing")};
                _movies.AddRange(saved.Movies.Select(m=>MapPaths(m,Restore)));
                _modelPreparationKey=saved.ModelPreparationKey;Model=saved.Model;_modelPath=Restore(saved.ModelPath);_lastTrainingCount=saved.LastTrainingCount;_minDenoiseModel=saved.MinDenoiseModel;
                _gainRevision=saved.GainRevision;_defectsRevision=saved.DefectsRevision;
                _pendingTraining=saved.PendingTraining is {} pending?pending with{OutputModel=Restore(pending.OutputModel)}:null;
                LastInputAt=saved.LastInputAt;LastResultAt=saved.LastResultAt;_filters=saved.Filters;
                foreach(var m in _movies){m.ActiveStage="";_byInput[m.InputPath]=m;}
                foreach(var m in _movies)_changedRows.Add(m.Index);PublishRows();
                // A missing model file only stops new denoising until the next model; existing results stay valid.
                if(_modelPath.Length>0&&!File.Exists(_modelPath))_modelPath="";
                // A model trained on differently prepared input is not used.
                RecomputeStageKeys();
                if(Model>0&&_modelPreparationKey!=ModelKey)ForgetModel();
                AdoptKeysOfLinkedFiles();
                RefreshStates();
                RestoreHistogram(saved.Histogram);
                PublishRows();
                SavedAt=File.GetLastWriteTimeUtc(CheckpointPath);
            }
            catch(Exception ex) when(ex is IOException or JsonException or InvalidDataException)
            { _logger.Error(ex,"Cannot restore Warp session {Session}",identity.Key);throw new InvalidDataException("Warp session checkpoint could not be restored; original file has been retained.",ex); }
        }
        else
        {
            Settings=NormalizeSettings(initialSettings??Settings) with{OutputPath=Path.Combine(identity.SessionDirectory,"processing")};RecomputeStageKeys();
            // A cleared session keeps its filter thresholds (see KeepFilters); a new one starts from the defaults.
            _filters=ReadSavedFilters(identity.SessionDirectory)??new();
        }
        // While stopped, a histogram being built goes on without waiting, and the views it changes render at most once a
        // second until it is done; saves follow CheckpointInterval either way.
        _checkpointLoop=Task.Run(async()=>{try{bool more=false,unpublished=false;long published=Environment.TickCount64-1000;while(!_lifetime.IsCancellationRequested){if(!more)await Task.Delay(5000,_lifetime.Token);more=false;
            if(!Running){var pass=UpdateHistogramBatch();more=pass.More;unpublished|=pass.Changed;
                if(unpublished&&(!more||Environment.TickCount64-published>=1000)){Publish();published=Environment.TickCount64;unpublished=false;}}
            if(CheckpointDue())await SaveAsync();}}catch(OperationCanceledException){}catch(Exception ex){_logger.Error(ex,"Warp session checkpoint loop failed");}});
    }

    /// <param name="save">Write the checkpoint before returning; DataManager passes false and calls <see cref="FlushAsync"/>
    /// once it has left its lock.</param>
    public void Apply(WarpSettings settings,bool save=true)
    {
        lock(_sync)
        {
            if(Running)throw new InvalidOperationException("Stop processing before changing settings.");
            var (settingsBefore,gainBefore,defectsBefore,versionBefore)=(Settings,_gainRevision,_defectsRevision,_mutationVersion);
            var error=ValidateSettings(settings);if(error!=null)throw new ArgumentException(error);
            var next=NormalizeSettings(settings) with{OutputPath=Path.Combine(Identity.SessionDirectory,"processing")};
            var nextKeys=KeysFor(next);
            bool processingChanged=StageOrder.Any(stage=>_stageKeys[stage]!=nextKeys[stage]);
            // The histogram shows every pick's scores, so only new picks make it start over (not new score bounds).
            bool picksChanged=_stageKeys["pick"]!=nextKeys["pick"];
            bool modelChanged=Model>0&&RetrainsModel(Settings,next);
            var required=RequiredStages;
            Settings=next;RecomputeStageKeys();AdoptKeysOfLinkedFiles();
            // The model learned from inputs prepared the old way, or descends from another starting model; the next one
            // trains from the starting model now chosen (or from scratch).
            if(modelChanged)ForgetModel();
            // Fewer required stages (picking turned off) also clear failures: a picking error no longer keeps a movie out.
            if (processingChanged||(required&~RequiredStages)!=0)
            {
                foreach (var movie in _movies.Where(m => m.Failed))
                {
                    movie.Failed = false; movie.Error = ""; _changedRows.Add(movie.Index);
                }
            }
            if(picksChanged)ResetHistogram();
            RefreshStates();
            // The same settings applied again (every Start does) leave nothing to write, unless something else is unsaved:
            // a save writes the whole catalog.
            if(Settings!=settingsBefore||_gainRevision!=gainBefore||_defectsRevision!=defectsBefore||_mutationVersion!=versionBefore||_changedRows.Count>0)Save();
        }
        if(save)SaveAsync().GetAwaiter().GetResult();
        Publish();
    }
    /// <summary>Writes the checkpoint now if anything is unsaved.</summary>
    internal Task FlushAsync()=>SaveAsync();
    public string GetSettingsImpact(WarpSettings next)
    {
        if(next==Settings)return "";
        // Against the keys results are compared with, so that this says what Apply does: a stage is redone for a kind of movie
        // found unless one of the keys it would take on is its own (see AdoptKeysOfLinkedFiles).
        var before=_stageKeys;var normalized=NormalizeSettings(next);var (gain,defects)=RevisedReferences(normalized);
        var after=StageKeys(normalized,gain?.Token,defects?.Token);
        var kinds=_view.Select(m=>KindPattern(m.InputPath)).Distinct().Select(kind=>KindKeys(normalized,gain?.Token,defects?.Token,kind).Append(after).ToArray()).DefaultIfEmpty([after]).ToArray();
        // With junk detection turned off there is no junk to detect again, and with picking off nothing is picked again.
        string[] changed=StageOrder.Where(k=>kinds.Any(accepted=>accepted.All(keys=>keys[k]!=before[k]))&&(k!="junk"||next.DetectJunk)&&(k is not ("pick" or "extract")||next.PickingEnabled)).ToArray();
        // Apply forgets any model whose results are still current, also one whose file went missing.
        string retrain=Model>0&&_minDenoiseModel<=Model&&RetrainsModel(Settings,normalized)?" Train a new denoiser.":"";
        // Picking is in no key: turned on, it picks the movies without current picks and extracts them from the raw movies.
        int picking=next.PickingEnabled&&!Settings.PickingEnabled&&!changed.Contains("pick")
            ?_view.Count(m=>!m.Failed&&!(m.Completed.TryGetValue("pick",out ulong p)&&p==before["pick"]&&m.Completed.TryGetValue("extract",out ulong e)&&e==before["extract"])):0;
        string picks=picking>0?$" Pick and extract {picking:N0} {(picking==1?"micrograph":"micrographs")}.":"";
        if(changed.Length>0)return "Redo "+string.Join(", ",changed.Select(StageLabel))+"."+picks+retrain;
        if(picks.Length>0)return picks.TrimStart()+retrain;
        // A new starting model redoes nothing yet: the new denoiser does, once it is trained.
        if(retrain.Length>0)return "Train a new denoiser from the new starting model, then redo denoising, picking and extraction with it.";
        // Optics groups are made when exporting: they change exports run from now on, never processing.
        return ChangedSettings(next,Settings).All(EpuSettings.Contains)?"Retain current results; exports from now on use the new optics groups.":"Update discovery and training schedule; retain current results.";
    }
    private static readonly HashSet<string> EpuSettings=[nameof(WarpSettings.EpuOpticsGroups),nameof(WarpSettings.EpuMetadataPath),nameof(WarpSettings.EpuGroupRadius)];
    /// <summary>What applying these particle score bounds redoes: extraction, never picking.</summary>
    public string GetParticleBoundsImpact(WarpParticleBounds bounds)
    {
        if(bounds==Settings.ParticleBounds)return "";
        int extracted=_view.Count(m=>m.Done.HasFlag(WarpStage.Extract));
        return extracted==0?"Extraction will use them. Picking is not redone.":$"Redo extraction for {extracted:N0} {(extracted==1?"micrograph":"micrographs")}. Picking is not redone.";
    }
    public WarpStage ActiveStale(WarpMovie m)=>m.Stale&RequiredStages;
    public bool PassesFilters(WarpMovie m)=>PassesFilters(m,true);
    /// <summary>A particle range is set, and a movie not extracted yet has no count for it to judge.</summary>
    public bool AwaitsParticleCount(WarpMovie m)=>Settings.PickingEnabled&&(MinParticles>0||MaxParticles<int.MaxValue)&&!m.Done.HasFlag(WarpStage.Extract);
    // A CTF fit without an estimate (NaN, see CtfFit) is outside every range on purpose. Unmeasured metrics pass, except
    // that acceptance needs the particle count a range asks for (judgeUnextracted); the status waits for it instead.
    private bool PassesFilters(WarpMovie m,bool judgeUnextracted)=>
        (!m.Done.HasFlag(WarpStage.Ctf)||(m.Ctf>=MinCtf&&m.Ctf<=MaxCtf)&&!(m.CtfSignal<MinCtfSignal)&&!(m.CtfSignal>MaxCtfSignal)&&(!double.IsFinite(m.Ice)||m.Ice>=MinIce&&m.Ice<=MaxIce)&&(!(AstigmatismSigma(m)>MaxAstigmatismSigma)))&&
        (!m.Done.HasFlag(WarpStage.Motion)||m.Motion>=MinMotion&&m.Motion<=MaxMotion)&&
        // Without picking, a particle range set earlier no longer applies.
        (!Settings.PickingEnabled||MinParticles==0&&MaxParticles==int.MaxValue||(m.Done.HasFlag(WarpStage.Extract)?m.Particles>=MinParticles&&m.Particles<=MaxParticles:!judgeUnextracted));
    public bool Passes(WarpMovie m)=>!m.Failed&&!m.Excluded&&m.Disposition!=WarpDisposition.Exclude&&(m.Disposition==WarpDisposition.Keep||PassesFilters(m));
    public string Status(WarpMovie m)=>m.Failed?"Failed":m.Excluded||m.Disposition==WarpDisposition.Exclude?"Excluded":m.Done==0?"Unprocessed":ActiveStale(m)!=0?"Outdated":m.Disposition==WarpDisposition.Keep?"Kept":!PassesFilters(m,false)?"Filtered":(m.Done&RequiredStages)==RequiredStages?"Ready":"Partial";
    public string StatusColor(WarpMovie m)=>StatusColorFor(Status(m));
    public static string StatusColorFor(string status)=>StatusColorMapping.GetColor(status switch{"Failed"=>ProcessingStatus.Failed,"Kept"=>ProcessingStatus.Kept,"Excluded"=>ProcessingStatus.Deselected,"Outdated"=>ProcessingStatus.Outdated,"Filtered"=>ProcessingStatus.FilteredOut,"Ready"=>ProcessingStatus.Processed,"Partial"=>ProcessingStatus.Partial,_=>ProcessingStatus.Unprocessed});
    public void SetDisposition(IEnumerable<int> indices,WarpDisposition value)=>Mutate(()=>{foreach(int i in indices.Distinct())if(i>=0&&i<_movies.Count){_movies[i].Disposition=value;_movies[i].Excluded=value==WarpDisposition.Exclude;_changedRows.Add(i);}});
    /// <summary>
    /// Tries the movies again. Failed ones make anew whatever of their results has gone missing or cannot be read, and what
    /// is made from it; their files are looked at outside the lock, so that a large selection on a slow share holds up
    /// neither processing nor the view.
    /// </summary>
    public void Retry(IEnumerable<int> indices)
    {
        int[] chosen=indices.Distinct().ToArray();WarpMovie[] failed;string model;
        lock(_sync){failed=chosen.Where(i=>i>=0&&i<_movies.Count&&_movies[i].Failed).Select(i=>_movies[i] with{}).ToArray();model=_modelPath;}
        var missing=failed.ToDictionary(m=>m.Index,m=>(m.ProcessingPath,Stages:MissingResults(m)));
        // As on load, a model that is gone stops denoising until the next one is trained; one whose folder cannot be reached
        // just now (a mount down) is kept.
        bool modelGone=failed.Length>0&&model.Length>0&&!File.Exists(model)&&Directory.Exists(Path.GetDirectoryName(model));
        Mutate(()=>
        {
            foreach(int i in chosen)if(i>=0&&i<_movies.Count)
            {
                var m=_movies[i];
                if(m.Failed&&m.ActiveStage.Length==0&&missing.TryGetValue(i,out var gone)&&gone.ProcessingPath==m.ProcessingPath)RedoMissingResults(m,gone.Stages);
                m.Failed=false;m.Error="";_changedRows.Add(i);
            }
            if(modelGone&&_modelPath==model&&Settings.Denoise&&failed.Any(m=>!Current(_movies[m.Index],"denoise")))_modelPath="";
        });
    }
    /// <summary>
    /// A model trained on other inputs, or from another starting model, is dropped, so training starts over from the
    /// starting model. The version count goes on: whatever was denoised with a dropped model is redone once the next one
    /// exists, rather than passing as that model's work.
    /// </summary>
    private void ForgetModel(){if(Model==0)return;RetireModel(_modelPath);_modelPath="";_lastTrainingCount=0;_minDenoiseModel=Model+1;}
    /// <summary>Whether going from one set of settings to the other makes the session's model unfit: other inputs, or another starting model.</summary>
    private static bool RetrainsModel(WarpSettings before,WarpSettings after)=>ModelKeyFor(after)!=ModelKeyFor(before)||StartingModel(after)!=StartingModel(before);
    /// <summary>
    /// The deconvolution the denoiser's inputs go through: Noise2MicTorch's fixed values, as decimals written the way the
    /// former settings were, so the keys of sessions from then stay the same.
    /// </summary>
    public const decimal DeconvolutionStrength=.9m,DeconvolutionFalloff=.1m;
    /// <summary>
    /// What a trained denoiser depends on: the deconvolution its inputs went through, and whether objects were erased from
    /// them. Motion, averaging and CTF changes redo deconvolution and denoising with the same model; a new model can still
    /// be trained on demand. Sessions whose model was trained with the deconvolution formerly set otherwise forget it on
    /// load; changing <see cref="WarpSettings.EraseObjects"/> forgets it on <see cref="Apply"/>.
    /// </summary>
    private ulong ModelKey=>ModelKeyFor(Settings);
    // Models trained before junk came from JunkNet erased objects found another way; they are retrained. Phase-plate inputs
    // are deconvolved with the fitted phase shift, so fitting it trains another model.
    private static ulong ModelKeyFor(WarpSettings s)=>Fingerprint(new{DeconvolutionStrength,DeconvolutionFalloff,global::Warp.MovieDenoising.PreparationRevision,s.FitPhase,
        Erasure=ErasesJunk(s)?Fingerprint(new{global::Warp.JunkNetTorch.Revision,global::Warp.MovieDenoising.JunkRevision}):0UL});
    /// <summary>Denoised movies whose model is older than the current one.</summary>
    public int OlderModelMovies=>_counts.OlderModel;
    /// <summary>Outdates denoising, picking and extraction for every movie denoised with an older model.</summary>
    public void RedoDenoising()=>Mutate(()=>
    {
        if(!Settings.Denoise||!HasModel)throw new InvalidOperationException("There is no denoiser model to redo with.");
        _minDenoiseModel=Model;
    });
    public void Train()=>Mutate(()=>{if(!Running)throw new InvalidOperationException("Start processing before training.");_trainRequested=true;_trainingFailed=false;_trainingProblem="";});
    private void Mutate(Action action){lock(_sync){action();_plotDirty=true;RefreshStates();Save();}Publish();}
    private void Publish()
    {
        lock (_sync) { CountChangedRows(); PublishRows(); if (_plotDirty) { PlotVersion++; _plotDirty = false; } }
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { _logger.Warning(ex, "Warp session view notification failed"); }
        }
    }
    private void RefreshStates()
    {
        RefreshAstigmatism();
        int accepted=0,complete=0,pending=0,failed=0,outdated=0,trainingReady=0,awaiting=0,older=0;long particles=0;(int Movies,long Particles) micrographs=default,particleExport=default;
        var stages=new int[5];var statuses=new int[StatusNames.Length];var now=DateTime.UtcNow;
        bool awaitsModel=Settings.Denoise&&!HasModel,hasModel=Settings.Denoise&&HasModel;
        foreach(var m in _movies)
        {
            var priorStale=m.Stale;m.Stale=0;
            foreach(string stage in StageOrder)if(m.Completed.TryGetValue(stage,out ulong completed)&&(completed!=_stageKeys[stage]||RedoneByModel(m,stage)))m.Stale|=StaleFlag(stage);
            if(priorStale!=m.Stale)_changedRows.Add(m.Index);
            // Processed, and so accepted, means current results from every stage the settings require. A failed movie
            // waits for nothing (processing skips it until it is retried), so it counts as failed only.
            bool done=false;
            if(m.Failed)failed++;
            else if(ActiveStale(m)!=0)outdated++;
            else if((m.Done&RequiredStages)!=RequiredStages)pending++;
            else{complete++;done=true;}
            // Only movies finishing while processing runs count towards the rate, not ones restored or already done.
            if(!done)_completeMovies.Remove(m.Index);
            else if(_completeMovies.Add(m.Index)&&Running)_completions.Enqueue(now);
            // Particles as a particle export takes them: a stale extraction (picking since turned off) has none to give.
            if(done&&Passes(m)){accepted++;if(HasCurrentExtraction(m))particles+=m.Particles;}
            for(int k=0;k<5;k++)if(m.Done.HasFlag((WarpStage)(1<<k))&&!m.Stale.HasFlag((WarpStage)(1<<k)))stages[k]++;
            statuses[Array.IndexOf(StatusNames,Status(m))]++;
            if(TrainingReady(m))trainingReady++;
            if(awaitsModel&&!m.Failed&&Current(m,"average")&&Current(m,"ctf")&&!Current(m,"denoise"))awaiting++;
            if(hasModel&&!m.Failed&&Current(m,"denoise")&&m.DenoiseModel<Model)older++;
            if(Exportable(m,false)){micrographs=(micrographs.Movies+1,micrographs.Particles+m.Particles);if(ParticlesCurrent(m))particleExport=(particleExport.Movies+1,particleExport.Particles+m.Particles);}
        }
        _counts=new(accepted,complete,pending,failed,outdated,particles,ImmutableArray.Create(stages),ImmutableArray.Create(statuses),trainingReady,awaiting,older,micrographs,particleExport);
    }
    /// <summary>
    /// Counts rows changed without a refresh (a movie just discovered) before they are published: the coordinator refreshes
    /// only while changed rows wait, and a save or a view's publish in between would leave them uncounted.
    /// </summary>
    private void CountChangedRows(){if(_changedRows.Count>0)RefreshStates();}
    private void PublishRows()
    {
        if(_changedRows.Count>0)_plotDirty=true;
        foreach(int index in _changedRows.OrderBy(i=>i))
        {
            var row=_movies[index] with{Completed=new Dictionary<string,ulong>(_movies[index].Completed)};
            _view=index<_view.Count?_view.SetItem(index,row):_view.Add(row);
        }
        _changedRows.Clear();
    }
    private void Save(){PublishRows();_dirty=true;_mutationVersion++;}
    /// <summary>The row with the session's files for it mapped; its raw movie (<see cref="WarpMovie.InputPath"/>) stays as it is.</summary>
    private static WarpMovie MapPaths(WarpMovie m,Func<string,string> map)=>m with
    {
        ProcessingPath=map(m.ProcessingPath),MetadataPath=map(m.MetadataPath),AveragePath=map(m.AveragePath),EnhancedPath=map(m.EnhancedPath),
        ThumbnailPath=map(m.ThumbnailPath),ParticleStarPath=map(m.ParticleStarPath),ParticleStackPath=map(m.ParticleStackPath),MaskPath=map(m.MaskPath)
    };
    private async Task SaveAsync()
    {
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            WarpCheckpoint saved;long version;string[] terminalFiles;
            lock(_sync)
            {
                if(!_dirty)return;
                CountChangedRows();PublishRows();GetParticleHistogram();version=_mutationVersion;terminalFiles=_terminalFiles.ToArray();
                saved=new(1,Settings,_view,_modelPath,Model,_lastTrainingCount,LastInputAt,LastResultAt,_filters,HistogramCheckpoint(),_modelPreparationKey,_minDenoiseModel,_gainRevision,_defectsRevision,_pendingTraining);
            }
            // The session's own files are saved relative to its folder, so the checkpoint holds when the space moves.
            // The rows are the published view's copies, so they map outside the lock.
            string root=Identity.SessionDirectory;
            string Relative(string path)=>WarpPaths.Relative(root,path);
            saved=saved with
            {
                Settings=saved.Settings with{OutputPath=Relative(saved.Settings.OutputPath)},
                Movies=saved.Movies.Select(m=>MapPaths(m,Relative)).ToArray(),
                ModelPath=Relative(saved.ModelPath),
                PendingTraining=saved.PendingTraining is {} pending?pending with{OutputModel=Relative(pending.OutputModel)}:null
            };
            string temporary=CheckpointPath+".writing";var time=Stopwatch.StartNew();long bytes;
            using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None,65536,true))
            {await JsonSerializer.SerializeAsync(stream,saved,JsonOptions).ConfigureAwait(false);bytes=stream.Position;}
            File.Move(temporary,CheckpointPath,true);
            WriteSummary();
            // A file that cannot be pruned is no reason to call the saved checkpoint failed.
            foreach(string terminal in terminalFiles)try{File.Delete(terminal);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_logger.Warning(ex,"Could not prune compiled worker result {Path}",terminal);}
            bool recovered;
            lock(_sync){for(int i=0;i<terminalFiles.Length;i++)_terminalFiles.Dequeue();SavedAt=DateTime.UtcNow;_lastSave=Environment.TickCount64;recovered=_checkpointProblem.Length>0;_checkpointProblem="";if(version==_mutationVersion)_dirty=false;_checkpointInterval=CheckpointInterval(bytes,time.Elapsed);}
            if(recovered)_logger.Information("Warp session {Session} checkpoint saved again",Identity.Key);
        }
        // Saves are retried every few seconds: only the first failure in a row is an error, so a folder gone for good does not flood the log.
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            bool first;lock(_sync){first=_checkpointProblem.Length==0;_checkpointProblem="Checkpoint could not be saved: "+ex.Message;}
            if(first)_logger.Error(ex,"Warp session {Session} checkpoint failed",Identity.Key);else _logger.Debug(ex,"Warp session {Session} checkpoint still failing",Identity.Key);
        }
        finally{_saveGate.Release();}
    }
    private TimeSpan _checkpointInterval=MinimumCheckpointInterval;
    /// <summary>When this session last saved, by the local monotonic clock; null before its first save. <see cref="SavedAt"/>
    /// can come from the shared filesystem's clock (a load), which may run ahead.</summary>
    private long? _lastSave;
    private bool CheckpointDue()=>_dirty&&(_lastSave is not {} saved||Environment.TickCount64-saved>=(long)_checkpointInterval.TotalMilliseconds);
    internal static readonly TimeSpan MinimumCheckpointInterval=TimeSpan.FromSeconds(5),MaximumCheckpointInterval=TimeSpan.FromMinutes(1);
    /// <summary>
    /// How long the checkpoint loop waits after a save before the next: every save rewrites the whole catalog, so a large
    /// one is written less often (about 2 MB/s on average at most, or a tenth of the time). Stopping, unloading and
    /// applying settings still save at once; a crash loses at most this much, and processing redoes it.
    /// </summary>
    internal static TimeSpan CheckpointInterval(long bytes,TimeSpan duration)
    {
        var wait=TimeSpan.FromSeconds(bytes/2e6);if(wait<duration*10)wait=duration*10;
        return wait<MinimumCheckpointInterval?MinimumCheckpointInterval:wait>MaximumCheckpointInterval?MaximumCheckpointInterval:wait;
    }
    private const string KeptFiltersFile="warp-filters.json";
    /// <summary>
    /// The filter thresholds saved in a session folder: its checkpoint's, else those kept across a clear; null when there
    /// are none or they cannot be read.
    /// </summary>
    internal static WarpFilters ReadSavedFilters(string sessionDirectory)
    {
        try
        {
            string checkpoint=Path.Combine(sessionDirectory,"warp-mini.json");
            if(File.Exists(checkpoint))
            {
                using var stream=File.OpenRead(checkpoint);using var document=JsonDocument.Parse(stream);
                if(document.RootElement.TryGetProperty(nameof(WarpCheckpoint.Filters),out var saved)&&saved.ValueKind==JsonValueKind.Object)
                    return saved.Deserialize<WarpFilters>(JsonOptions);
            }
            string kept=Path.Combine(sessionDirectory,KeptFiltersFile);
            return File.Exists(kept)?JsonSerializer.Deserialize<WarpFilters>(File.ReadAllText(kept),JsonOptions):null;
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException){return null;}
    }
    /// <summary>
    /// Filter thresholds are configuration, like the settings the job keeps: clearing a session's results keeps them, so
    /// the next session in the folder starts from them.
    /// </summary>
    internal static void KeepFilters(string sessionDirectory,WarpFilters filters)
    {
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory,KeptFiltersFile),JsonSerializer.Serialize(filters,JsonOptions));
    }
    // Decimals are hashed by value: 2.7 and 2.70 are the same setting, as ChangedSettings compares them.
    internal static ulong Fingerprint(object value)=>BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value,FingerprintOptions))),0);
    private static readonly JsonSerializerOptions FingerprintOptions=new(JsonOptions){Converters={new DecimalByValue()}};
    private sealed class DecimalByValue:JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>reader.GetDecimal();
        // Division by one with the most decimal places drops trailing zeros.
        public override void Write(Utf8JsonWriter writer,decimal value,JsonSerializerOptions options)=>writer.WriteNumberValue(value/1.0000000000000000000000000000m);
    }
    public void Dispose(){lock(_sync){if(_disposed)return;_disposed=true;_runCancellation?.Cancel();Save();}_lifetime.Cancel();_checkpointLoop.GetAwaiter().GetResult();SaveAsync().GetAwaiter().GetResult();}
}
