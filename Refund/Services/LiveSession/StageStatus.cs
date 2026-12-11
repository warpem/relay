using System.Text.Json.Serialization;

namespace Refund.Services.LiveSession;

/// <summary>Where one stage of one item stands, as the stage dots, the pipeline map and the filters show it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StageStatus>))]
public enum StageStatus
{
    /// <summary>Turned off in the settings, or not for this item.</summary>
    Off,
    /// <summary>Waiting for the stages before it, or for what the stage needs first.</summary>
    Waiting,
    /// <summary>Held until a session-wide decision is settled (Warp Tomo's tilt axis &amp; defocus handedness checkpoint).</summary>
    Held,
    /// <summary>Issued to a worker task that no worker has claimed yet.</summary>
    Queued,
    /// <summary>A worker is making it now.</summary>
    Running,
    Done,
    /// <summary>Done, with something to look at.</summary>
    DoneWithWarning,
    /// <summary>Made under inputs that changed since; it is made anew.</summary>
    Outdated,
    /// <summary>Failed with its current inputs.</summary>
    Failed,
    /// <summary>Made from a stage that failed.</summary>
    Blocked
}
