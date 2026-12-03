using System.Globalization;
using Warp;

namespace Refund.Tests.WarpTomo;

/// <summary>
/// Tilt series built from a small tomostar listing, which Warp needs to construct a series; the listings are written to a
/// temporary folder that the fixture removes.
/// </summary>
internal sealed class SyntheticTiltSeries : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay_warptomo_" + Guid.NewGuid().ToString("N"));
    private int _count;

    public SyntheticTiltSeries() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, true);

    public TiltSeries Series(float[] angles)
    {
        string name = $"series{_count++}";
        string path = Path.Combine(_directory, name + ".tomostar");
        File.WriteAllText(path, "data_\n\nloop_\n_wrpMovieName #1\n_wrpAngleTilt #2\n_wrpDose #3\n" +
                                string.Concat(angles.Select((a, t) => $"{name}_tilt{t}.mrc {a.ToString(CultureInfo.InvariantCulture)} {t + 1}\n")));
        return new TiltSeries(path);
    }

    public static float[] Angles(float first, float last, float step) =>
        Enumerable.Range(0, (int)Math.Round((last - first) / step) + 1).Select(i => first + i * step).ToArray();
}
