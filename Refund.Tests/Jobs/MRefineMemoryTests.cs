using System.Text.Json.Nodes;
using Xunit;
using RefineJob = Refund.Jobs.M.Refine.Refine;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public class MRefineMemoryTests
{
    [Fact]
    public void NewJob_RequestsMemoryForEveryWorker()
    {
        JobRegistry.EnsurePopulated();
        var job = new RefineJob { NGpus = 2, PerDevice = 1 };

        Assert.Equal(32, job.MemoryPerWorker);
        Assert.Equal(64, job.MemoryGb);
    }

    [Fact]
    public void SavedJob_KeepsItsStoredMemory()
    {
        JobRegistry.EnsurePopulated();
        var saved = new RefineJob { MemoryPerWorker = 8 };
        var node = new JsonObject();
        saved.WriteToJson(node);

        var loaded = new RefineJob();
        loaded.ReadFromJson(node);

        Assert.Equal(8, loaded.MemoryPerWorker);
    }
}
