using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>How a stage status is drawn, the same in every live session: its colour and whether it is a ring or a dot.</summary>
public static class StageStatusLook
{
    /// <summary>The status's colour; waiting, queued and running use Relay's tokens so they follow the theme. Waiting on a failed stage is a ring in the failed colour.</summary>
    public static string Color(StageStatus status) => status switch
    {
        StageStatus.Waiting => "var(--colorNeutralStroke1)",
        StageStatus.Blocked => "#d94a4a",
        StageStatus.Held => "#9aa0a6",
        StageStatus.Queued or StageStatus.Running => "var(--colorBrandBackground)",
        StageStatus.Done => "#a0d598",
        StageStatus.DoneWithWarning => "#dca477",
        StageStatus.Outdated => "#f6d282",
        StageStatus.Failed => "#d94a4a",
        _ => "transparent"
    };
    /// <summary>Drawn as a hollow ring rather than a filled dot: not started yet.</summary>
    public static bool IsRing(StageStatus status) => status is StageStatus.Waiting or StageStatus.Queued or StageStatus.Blocked;
    public static bool IsDone(StageStatus status) => status is StageStatus.Done or StageStatus.DoneWithWarning;
}
