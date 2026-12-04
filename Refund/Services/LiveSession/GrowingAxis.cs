namespace Refund.Services.LiveSession;

/// <summary>
/// A histogram axis from 0 whose range doubles while an incoming value reaches its maximum. Doubling merges pairs of bins,
/// so counts made over the smaller range stay exact and can still be subtracted bin by bin. A value below 0 is counted in
/// the first bin; one at or above the maximum, which doubling first prevents, in the last.
/// </summary>
internal static class GrowingAxis
{
    public static int Bin(double value, double maximum, int bins) => Math.Clamp((int)(value / maximum * bins), 0, bins - 1);

    /// <summary>
    /// <paramref name="counts"/>, <paramref name="rows"/> bins along the axis of <paramref name="columns"/> each, with the
    /// axis' range doubled <paramref name="times"/> times: row y goes to row y / 2 each time.
    /// </summary>
    public static int[] Doubled(int[] counts, int rows, int columns, int times = 1)
    {
        for (int t = 0; t < times; t++)
        {
            var merged = new int[rows * columns];
            for (int y = 0; y < rows; y++) for (int x = 0; x < columns; x++) merged[(y / 2) * columns + x] += counts[y * columns + x];
            counts = merged;
        }
        return counts;
    }
}
