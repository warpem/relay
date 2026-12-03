using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Refund.Jobs.Fs.Warp;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using static Refund.Tests.Warp.WarpReflection;

namespace Refund.Tests.Warp;

/// <summary>The session's counts, statuses, particle histogram and checkpoint cadence.</summary>
public sealed class WarpCurationTests
{
    [Fact]
    public void AHistogramIsStillSavedAfterAMovieLeavesIt()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);var a=f.AddMovie();var b=f.AddMovie();
        Pass(f.Session);Assert.Equal(4,f.Session.GetParticleHistogram().Total);
        b.Failed=true;f.Session.SetDisposition([b.Index],WarpDisposition.Auto);
        Pass(f.Session);Assert.Equal(2,f.Session.GetParticleHistogram().Total);
        // Only the checkpoint can give the histogram back now.
        f.Manager.Remove(f.Identity);File.Delete(a.ParticleStarPath);File.Delete(b.ParticleStarPath);
        var restored=f.Manager.GetOrCreate(f.Identity);
        Assert.Equal(2,restored.GetParticleHistogram().Total);
        Assert.Equal(new[]{a.Index},Field<Dictionary<int,long>>(restored,"_histogramMembers").Keys);
    }
    [Fact]
    public void AHistogramStillBeingBuiltSurvivesAnUnload()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);for(int i=0;i<300;i++)f.AddMovie();
        Pass(f.Session);long counted=f.Session.GetParticleHistogram().Total;
        Assert.InRange(counted,2,599);
        f.Manager.Remove(f.Identity);
        foreach(var star in Directory.GetFiles(f.Root,"*.star"))File.Delete(star);
        var restored=f.Manager.GetOrCreate(f.Identity);
        Assert.Equal(counted,restored.GetParticleHistogram().Total);
        Assert.Equal(counted/2,Field<Dictionary<int,long>>(restored,"_histogramMembers").Count);
    }
    [Fact]
    public void UnreadablePicksDoNotStopTheHistogram()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);var movies=Enumerable.Range(0,6).Select(_=>f.AddMovie()).ToArray();
        foreach(var m in movies.Take(4))File.Delete(m.ParticleStarPath);
        Pass(f.Session);Pass(f.Session);
        Assert.Equal(4,f.Session.GetParticleHistogram().Total);
    }
    [Fact]
    public void RedoingDenoisingStartsTheHistogramOverInsteadOfReadingEveryPick()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);InstallModel(f.Session,f.Root,2);
        var movies=Enumerable.Range(0,20).Select(_=>f.AddMovie()).ToArray();
        foreach(var m in movies)m.DenoiseModel=1;
        f.Session.SetDisposition([0],WarpDisposition.Auto);
        for(int i=0;i<5;i++)Pass(f.Session);
        Assert.Equal(40,f.Session.GetParticleHistogram().Total);
        // Subtracting would read these, which no longer hold the picks counted.
        foreach(var m in movies)File.WriteAllText(m.ParticleStarPath,Picks(1));
        f.Session.RedoDenoising();Pass(f.Session);
        Assert.Equal(0,f.Session.GetParticleHistogram().Total);Assert.Equal(0,f.Session.GetParticleHistogram().Bins.Sum());
        Assert.Empty(Field<Dictionary<int,long>>(f.Session,"_histogramMembers"));
    }
    [Fact]
    public async Task AMovieLeavingTheHistogramIsReadOutsideTheSessionLock()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new WarpSessionFixture();Hold(f.Session);f.AddMovie();var leaving=f.AddMovie();Pass(f.Session);
        leaving.Failed=true;f.Session.SetDisposition([leaving.Index],WarpDisposition.Auto);
        byte[] star=MakeFifo(leaving.ParticleStarPath);
        // As if the list counted had been this one: the pass then reads it to subtract it.
        Field<Dictionary<int,(long,long)>>(f.Session,"_histogramStamps")[leaving.Index]=StampOf(leaving.ParticleStarPath);
        await AssertReadOutsideTheLock(f.Session,leaving.ParticleStarPath,star,()=>Pass(f.Session));
        // Feeding the list rewrites it, so the pass may have started over instead; either way the next one is exact.
        Pass(f.Session);Assert.Equal(2,f.Session.GetParticleHistogram().Total);
    }
    [Fact]
    public async Task PicksWithinBoundsAreReadOutsideTheSessionLock()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new WarpSessionFixture();Hold(f.Session);var m=f.AddMovie();byte[] star=MakeFifo(m.ParticleStarPath);int? count=null;
        await AssertReadOutsideTheLock(f.Session,m.ParticleStarPath,star,()=>count=f.Session.CountPicksWithin(m.Index,new()));
        Assert.Equal(2,count);
    }
    [Fact]
    public void PicksThatCannotBeParsedCountAsNone()
    {
        using var f=new WarpSessionFixture();var m=f.AddMovie();
        File.WriteAllText(m.ParticleStarPath,"data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateX #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n10 20 0.5 1\n");
        Assert.Null(f.Session.CountPicksWithin(m.Index,new()));
    }
    [Fact]
    public void AMovieLeavingAfterItWasPickedAnewStartsTheHistogramOver()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);f.AddMovie();var b=f.AddMovie();f.AddMovie();Pass(f.Session);
        Assert.Equal(6,f.Session.GetParticleHistogram().Total);
        // Saved while b still counts; the load queues it to be subtracted.
        b.Failed=true;f.Session.SetDisposition([b.Index],WarpDisposition.Auto);f.Manager.Remove(f.Identity);
        var restored=f.Manager.GetOrCreate(f.Identity);Hold(restored);
        Assert.Single(Field<System.Collections.IList>(restored,"_histogramDepartures"));
        // Retried and picked anew before the subtraction: three picks elsewhere in the histogram.
        File.WriteAllText(b.ParticleStarPath,Picks(3));
        var row=Field<List<WarpMovie>>(restored,"_movies")[b.Index];row.Failed=false;row.PickingRevision=2;restored.SetDisposition([b.Index],WarpDisposition.Auto);
        Pass(restored);Pass(restored);
        Assert.Equal(7,restored.GetParticleHistogram().Total);
    }
    [Fact]
    public void AMovieWhosePicksWereRewrittenBeforeItsSubtractionStartsTheHistogramOver()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);f.AddMovie();var b=f.AddMovie();f.AddMovie();Pass(f.Session);
        b.Failed=true;f.Session.SetDisposition([b.Index],WarpDisposition.Auto);f.Manager.Remove(f.Identity);
        // A worker of the previous run rewrote the list; its new revision was never collected.
        File.WriteAllText(b.ParticleStarPath,Picks(3));File.SetLastWriteTimeUtc(b.ParticleStarPath,DateTime.UtcNow.AddMinutes(-5));
        var restored=f.Manager.GetOrCreate(f.Identity);Hold(restored);
        Pass(restored);Pass(restored);
        Assert.Equal(4,restored.GetParticleHistogram().Total);Assert.Equal(4,restored.GetParticleHistogram().Bins.Sum());
    }
    [Fact]
    public void UnreadablePicksAreTriedAgainLater()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);f.AddMovie();var b=f.AddMovie();
        string text=File.ReadAllText(b.ParticleStarPath);File.Delete(b.ParticleStarPath);
        Pass(f.Session);Assert.Equal(2,f.Session.GetParticleHistogram().Total);
        File.WriteAllText(b.ParticleStarPath,text);
        Pass(f.Session);Assert.Equal(2,f.Session.GetParticleHistogram().Total);
        // Once the wait is over (as if it failed eleven minutes ago), it is read again.
        Field<Dictionary<int,(long,long)>>(f.Session,"_histogramUnreadable")[b.Index]=(1,Environment.TickCount64-(long)TimeSpan.FromMinutes(11).TotalMilliseconds);
        Pass(f.Session);Assert.Equal(4,f.Session.GetParticleHistogram().Total);
    }
    [Fact]
    public async Task EditsAfterALoadAreSavedEvenWhenTheShareClockRunsAhead()
    {
        using var f=new WarpSessionFixture();f.AddMovie();f.Manager.Remove(f.Identity);
        string path=Path.Combine(f.Root,"warp-mini.json");var ahead=DateTime.UtcNow.AddHours(1);File.SetLastWriteTimeUtc(path,ahead);
        var restored=f.Manager.GetOrCreate(f.Identity);restored.SetDisposition([0],WarpDisposition.Keep);
        // The checkpoint loop saves it on its next round (every 5 s).
        for(int i=0;i<150&&File.GetLastWriteTimeUtc(path)==ahead;i++)await Task.Delay(100);
        Assert.NotEqual(ahead,File.GetLastWriteTimeUtc(path));
        Assert.Equal((int)WarpDisposition.Keep,(int)JsonNode.Parse(File.ReadAllText(path))!["Movies"]![0]!["Disposition"]!);
    }
    [Fact]
    public void ACheckpointIsDueOnlyOnceItsIntervalHasPassed()
    {
        using var f=new WarpSessionFixture();Hold(f.Session);f.AddMovie();
        var state=Field<SessionStateFile>(f.Session,"_stateFile");
        SetField(state,"_interval",TimeSpan.FromMinutes(1));SetField(state,"_lastSave",(long?)Environment.TickCount64);
        state.MarkChanged();Assert.False(state.Due);
        SetField(state,"_lastSave",(long?)(Environment.TickCount64-61_000));state.MarkChanged();Assert.True(state.Due);
        SetField(state,"_dirty",false);Assert.False(state.Due);
    }
    [Fact]
    public async Task AHistogramRebuiltWhileStoppedRendersAtMostOnceASecond()
    {
        using var f=new WarpSessionFixture();f.AddMovies(2000);
        var published=new List<long>();f.Session.Changed+=()=>{lock(published)published.Add(Environment.TickCount64);};
        for(int i=0;i<600&&f.Session.GetParticleHistogram().Total<4000;i++)await Task.Delay(100);
        Assert.Equal(4000,f.Session.GetParticleHistogram().Total);await Task.Delay(300);
        lock(published)
        {
            Assert.NotEmpty(published);
            // Eight passes of up to 256 movies; one render per second of rebuilding, and the last.
            double seconds=(published[^1]-published[0])/1000.0;
            Assert.InRange(published.Count,1,2+(int)seconds);
        }
    }
    [Fact]
    public async Task AMovieDiscoveredBeforeACheckpointIsCounted()
    {
        using var f=new WarpSessionFixture();f.AddMovie();
        void Discover(){lock(Field<object>(f.Session,"_sync")){var movies=Field<List<WarpMovie>>(f.Session,"_movies");int i=movies.Count;
            movies.Add(new WarpMovie{Index=i,Id=i.ToString(),Name=i.ToString(),InputPath=Path.Combine(f.Root,$"{i}.eer")});Field<HashSet<int>>(f.Session,"_changedRows").Add(i);}}
        // The checkpoint loop saves between discovery and the coordinator's refresh, which then finds no changed rows.
        Discover();Field<SessionStateFile>(f.Session,"_stateFile").MarkChanged();await (Task)Invoke(f.Session,"SaveAsync")!;
        Assert.Equal(1,f.Session.Pending);Assert.Equal(1,f.Session.Summary.StatusCounts[0]);
        // So does a view's publish.
        Discover();Invoke(f.Session,"Publish");
        Assert.Equal(2,f.Session.Pending);Assert.Equal(2,f.Session.Summary.StatusCounts[0]);
    }
    [Fact]
    public void TheRefreshCountsWhatAnExportWouldTake()
    {
        using var f=new WarpSessionFixture();var movies=Enumerable.Range(0,4).Select(_=>f.AddMovie()).ToArray();
        for(int i=0;i<4;i++){movies[i].Ctf=3;movies[i].Motion=1;movies[i].CtfSignal=12;movies[i].Particles=10+i;}
        movies[1].Completed["extract"]^=1;movies[2].Disposition=WarpDisposition.Exclude;f.Session.SetDisposition([3],WarpDisposition.Keep);
        Assert.Equal(f.Session.ExportCounts(false),f.Session.Counts.MicrographExport);Assert.Equal(f.Session.ExportCounts(true),f.Session.Counts.ParticleExport);
        Assert.Equal((3,34L),f.Session.ExportCounts(false));Assert.Equal((2,23L),f.Session.ExportCounts(true));
    }
    [Fact]
    public void MoviesWithoutACtfEstimateDoNotWidenTheirNeighboursAstigmatism()
    {
        using var f=new WarpSessionFixture();var movies=Enumerable.Range(0,30).Select(_=>f.AddMovie()).ToArray();
        foreach(var m in movies){m.Ctf=3;m.Astigmatism=.1+.01*(m.Index%3);m.AstigmatismAngle=0;}
        var outlier=movies[15];outlier.Astigmatism=.3;f.Session.SetDisposition([0],WarpDisposition.Auto);
        double sigma=f.Session.AstigmatismSigma(outlier);Assert.True(sigma>3);
        // Spectra without Thon rings give astigmatism at random.
        var blind=Enumerable.Range(0,30).Select(_=>f.AddMovie()).ToArray();
        foreach(var m in blind){m.Ctf=double.NaN;m.Astigmatism=m.Index%2==0?2:.01;m.AstigmatismAngle=m.Index*37;}
        f.Session.SetDisposition([0],WarpDisposition.Auto);
        Assert.Equal(sigma,f.Session.AstigmatismSigma(outlier));Assert.True(double.IsNaN(f.Session.AstigmatismSigma(blind[0])));
    }
    [Fact]
    public void LargeCheckpointsAreWrittenLessOften()
    {
        static TimeSpan Of(long bytes,double seconds)=>SessionStateFile.SaveInterval(bytes,TimeSpan.FromSeconds(seconds));
        Assert.Equal(TimeSpan.FromSeconds(5),Of(100_000,.01));
        Assert.Equal(TimeSpan.FromSeconds(10),Of(20_000_000,.2));
        Assert.Equal(TimeSpan.FromSeconds(30),Of(1_000_000,3));
        Assert.Equal(TimeSpan.FromMinutes(1),Of(125_000_000,1));
    }
    [Fact]
    public void CountsNeverShowARefreshHalfDone()
    {
        using var f=new WarpSessionFixture();var spy=new Spy();var keys=Field<Dictionary<string,ulong>>(f.Session,"_stageKeys");
        for(int i=0;i<3;i++){var m=f.AddMovie();m.Ctf=3;m.Motion=1;m.CtfSignal=12;m.Particles=2;m.Completed=new(keys,spy);}
        f.Session.SetDisposition([0],WarpDisposition.Auto);
        var stable=(f.Session.Complete,f.Session.Accepted,f.Session.Failed,f.Session.ParticleCount,f.Session.StageCounts[1]);
        Assert.Equal((3,3,0,6L,3),stable);
        var seen=new List<(int,int,int,long,int)>();
        // Read from inside the refresh, as a render on another thread could.
        spy.Hashed=()=>seen.Add((f.Session.Complete,f.Session.Accepted,f.Session.Failed,f.Session.ParticleCount,f.Session.StageCounts[1]));
        f.Session.SetDisposition([0],WarpDisposition.Auto);spy.Hashed=null;
        Assert.NotEmpty(seen);Assert.All(seen,s=>Assert.Equal(stable,s));
    }
    [Fact]
    public void SummaryReportsTheLatestRefreshWithoutVisitingTheMovies()
    {
        using var f=new WarpSessionFixture();f.Session.Apply(f.Session.Settings with{TrainCount=2});
        var keys=Field<Dictionary<string,ulong>>(f.Session,"_stageKeys");
        for(int i=0;i<3;i++){var m=f.AddMovie();m.Done=WarpStage.Motion|WarpStage.Ctf;m.Completed=keys.Where(k=>k.Key is "motion" or "average" or "junk" or "ctf").ToDictionary();}
        f.Session.SetDisposition([0],WarpDisposition.Auto);
        Assert.Equal(0,f.Session.Summary.TrainingMoviesReady);
        // A copy the session published; only a refresh of the session itself changes the counts.
        f.Session.Movies[0].TrainingPairReady=true;
        Assert.Equal(0,f.Session.Summary.TrainingMoviesReady);
        Field<List<WarpMovie>>(f.Session,"_movies")[0].TrainingPairReady=true;f.Session.SetDisposition([0],WarpDisposition.Auto);
        Assert.Equal(1,f.Session.Summary.TrainingMoviesReady);Assert.Equal(1,f.Session.TrainingMoviesReady);
    }
    [Fact]
    public void AMovieAwaitingItsParticleCountIsPartialNotFiltered()
    {
        using var f=new WarpSessionFixture();var m=f.AddMovie();m.Ctf=3;m.Motion=1;m.CtfSignal=12;m.Done=WarpStage.Motion|WarpStage.Ctf|WarpStage.Enhance;
        f.Session.FilterMetric("particles-min",10);
        Assert.Equal("Partial",f.Session.Status(m));
        // Not accepted, and so not exported, until its count is known.
        Assert.False(f.Session.Passes(m));
        m.Done=WarpStage.All;m.Particles=5;Assert.Equal("Filtered",f.Session.Status(m));
        m.Particles=20;Assert.Equal("Ready",f.Session.Status(m));Assert.True(f.Session.Passes(m));
        // Other filters still judge it before its extraction.
        m.Done=WarpStage.Motion|WarpStage.Ctf;m.Ctf=8;Assert.Equal("Filtered",f.Session.Status(m));
    }
    [Fact]
    public void FailedMoviesWithOutdatedStagesCountAsFailedOnly()
    {
        using var f=new WarpSessionFixture();var failed=f.AddMovie();
        failed.Failed=true;failed.Error="Picking failed";failed.Completed["pick"]^=1;
        f.Session.SetDisposition([0],WarpDisposition.Auto);
        Assert.Equal("Failed",f.Session.Status(failed));
        var summary=f.Session.Summary;
        Assert.Equal((1,0,0),(summary.Failed,summary.Outdated,summary.Pending));
        Assert.Equal("caught up",SessionText.Queue(true,summary.Pending,summary.Outdated));
    }
    [Fact]
    public void ParticlesOfOutdatedExtractionsAreNotCounted()
    {
        using var f=new WarpSessionFixture();var m=f.AddMovie();m.Ctf=3;m.Motion=1;m.CtfSignal=12;m.Particles=6;
        f.Session.SetDisposition([0],WarpDisposition.Auto);Assert.Equal(6,f.Session.ParticleCount);
        // Without picking, the movie is processed with the extraction it had, now outdated.
        f.Session.Apply(f.Session.Settings with{PickingEnabled=false,Diameter=150});
        Assert.True(f.Session.Movies[0].Stale.HasFlag(WarpStage.Extract));
        Assert.Equal((1,1),(f.Session.Complete,f.Session.Accepted));
        Assert.Equal(0,f.Session.ParticleCount);Assert.Equal(f.Session.ExportCounts(true).Particles,f.Session.ParticleCount);
    }

    [DllImport("libc",SetLastError=true)] private static extern int open(string path,int flags);
    [DllImport("libc")] private static extern int close(int fd);
    private static void Pass(WarpSession session)=>Invoke(session,"UpdateHistogramBatch");
    private static string Picks(int count)=>WarpSessionFixture.Header+string.Concat(Enumerable.Range(0,count).Select(i=>$"{10+i} 20 0.05 0.1\n"));
    private static (long,long) StampOf(string path){var info=new FileInfo(path);return (info.Length,info.LastWriteTimeUtc.Ticks);}
    /// <summary>Replaces the list with a FIFO, whose reads block until something writes; returns the list's bytes.</summary>
    private static byte[] MakeFifo(string path){byte[] star=File.ReadAllBytes(path);File.Delete(path);Assert.Equal(0,mkfifo(path,0x1B6));return star;}
    /// <summary>Runs <paramref name="read"/>, which reads the FIFO, and checks the session's lock is free while the read blocks.</summary>
    private static async Task AssertReadOutsideTheLock(WarpSession session,string fifo,byte[] star,Action read)
    {
        var reading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new ManualResetEventSlim();
        // Threads of their own: blocked opens must not wait for the thread pool of a busy test run.
        Task Thread(Action action)=>Task.Factory.StartNew(action,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        // An open for writing waits for the reader to open the list, which proves it is reading it.
        var writer=Thread(()=>{using var w=new FileStream(fifo,FileMode.Open,FileAccess.Write);reading.SetResult();resume.Wait(TimeSpan.FromSeconds(20));w.Write(star);});
        var pass=Thread(read);Task feeder=Task.CompletedTask;
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var summary=Thread(()=>_=session.Summary);
            Assert.True(await Task.WhenAny(summary,Task.Delay(2000))==summary,"The session lock was held while reading picks.");
        }
        finally
        {
            resume.Set();
            // Reading a STAR opens it more than once; an open for writing can also meet a read already ending, so it repeats.
            feeder=Thread(()=>{while(!pass.IsCompleted)try{using var w=new FileStream(fifo,FileMode.Open,FileAccess.Write);w.Write(star);}catch(IOException){}});
            await pass.WaitAsync(TimeSpan.FromSeconds(10));await writer.WaitAsync(TimeSpan.FromSeconds(10));
            // A reader that does not wait lets a feeder go that waits for one.
            for(int i=0;i<500&&!feeder.IsCompleted;i++){int fd=open(fifo,OperatingSystem.IsMacOS()?4:0x800);if(fd>=0)close(fd);await Task.Delay(10);}
            await feeder.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
    /// <summary>As while processing runs: the checkpoint loop then leaves the histogram to the test's own passes.</summary>
    private static void Hold(WarpSession session)=>SetField(session,"<Running>k__BackingField",true);
    private sealed class Spy:IEqualityComparer<string>
    {
        public Action? Hashed;
        public bool Equals(string? x,string? y)=>string.Equals(x,y,StringComparison.Ordinal);
        public int GetHashCode(string value){Hashed?.Invoke();return StringComparer.Ordinal.GetHashCode(value);}
    }
    private static void InstallModel(WarpSession session,string root,int version)
    {
        string model=Path.Combine(root,$"model-{version}.pt");File.WriteAllText(model,"model "+version);
        var models=Field<ModelVersions>(session,"_models");models.CurrentFile=model;models.Version=version;
        Invoke(session,"RecomputeStageKeys");
        SetField(session,"_modelPreparationKey",typeof(WarpSession).GetProperty("ModelKey",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(session)!);
        Invoke(session,"RefreshStates");Invoke(session,"Publish");
    }
}
