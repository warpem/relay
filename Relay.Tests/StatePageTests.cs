using System.Reflection;
using Refund.Services.Warp;
using Xunit;

namespace Relay.Tests;

public sealed class StatePageTests
{
    // A session whose checkpoint cannot be saved stays loaded past its idle time, but only for a while
    // (WarpSessionManager.TryUnload): the State page warns that unloading loses its unsaved changes.
    [Theory]
    [InlineData(false, 0, "Idle")]
    [InlineData(true, 0, "Idle · saves failing, unsaved changes are lost if it unloads")]
    [InlineData(true, 1, "1 view or command · saves failing, unsaved changes are lost if it unloads")]
    public void SessionsSayWhenTheirSavesAreFailing(bool failing, int leases, string shown)
    {
        var page = typeof(Relay.Screens.Overlay.Settings.StatePage);
        var session = new WarpSessionManager.LoadedSession("1/1/1", new WarpSessionIdentity(1, 1, 1, "/s", "/q"), 10, leases, false, false, DateTime.UtcNow, failing);
        Assert.Equal(shown, page.GetMethod("InUse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [session]));
    }
}
