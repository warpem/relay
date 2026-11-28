using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Refund.Services.Warp;
using Warp.Workers.Queue;
using Warp.Workers;
using Warp;

namespace Refund.Tests.Warp;

/// <summary>Training, denoiser and dispatch: training halves, the training schedule, the task window and the heartbeat.</summary>
public sealed partial class SessionServiceTests
{
    /// <summary>Whether the movie's pending task exports training halves; null when it has no averaging task.</summary>
    private static bool? HalvesOf(Fixture f,WarpMovie movie)=>f.PendingTasks()
        .Select(t=>t.Main.FirstOrDefault(c=>c.Name==WorkerCommandNames.MovieExportMovie&&(string)c.Content[0]==movie.ProcessingPath))
        .Where(c=>c!=null).Select(c=>(bool?)((ProcessingOptionsMovieExport)c!.Content[1]).DoDenoise).SingleOrDefault();
    /// <summary>What CollectCompletions records for a task that finished these stages.</summary>
    private static void Finish(WarpSession session,WarpMovie movie,params string[] stages)
    {
        var keys=Field<Dictionary<string,ulong>>(session,"_stageKeys");var inflight=Field<IDictionary>(session,"_inflight");
        foreach(string stage in stages)movie.Completed[stage]=keys[stage];
        foreach(object id in inflight.Keys.Cast<object>().ToArray())
            if(Equals(inflight[id]!.GetType().GetProperty("MovieIndex")!.GetValue(inflight[id]),movie.Index))inflight.Remove(id);
        movie.ActiveStage="";if(stages.Length>0)movie.ResultRevision++;
    }
    private static void SetWorkers(WarpSession session,int processes)=>
        typeof(WarpSession).GetProperty("WorkerProcesses",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(session,(Func<int>)(()=>processes));

    [Fact]
    public void TurningDenoisingOnAfterAveragingExportsTrainingHalvesAgain()
    {
        // Averages made without denoising have no halves, and turning it on redoes no average: those movies export them again.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false,TrainCount=3});
        var rows=new List<WarpMovie>();
        for(int i=0;i<5;i++){var m=f.AddMovie();m.ProcessingPath=Path.Combine(f.Root,$"processing-{i}.eer");m.AveragePath=Path.Combine(f.Root,$"average-{i}.mrc");rows.Add(m);}
        f.Session.Apply(f.Session.Settings with{Denoise=true});
        f.Dispatch();
        // The latest ones, as the sample takes them; the average keeps its key, and its preview leaves the junk out again.
        Assert.Equal([null,null,true,true,true],rows.Select(m=>HalvesOf(f,m)));
        var task=Assert.Single(f.PendingTasks(),t=>t.Main.Any(c=>c.Name==WorkerCommandNames.MovieExportMovie&&(string)c.Content[0]==rows[4].ProcessingPath));
        Assert.True(task.Priority);
        Assert.Contains(task.Main,c=>c.Name==WorkerCommandNames.MicrographCreatePreview&&(string)c.Content[0]==rows[4].AveragePath&&(string)c.Content[3]!="");
        Assert.Equal(WarpStage.None,rows[4].Stale&(WarpStage.Motion|WarpStage.Ctf));
        // Once they have them, the first model trains.
        foreach(var m in rows.Skip(2)){Finish(f.Session,m,"average");m.TrainingPairReady=true;}
        f.ClearPending();f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
    }
    [Fact]
    public void AveragingAgainBeforeTheFirstModelKeepsTheTrainingSample()
    {
        // Halves of averages being made again count for nothing: the old sample exports them again, rather than losing them.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=3});
        var rows=new List<WarpMovie>();
        for(int i=0;i<5;i++)
        {
            var m=f.AddMovie();m.ProcessingPath=Path.Combine(f.Root,$"processing-{i}.eer");m.TrainingPairReady=i<3;rows.Add(m);
            var metadata=new Movie(m.ProcessingPath);
            if(i<3)foreach(string half in new[]{metadata.AverageOddPath,metadata.AverageEvenPath}){Directory.CreateDirectory(Path.GetDirectoryName(half)!);File.WriteAllText(half,"half");}
        }
        f.Session.Apply(f.Session.Settings with{TotalDose=f.Session.Settings.TotalDose+10});
        f.Dispatch();
        Assert.Equal([true,true,true,false,false],rows.Select(m=>HalvesOf(f,m)));
        Assert.True(File.Exists(new Movie(rows[1].ProcessingPath).AverageOddPath));
    }
    [Fact]
    public void CurrentHalvesStillCountWhileOnlyTheirCtfIsRedone()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=1});
        var sample=f.AddMovie();sample.TrainingPairReady=true;sample.Completed["ctf"]^=1;sample.ProcessingPath=Path.Combine(f.Root,"sample.eer");
        var next=f.AddMovie();next.Completed.Clear();next.Done=0;next.ProcessingPath=Path.Combine(f.Root,"next.eer");
        f.Dispatch();
        Assert.False(HalvesOf(f,next));
    }
    [Fact]
    public void MoviesThatGiveNoTrainingHalvesSaySoAndAreNotAskedAgain()
    {
        // A movie with a single frame left after the skips has no halves to split; the session must say why it cannot train.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=2});
        var rows=new List<WarpMovie>();
        for(int i=0;i<2;i++)rows.Add(f.Unprocessed());
        f.Dispatch();
        Assert.All(rows,m=>Assert.True(HalvesOf(f,m)));
        foreach(var m in rows)Finish(f.Session,m,"motion","average","junk","ctf");
        f.ClearPending();f.Dispatch();
        Assert.Empty(f.PendingTasks());
        Assert.Contains("no training halves",f.Session.Problem);Assert.Contains("frames",f.Session.Problem);
    }
    [Fact]
    public void TheTaskWindowGrowsWithThePool()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false});
        for(int i=0;i<300;i++)f.Unprocessed();
        var inflight=Field<IDictionary>(f.Session,"_inflight");
        SetWorkers(f.Session,100);
        for(int i=0;i<10;i++)f.Dispatch();
        Assert.Equal(201,inflight.Count);Assert.Equal(201,f.PendingTasks().Length);
        // A small pool keeps the window it always had.
        SetWorkers(f.Session,8);foreach(var m in Field<List<WarpMovie>>(f.Session,"_movies"))m.ActiveStage="";inflight.Clear();f.ClearPending();
        for(int i=0;i<10;i++)f.Dispatch();
        Assert.Equal(64,inflight.Count);
    }
    [Fact]
    public void ExtractionsWithoutPicksWithinTheBoundsAreBudgetedPerTick()
    {
        // Each reads a pick list and deletes files under the session lock; thousands in one tick would freeze the session.
        using var f=new Fixture();InstallModel(f.Session,f.Root,1);
        for(int i=0;i<300;i++){var m=f.AddMovie();m.Picks=2;m.Particles=2;}
        f.Session.Apply(f.Session.Settings with{ParticleBounds=new(.95,1,0,null)});
        var movies=Field<List<WarpMovie>>(f.Session,"_movies");
        int Extracted()=>movies.Count(m=>m.Completed["extract"]==Field<Dictionary<string,ulong>>(f.Session,"_stageKeys")["extract"]);
        f.Dispatch();
        Assert.InRange(Extracted(),1,64);
        for(int i=0;i<5&&Extracted()<300;i++)f.Dispatch();
        Assert.Equal(300,Extracted());Assert.Empty(f.PendingTasks());Assert.All(movies,m=>Assert.Equal(0,m.Particles));
    }
    [Fact]
    public void AnUnreadablePickListIsLeftToTheWorkerRatherThanStoppingDispatch()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();InstallModel(f.Session,f.Root,1);var movie=f.AddMovie();movie.Picks=2;
        File.Delete(movie.ParticleStarPath);Directory.CreateDirectory(movie.ParticleStarPath);
        f.Session.Apply(f.Session.Settings with{ParticleBounds=new(.95,1,0,null)});
        f.Dispatch();
        Assert.Single(f.PendingTasks()).Main.Single(c=>c.Name==WorkerCommandNames.MovieExportParticlesFromStar);
    }
    [Fact]
    public void DenoisingAgainOutdatesPicksEvenWhenPickingIsOff()
    {
        // The picks came from the micrograph a newer model replaces; picking turned on again must redo them.
        using var f=new Fixture();InstallModel(f.Session,f.Root,2);var movie=f.AddMovie();movie.DenoiseModel=1;movie.ProcessingPath=Path.Combine(f.Root,"0.eer");
        f.Session.Apply(f.Session.Settings with{PickingEnabled=false});f.Session.SetDisposition([0],WarpDisposition.Auto);f.Session.RedoDenoising();
        f.Dispatch();
        var task=Assert.Single(f.PendingTasks());
        Assert.Contains(task.Main,c=>c.Name==WorkerCommandNames.MovieDenoise);Assert.DoesNotContain(task.Main,c=>c.Name==WorkerCommandNames.MicrographPickBlobs);
        Finish(f.Session,movie,"denoise");movie.DenoiseModel=2;
        f.Session.Apply(f.Session.Settings with{PickingEnabled=true});
        Assert.Equal(WarpStage.Pick|WarpStage.Extract,f.Session.Movies[0].Stale);
        f.ClearPending();f.Dispatch();
        var again=Assert.Single(f.PendingTasks());
        Assert.Contains(again.Main,c=>c.Name==WorkerCommandNames.MicrographPickBlobs);Assert.Contains(again.Main,c=>c.Name==WorkerCommandNames.MovieExportParticlesFromStar);
    }
    [Fact]
    public void ATaskThatFailsAfterDenoisingLeavesItsPicksOutdated()
    {
        using var f=new Fixture();InstallModel(f.Session,f.Root,2);var movie=f.AddMovie();movie.DenoiseModel=1;movie.ProcessingPath=Path.Combine(f.Root,"0.eer");
        f.Session.SetDisposition([0],WarpDisposition.Auto);f.Session.RedoDenoising();
        f.Dispatch();
        Assert.Contains(Assert.Single(f.PendingTasks()).Main,c=>c.Name==WorkerCommandNames.MicrographPickBlobs);
        // Picking failed after denoising was recorded with the new model; Retry must not take the old picks for current.
        Finish(f.Session,movie,"denoise");movie.DenoiseModel=2;movie.Failed=true;f.Session.Retry([0]);
        Assert.Equal(WarpStage.Pick|WarpStage.Extract,f.Session.Movies[0].Stale);Assert.Equal("Outdated",f.Session.Status(f.Session.Movies[0]));
    }
    [Fact]
    public async Task AnInterruptedFineTuneIsOwedAtTheNextStart()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=2,FineTune=true,FineTuneEvery=2});InstallModel(f.Session,f.Root,1);
        for(int i=0;i<3;i++){var m=f.AddMovie();m.TrainingPairReady=i<2;m.DenoiseModel=1;}
        SetField(f.Session,"_lastTrainingCount",1);f.SetRunning(true);
        f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
        Assert.Equal(1,Field<int>(f.Session,"_lastTrainingCount"));
        // Stopped before the model came; the next run fine-tunes at once rather than another FineTuneEvery movies later.
        f.SetRunning(false);
        await f.StartAndStop();
        f.SetRunning(true);f.ClearPending();
        f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
    }
    [Fact]
    public async Task ARequestedTrainingCutShortByARestartIsRequestedAgain()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=1});InstallModel(f.Session,f.Root,1);
        var sample=f.AddMovie();sample.TrainingPairReady=true;sample.DenoiseModel=1;f.Session.SetDisposition([0],WarpDisposition.Auto);
        f.SetRunning(true);f.Session.Train();
        f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
        // Relay restarts mid-training: the checkpoint remembers the request.
        f.SetRunning(false);f.Session.SetDisposition([0],WarpDisposition.Auto);
        f.Manager.Remove(f.Identity);var restored=f.Manager.GetOrCreate(f.Identity);
        await f.StartAndStop(restored);
        SetField(restored,"<Running>k__BackingField",true);f.ClearPending();
        f.Dispatch(restored);
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
    }
    [Fact]
    public async Task ATrainingThatFinishedWhileRelayWasAwayIsTakenUp()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=1});
        var sample=f.AddMovie();sample.TrainingPairReady=true;f.Session.SetDisposition([0],WarpDisposition.Auto);
        var layout=f.Layout;
        f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
        string output=Field<string>(f.Session,"_trainingOutput");
        f.Manager.Remove(f.Identity);
        // The worker saved the model and removed its progress file; Start then drops the queue with its done record.
        File.WriteAllText(output,"model");Directory.Delete(f.Identity.QueueDirectory,true);
        var restored=f.Manager.GetOrCreate(f.Identity);
        await f.StartAndStop(restored);
        Assert.True(restored.HasModel);Assert.Equal(1,restored.Model);Assert.Equal(output,Field<string>(restored,"_modelPath"));
        layout.EnsureDirectories();SetField(restored,"<Running>k__BackingField",true);
        f.Dispatch(restored);
        Assert.DoesNotContain(f.PendingTasks(),t=>t.Stage=="train");
    }
    /// <summary>A fine-tune dispatched and poisoned: the session holds three prepared movies and last trained at one.</summary>
    private static void FailedFineTune(Fixture f)
    {
        f.Session.Apply(f.Session.Settings with{TrainCount=2,FineTune=true,FineTuneEvery=2});InstallModel(f.Session,f.Root,1);
        for(int i=0;i<3;i++){var m=f.AddMovie();m.TrainingPairReady=i<2;m.DenoiseModel=1;}
        SetField(f.Session,"_lastTrainingCount",1);f.SetRunning(true);
        f.Dispatch();
        var train=Assert.Single(f.PendingTasks());f.ClearPending();
        f.Finished(train.TaskId,"CUDA out of memory");
        f.Collect();
        Assert.Contains("Denoiser training failed",f.Session.Problem);
    }
    [Fact]
    public async Task AFailedFineTuneIsOwedAtTheNextStart()
    {
        using var f=new Fixture();FailedFineTune(f);
        Assert.Equal(1,Field<int>(f.Session,"_lastTrainingCount"));
        f.SetRunning(false);
        await f.StartAndStop();f.SetRunning(true);
        f.Dispatch();
        Assert.Equal("train",Assert.Single(f.PendingTasks()).Stage);
    }
    [Fact]
    public void ATrainingFailureIsReportedUntilTrainingAgain()
    {
        using var f=new Fixture();FailedFineTune(f);
        f.Session.Train();Assert.Equal("",f.Session.Problem);
        f.Dispatch();
        var retry=Assert.Single(f.PendingTasks());
        File.WriteAllText(Field<string>(f.Session,"_trainingOutput"),"model");f.Finished(retry.TaskId);
        f.Collect();
        Assert.Equal(2,f.Session.Model);Assert.Equal("",f.Session.Problem);Assert.Equal(3,Field<int>(f.Session,"_lastTrainingCount"));
    }
    [Fact]
    public void AWaitingTaskThatCannotBeTakenBackDoesNotFailATrainedModel()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=1});
        var movie=f.AddMovie();movie.Completed.Clear();movie.Done=0;movie.ProcessingPath=Path.Combine(f.Root,"0.eer");
        var layout=f.Layout;
        f.Dispatch();
        var waiting=Assert.Single(f.PendingTasks());
        string model=Path.Combine(f.Root,"trained.pt");File.WriteAllText(model,"model");
        var inflight=Field<IDictionary>(f.Session,"_inflight");
        inflight["train-task"]=Activator.CreateInstance(inflight.GetType().GetGenericArguments()[1],-1,"train",ModelKeyOf(f.Session),model,0L,0L,null,0,false)!;
        f.Finished("train-task");
        // Taking the task back fails on the shared filesystem: here pending/ cannot be changed.
        if(OperatingSystem.IsWindows())return;
        File.SetUnixFileMode(layout.Pending,UnixFileMode.UserRead|UnixFileMode.UserExecute);
        try
        {
            // Permissions do not apply to root.
            try{File.WriteAllText(Path.Combine(layout.Pending,"probe"),"");File.Delete(Path.Combine(layout.Pending,"probe"));return;}catch(UnauthorizedAccessException){}
            f.Collect();
        }
        finally{File.SetUnixFileMode(layout.Pending,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);}
        Assert.Equal(1,f.Session.Model);Assert.False(Field<bool>(f.Session,"_trainingFailed"));Assert.DoesNotContain("training failed",f.Session.Problem);
        Assert.True(inflight.Contains(waiting.TaskId));
    }
    [Fact]
    public void MoviesAForgottenModelDenoisedWaitForTheNextOne()
    {
        using var f=new Fixture();InstallModel(f.Session,f.Root,2);var movie=f.AddMovie();movie.DenoiseModel=2;
        f.Session.Apply(f.Session.Settings with{EraseObjects=false});
        Assert.False(f.Session.HasModel);Assert.Equal(1,f.Session.AwaitingDenoiser);
    }
    [Fact]
    public async Task TheManagerHeartbeatKeepsTickingWhileTheMovieFolderHangs()
    {
        // A hung input mount blocks discovery; workers that stop hearing the manager quit after 2 minutes.
        using var f=new Fixture();using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        SetField(f.Session,"_discovery",new Hanging(entered,release));
        using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var run=Task.Run(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,cancel.Token));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var layout=new QueueLayout(f.Identity.QueueDirectory);
            long before=HeartbeatReader.MaxSequence(layout.Heartbeat,"tick-");
            await Task.Delay(3500);
            Assert.InRange(HeartbeatReader.MaxSequence(layout.Heartbeat,"tick-"),before+2,long.MaxValue);
        }
        finally{cancel.Cancel();release.Set();await run;}
    }
    [Fact]
    public async Task AStopBeforeTheHalvesComeBackAsksForThemAgain()
    {
        // Users stop to turn denoising on; stopping again before the averages come back must not count them as giving none.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false,TrainCount=1});
        var movie=f.AddMovie();movie.ProcessingPath=Path.Combine(f.Root,"0.eer");
        f.Session.Apply(f.Session.Settings with{Denoise=true});
        using(var cancel=new CancellationTokenSource())
        {
            var run=Task.Run(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,cancel.Token));
            for(var deadline=DateTime.UtcNow.AddSeconds(30);HalvesOf(f,movie)!=true;await Task.Delay(100))Assert.True(DateTime.UtcNow<deadline);
            cancel.Cancel();await run;
        }
        f.ClearPending();f.Dispatch();
        Assert.True(HalvesOf(f,movie));Assert.Equal("",f.Session.Problem);
    }
    [Fact]
    public void ARefilledAverageWhosePreviewFailsIsAskedForItsHalvesAgain()
    {
        // The junk-aware preview finishes the average: a task failing there records nothing, rather than every stage.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false,TrainCount=1});
        var movie=f.AddMovie();movie.ProcessingPath=Path.Combine(f.Root,"0.eer");
        movie.MetadataPath=Path.Combine(f.Root,"0.xml");movie.AveragePath=Path.Combine(f.Root,"0.mrc");File.WriteAllText(movie.MetadataPath,"");File.WriteAllText(movie.AveragePath,"");
        f.Session.Apply(f.Session.Settings with{Denoise=true});
        f.Dispatch();
        var task=Assert.Single(f.PendingTasks());
        int preview=Array.FindIndex(task.Main,c=>c.Name==WorkerCommandNames.MicrographCreatePreview&&c.Content.Length>3&&(string)c.Content[3] is {Length:>0});
        f.ClearPending();
        f.Finished(task.TaskId,"preview failed",preview);
        f.Collect();
        Assert.True(movie.Failed);Assert.Equal(0,movie.ResultRevision);
        f.Session.Retry([0]);f.Dispatch();
        Assert.True(HalvesOf(f,movie));
    }
    [Fact]
    public void OneMovieWithoutHalvesSaysNothingWhileOthersAreStillExportingThem()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=2});
        var rows=new List<WarpMovie>();
        for(int i=0;i<3;i++)rows.Add(f.Unprocessed());
        f.Dispatch();
        Assert.Equal([true,true,false],rows.Select(m=>HalvesOf(f,m)));
        Finish(f.Session,rows[0],"motion","average","junk","ctf");
        f.ClearPending();f.Dispatch();
        Assert.Equal("",f.Session.Problem);
        // Movie 2 is asked for its halves once movie 1 has its own; it gives none either, and now training is stuck.
        Finish(f.Session,rows[1],"motion","average","junk","ctf");rows[1].TrainingPairReady=true;Finish(f.Session,rows[2],"motion","average","junk","ctf");
        f.ClearPending();f.Dispatch();
        Assert.True(HalvesOf(f,rows[2]));Assert.Equal("",f.Session.Problem);
        Finish(f.Session,rows[2],"average");f.ClearPending();f.Dispatch();
        Assert.StartsWith("2 movies gave no training halves",f.Session.Problem);
    }
    [Fact]
    public void AnUnreadableMovieFolderIsShownBeforeMissingHalves()
    {
        using var f=new Fixture();
        SetField(f.Session,"_halvesProblem","1 movie gave no training halves");SetField(f.Session,"_discoveryProblem","Can't read the movie folder: gone");
        Assert.Equal("Can't read the movie folder: gone",f.Session.Problem);
    }
    private static void MakePipe(string path)
    {
        using var p=Process.Start(new ProcessStartInfo("mkfifo",[path]){UseShellExecute=false})!;p.WaitForExit();Assert.Equal(0,p.ExitCode);
    }
    /// <summary>Opens the pipe's other end: the heartbeat blocked reading it as a failed task reads nothing, and its Tick throws.</summary>
    private static void ReleasePipe(string path)=>Assert.True(Task.Run(()=>{using var writer=new FileStream(path,FileMode.Open,FileAccess.Write);}).Wait(TimeSpan.FromSeconds(10)));
    /// <summary>A heartbeat ticks every second; none for 2.5 s means its Tick hangs.</summary>
    private static async Task WaitUntilTheHeartbeatHangs(QueueLayout layout)
    {
        for(var deadline=DateTime.UtcNow.AddSeconds(30);DateTime.UtcNow<deadline;)
        {
            long before=HeartbeatReader.MaxSequence(layout.Heartbeat,"tick-");await Task.Delay(2500);
            if(before>0&&HeartbeatReader.MaxSequence(layout.Heartbeat,"tick-")==before)return;
        }
        Assert.Fail("The manager heartbeat never hung.");
    }
    [Fact]
    public async Task AQueueCallThatFailsWhileProcessingStopsIsNoFailure()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();var layout=f.Layout;
        string pipe=Path.Combine(layout.Failed,"hung.json");MakePipe(pipe);bool released=false;
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        SetField(f.Session,"_discovery",new Hanging(entered,release));
        using var cancel=new CancellationTokenSource();
        var run=Task.Run(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,cancel.Token));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));await WaitUntilTheHeartbeatHangs(layout);
            // Stop, then the heartbeat's queue call fails before the coordinator notices the stop.
            cancel.Cancel();ReleasePipe(pipe);released=true;await Task.Delay(1000);release.Set();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("",f.Session.Problem);
        }
        finally{cancel.Cancel();release.Set();if(!released)ReleasePipe(pipe);try{await run.WaitAsync(TimeSpan.FromSeconds(30));}catch{}}
    }
    [Fact]
    public async Task AHeartbeatHungInTheQueueDoesNotHoldUpTheStop()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();var layout=f.Layout;
        string pipe=Path.Combine(layout.Failed,"hung.json");MakePipe(pipe);
        using var cancel=new CancellationTokenSource();
        var run=Task.Run(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,cancel.Token));
        try
        {
            await WaitUntilTheHeartbeatHangs(layout);
            cancel.Cancel();await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(f.Session.Running);
            // The queue lock is free: processing starts again while the old heartbeat is still stuck.
            await f.StartAndStop();Assert.Equal("",f.Session.Problem);
        }
        finally{cancel.Cancel();ReleasePipe(pipe);try{await run.WaitAsync(TimeSpan.FromSeconds(30));}catch{}}
    }
    private sealed class Hanging(ManualResetEventSlim entered,ManualResetEventSlim release):IEnumerator<string>
    {
        public string Current=>"";object IEnumerator.Current=>Current;
        public bool MoveNext(){entered.Set();release.Wait();return false;}
        public void Reset(){}
        public void Dispose(){}
    }
    [Fact]
    public void TurningPickingOnSaysWhatItPicksAndOffClearsPickingFailures()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{PickingEnabled=false});
        var picked=f.AddMovie();var unpicked=f.AddMovie();unpicked.Completed.Remove("pick");unpicked.Completed.Remove("extract");
        f.Session.SetDisposition([0,1],WarpDisposition.Auto);
        Assert.Equal("Pick and extract 1 micrograph.",f.Session.GetSettingsImpact(f.Session.Settings with{PickingEnabled=true}));
        // Settings picking alone uses redo nothing while picking is off.
        Assert.DoesNotContain("picking",f.Session.GetSettingsImpact(f.Session.Settings with{Diameter=f.Session.Settings.Diameter+10}));
        f.Session.Apply(f.Session.Settings with{PickingEnabled=true});
        unpicked.Failed=true;unpicked.Error="picking failed";f.Session.SetDisposition([1],WarpDisposition.Auto);
        f.Session.Apply(f.Session.Settings with{PickingEnabled=false});
        Assert.False(f.Session.Movies[1].Failed);Assert.NotEqual("Failed",f.Session.Status(f.Session.Movies[1]));
    }
    [Fact]
    public void ChangingTheStartingModelSaysSoWhenTheModelFileIsMissing()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{PretrainedDenoiser=false});InstallModel(f.Session,f.Root,1);
        var movie=f.AddMovie();movie.DenoiseModel=1;
        SetField(f.Session,"_modelPath","");Assert.False(f.Session.HasModel); // As a checkpoint loads when the model file is gone.
        var next=f.Session.Settings with{PretrainedDenoiser=true};
        Assert.Contains("denoiser",f.Session.GetSettingsImpact(next));
        f.Session.Apply(next);
        Assert.Equal(WarpStage.Enhance|WarpStage.Pick|WarpStage.Extract,movie.Stale);
    }
}
