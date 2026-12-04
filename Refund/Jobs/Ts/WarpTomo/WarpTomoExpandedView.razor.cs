using Refund.Components;
using Refund.DataModel.ReadOnly;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

public partial class WarpTomoExpandedView
{
    private static readonly string[] ViewIds = ["Overview"];
    protected override IReadOnlyList<string> Views => ViewIds;
    protected override string ViewStorageName => "warp-tomo";
    private int _queueId = -1;
    private bool _busy;
    private string _actionError;

    // Also what disables Start, so the button and its tooltip agree.
    private string StartBlockedReason => ExecutionActive ? null : _queueId < 0 ? "Configure a GPU worker queue first" : WarpTomoSession.Validate(Session.Settings);
    private bool HasWorkerQueues => DataManager.GetWarpWorkerQueues().Count > 0;
    private IEnumerable<SelectOption<string>> QueueOptions
    {
        get
        {
            var queues = DataManager.GetWarpWorkerQueues();
            return queues.Count == 0
                ? [new SelectOption<string> { Value = "-1", Text = "No GPU queues configured" }]
                : queues.Select(q => new SelectOption<string> { Value = q.Id.ToString(), Text = string.IsNullOrWhiteSpace(q.Alias) ? $"Queue {q.Id}" : q.Alias });
        }
    }

    protected override ILiveSessionLease<WarpTomoSession> AcquireSession(ReadOnlyWarpTomoJob job) => DataManager.WarpTomoSessions.Acquire(job.Identity, job.Settings);
    protected override bool IsCurrent(WarpTomoSession session) => DataManager.WarpTomoSessions.IsCurrent(session);
    protected override void SessionLeased(bool opening)
    {
        _queueId = Job.PoolQueueId;
        if (_queueId < 0) _queueId = DataManager.GetWarpWorkerQueues().FirstOrDefault()?.Id ?? -1;
    }

    private async Task ToggleProcessing()
    {
        if (_busy) return;
        _busy = true; _actionError = null;
        try { await (ExecutionActive ? DataManager.StopLiveSession(RelaySession.User, Job) : DataManager.StartLiveSession(RelaySession.User, Job, _queueId)); }
        catch (Exception ex) { _actionError = ex.Message; }
        finally { _busy = false; }
    }
}
