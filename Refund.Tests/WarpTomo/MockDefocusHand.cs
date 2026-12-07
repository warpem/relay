using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

/// <summary>
/// The defocus handedness measurement for the mock worker's synthetic tilt movies, whose local defocus follows no
/// geometry: each used tilt with a local defocus grid gives samples that follow the series' geometry with a slope of 1,
/// or −1 when the series' name contains "flipped", plus small noise. Tilts without one are skipped, and a series that
/// lacks what the real measurement needs is a missing member, as it is for the real measurement.
/// </summary>
static class MockDefocusHand
{
    public static DefocusHandMeasurement Measure(TiltSeries series, Movie[] movies, float3 volume)
    {
        if (DefocusHandMeasurement.Unmeasurable(series, movies, volume) is { } missing)
            return missing;

        float sign = Path.GetFileNameWithoutExtension(series.Path).Contains("flipped", StringComparison.Ordinal) ? -1 : 1;
        float offset = Math.Min(series.ImageDimensionsPhysical.X, series.ImageDimensionsPhysical.Y) / 4;
        var samples = new List<DefocusHandSample>();
        int usable = 0, skipped = 0;
        for (int t = 0; t < series.NTilts; t++)
        {
            if (!series.UseTilt[t]) continue;
            if (!DefocusHandMeasurement.HasLocalDefocus(movies[t].GridCTFDefocus)) { skipped++; continue; }
            float sin = MathF.Sin(series.Angles[t] * global::Warp.Tools.Helper.ToRad), axis = series.TiltAxisAngles[t] * global::Warp.Tools.Helper.ToRad;
            for (int direction = 0; direction < 2; direction++)
            {
                // The depth difference, in µm, between two points 2·offset apart along X or Y: the axis points along
                // (−sin α, cos α), so only their separation across it, along (cos α, sin α), tilts out of the plane.
                double predicted = 2 * offset * sin * (direction == 0 ? MathF.Cos(axis) : MathF.Sin(axis)) * 1e-4;
                samples.Add(new(direction, predicted, sign * predicted + .001 * Math.Sin(12.9898 * t + 78.233 * direction)));
            }
            usable++;
        }
        return DefocusHandMeasurement.FromSamples(samples, usable, skipped);
    }
}
