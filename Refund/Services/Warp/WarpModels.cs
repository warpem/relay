using System.Text.Json.Serialization;
using Refund.Utils;
namespace Refund.Services.Warp;

[Flags] public enum WarpStage { None=0,Motion=1,Ctf=2,Enhance=4,Pick=8,Extract=16,All=31 }
public enum WarpDisposition { Auto,Keep,Exclude }
/// <summary>
/// A folder movies are found in. Numbers are given when a folder is added and never reused, so a removed folder's movies
/// keep theirs and optics groups named after it stay apart.
/// </summary>
public sealed record WarpInputFolder
{
    public int Number {get;init;}=1;
    public string Path {get;init;}="";
    /// <summary>Wildcard matched against movie file names, e.g. FoilHole*.eer.</summary>
    public string Pattern {get;init;}="*.eer";
    public bool Subfolders {get;init;}
    /// <summary>This folder's gain reference, used with <see cref="WarpSettings.CorrectGain"/>; its orientation is the session's.</summary>
    public string GainPath {get;init;}="";
    /// <summary>Where EPU's per-exposure XMLs are when not beside the movies; searched recursively. "" looks beside them only.</summary>
    public string EpuMetadataPath {get;init;}="";
    /// <summary>
    /// No longer looked in. Its movies stay with their results, and its gain reference and EPU metadata folder still serve
    /// them; a folder without movies is dropped instead.
    /// </summary>
    public bool Removed {get;init;}
}
public sealed record WarpSettings
{
    public decimal Pixel {get;init;}=1;
    public decimal TargetPixelSize {get;init;}=1;
    public decimal TotalDose {get;init;}=40;
    /// <summary>The folders movies are found in; a file name is in the session once, whichever folder holds it.</summary>
    public ValueList<WarpInputFolder> Folders {get;init;}=[new()];
    public string OutputPath {get;init;}="";
    public decimal MinimumFileSizeMb {get;init;}
    public string Preset {get;init;}="";
    public int EerGrouping {get;init;}=40;
    public int MotionGrid {get;init;}=5;
    public bool MotionGridAuto {get;init;}=true;
    public bool CtfGridAuto {get;init;}=true;
    public decimal CtfMin {get;init;}=30;
    public decimal CtfMax {get;init;}=4;
    public decimal Diameter {get;init;}=140;
    /// <summary>Hole diameter in Å for ring picking. Zero selects the solid blob template.</summary>
    public decimal InnerDiameter {get;init;}
    public decimal MinSeparation {get;init;}=.8m;
    public bool PickingEnabled {get;init;}=true;
    /// <summary>The picks extraction keeps; picks outside are never extracted, so changing these redoes extraction only.</summary>
    public WarpParticleBounds ParticleBounds {get;init;}=new();
    public int Box {get;init;}=256;
    /// <summary>Saves particles Fourier-cropped to <see cref="RescaledBox"/>: the same field of view at a coarser pixel size.</summary>
    public bool RescaleParticles {get;init;}
    public int RescaledBox {get;init;}=128;
    /// <summary>The box extracted particles are saved in.</summary>
    [JsonIgnore] public int ParticleBox=>RescaleParticles?RescaledBox:Box;
    /// <summary>The pixel size of saved particles, Å.</summary>
    [JsonIgnore] public decimal ParticlePixelSize=>ParticleBox>0?TargetPixelSize*Box/ParticleBox:TargetPixelSize;
    [JsonIgnore] public int TrainAfter {get;init;}=100;
    public bool FineTune {get;init;}
    [JsonIgnore] public decimal BinTimes { get; init; }
    public bool CorrectGain { get; init; }
    public string DefectsPath { get; init; } = "";
    public bool CorrectDefects { get; init; }
    public bool GainFlipX { get; init; }
    public bool GainFlipY { get; init; }
    public bool GainTranspose { get; init; }
    /// <summary>Exports put micrographs in optics groups by EPU's beam shift (<see cref="WarpEpu"/>); processing ignores it.</summary>
    public bool EpuOpticsGroups { get; init; } = true;
    /// <summary>
    /// How far an exposure's beam shift may be from a group's mean to join it, in EPU's units. The default keeps each hole
    /// of a multi-hole pattern together (shots within a hole are ~0.025 apart, holes ~0.1); ~0.01 separates shots.
    /// </summary>
    public decimal EpuGroupRadius { get; init; } = .05m;
    public int MotionGridY { get; init; } = 5;
    public int MotionGridZ { get; init; } = 20;
    public decimal MotionMin { get; init; } = 500;
    public decimal MotionMax { get; init; } = 8;
    public decimal MotionBfactor { get; init; } = -500;
    public int Voltage { get; init; } = 300;
    public decimal Cs { get; init; } = 2.7m;
    public decimal Amplitude { get; init; } = .07m;
    public int CtfWindow { get; init; } = 512;
    public int CtfGridX { get; init; } = 5;
    public int CtfGridY { get; init; } = 5;
    public decimal DefocusMin { get; init; } = .3m;
    public decimal DefocusMax { get; init; } = 5;
    public bool FitPhase { get; init; }
    public bool FitThickness { get; init; }
    public int SkipFirst { get; init; }
    public int SkipLast { get; init; }
    public bool Denoise { get; init; } = true;
    public int FineTuneEvery { get; init; } = 1000;
    public int TrainCount { get; init; } = 100;
    /// <summary>
    /// Epochs of 4 patches per training movie. Fine-tuning (the usual case, from the pretrained model or the session's
    /// last one) needs 4. Training from scratch needs far more steps than a session's sample gives at this budget.
    /// </summary>
    public int TrainingEpochs { get; init; } = 4;
    /// <summary>
    /// Whether the session's first training fine-tunes the pretrained model that comes with WarpTools (Noise2Mic trained
    /// on the BoxNet corpus); workers find it in their installation. Off, <see cref="DenoiserStart"/> applies.
    /// </summary>
    public bool PretrainedDenoiser { get; init; } = true;
    /// <summary>With <see cref="PretrainedDenoiser"/> off: a trained Noise2Mic model the first training fine-tunes; "" trains from scratch.</summary>
    public string DenoiserStart { get; init; } = "";
    /// <summary>
    /// Whether the junk <see cref="DetectJunk"/> finds is replaced with matched noise before deconvolution and restored
    /// after it, for training and denoising alike, so its edges do not ring into the ice. Changing it redoes denoising and
    /// trains a new model: a model trained one way does not fit inputs prepared the other.
    /// </summary>
    public bool EraseObjects { get; init; } = true;
    /// <summary>
    /// Whether JunkNet segments junk (carbon, gold, ice) in each average. Its mask is saved with the movie, erased before
    /// deconvolution (<see cref="EraseObjects"/>) and keeps picks away from junk (<see cref="JunkDistance"/>).
    /// </summary>
    public bool DetectJunk { get; init; } = true;
    /// <summary>How far particle edges must stay from junk, Å; picks closer are dropped. 0 keeps particles off junk.</summary>
    public decimal JunkDistance { get; init; }

}
public sealed record WarpMovie
{
    public int Index {get;set;}
    public string Id {get;set;}="";
    public string Name {get;set;}="";
    /// <summary>The number of the folder the movie was found in (<see cref="WarpInputFolder.Number"/>).</summary>
    public int Folder {get;set;}=1;
    /// <summary>Where each of <see cref="WarpSession.DotStages"/> stands for the movie, as the session last refreshed it; derived, not saved.</summary>
    [JsonIgnore] public Refund.Services.LiveSession.StageStatus[] Stages {get;set;}
    public string InputPath {get;set;}="";
    public string ProcessingPath {get;set;}="";
    public string MetadataPath {get;set;}="";
    public string AveragePath {get;set;}="";
    /// <summary>The junk mask JunkNet saved for this movie; empty without junk detection.</summary>
    public string MaskPath {get;set;}="";
    public string EnhancedPath {get;set;}="";
    public string ThumbnailPath {get;set;}="";
    public string ParticleStarPath {get;set;}="";
    public string ParticleStackPath {get;set;}="";
    public double PixelSize {get;set;}
    /// <summary>The enhanced micrograph's pixel size along X, Å: a denoised one's sides are rounded to even pixels, so each axis has its own.</summary>
    public double EnhancedPixelSize {get;set;}
    /// <summary>Its pixel size along Y.</summary>
    public double EnhancedPixelSizeY {get;set;}
    public double Defocus {get;set;}=double.NaN;
    public double Ctf {get;set;}=double.NaN;
    /// <summary>How clearly the spectrum shows the fitted CTF (Warp's CtfSignal score); NaN until measured.</summary>
    public double CtfSignal {get;set;}=double.NaN;
    public double Motion {get;set;}=double.NaN;
    public double Ice {get;set;}=double.NaN;
    /// <summary>Percentage of the micrograph JunkNet marked as junk; NaN until segmented.</summary>
    public double Junk {get;set;}=double.NaN;
    public double Astigmatism {get;set;}=double.NaN;
    public double AstigmatismAngle {get;set;}=double.NaN;
    /// <summary>Blob picks detected on the micrograph, before the particle score bounds.</summary>
    public int Picks {get;set;}
    /// <summary>Particles extracted: the picks within the score bounds when extraction ran.</summary>
    public int Particles {get;set;}
    public WarpStage Done {get;set;}
    public WarpStage Stale {get;set;}
    public bool Failed {get;set;}
    public bool Excluded {get;set;}
    public WarpDisposition Disposition {get;set;}
    public string Error {get;set;}="";
    public string ActiveStage {get;set;}="";
    public long ResultRevision {get;set;}
    public long MotionRevision {get;set;}
    public long CtfRevision {get;set;}
    public long PickingRevision {get;set;}
    public long ExtractionRevision {get;set;}
    /// <summary>Raised when denoising rewrites the denoised micrograph; views reload it by this, not every result.</summary>
    public long DenoiseRevision {get;set;}
    /// <summary>EPU's beam shift for the exposure, read when first exported with EPU optics groups; null until found.</summary>
    public WarpBeamShift BeamShift {get;set;}
    public bool TrainingPairReady {get;set;}
    /// <summary>Version of the denoiser that produced this movie's denoised micrograph; 0 if none.</summary>
    public int DenoiseModel {get;set;}
    public bool InputReady {get;set;}=true;
    public long SourceLength {get;set;}
    public long SourceWriteTicks {get;set;}
    public DateTime DiscoveredAt {get;set;}
    public Dictionary<string,ulong> Completed {get;set;}=[];
    /// <summary>The extracted picks' rows, in the particle stack's order (written by extraction next to the stack).</summary>
    [JsonIgnore] public string ExtractedStarPath=>string.IsNullOrEmpty(ParticleStackPath)?"":Path.ChangeExtension(ParticleStackPath,".star");
}
/// <summary>
/// Pearson correlation with the blob template and local power a pick needs to be extracted, inclusive; a null maximum
/// power is unbounded.
/// </summary>
public sealed record WarpParticleBounds(double MinCorrelation=0,double MaxCorrelation=1,double MinPower=0,double? MaxPower=null)
{
    public bool Contains(WarpParticle p)=>p.Correlation>=MinCorrelation&&p.Correlation<=MaxCorrelation&&p.Power>=MinPower&&(!MaxPower.HasValue||p.Power<=MaxPower.Value);
    [JsonIgnore] public bool Valid=>double.IsFinite(MinCorrelation)&&double.IsFinite(MaxCorrelation)&&double.IsFinite(MinPower)&&(!MaxPower.HasValue||double.IsFinite(MaxPower.Value))&&
        MinCorrelation>=0&&MinCorrelation<=MaxCorrelation&&MaxCorrelation<=1&&MinPower>=0&&(!MaxPower.HasValue||MaxPower.Value>=MinPower);
    /// <summary>Clamped into a valid range: correlation within 0–1, nonnegative power, minimums at most maximums.</summary>
    public WarpParticleBounds Clamped()
    {
        double min=Math.Clamp(double.IsFinite(MinCorrelation)?MinCorrelation:0,0,1),power=Math.Max(0,double.IsFinite(MinPower)?MinPower:0);
        return new(min,Math.Clamp(double.IsFinite(MaxCorrelation)?MaxCorrelation:1,min,1),power,MaxPower is {} max&&double.IsFinite(max)?Math.Max(power,max):null);
    }
}
public readonly record struct WarpParticle(double X,double Y,double Correlation,double Power,int RowIndex);
public sealed record WarpParticleHistogram(int[] Bins,int Columns,int Rows,double PowerMaximum,long Total,int Movies)
{
    /// <summary>Picks within the bounds, estimated from bin centres; extraction applies the exact limits.</summary>
    public long CountWithin(WarpParticleBounds bounds)
    {
        long count=0;
        for(int y=0;y<Rows;y++)for(int x=0;x<Columns;x++)
            if(Bins[y*Columns+x] is int n&&n>0&&bounds.Contains(new WarpParticle(0,0,(x+.5)/Columns,(y+.5)*PowerMaximum/Rows,0)))count+=n;
        return count;
    }
}
/// <param name="Filters">The filter thresholds that decided which movies were accepted.</param>
/// <param name="InputListPath">The exported movies, one path per line in <paramref name="DataDirectory"/>, for WarpTools' --input_data.</param>
/// <param name="OpticsGroups">How the export's rows were put in optics groups.</param>
/// <param name="MoviePattern">Matches the exported movies' links in <paramref name="DataDirectory"/>: their extension when they share one.</param>
/// <param name="GainPath">The gain reference of the exported movies' folders; "" without gain correction or when they use different ones.</param>
/// <param name="MixedGain">The exported movies come from folders with different gain references: no one gain reference
/// serves jobs that read the raw movies again, so the export offers no movies.</param>
public sealed record WarpExportManifest(string StarPath,bool Particles,int MovieCount,long ParticleCount,WarpSettings Settings,string SessionDirectory,DateTime Created,string ProcessedItemsJson,bool HasParticleData,string ProcessingDirectory,string DataDirectory,WarpFilters Filters,string InputListPath,WarpOpticsGroups OpticsGroups,
    string MoviePattern,string GainPath,bool MixedGain)
{
    /// <summary>The manifest with its files relative to <paramref name="root"/> (the space's), as export jobs save it.</summary>
    public WarpExportManifest RelativeTo(string root)=>MapPaths(path=>WarpPaths.Relative(root,path));
    /// <summary>A saved manifest with its files as absolute paths under <paramref name="root"/>.</summary>
    public WarpExportManifest ResolvedIn(string root)=>MapPaths(path=>WarpPaths.Resolve(root,path));
    internal WarpExportManifest MapPaths(Func<string,string> map)=>this with
    {
        StarPath=map(StarPath),SessionDirectory=map(SessionDirectory),ProcessedItemsJson=map(ProcessedItemsJson),
        ProcessingDirectory=map(ProcessingDirectory),DataDirectory=map(DataDirectory),InputListPath=map(InputListPath),
        // The raw data's paths (input, gain, defects, EPU metadata) are outside the space and stay as they are.
        Settings=Settings==null?null:Settings with{OutputPath=map(Settings.OutputPath)}
    };
}
/// <summary>An export's optics groups: from EPU beam shift (<paramref name="FromEpu"/>) or one group for everything.</summary>
/// <param name="WithoutMetadata">Exported micrographs without EPU metadata, together in a group of their own.</param>
public sealed record WarpOpticsGroups(bool FromEpu,int Groups,int WithoutMetadata);
public sealed record WarpCalibrationPreset(string Name,Dictionary<string,System.Text.Json.JsonElement> Values);
/// <summary>
/// What a Warp session's card and header show, readable without loading the session: the session keeps it current while
/// loaded and saves it beside its checkpoint (warp-summary.json).
/// </summary>
/// <param name="StatusCounts">Movies per status, in <see cref="WarpSession.StatusNames"/> order.</param>
/// <param name="ProcessingRate">Movies per hour while processing; null otherwise.</param>
public sealed record WarpSessionSummary(int[] StatusCounts,DateTime? LastInputAt,int Received,int Pending,int Outdated,int Complete,
    int Accepted,int Failed,long ParticleCount,double? ProcessingRate,bool Running,bool Denoise,bool Training,int TrainingPercent,
    bool HasModel,int Model,int TrainingMoviesReady,int TrainAfter);
public sealed record WarpInputCheck(string Item,bool? Passed,string Detail);
