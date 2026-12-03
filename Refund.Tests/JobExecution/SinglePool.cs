using Refund.JobExecution;

namespace Refund.Tests.JobExecution;

internal static class SinglePool
{
    // The request of a job with one worker pool: at least one worker, and the limit shared among the initial workers.
    public static WorkerGroupRequest[] Request(int queueId, int desiredCount, int submissionLimit) =>
    [
        new WorkerGroupRequest(
            WorkerGroupRequest.SinglePoolName,
            queueId,
            desiredCount,
            MinimumSize: 1,
            submissionLimit,
            submissionLimit / Math.Max(1, desiredCount))
    ];
}
