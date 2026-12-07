using System.Globalization;

namespace Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;

/// <summary>
/// What the browser-side explorer of a finished pca3d run loads, handed to JavaScript in one interop call. The files
/// are Relay file-API URLs that JavaScript fetches itself, with HTTP ranges where it reads part of one, so exploring
/// costs the server nothing. Every URL carries the run's stamp, so a rerun's files never come from a stale cache.
/// </summary>
/// <param name="ComponentCount">The run's K (generator maps), whatever the job's field says now.</param>
/// <param name="SymmetryOperators">Operators of the point group (G). With an older Beam (format "copies") the
/// embedding has a row per symmetry copy, told apart by its <c>copy</c> array (a particle is its row with copy 0);
/// never stride or size by G.</param>
/// <param name="PixelSize">Voxel size of the working grid in Å, which every map shares.</param>
/// <param name="Box">Edge of the cubic working grid in pixels.</param>
/// <param name="Particles">Particle images embedded, not counting symmetry copies.</param>
/// <param name="ComponentUrls">Components 1 to K, in order; signed maps in the mean's units.</param>
/// <param name="DensityUrl">The deconvolved population density, or null when the run skipped it.</param>
/// <param name="HalfSetResolutions">Half-set FSC 0.143 resolution in Å of the mean (first) and each component; null
/// where unresolved.</param>
/// <param name="HalfSetControlShells">The matching last significant FSC shells, -1 where unknown. A component below
/// <see cref="NullArtefactShell"/> likely describes noise and is no axis to offer.</param>
/// <param name="ProjectId">With <paramref name="SpaceId"/> and the job id, keys the browser's saved drafts.</param>
/// <param name="ResultStamp">The run's <c>ResultStamp</c> (invariant UTC ticks): drafts and exports belong to one set of
/// results, and an export of other results is refused.</param>
/// <param name="CanExport">Whether the explorer may offer to export a selection.</param>
/// <param name="Format">"closure" (one row per particle, G·K site-major latents), "copies" (an older Beam), or null
/// when unknown (the browser then takes the embedding's).</param>
/// <param name="Sites">The latent layout's sites G (1 for copies); 0 when unknown.</param>
/// <param name="LatentDimension">Latent columns per particle D; 0 when unknown.</param>
/// <param name="Operators">The symmetry operators, G 3×3 matrices (row-major, acting on (x, y, z) column vectors,
/// identity first); null when unknown or for copies.</param>
/// <param name="HalfSetResolved">Beam's own resolved flag per FSC channel (mean first); null entries where unknown.</param>
/// <param name="HalfSetBandLimited">Whether a channel's resolution is limited by the final band, mean first.</param>
/// <param name="HalfSetMasks">The mask that measured each channel's FSC, mean first: "channel" or "solvent"; null
/// entries where unknown.</param>
/// <param name="HalfSetMaskFractions">That mask's effective share of the box, mean first; null entries where unknown.</param>
/// <param name="Closure">Per generator, Beam's closure statistics; null for copies or unknown results. The explorer
/// derives the sum axes' sign characters from their rank and gram, as the server does.</param>
/// <param name="StarLatents">Which latents the particle STAR holds ("population", ...); null when unknown.</param>
/// <param name="ValidEmbeddings">Particles with a valid embedding; null when unknown.</param>
/// <param name="TiltSeries">Whether the particles are tilt series (Beam's modality, else the connected input); null
/// when unknown. The export dialog's tilt-series warning follows it.</param>
public sealed record Pca3DExplorerData(
    int JobId,
    int ProjectId,
    int SpaceId,
    string ResultStamp,
    bool CanExport,
    int ComponentCount,
    string Symmetry,
    int SymmetryOperators,
    double PixelSize,
    int Box,
    int Particles,
    string MeanUrl,
    string[] ComponentUrls,
    string MaskUrl,
    string SummaryUrl,
    string EmbeddingUrl,
    string DensityUrl,
    double?[] HalfSetResolutions,
    int[] HalfSetControlShells,
    string Format,
    int Sites,
    int LatentDimension,
    double[][][] Operators,
    bool?[] HalfSetResolved,
    bool?[] HalfSetBandLimited,
    Pca3DClosureStatistics[] Closure,
    string StarLatents,
    int? ValidEmbeddings,
    bool? TiltSeries,
    string[] HalfSetMasks,
    double?[] HalfSetMaskFractions)
{
    /// <summary>Beam's null-artefact shell, so the browser applies the same rule.</summary>
    public int NullArtefactShell => Refund.JobResources.Pca3DModel.NullArtefactShell;

    /// <summary>What one export may hold, so the explorer refuses larger selections before sending them.</summary>
    public Pca3DSelect.Pca3DExportLimits.Values Limits => Pca3DSelect.Pca3DExportLimits.Current;

    /// <summary>
    /// Whether a channel (0 is the mean) is resolved: Beam's own flag when it has one, else resolved beyond the shells
    /// null data reach.
    /// </summary>
    public bool IsResolved(int channel)
    {
        if (HalfSetResolved != null && channel < HalfSetResolved.Length && HalfSetResolved[channel] is { } resolved)
            return resolved;
        return channel < HalfSetResolutions.Length && HalfSetResolutions[channel].HasValue &&
               channel < HalfSetControlShells.Length && HalfSetControlShells[channel] >= NullArtefactShell;
    }

    /// <summary>The explorer's data for a job with results, or null. Reads no files.</summary>
    /// <param name="url">Registers a file with the file API and returns its URL (<c>FileService.GetUrl</c>).</param>
    public static Pca3DExplorerData For(ReadOnlyBeamPca3D job, Func<string, string> url)
    {
        if (job is not { HasResults: true }) return null;
        string stamp = job.ResultStamp.ToString(CultureInfo.InvariantCulture);
        string Url(string path) => $"{url(path)}?v={stamp}";
        int K = job.ResultGenerators, G = job.LatentSites;
        bool closure = job.ResultFormat == "closure";
        double[][][] operators = null;
        if (closure && G > 0 && job.SymmetryMatrices is { } matrices && matrices.Length == G * 9)
            operators = Enumerable.Range(0, G).Select(g =>
                Enumerable.Range(0, 3).Select(i => matrices.AsSpan(g * 9 + i * 3, 3).ToArray()).ToArray()).ToArray();
        Pca3DClosureStatistics[] statistics = null;
        if (closure && G > 0)
        {
            double?[] Row(double?[] values, int k) =>
                values is { } v && v.Length == K * G ? v.AsSpan(k * G, G).ToArray() : null;
            double? At(double?[] values, int k) => values is { } v && k < v.Length ? v[k] : null;
            statistics = Enumerable.Range(0, K).Select(k => new Pca3DClosureStatistics(
                At(job.MaskedEnergy, k),
                Row(job.ClosureGram, k),
                Row(job.ClosureSpectrum, k),
                job.ClosureRank is { } rank && k < rank.Length && rank[k] >= 0 ? rank[k] : null,
                At(job.CrossClosureOverlap, k),
                At(job.CrossSiteCorrelation, k))).ToArray();
        }
        return new(
            job.Id,
            job.Space?.Project?.Id ?? 0,
            job.Space?.Id ?? 0,
            stamp,
            job.HasResults,
            K,
            job.ResultSymmetry,
            Math.Max(1, job.SymmetryOperators),
            (double)job.WorkingPixelSize,
            job.WorkingGridBox,
            job.EmbeddedParticles,
            Url(job.MapPath(0)),
            Enumerable.Range(1, K).Select(c => Url(job.MapPath(c))).ToArray(),
            Url(job.MaskPath),
            Url(job.SummaryPath),
            Url(job.EmbeddingPath),
            job.HasDensityResult ? Url(job.DensityPath) : null,
            job.HalfSetResolutions ?? [],
            job.HalfSetControlShells ?? [],
            job.ResultFormat,
            Math.Max(0, G),
            Math.Max(0, job.LatentDimension),
            operators,
            job.HalfSetResolved ?? [],
            job.HalfSetBandLimited ?? [],
            statistics,
            job.StarLatents,
            job.ValidEmbeddings >= 0 ? job.ValidEmbeddings : null,
            job.ResultTiltSeries,
            job.HalfSetMasks ?? [],
            job.HalfSetMaskFractions ?? []);
    }
}

/// <summary>Beam's closure statistics of one generator (summary.json <c>components[k]</c>); null where unknown.</summary>
/// <param name="Gram">cos(h_0 X, h_g X) for every site g.</param>
/// <param name="Spectrum">The orbit Gram's eigenvalues over the largest, descending.</param>
/// <param name="Rank">Eigenvalues of at least 0.1 of the largest.</param>
/// <param name="CrossClosureOverlap">The largest |cos| with another generator's copies.</param>
/// <param name="CrossSiteCorrelation">The largest |corr| with any generator at another site (a diagnostic only).</param>
public sealed record Pca3DClosureStatistics(
    double? MaskedEnergy,
    double?[] Gram,
    double?[] Spectrum,
    int? Rank,
    double? CrossClosureOverlap,
    double? CrossSiteCorrelation);
