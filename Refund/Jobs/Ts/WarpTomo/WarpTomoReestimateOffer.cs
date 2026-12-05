using Refund.DataModel.ReadOnly;
using Refund.Services.Core.DataManager;
using Refund.Services.WarpTomo;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// Re-estimate where the checkpoint is shown: what re-estimating redoes, projected from the applied settings as its
/// confirm opens (null while closed), and the re-estimate once confirmed.
/// </summary>
internal sealed class WarpTomoReestimateOffer
{
    public WarpTomoImpact Impact { get; private set; }

    public async Task Toggle(WarpTomoSession session) => Impact = Impact == null ? await Task.Run(() => session.ReestimateImpact(withDraft: false)) : null;
    public void Close() => Impact = null;

    public Task Confirm(DataManager dataManager, ReadOnlyUser user, ReadOnlyWarpTomoJob job, WarpTomoSession session)
    {
        Impact = null;
        return dataManager.ApplyWarpTomoSettings(user, job, session.Settings, reestimate: true);
    }
}
