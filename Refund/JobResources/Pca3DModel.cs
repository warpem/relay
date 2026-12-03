using System.Globalization;
using Refund.DataModel;

namespace Refund.JobResources;

/// <summary>
/// Continuous heterogeneity as 3-D principal components, fitted by <c>beam pca3d</c> at refined poses: a symmetric mean
/// map and K generator (component) maps on a Fourier-cropped working grid, together with every embedded particle's
/// latents. Under a point group of G operators h_g each particle has one row of D = G·K site-major latents (column
/// g·K + k is generator k at site g), and its in-band structure at latent z is
/// <c>S(z) = m + Σ_g h_g·(Σ_k z[g·K + k]·V_k)</c>; without symmetry (G = 1) that is <c>mean + Σ z_k component_k</c>.
/// All files sit in one flat directory under Beam's own names; a run writes them at its end, and <c>summary.json</c>
/// last.
/// </summary>
/// <remarks>
/// It carries what selecting particles by latents needs to write a valid particle STAR subset: the particles as
/// pca3d wrote them, described like the connected input, the input itself and its tilt-series metadata. Results of an
/// older Beam (<see cref="ResultFormat"/> "copies") have a row per symmetry copy of an image instead, copy g at pose
/// h_g R (<c>bmPca3dSymmetryCopy</c> g, from 1; <c>copy</c> g − 1 in the embedding) with K latents each; a particle is
/// its first copy, the row whose copy column is 1 in the STAR (0 in the embedding), or every row when the column is
/// absent. Such rows are told apart by that column only, never by position or by G.
/// </remarks>
public class Pca3DModel : Resource
{
    public const string SummaryName = "summary.json";
    public const string MaskName = "pca3d_mask.mrc";
    public const string FscName = "pca3d_fsc.tsv";
    public const string ParticlesName = "pca3d_particles.star";
    public const string EmbeddingName = "pca3d_embedding.npz";
    public const string DensityName = "pca3d_density.npz";

    /// <summary>STAR column numbering symmetry copies from 1, present only when rows are copies.</summary>
    public const string SymmetryCopyColumn = "bmPca3dSymmetryCopy";

    /// <summary>
    /// Beam's null-artefact shell: null tests resolve components up to about this half-set FSC control shell from the
    /// projection geometry and CTFs alone, so a channel resolved only below it likely describes noise.
    /// </summary>
    public const int NullArtefactShell = 6;

    /// <summary>Beam's name of a channel: 0 is the mean, 1 to K the components.</summary>
    public static string ChannelName(int channel) =>
        channel == 0 ? "mean" : $"component{channel.ToString("D3", CultureInfo.InvariantCulture)}";

    /// <summary>The combined model's map of a channel (0 is the mean): regularized by the local prior.</summary>
    public static string MapName(int channel) => $"pca3d_{ChannelName(channel)}.mrc";

    /// <summary>A channel's unregularized map of half-set 1 or 2, on which resolution is measured.</summary>
    public static string HalfMapName(int half, int channel) =>
        $"pca3d_half{half.ToString(CultureInfo.InvariantCulture)}_{ChannelName(channel)}_unfiltered.mrc";

    /// <summary>The flat directory pca3d writes into.</summary>
    public string OutputDirectory { get; init; } = "";

    /// <summary>Number of principal components (generator maps) K of the run.</summary>
    public int ComponentCount { get; init; }

    /// <summary>The point group the poses were refined under, as the run reported it (or as passed to pca3d).</summary>
    public string Symmetry { get; init; } = "C1";

    /// <summary>
    /// Operators of the point group (G), or 0 until a finished run has reported it. Not the number of rows per image
    /// in results of an older Beam: select a particle's row by its copy column (<see cref="SymmetryCopyColumn"/>),
    /// never by striding by G.
    /// </summary>
    public int SymmetryOperators { get; init; }

    /// <summary>"closure" (one row per particle, G·K latents) or "copies" (an older Beam); null until known.</summary>
    public string ResultFormat { get; init; }

    /// <summary>The sites G of the latent layout (1 for copies), or 0 until known.</summary>
    public int LatentSites { get; init; }

    /// <summary>Latent columns per particle D = G·K, or 0 until known.</summary>
    public int LatentDimension { get; init; }

    /// <summary>Edge of the cubic working grid in pixels, or 0 until a finished run has reported it.</summary>
    public int Box { get; init; }

    /// <summary>Voxel size of the working grid in Å, or 0 until a finished run has reported it.</summary>
    public decimal PixelSize { get; init; }

    /// <summary>
    /// When the run wrote its results (UTC ticks of summary.json), telling one run's files from the next's; 0 until a
    /// finished run has reported them. A selection records it and refuses results with another stamp.
    /// </summary>
    public long ResultStamp { get; init; }

    /// <summary>Whether the run deconvolved the latents' population density (<see cref="DensityPath"/>).</summary>
    public bool HasDensity { get; init; }

    /// <summary>
    /// The embedded particles as pca3d wrote them (<see cref="ParticlesPath"/>), otherwise described like the input:
    /// optics, half-sets, poses and every input column, plus their latents, amplitude and validity, and with symmetry
    /// possibly a row per copy. Unknown count: rows may be copies, and a particle limit may have left particles out.
    /// </summary>
    public ParticleSet Particles { get; init; }

    /// <summary>The particle set connected as the input, as it was described to pca3d.</summary>
    public ParticleSet SourceParticles { get; init; }

    /// <summary>The input's tilt-series metadata, unchanged, for particle tilt stacks; null for single images.</summary>
    public TiltSeriesSet TiltSeries { get; init; }

    public string MeanPath => Path.Combine(OutputDirectory, MapName(0));
    /// <summary>Map of component 1 to K.</summary>
    public string ComponentPath(int component) => Path.Combine(OutputDirectory, MapName(component));
    public string HalfMapPath(int half, int channel) => Path.Combine(OutputDirectory, HalfMapName(half, channel));
    public string MaskPath => Path.Combine(OutputDirectory, MaskName);
    public string FscPath => Path.Combine(OutputDirectory, FscName);
    public string ParticlesPath => Path.Combine(OutputDirectory, ParticlesName);
    public string EmbeddingPath => Path.Combine(OutputDirectory, EmbeddingName);
    public string DensityPath => Path.Combine(OutputDirectory, DensityName);
    public string SummaryPath => Path.Combine(OutputDirectory, SummaryName);

    public override IEnumerable<Downloadable> GetDownloadables()
    {
        if (string.IsNullOrEmpty(OutputDirectory))
            yield break;
        yield return new Downloadable("Mean map", "The combined model's mean, regularized by the local prior", MeanPath);
        for (int component = 1; component <= ComponentCount; component++)
            yield return new Downloadable($"Component {component} map",
                LatentSites > 1
                    ? "A generator in the mean's units; each symmetry site adds its rotated copy weighted by that site's latent"
                    : "In the mean's units, so that mean + z · component is a structure",
                ComponentPath(component));
        yield return new Downloadable("Mask", "The mask on the working grid", MaskPath);
        yield return new Downloadable("Half-set FSC", "Masked FSC of the unregularized half-set maps, per channel and shell", FscPath);
        yield return new Downloadable("Particles STAR file", "Embedded particles with their latents", ParticlesPath);
        yield return new Downloadable("Embedding", "Per-particle latents, covariances and evidence (NumPy .npz)", EmbeddingPath);
        if (HasDensity)
            yield return new Downloadable("Population density", "Deconvolved Gaussian mixture of the latents (NumPy .npz)", DensityPath);
        yield return new Downloadable("Summary", "Plan, stages, validation and provenance", SummaryPath);
    }
}
