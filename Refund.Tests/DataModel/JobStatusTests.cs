using Refund.DataModel;
using Refund.Jobs.Common.Notes.Note;
using Refund.Jobs.Fs.Warp;
using Refund.Utils;

namespace Refund.Tests.DataModel;

[Collection("JobRegistry")]
public sealed class JobStatusTests
{
    [Fact]
    public void ClearingCanFailAndBeRetried()
    {
        Assert.True(new Note { Status = JobStatus.Clearing }.CanTransitionState(JobStatus.Failed));
        Assert.True(new Note { Status = JobStatus.Failed }.CanTransitionState(JobStatus.Clearing));
    }

    [Fact]
    public void InterruptedIsTerminalAndCanBeQueuedAgain()
    {
        var job = new Note { Status = JobStatus.Interrupted };

        Assert.False(job.Status.IsUnsettled());
        Assert.True(job.CanTransitionState(JobStatus.Waiting));
        Assert.Equal(EventType.Interrupted, job.Status.ToEventType());
    }

    [Fact]
    public void OrdinaryJobsKeepTheirLifecycleWords()
    {
        JobRegistry.EnsurePopulated();
        var note = new Note { Status = JobStatus.Aborted }.AsReadOnly();
        Assert.Equal("Aborted", note.GetStatusLabel());
        Assert.Equal("Aborted", note.GetStatusDescription());
        Assert.False(note.IsPaused(JobStatus.Aborted));
        Assert.Equal("Aborted", note.EventLabel(EventType.Aborted));
        Assert.Equal("Running", new Note { Status = JobStatus.Running }.AsReadOnly().GetStatusLabel());
        Assert.Equal("Finalizing: collecting results and logs", new Note { Status = JobStatus.Finalizing }.AsReadOnly().GetStatusDescription());
        Assert.Equal("Interrupted", note.EventLabel(EventType.Interrupted));
    }

    [Theory]
    [InlineData(JobStatus.Running, "Processing", false)]
    [InlineData(JobStatus.Aborting, "Pausing", false)]
    [InlineData(JobStatus.Finalizing, "Stopping", false)]
    [InlineData(JobStatus.Aborted, "Paused", true)]
    [InlineData(JobStatus.Interrupted, "Paused", true)]
    [InlineData(JobStatus.Finished, "Paused", true)]
    [InlineData(JobStatus.Failed, "Stopped by error", false)]
    [InlineData(JobStatus.Building, "Building", false)]
    public void WarpSessionsReadAsPausedWhenTheyStop(JobStatus status, string label, bool paused)
    {
        JobRegistry.EnsurePopulated();
        var job = new WarpJob { Status = status }.AsReadOnly();
        Assert.Equal(label, job.GetStatusLabel());
        Assert.Equal(paused, job.IsPaused(status));
        // Every way a session stops keeps its checkpoint, so no tooltip calls it aborted or interrupted.
        Assert.DoesNotContain("Abort", job.GetStatusDescription());
        Assert.DoesNotContain("Interrupt", job.GetStatusDescription());
    }

    [Fact]
    public void WarpTimelineSpeaksOfProcessingAndPauses()
    {
        JobRegistry.EnsurePopulated();
        var job = new WarpJob().AsReadOnly();
        Assert.Equal("Processing", job.EventLabel(EventType.RunningStarted));
        Assert.Equal("Pausing", job.EventLabel(EventType.Aborting));
        Assert.Equal("Paused", job.EventLabel(EventType.Aborted));
        Assert.Equal("Paused by a Relay restart", job.EventLabel(EventType.Interrupted));
        Assert.Equal("Stopped by error", job.EventLabel(EventType.Failed));
        Assert.Equal("Created", job.EventLabel(EventType.Created));
        Assert.Equal("Cleared", job.EventLabel(EventType.ClearingFinished));
    }

    [Fact]
    public void FinalizingMapsToItsOwnEvent()
    {
        Assert.Equal(EventType.FinalizingStarted, JobStatus.Finalizing.ToEventType());
    }

    [Fact]
    public void WaitingAndFastSchedulerJobsSupportRealLifecycleTransitions()
    {
        var waiting = new Note { Status = JobStatus.Waiting };
        var staging = new Note { Status = JobStatus.Staging };

        Assert.True(waiting.CanTransitionState(JobStatus.Aborting));
        Assert.True(staging.CanTransitionState(JobStatus.Finalizing));
    }
}
