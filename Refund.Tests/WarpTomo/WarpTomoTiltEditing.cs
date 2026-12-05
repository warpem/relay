using Refund.Services.WarpTomo;

namespace Refund.Tests.WarpTomo;

/// <summary>One part of a series' tilt edits changed, the other kept, from the series' current edit count.</summary>
internal static class WarpTomoTiltEditing
{
    public static WarpTomoImpact Trim(this WarpTomoSession session, string series, decimal? keepDegrees)
    {
        var s = session.Series.Single(x => x.Name == series);
        return session.SetTiltEdit(series, s.TiltEdits, s.Deselected, keepDegrees);
    }

    public static WarpTomoImpact Deselect(this WarpTomoSession session, string series, IReadOnlyCollection<WarpTomoTiltIdentity> tilts)
    {
        var s = session.Series.Single(x => x.Name == series);
        return session.SetTiltEdit(series, s.TiltEdits, tilts, s.TrimDegrees);
    }
}
