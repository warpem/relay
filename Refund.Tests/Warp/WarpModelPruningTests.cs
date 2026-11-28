using Refund.Services.Warp;

namespace Refund.Tests.Warp;

public sealed partial class SessionServiceTests
{
    [Fact]
    public async Task AReplacedModelIsDeletedOnlyOnceNoTaskThatMayUseItIsInFlight()
    {
        using var f=new Fixture();var training=FirstTraining(f);
        string first=Field<string>(f.Session,"_trainingOutput");File.WriteAllText(first,"model 1");f.Finished(training.TaskId);
        f.Collect();Assert.True(f.Session.HasModel);
        f.ClearPending();f.Unprocessed();f.Dispatch();
        var task=Assert.Single(f.PendingTasks());
        // A fine-tune finishes while that task, issued with the first model, is still in flight.
        string second=Path.Combine(Path.GetDirectoryName(first)!,"model-second.pt");File.WriteAllText(second,"model 2");
        Invoke(f.Session,"AdoptModel",second,ModelKeyOf(f.Session));
        f.Collect();
        Invoke(f.Session,"Save");await (Task)Invoke(f.Session,"SaveAsync")!;
        Assert.True(File.Exists(first));
        f.Finished(task.TaskId,"GPU worker failed");
        f.Collect();
        Invoke(f.Session,"Save");await (Task)Invoke(f.Session,"SaveAsync")!;
        Assert.False(File.Exists(first));Assert.True(File.Exists(second));Assert.Equal(2,f.Session.Model);
    }
    [Fact]
    public void ModelsNoLongerUsedAreRemovedWhenProcessingStarts()
    {
        using var f=new Fixture();string models=Path.Combine(f.Root,"models");Directory.CreateDirectory(models);
        string current=Path.Combine(models,"model-current.pt"),old=Path.Combine(models,"model-old.pt"),oldProgress=old+".progress.json",
            owed=Path.Combine(models,"model-owed.pt"),owedProgress=owed+".progress.json",other=Path.Combine(models,"notes.txt"),outside=Path.Combine(f.Root,"model-outside.pt");
        foreach(string file in new[]{current,old,oldProgress,owedProgress,other,outside})File.WriteAllText(file,"x");
        SetField(f.Session,"_modelPath",current);SetField(f.Session,"<Model>k__BackingField",3);
        var pending=typeof(WarpSession).Assembly.GetType("Refund.Services.Warp.WarpPendingTraining")!;
        SetField(f.Session,"_pendingTraining",Activator.CreateInstance(pending,owed,1UL,3,"",10,false)!);
        Invoke(f.Session,"PruneModels");
        Assert.True(File.Exists(current));Assert.True(File.Exists(owedProgress));Assert.True(File.Exists(other));Assert.True(File.Exists(outside));
        Assert.False(File.Exists(old));Assert.False(File.Exists(oldProgress));
    }
}
