#nullable enable
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// One member's tilt axis, in degrees within (−180, 180]. <see cref="DeviationDegrees"/> is the signed difference from the
/// consensus, wrapped to (−180, 180], and null when there is no consensus. A member without a usable axis has a
/// <see cref="MissingReason"/> and no values.
/// </summary>
public sealed record TiltAxisMember(double? AxisDegrees, double? DeviationDegrees, string? MissingReason)
{
    public bool Disagrees => DeviationDegrees is { } deviation && Math.Abs(deviation) > TiltAxisConsensus.DisagreementDegrees;
}

/// <summary>
/// The members' consensus tilt axis in degrees within (−180, 180], or null with a <see cref="MissingReason"/>.
/// <see cref="Members"/> follows the order of the input series.
/// </summary>
public sealed record TiltAxisConsensus(double? AxisDegrees, string? MissingReason, IReadOnlyList<TiltAxisMember> Members)
{
    /// <summary>A member further than this from the consensus has its axis pointing the other way.</summary>
    public const double DisagreementDegrees = 90;

    /// <summary>
    /// The consensus of the members' axes as <see cref="MemberAxis"/> gives them: the direction of the geometric median of
    /// their unit axis vectors (the mean for 3 members or fewer, where a median is not robust). Axes are 360°-periodic:
    /// with the tilt-angle sign fixed, axes 180° apart are opposite rotation senses, so they are not merged.
    /// </summary>
    public static TiltAxisConsensus Estimate(IReadOnlyList<(double? Axis, string? Reason)> axes)
    {
        var vectors = axes.Where(a => a.Axis.HasValue)
                          .Select(a => new float2((float)Math.Cos(a.Axis!.Value * Math.PI / 180), (float)Math.Sin(a.Axis.Value * Math.PI / 180)))
                          .ToArray();

        double? consensus = null;
        string? reason = null;
        if (vectors.Length == 0)
            reason = "No member has a tilt axis.";
        else
        {
            float2 centre = vectors.Length > 3 ? MathHelper.GeometricMedian(vectors) : MathHelper.Mean(vectors);
            // Unit vectors pointing in opposite directions can cancel, leaving no direction.
            if (centre.Length() < 1e-4f)
                reason = "The members' tilt axes cancel out.";
            else
                consensus = WrapDegrees(Math.Atan2(centre.Y, centre.X) * 180 / Math.PI);
        }

        return new(consensus, reason, axes.Select(a => a.Axis is { } axis
                                                    ? new TiltAxisMember(axis, consensus is { } c ? WrapDegrees(axis - c) : null, null)
                                                    : new TiltAxisMember(null, null, a.Reason)).ToArray());
    }

    /// <summary>A series' axis: the circular mean of its used tilts' axis angles; or why it has none.</summary>
    internal static (double? Axis, string? Reason) MemberAxis(TiltSeries series)
    {
        if (series.TiltAxisAngles == null || series.TiltAxisAngles.Length == 0)
            return (null, "The tilt series has no tilts.");
        var used = series.TiltAxisAngles.Where((_, t) => t < series.UseTilt.Length && series.UseTilt[t]).Select(a => (double)a).ToArray();
        if (used.Length == 0)
            return (null, "The tilt series uses no tilt.");
        if (used.Any(a => !double.IsFinite(a)))
            return (null, "The tilt series has non-finite tilt axis angles.");
        return CircularMeanDegrees(used) is { } mean ? (mean, null) : (null, "The tilt series' axis angles cancel out.");
    }

    /// <summary>The direction of the mean of the angles' unit vectors, ° within (−180, 180]; null for none, or when they cancel.</summary>
    internal static double? CircularMeanDegrees(IReadOnlyCollection<double> degrees)
    {
        if (degrees.Count == 0) return null;
        double x = degrees.Average(a => Math.Cos(a * Math.PI / 180)), y = degrees.Average(a => Math.Sin(a * Math.PI / 180));
        return Math.Sqrt(x * x + y * y) < 1e-6 ? null : WrapDegrees(Math.Atan2(y, x) * 180 / Math.PI);
    }

    /// <summary>Wraps an angle to (−180, 180].</summary>
    internal static double WrapDegrees(double degrees)
    {
        double wrapped = Math.IEEERemainder(degrees, 360);
        return wrapped <= -180 ? wrapped + 360 : wrapped;
    }
}
