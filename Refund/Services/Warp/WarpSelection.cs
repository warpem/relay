using System.Diagnostics;
using System.Globalization;
using Warp.Tools;
using Warp;
using Refund.Services.LiveSession;
using PickStamp=(long Length,long WriteTicks);

namespace Refund.Services.Warp;
public sealed partial class WarpSession
{
    public double MinCtf=>_filters.MinCtf;public double MaxCtf=>_filters.MaxCtf;
    /// <summary>The accepted CTF signal scores; unmeasured scores pass. A null maximum has no upper limit.</summary>
    public double MinCtfSignal=>_filters.MinCtfSignal;public double? MaxCtfSignal=>_filters.MaxCtfSignal;
    public double MinMotion=>_filters.MinMotion;public double MaxMotion=>_filters.MaxMotion;
    public double MinIce=>_filters.MinIce;public double MaxIce=>_filters.MaxIce;
    public int MinParticles=>_filters.MinParticles;public int MaxParticles=>_filters.MaxParticles;
    public double MaxAstigmatismSigma=>_filters.MaxAstigmatismSigma;
    public void FilterMetric(string metric,double value)
    {
        if(!double.IsFinite(value))return;
        Mutate(()=>_filters=metric switch{
            "ctf-min"=>_filters with{MinCtf=Math.Clamp(value,0,MaxCtf)},"ctf" or "ctf-max"=>_filters with{MaxCtf=Math.Max(MinCtf,value)},
            "ctf-signal" or "ctf-signal-min"=>_filters with{MinCtfSignal=Math.Clamp(value,0,MaxCtfSignal??double.MaxValue)},
            "ctf-signal-max"=>_filters with{MaxCtfSignal=Math.Max(MinCtfSignal,value)},
            "motion-min"=>_filters with{MinMotion=Math.Clamp(value,0,MaxMotion)},"motion" or "motion-max"=>_filters with{MaxMotion=Math.Max(MinMotion,value)},
            "ice-min"=>_filters with{MinIce=Math.Clamp(value,0,MaxIce)},"ice" or "ice-max"=>_filters with{MaxIce=Math.Max(MinIce,value)},
            "particles" or "particles-min"=>_filters with{MinParticles=(int)Math.Clamp(value,0,MaxParticles)},"particles-max"=>_filters with{MaxParticles=(int)Math.Clamp(value,MinParticles,int.MaxValue)},
            "astigmatism"=>_filters with{MaxAstigmatismSigma=Math.Max(0,value)},_=>_filters});
    }
    /// <summary>Sets the CTF signal's upper limit; null removes it (the field's empty state).</summary>
    public void FilterCtfSignalMaximum(double? value)
    {
        if(value.HasValue&&!double.IsFinite(value.Value))return;
        Mutate(()=>_filters=_filters with{MaxCtfSignal=value.HasValue?Math.Max(MinCtfSignal,value.Value):null});
    }
    /// <summary>The movie's picks are from the current settings (later stages may still be redone, e.g. for new score bounds).</summary>
    public bool HasCurrentParticleMetrics(WarpMovie m)=>HistogramEligible(m)&&File.Exists(m.ParticleStarPath);
    /// <summary>The movie's extraction is current, so its extracted particles are what the session exports.</summary>
    public bool HasCurrentExtraction(WarpMovie m)=>!m.Failed&&m.Done.HasFlag(WarpStage.Extract)&&!m.Stale.HasFlag(WarpStage.Extract);
    // The histogram's movies and the picking revision each was counted at; with them, a histogram still being built is
    // saved, and a movie that leaves is taken out again.
    private readonly Dictionary<int,long> _histogramMembers=[];
    /// <summary>
    /// Length and write time of each member's pick list when it was counted: a worker can rewrite the list before its new
    /// revision is collected, and then the picks counted are gone.
    /// </summary>
    private readonly Dictionary<int,PickStamp> _histogramStamps=[];
    /// <summary>Movies taken out of the histogram whose picks are still counted: the next pass reads and subtracts them.</summary>
    private readonly List<(int Index,long Revision,PickStamp Stamp,string Path)> _histogramDepartures=[];
    /// <summary>Movies whose picks could not be read, at that revision and when: tried again once picked anew, or after <see cref="UnreadableRetry"/>.</summary>
    private readonly Dictionary<int,(long Revision,long FailedAt)> _histogramUnreadable=[];
    /// <summary>A pick list that could not be read is tried again after this long: a share's error is often brief.</summary>
    internal static readonly TimeSpan UnreadableRetry=TimeSpan.FromMinutes(10);
    private int _histogramGeneration,_histogramPass;
    private void ResetHistogram()
    {
        _histogramMembers.Clear();_histogramStamps.Clear();_histogramDepartures.Clear();_histogramUnreadable.Clear();_histogramGeneration++;_histogram=new(new int[64*48],64,48,1,0,0);
    }
    /// <summary>Takes the movie out of the histogram; its picks are read and subtracted outside the lock, by the next pass.</summary>
    private void RemoveHistogramMovie(WarpMovie movie)
    {
        _histogramUnreadable.Remove(movie.Index);
        if(!_histogramMembers.Remove(movie.Index,out long revision)|!_histogramStamps.Remove(movie.Index,out var stamp)||_histogram==null)return;
        _histogramDepartures.Add((movie.Index,revision,stamp,movie.ParticleStarPath));
    }
    /// <summary>The histogram as saved: its bins and the movies they count, those leaving included (a load subtracts them).</summary>
    private WarpHistogramCheckpoint HistogramCheckpoint()=>_histogram==null?null:new(_histogram,
        _histogramMembers.Select(p=>(Index:p.Key,Revision:p.Value,Stamp:_histogramStamps[p.Key])).Concat(_histogramDepartures.Select(d=>(d.Index,d.Revision,d.Stamp)))
            .Select(p=>new WarpHistogramMember(p.Index,p.Revision,p.Stamp.Length,p.Stamp.WriteTicks)).ToArray());
    private void RestoreHistogram(WarpHistogramCheckpoint saved)
    {
        if(saved?.Histogram is not {Bins.Length:64*48} h||!h.Bins.All(v=>v>=0)||h.Bins.Sum(v=>(long)v)!=h.Total||saved.Members==null)return;
        foreach(var (index,revision,length,writeTicks) in saved.Members)
        {
            // Picks made anew since replaced the ones counted, which can then no longer be subtracted.
            if(index<0||index>=_movies.Count||_movies[index].PickingRevision!=revision){_histogramMembers.Clear();_histogramStamps.Clear();_histogramDepartures.Clear();return;}
            // A movie counted twice (it left, then came back before its picks were subtracted) is subtracted once.
            if(HistogramEligible(_movies[index])&&_histogramMembers.TryAdd(index,revision))_histogramStamps[index]=(length,writeTicks);
            else _histogramDepartures.Add((index,revision,(length,writeTicks),_movies[index].ParticleStarPath));
        }
        _histogram=h with{Movies=_histogramMembers.Count};
    }
    // Rendering and dragging the score bounds never read STAR files: the histogram aggregates every current pick.
    public WarpParticleHistogram GetParticleHistogram()
    {
        lock(_sync)return _histogram??=new(new int[64*48],64,48,1,0,0);
    }
    private static int Bin(WarpParticle p,double maximum)=>Math.Clamp((int)(p.Power/maximum*48),0,47)*64+Math.Clamp((int)(p.Correlation*64),0,63);
    /// <summary>
    /// One pass: subtracts movies that left and adds movies with new picks, reading their STARs outside the catalog lock
    /// for up to 100 ms while processing runs (250 ms while stopped). A pass whose reads a reset superseded is dropped.
    /// Changed: the histogram changed; More: movies are left for the next pass.
    /// </summary>
    private (bool Changed,bool More) UpdateHistogramBatch()
    {
        // The coordinator and the checkpoint loop may both call this; one pass at a time keeps subtractions to one each.
        if(Interlocked.Exchange(ref _histogramPass,1)==1)return (false,false);
        try
        {
            (int Index,long Revision,PickStamp Stamp,string Path)[] departing;WarpMovie[] pending;int generation;bool changed;
            lock(_sync)
            {
                // Picked anew while counted, or after it left: the picks counted are gone, so the histogram starts over.
                changed=_histogramMembers.Any(p=>_movies[p.Key].PickingRevision!=p.Value)||_histogramDepartures.Any(d=>_movies[d.Index].PickingRevision!=d.Revision);
                if(!changed)
                {
                    foreach(int index in _histogramMembers.Keys.Where(i=>!HistogramEligible(_movies[i])).ToArray())RemoveHistogramMovie(_movies[index]);
                    // When most movies leave at once (a redo of denoising, a new starting model) counting the rest anew reads
                    // fewer files than subtracting the leavers, all of which are picked anew anyway.
                    changed=_histogramDepartures.Count>16&&_histogramDepartures.Count>=_histogramMembers.Count;
                }
                if(changed)ResetHistogram();
                generation=_histogramGeneration;departing=_histogramDepartures.ToArray();long now=Environment.TickCount64;
                pending=_movies.Where(m=>HistogramEligible(m)&&!_histogramMembers.ContainsKey(m.Index)&&
                        !(_histogramUnreadable.TryGetValue(m.Index,out var u)&&u.Revision==m.PickingRevision&&now-u.FailedAt<UnreadableRetry.TotalMilliseconds))
                    .Take(256).Select(m=>m with{}).ToArray();
                if(changed){CountChangedRows();Save();}
            }
            var time=Stopwatch.StartNew();long budget=Running?100:250;
            var subtracted=new List<WarpParticle[]>();bool restart=false;
            foreach(var departure in departing)
            {
                if(time.ElapsedMilliseconds>budget)break;
                try
                {
                    // Only the very list that was counted can be subtracted: a worker may have rewritten it since.
                    if(Stamp(departure.Path)!=departure.Stamp){restart=true;break;}
                    var particles=ReadParticles(departure.Path);
                    if(Stamp(departure.Path)!=departure.Stamp){restart=true;break;}
                    subtracted.Add(particles);
                }
                catch(Exception ex) when(IsOverlayFailure(ex)){restart=true;_logger.Warning(ex,"Rebuilding particle histogram after missing departing result");break;}
            }
            var added=new List<(WarpMovie Movie,WarpParticle[] Particles,PickStamp Stamp)>();
            foreach(var movie in pending)
            {
                if(time.ElapsedMilliseconds>budget)break;
                try
                {
                    var stamp=Stamp(movie.ParticleStarPath);var particles=ReadParticles(movie.ParticleStarPath);
                    // Rewritten while read: the next pass reads it again.
                    if(Stamp(movie.ParticleStarPath)==stamp)added.Add((movie,particles,stamp));
                }
                catch(Exception ex) when(IsOverlayFailure(ex)){added.Add((movie,null,default));_logger.Warning(ex,"Cannot add particle scores for {Movie}",movie.Name);}
            }
            lock(_sync)
            {
                if(generation!=_histogramGeneration)return (true,true);
                if(restart){ResetHistogram();CountChangedRows();Save();return (true,true);}
                if(subtracted.Count==0&&added.Count==0)return (changed,false);
                _histogram??=new(new int[64*48],64,48,1,0,0);
                var bins=(int[])_histogram.Bins.Clone();double maximum=_histogram.PowerMaximum;
                foreach(var particles in subtracted)foreach(var p in particles){int bin=Bin(p,maximum);bins[bin]=Math.Max(0,bins[bin]-1);}
                // The lists read were the ones counted (their stamps held), so a revision since changes nothing here.
                _histogramDepartures.RemoveRange(0,subtracted.Count);
                foreach(var (movie,particles,stamp) in added)
                {
                    var current=_movies[movie.Index];
                    if(!HistogramEligible(current)||current.PickingRevision!=movie.PickingRevision||_histogramMembers.ContainsKey(movie.Index))continue;
                    if(particles==null){_histogramUnreadable[movie.Index]=(movie.PickingRevision,Environment.TickCount64);continue;}
                    _histogramUnreadable.Remove(movie.Index);
                    double incoming=particles.Length==0?0:particles.Max(p=>p.Power);
                    while(incoming>=maximum)
                    {
                        var merged=new int[64*48];
                        for(int y=0;y<48;y++)for(int x=0;x<64;x++)merged[(y/2)*64+x]+=bins[y*64+x];
                        bins=merged;maximum*=2;
                    }
                    foreach(var particle in particles)bins[Bin(particle,maximum)]++;
                    _histogramMembers[movie.Index]=movie.PickingRevision;_histogramStamps[movie.Index]=stamp;
                }
                _histogram=new(bins,64,48,maximum,bins.Sum(v=>(long)v),_histogramMembers.Count);
                CountChangedRows();Save();
                return (true,departing.Length>subtracted.Count||pending.Length>added.Count||pending.Length==256);
            }
        }
        finally{Volatile.Write(ref _histogramPass,0);}
    }
    private static PickStamp Stamp(string path){var info=new FileInfo(path);return info.Exists?(info.Length,info.LastWriteTimeUtc.Ticks):(-1,-1);}
    private static bool HistogramEligible(WarpMovie m)=>!m.Failed&&m.Done.HasFlag(WarpStage.Pick)&&!m.Stale.HasFlag(WarpStage.Pick);
    /// <summary>The picks of <paramref name="m"/>, a copy of its row: read outside the lock, cached under it.</summary>
    private WarpParticle[] GetParticles(WarpMovie m)
    {
        lock(_sync)if(_particleCache.TryGetValue(m.Index,out var entry)&&entry.Revision==m.PickingRevision)return entry.Particles;
        var particles=ReadParticles(m.ParticleStarPath);
        // Picks completed while reading may be in what was read, so those are not kept under the older revision.
        if(particles.Length<=16000)lock(_sync)if(_movies[m.Index].PickingRevision==m.PickingRevision)
        {
            if(!_particleCache.ContainsKey(m.Index))
            {
                while(_particleCache.Count>=8&&_particleCacheOrder.TryDequeue(out int old))_particleCache.Remove(old);
                _particleCacheOrder.Enqueue(m.Index);
            }
            _particleCache[m.Index]=(m.PickingRevision,particles);
        }
        return particles;
    }
    /// <summary>A copy of the movie's row when <paramref name="current"/> holds for it, else null; overlays read files outside the lock with it.</summary>
    private WarpMovie CurrentRow(int index,Func<WarpMovie,bool> current){lock(_sync)return index>=0&&index<_movies.Count&&current(_movies[index])?_movies[index] with{}:null;}
    internal static WarpParticle[] ReadParticles(string path)
    {
        var table=Star.ContainsTable(path,"particles")?new Star(path,"particles"):new Star(path);
        string[] x=table.GetColumn("rlnCoordinateX"),y=table.GetColumn("rlnCoordinateY"),correlation=table.GetColumn("rlnAutopickFigureOfMerit"),power=table.GetColumn("wrpAutopickPower");
        if(x==null||y==null||correlation==null||power==null)throw new InvalidDataException("Particle STAR requires coordinates, Pearson correlation and local power columns.");
        var result=new WarpParticle[x.Length];
        for(int i=0;i<result.Length;i++)
        {
            double px=double.Parse(x[i],CultureInfo.InvariantCulture),py=double.Parse(y[i],CultureInfo.InvariantCulture),c=double.Parse(correlation[i],CultureInfo.InvariantCulture),p=double.Parse(power[i],CultureInfo.InvariantCulture);
            if(!double.IsFinite(px)||!double.IsFinite(py)||!double.IsFinite(c)||!double.IsFinite(p)||p<0)throw new InvalidDataException("Particle STAR contains invalid coordinates or scores.");
            result[i]=new(px,py,c,p,i);
        }
        return result;
    }
    /// <summary>
    /// The movie's current picks within <paramref name="bounds"/>, as a STAR overlay in the pixels of the displayed image
    /// (default: the image picking ran on); null without current picks. Used to try bounds before applying them.
    /// <paramref name="onEnhanced"/> says whether that image is the enhanced micrograph (default: inferred from its pixel size).
    /// </summary>
    public string GetPicksWithinStar(int movieIndex,WarpParticleBounds bounds,double? displayPixelSize=null,bool? onEnhanced=null)
    {
        if(CurrentRow(movieIndex,HistogramEligible) is not {} m||!File.Exists(m.ParticleStarPath))return null;
        try{return WriteOverlay(m,"picks",StageKey.Fingerprint(new{m.PickingRevision,bounds}).ToString("x16"),()=>GetParticles(m).Where(bounds.Contains),displayPixelSize,onEnhanced);}
        catch(Exception ex) when(IsOverlayFailure(ex)){_logger.Warning(ex,"Cannot show picks for {Movie}",m.Name);return null;}
    }
    // Overlays are made while the view renders: a list that cannot be read or an overlay that cannot be written (NFS, a
    // full quota) shows no overlay rather than an error in place of the view. Star throws ArgumentException for a repeated
    // column and IndexOutOfRangeException for a column past the end of a row. The histogram skips such a list the same way.
    private static bool IsOverlayFailure(Exception ex)=>ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or ArgumentException or IndexOutOfRangeException;
    /// <summary>How many of the movie's current picks lie within <paramref name="bounds"/>; null without current picks.</summary>
    public int? CountPicksWithin(int movieIndex,WarpParticleBounds bounds)
    {
        if(CurrentRow(movieIndex,HistogramEligible) is not {} m||!File.Exists(m.ParticleStarPath))return null;
        try{return GetParticles(m).Count(bounds.Contains);}
        catch(Exception ex) when(IsOverlayFailure(ex)){return null;}
    }
    /// <summary>
    /// The particles the movie's current extraction kept, as a STAR overlay in the pixels of the displayed image; null
    /// without a current extraction or when it kept none. <paramref name="onEnhanced"/> as for <see cref="GetPicksWithinStar"/>.
    /// </summary>
    public string GetExtractedParticleStar(int movieIndex,double? displayPixelSize=null,bool? onEnhanced=null)
    {
        if(CurrentRow(movieIndex,r=>HasCurrentExtraction(r)&&r.Particles!=0) is not {} m||!File.Exists(m.ExtractedStarPath))return null;
        try{return WriteOverlay(m,"extracted",StageKey.Fingerprint(new{m.ExtractionRevision,m.Particles}).ToString("x16"),()=>ReadParticles(m.ExtractedStarPath),displayPixelSize,onEnhanced);}
        catch(Exception ex) when(IsOverlayFailure(ex)){_logger.Warning(ex,"Cannot show extracted particles for {Movie}",m.Name);return null;}
    }
    /// <summary>The overlay of <paramref name="particles"/>, read only when it is not written yet: its key names their revision.</summary>
    private string WriteOverlay(WarpMovie m,string kind,string key,Func<IEnumerable<WarpParticle>> particles,double? displayPixelSize,bool? onEnhanced)
    {
        double pixel=displayPixelSize??m.EnhancedPixelSize;if(!double.IsFinite(pixel)||pixel<=0)throw new ArgumentOutOfRangeException(nameof(displayPixelSize));
        // Picks are in the enhanced micrograph's pixels, whose sides were rounded. Shown on it (its own pixel size), they
        // stay as they are; any other image (the average) is exact at its pixel size, so each axis scales by its own.
        // A new pixel size comes with new picks, whose revision is in the key. The average can share the micrograph's X size
        // (6 Å or more, an even side), so a view that knows which image it shows says so.
        bool own=onEnhanced??pixel==m.EnhancedPixelSize;double scaleX=own?1:m.EnhancedPixelSize/pixel,scaleY=own?1:m.EnhancedPixelSizeY/pixel;
        key=StageKey.Fingerprint(new{key,pixel,own}).ToString("x16");
        string directory=Path.Combine(Identity.SessionDirectory,"overlays");Directory.CreateDirectory(directory);
        string path=Path.Combine(directory,$"{m.Id}-{kind}-{key}.star");if(File.Exists(path))return path;
        var rows=particles();
        // Views may write the same overlay at once now that this runs outside the lock: each writes its own file.
        string temporary=$"{path}.{Guid.NewGuid():N}.writing";
        try
        {
            using(var writer=new StreamWriter(temporary))
            {
                writer.WriteLine("data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4");
                foreach(var p in rows)writer.WriteLine(FormattableString.Invariant($"{p.X*scaleX:G9} {p.Y*scaleY:G9} {p.Correlation:G9} {p.Power:G9}"));
            }
            File.Move(temporary,path,true);
        }
        // Names of their own would otherwise pile up while writes fail (a full quota).
        catch{try{File.Delete(temporary);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}throw;}
        return path;
    }
}
