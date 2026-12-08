using System.Globalization;
using Refund.DataModel;
using Refund.JobResources;
using Warp;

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
/// <item>Offsets: <c>--offset_range</c> and <c>--offset_step</c> are in <b>pixels</b>; Relay shows Å. The step is
/// additionally doubled, because it is the pre-oversampling step.</item>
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

    /// <summary>Converts an offset range in Å to the pixels of <c>--offset_range</c>.</summary>
    public static decimal ToCliOffsetRange(decimal angstrom, decimal pixelSize) =>
        angstrom / RequirePixelSize(pixelSize);

    /// <summary>Converts an offset step in Å to the (pre-oversampling) pixels of <c>--offset_step</c>.</summary>
    public static decimal ToCliOffsetStep(decimal angstrom, decimal pixelSize) =>
        angstrom / RequirePixelSize(pixelSize) * (decimal)Math.Pow(2, Oversampling);

    /// <summary>
    /// Converts a helical angular search range in degrees to the sigma of <c>--sigma_rot/tilt/psi</c>. Negative
    /// values mean "no prior" and are passed on unchanged; ranges are capped at <see cref="MaxHelicalRange"/>.
    /// </summary>
    public static float ToCliSigma(float range) =>
        range < 0 ? range : Math.Min(range, MaxHelicalRange) / 3f;

    public static string Format(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    public static string Format(float value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// Rewrites <c>offset_range</c> / <c>offset_step</c> in <paramref name="args"/> from Å to RELION pixels.
    /// Arguments that are not present (e.g. hidden because alignment is off) are left alone.
    /// </summary>
    public static void ConvertOffsets(Dictionary<string, string> args, decimal pixelSize)
    {
        if (args.TryGetValue("offset_range", out var range) && decimal.TryParse(range, NumberStyles.Float, CultureInfo.InvariantCulture, out var rangeA))
            args["offset_range"] = Format(ToCliOffsetRange(rangeA, pixelSize));
        if (args.TryGetValue("offset_step", out var step) && decimal.TryParse(step, NumberStyles.Float, CultureInfo.InvariantCulture, out var stepA))
            args["offset_step"] = Format(ToCliOffsetStep(stepA, pixelSize));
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

    private static decimal RequirePixelSize(decimal pixelSize) =>
        pixelSize > 0 ? pixelSize : throw new ArgumentOutOfRangeException(nameof(pixelSize), pixelSize, "Pixel size must be positive.");

    #region Pixel size lookup

    /// <summary>
    /// Pixel size (Å) of the particles connected to <paramref name="port"/>. With several inputs, RELION works at
    /// the pixel size of the first one, and the merged STAR file only exists after staging, so the first source
    /// is read instead of the merged description.
    /// </summary>
    public static decimal GetParticlePixelSize(PortIn port, string rootDirectory)
    {
        var first = ParticleInputs.Sources(port).FirstOrDefault().Resource
                    ?? throw new InvalidOperationException("Cannot determine the particle pixel size: no particle input.");
        return GetParticlePixelSize(first, rootDirectory);
    }

    /// <summary>
    /// Pixel size (Å) of the particle images RELION will read, i.e. <c>rlnImagePixelSize</c> of the first optics group
    /// of the particles STAR file (for tilt-series particles without one, the file the optimisation set references).
    /// </summary>
    /// <param name="particles">The particle input.</param>
    /// <param name="rootDirectory">The space's root directory, against which STAR-internal paths are relative.</param>
    public static decimal GetParticlePixelSize(ParticleSet particles, string rootDirectory)
    {
        string starPath = particles.ParticlesSingleStarPath;

        // Tilt-series particles normally carry their particles file as well; only fall back to the
        // optimisation set when they don't.
        if (string.IsNullOrWhiteSpace(starPath) && particles.DataDimensionality == ParticleType.Tiltseries)
        {
            if (string.IsNullOrWhiteSpace(particles.OptimisationSetStarPath))
                throw new InvalidOperationException("Cannot determine the particle pixel size: the input has no particles file or optimisation set.");

            var set = new StarParameters(particles.OptimisationSetStarPath);
            if (!set.HasColumn("rlnTomoParticlesFile"))
                throw new InvalidOperationException("Cannot determine the particle pixel size: the optimisation set has no rlnTomoParticlesFile.");

            starPath = Resolve(rootDirectory, set.GetRowValue(0, "rlnTomoParticlesFile"));
        }

        return ReadOpticsPixelSize(starPath);
    }

    /// <summary>
    /// Pixel size (Å) of a RELION 3D classification run, from <c>rlnPixelSize</c> in the model STAR file its
    /// optimiser file points at. Used when continuing, where no particle input is connected.
    /// </summary>
    public static decimal GetOptimizerPixelSize(string optimizerStarPath, string rootDirectory)
    {
        var optimizer = new StarParameters(optimizerStarPath, "optimiser_general");
        string modelFile = Resolve(rootDirectory, optimizer.GetRowValue(0, "rlnModelStarFile"));
        var model = new StarParameters(modelFile, "model_general");
        return ParsePixelSize(model.GetRowValue(0, "rlnPixelSize"), modelFile);
    }

    private static decimal ReadOpticsPixelSize(string starPath)
    {
        if (string.IsNullOrWhiteSpace(starPath) || !File.Exists(starPath))
            throw new FileNotFoundException("Cannot determine the particle pixel size: particle STAR file not found.", starPath);

        var optics = new Warp.Star(starPath, "optics");
        if (optics.RowCount == 0 || !optics.HasColumn("rlnImagePixelSize"))
            throw new InvalidOperationException($"Cannot determine the particle pixel size: {starPath} has no rlnImagePixelSize in its optics table.");

        return ParsePixelSize(optics.GetColumn("rlnImagePixelSize")[0], starPath);
    }

    private static decimal ParsePixelSize(string text, string source) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new InvalidOperationException($"Invalid pixel size '{text}' in {source}.");

    private static string Resolve(string rootDirectory, string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(rootDirectory, path);

    #endregion
}
