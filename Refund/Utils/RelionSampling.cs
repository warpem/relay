using System.Globalization;

namespace Refund.Utils;

/// <summary>
/// Converts Relay's sampling and search-range parameters to the units the RELION command line expects.
/// Mirrors what the RELION GUI (<c>pipeline_jobs.cpp</c>) writes, so a Relay job and the same job set up in
/// the RELION GUI give the same command.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Angular sampling: the UI lists the sampling <i>after</i> adaptive oversampling (order 5 = 1.8°). The CLI's
/// <c>--healpix_order</c> and <c>--auto_local_healpix_order</c> are the order <i>before</i> oversampling, so with
/// <c>--oversampling 1</c> both are one lower than the UI value. UI order 0 (60°) does not exist in RELION.</item>
/// <item>Offsets: <c>--offset_range</c> and <c>--offset_step</c> are in pixels, as in the Relay UI. The step is
/// doubled, because it is the pre-oversampling step.</item>
/// <item>Helical angular ranges: the CLI takes the Gaussian prior's standard deviation (<c>--sigma_*</c>), the UI the
/// range (±3 sigma).</item>
/// </list>
/// </remarks>
public static class RelionSampling
{
    /// <summary>Adaptive oversampling Relay always passes as <c>--oversampling</c>.</summary>
    public const int Oversampling = 1;

    /// <summary>Largest helical angular range the RELION GUI accepts, in degrees.</summary>
    public const float MaxHelicalRange = 90f;

    /// <summary>
    /// Converts a UI HEALPix order (see <c>UiHealpix</c>) to the CLI value of <c>--healpix_order</c> /
    /// <c>--auto_local_healpix_order</c>.
    /// </summary>
    public static int ToCliHealpixOrder(int uiOrder)
    {
        if (uiOrder < 1 || uiOrder > 9)
            throw new ArgumentOutOfRangeException(nameof(uiOrder), uiOrder,
                "RELION supports angular samplings from 30° (order 1) to 0.1° (order 9).");

        return uiOrder - Oversampling;
    }

    /// <summary>Converts an offset step in pixels to the (pre-oversampling) step of <c>--offset_step</c>.</summary>
    public static decimal ToCliOffsetStep(decimal pixels) => pixels * (decimal)Math.Pow(2, Oversampling);

    /// <summary>
    /// Converts a helical angular search range in degrees to the sigma of <c>--sigma_rot/tilt/psi</c>. As in the
    /// RELION GUI, the range is clamped to 0..<see cref="MaxHelicalRange"/> first, so a negative range (no local
    /// search) becomes sigma 0.
    /// </summary>
    public static float ToCliSigma(float range) =>
        Math.Clamp(range, 0f, MaxHelicalRange) / 3f;

    public static string Format(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    public static string Format(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Rewrites <c>offset_step</c> in <paramref name="args"/> to RELION's pre-oversampling step.</summary>
    public static void ConvertOffsetStep(Dictionary<string, string> args)
    {
        if (args.TryGetValue("offset_step", out var step) && decimal.TryParse(step, NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels))
            args["offset_step"] = Format(ToCliOffsetStep(pixels));
    }

    /// <summary>Rewrites <c>sigma_rot/tilt/psi</c> in <paramref name="args"/> from a range to a sigma.</summary>
    public static void ConvertHelicalSigmas(Dictionary<string, string> args)
    {
        foreach (var key in new[] { "sigma_rot", "sigma_tilt", "sigma_psi" })
            if (args.TryGetValue(key, out var value) && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var range))
                args[key] = Format(ToCliSigma(range));
    }

    /// <summary>Drops <c>sigma_rot/tilt/psi</c>: the GUI only passes them for global searches.</summary>
    public static void RemoveHelicalSigmas(Dictionary<string, string> args)
    {
        args.Remove("sigma_rot");
        args.Remove("sigma_tilt");
        args.Remove("sigma_psi");
    }
}
