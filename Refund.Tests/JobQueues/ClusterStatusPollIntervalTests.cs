using Refund.DataModel;
using Refund.JobExecution;
using Refund.JobQueues;

namespace Refund.Tests.JobQueues;

// StatusPollInterval is process-wide, so these tests must not overlap other queue tests.
[CollectionDefinition("ClusterStatusPolling", DisableParallelization = true)]
public class ClusterStatusPollingCollection;

[Collection("ClusterStatusPolling")]
public sealed class ClusterStatusPollIntervalTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("relay-poll-").FullName;

    public void Dispose()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.Zero;
        Directory.Delete(_directory, recursive: true);
    }

    // A command that records each run in its own counter file and prints the given output.
    private string Counted(string name, string output) =>
        $"echo x >> '{Path.Combine(_directory, name)}'; printf '{output}'";

    private int Runs(string name)
    {
        string path = Path.Combine(_directory, name);
        return File.Exists(path) ? File.ReadAllLines(path).Length : 0;
    }

    private ClusterQueue Queue(string list = "") => new()
    {
        SchedulerType = ClusterScheduler.Custom,
        StatusJobTemplate = Counted("status", "RUNNING") + " # {{ job_id }}",
        TerminalStatusJobTemplate = Counted("terminal", "COMPLETED") + " # {{ job_id }}",
        ListJobsTemplate = list,
        JobStatusParseTemplateRunning = "RUNNING",
        JobStatusParseTemplateSucceeded = "COMPLETED"
    };

    [Fact]
    public async Task WithoutInterval_EveryObservationRunsTheStatusCommand()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.Zero;
        var queue = Queue();

        await queue.ObserveReceipt("1");
        await queue.ObserveReceipt("1");

        Assert.Equal(2, Runs("status"));
    }

    [Fact]
    public async Task WithInterval_RepeatedObservationsReuseTheResult()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);

        // Queues are rebuilt from snapshots for every observation, so use a new one each time.
        var first = await Queue().ObserveReceipt("1");
        var second = await Queue().ObserveReceipt("1");
        await Queue().ObserveReceipt("2");

        Assert.Equal(BackendObservationKind.Running, first.Kind);
        Assert.Equal(BackendObservationKind.Running, second.Kind);
        Assert.Equal(2, Runs("status"));
    }

    [Fact]
    public async Task WithInterval_ConcurrentObservationsShareOneCommand()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Queue().ObserveReceipt("1")));

        Assert.Equal(1, Runs("status"));
    }

    [Fact]
    public async Task WithInterval_CommandRunsAgainAfterTheIntervalEnds()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMilliseconds(200);

        await Queue().ObserveReceipt("1");
        await Task.Delay(400);
        await Queue().ObserveReceipt("1");

        Assert.Equal(2, Runs("status"));
    }

    [Fact]
    public async Task WithInterval_FailuresAreReusedToo()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);
        var queue = new ClusterQueue
        {
            SchedulerType = ClusterScheduler.Custom,
            StatusJobTemplate = Counted("status", "") + "; exit 1 # {{ job_id }}",
            TerminalStatusJobTemplate = Counted("terminal", "") + "; exit 1 # {{ job_id }}",
            JobStatusParseTemplateRunning = "RUNNING"
        };

        await queue.ObserveReceipt("1");
        await queue.ObserveReceipt("1");

        Assert.Equal(1, Runs("status"));
        Assert.Equal(1, Runs("terminal"));
    }

    [Fact]
    public async Task WithInterval_OneListingAnswersEveryListedJob()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);
        string list = Counted("list", "1,RUNNING\\n2,RUNNING\\n");

        var one = await Queue(list).ObserveReceipt("1");
        var two = await Queue(list).ObserveReceipt("2");
        var three = await Queue(list).ObserveReceipt("3");

        Assert.Equal(BackendObservationKind.Running, one.Kind);
        Assert.Equal(BackendObservationKind.Running, two.Kind);
        Assert.Equal(BackendObservationKind.Running, three.Kind);
        Assert.Equal(1, Runs("list"));
        // Only the unlisted job falls back to its own status command.
        Assert.Equal(1, Runs("status"));
    }

    [Fact]
    public async Task WithInterval_UsersShareAListingUnlessTheSendCommandNamesThem()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);
        string list = Counted("list", "1,RUNNING\\n");
        ClusterQueue Sent(string sendTemplate)
        {
            var queue = Queue(list);
            queue.SendCommmandTemplate = sendTemplate;
            return queue;
        }

        await Sent("{{ command }}").ObserveReceipt("1", "alice");
        await Sent("{{ command }}").ObserveReceipt("1", "bob");
        Assert.Equal(1, Runs("list"));

        await Sent("true {{ username }}; {{ command }}").ObserveReceipt("1", "alice");
        await Sent("true {{ username }}; {{ command }}").ObserveReceipt("1", "bob");
        Assert.Equal(3, Runs("list"));
    }

    [Fact]
    public async Task WithInterval_CancellationIsNeverDeferred()
    {
        ClusterQueue.StatusPollInterval = TimeSpan.FromMinutes(5);
        var queue = Queue();
        queue.AbortJobTemplate = Counted("cancel", "") + " # {{ job_id }}";

        await queue.CancelReceipt("1");
        await queue.CancelReceipt("1");

        Assert.Equal(2, Runs("cancel"));
    }
}
