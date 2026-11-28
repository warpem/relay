using System.Collections;
using Refund.Services.Warp;
using Warp.Workers.Queue;
using Warp.Workers;

namespace Refund.Tests.Warp;

/// <summary>The session's tasks in the queue: time limits, logs, a stop, and writes that fail.</summary>
public sealed partial class SessionServiceTests
{
    /// <summary>A session whose first training is issued: one movie with current halves, nothing else to do.</summary>
    private static TaskItem FirstTraining(Fixture f)
    {
        f.Session.Apply(f.Session.Settings with{TrainCount=1});var movie=f.AddMovie();movie.TrainingPairReady=true;
        f.Dispatch();return Assert.Single(f.PendingTasks(),t=>t.Stage=="train");
    }

    [Fact]
    public void EveryIssuedTaskHasATimeLimit()
    {
        // Without one, a worker stuck in a hung GPU call or mount holds its task, and its movie, until the next start.
        using var f=new Fixture();var training=FirstTraining(f);
        Assert.Equal(WarpSession.TrainingTaskSeconds(1,f.Session.Settings.TrainingEpochs),training.MaxRuntimeSeconds);
        Assert.InRange(training.MaxRuntimeSeconds,4*3600,int.MaxValue);
        InstallModel(f.Session,f.Root,1);SetField(f.Session,"<Training>k__BackingField",false);f.ClearPending();f.Unprocessed();
        f.Dispatch();
        var task=Assert.Single(f.PendingTasks());
        Assert.Equal(WarpSession.MovieTaskSeconds(7),task.MaxRuntimeSeconds);
    }
    [Fact]
    public void ATrainingThatLeavesAnEmptyModelFails()
    {
        using var f=new Fixture();var training=FirstTraining(f);
        File.WriteAllText(Field<string>(f.Session,"_trainingOutput"),"");f.Finished(training.TaskId);
        f.Collect();
        Assert.False(f.Session.HasModel);Assert.Contains("empty model",f.Session.Problem);
    }
    [Fact]
    public async Task AFinishedTasksLogIsPrunedAndAFailedOnesKept()
    {
        using var f=new Fixture();var training=FirstTraining(f);string logs=Path.Combine(f.Root,"logs");Directory.CreateDirectory(logs);
        string Log(TaskItem task){string path=Path.Combine(logs,task.TaskId+".log");File.WriteAllText(path,"log");return path;}
        string trainingLog=Log(training);
        File.WriteAllText(Field<string>(f.Session,"_trainingOutput"),"model");f.Finished(training.TaskId);
        f.Collect();Assert.True(f.Session.HasModel);
        f.ClearPending();f.Unprocessed();f.Dispatch();
        var task=Assert.Single(f.PendingTasks());string movieLog=Log(task);
        f.Finished(task.TaskId,"GPU worker failed");
        f.Collect();
        Invoke(f.Session,"Save");await (Task)Invoke(f.Session,"SaveAsync")!;
        Assert.False(File.Exists(trainingLog));Assert.True(File.Exists(movieLog));
    }
    [Fact]
    public void ATaskThatCannotBeWrittenIsTakenBackFromItsMovie()
    {
        using var f=new Fixture();InstallModel(f.Session,f.Root,1);var movies=new[]{f.Unprocessed(),f.Unprocessed()};
        var layout=f.Layout;Directory.Delete(layout.Pending);
        var error=Assert.Throws<System.Reflection.TargetInvocationException>(()=>Invoke(f.Session,"Dispatch",new TaskQueue(layout),CancellationToken.None));
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        Assert.Empty(Field<IDictionary>(f.Session,"_inflight"));Assert.All(movies,m=>Assert.Equal("",m.ActiveStage));
        // Written next time.
        Directory.CreateDirectory(layout.Pending);f.Dispatch();
        Assert.Equal(2,f.PendingTasks().Length);Assert.All(movies,m=>Assert.NotEqual("",m.ActiveStage));
    }
    [Fact]
    public async Task AStopTakesBackTheTasksNoWorkerClaimed()
    {
        // They would run with nobody to collect them.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false});f.Unprocessed();
        var layout=new QueueLayout(f.Identity.QueueDirectory);
        using(var cancel=new CancellationTokenSource())
        {
            var run=Task.Run(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,cancel.Token));
            for(var deadline=DateTime.UtcNow.AddSeconds(30);!Directory.Exists(layout.Pending)||PendingTasks(layout).Length==0;await Task.Delay(50))Assert.True(DateTime.UtcNow<deadline);
            cancel.Cancel();await run;
        }
        Assert.Empty(PendingTasks(layout));Assert.Equal("",f.Session.Movies[0].ActiveStage);
    }
    [Fact]
    public void AnUnreadableRecordDoesNotKeepAChangedMovieFromStartingOver()
    {
        using var f=new Fixture();var movie=f.AddMovie();File.WriteAllText(movie.InputPath,"raw");var source=new FileInfo(movie.InputPath);
        movie.SourceLength=source.Length;movie.SourceWriteTicks=source.LastWriteTimeUtc.Ticks;movie.Completed.Clear();movie.Done=0;
        var layout=f.Layout;f.Dispatch();
        string task=(string)Field<IDictionary>(f.Session,"_inflight").Keys.Cast<object>().Single();
        File.AppendAllText(movie.InputPath,"changed");File.WriteAllText(Path.Combine(layout.Poisoned,task+".json"),"{ cut short");
        f.Collect();
        Assert.False(movie.Failed);Assert.False(movie.InputReady);Assert.Empty(movie.Completed);Assert.Equal("",movie.ActiveStage);
    }
    [Fact]
    public void ATrainingThatCannotBeWrittenIsStillOwed()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{TrainCount=1});var movie=f.AddMovie();movie.TrainingPairReady=true;
        SetField(f.Session,"_trainRequested",true);
        var layout=f.Layout;Directory.Delete(layout.Pending);
        Assert.Throws<System.Reflection.TargetInvocationException>(()=>Invoke(f.Session,"Dispatch",new TaskQueue(layout),CancellationToken.None));
        Assert.False(f.Session.Training);Assert.Empty(Field<IDictionary>(f.Session,"_inflight"));
        Assert.Null(typeof(WarpSession).GetField("_pendingTraining",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(f.Session));
        Assert.True(Field<bool>(f.Session,"_trainRequested"));
        Directory.CreateDirectory(layout.Pending);f.Dispatch();
        Assert.Single(f.PendingTasks(),t=>t.Stage=="train");Assert.True(f.Session.Training);
    }
}
