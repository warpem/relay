namespace Refund.Jobs.Ts.Extraction;

/// <summary>The conventions a tilt-series particle export follows, in Extract particles and in Warp Tomo.</summary>
public static class ParticleExportRules
{
    /// <summary>
    /// Beam's tilt stacks are raw: not CTF-premultiplied, and their input images not normalized. Only 2D tilt stacks
    /// have a format; subtomograms are always made the same way.
    /// </summary>
    public static bool RawTiltStacks(bool tiltSeries, bool beam) => tiltSeries && beam;

    /// <summary>A size whose prime factors are only 2, 3, 5 and 7, which Fourier transforms are fast for.</summary>
    public static bool IsFftFriendly(int n)
    {
        if (n < 1) return false;
        foreach (int p in new[] { 2, 3, 5, 7 })
            while (n % p == 0) n /= p;
        return n == 1;
    }

    /// <summary>The smallest even, FFT-friendly size of at least <paramref name="n"/>.</summary>
    public static int FftFriendlyEven(int n)
    {
        int box = Math.Max(2, n + (n & 1));
        while (!IsFftFriendly(box)) box += 2;
        return box;
    }

    /// <summary>How many diameters the box for a diameter holds (<see cref="DefaultBox"/>).</summary>
    public const int DiametersPerBox = 2;
    /// <summary>The box for a diameter: the smallest even, FFT-friendly size holding <see cref="DiametersPerBox"/> × the diameter at the pixel size.</summary>
    public static int DefaultBox(decimal diameterAngstrom, decimal pixelAngstrom) =>
        FftFriendlyEven((int)Math.Ceiling(DiametersPerBox * diameterAngstrom / pixelAngstrom));

    /// <summary>Why a box cannot be exported, or null.</summary>
    public static string BoxProblem(int box) => box < 2 || box % 2 != 0 ? $"The box must be an even number of pixels; {box} is not." : null;

    /// <summary>A note for an even box that Fourier transforms are slow for, with the next one they are fast for; null otherwise.</summary>
    public static string BoxHint(int box) =>
        BoxProblem(box) == null && !IsFftFriendly(box) ? $"A box of {box} px is slow to Fourier transform; {FftFriendlyEven(box)} px is not." : null;
}
