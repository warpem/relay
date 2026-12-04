using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    // Shared like WarpSessions, and unloaded after the same idle time.
    public LiveSessionManager<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary> WarpTomoSessions { get; } =
        new(Log.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Refund.Services.WarpTomo.WarpTomoSessionManager"), WarpSessionIdleUnload);
}
