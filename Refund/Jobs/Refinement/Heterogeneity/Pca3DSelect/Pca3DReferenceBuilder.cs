using Refund.Utils;
using Warp;
using Warp.Headers;
using Warp.Tools;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

/// <summary>
/// Writes each gate's reference map within a memory budget. One site: <c>mean + Σ_k z̄_k component_k</c> at the gate's
/// reference latent z̄; gates go in batches of <c>B = max(1, floor(budget / (box³ · 4)) − 1)</c> maps; a batch reads the
/// mean once, starts every map from it, then reads each component map once into one reused buffer (the "− 1") and adds
/// its share to every map of the batch. With symmetry the structure <c>m + Σ_g h_g·(Σ_k z̄[g·K + k] component_k)</c>
/// (see the layout overload). Maps are read and written slice by slice from those buffers; no rotated copy of a
/// component is ever held.
/// </summary>
internal static class Pca3DReferenceBuilder
{
    public const long DefaultBudgetBytes = 512L * 1024 * 1024;

    /// <summary>Maps built at once for maps of <paramref name="voxels"/> voxels within the budget.</summary>
    public static int BatchSize(long voxels, long memoryBudgetBytes, int gates) =>
        (int)Math.Clamp(memoryBudgetBytes / Math.Max(1, voxels * sizeof(float)) - 1, 1, Math.Max(1, gates));

    /// <param name="pixelSize">Voxel size written into the maps in Å; 0 or less keeps the mean's.</param>
    public static void Write(string meanPath, IReadOnlyList<string> componentPaths, IReadOnlyList<double[]> gateMeans,
        IReadOnlyList<string> outputPaths, double pixelSize, long memoryBudgetBytes = DefaultBudgetBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(componentPaths);
        ArgumentNullException.ThrowIfNull(gateMeans);
        ArgumentNullException.ThrowIfNull(outputPaths);
        if (gateMeans.Count != outputPaths.Count)
            throw new ArgumentException("Every selection needs one output path.", nameof(outputPaths));
        if (gateMeans.Any(z => z == null || z.Length != componentPaths.Count))
            throw new ArgumentException($"Every selection's mean latent needs {componentPaths.Count} components.", nameof(gateMeans));
        if (gateMeans.Count == 0)
            return;

        var meanHeader = MapHeader.ReadFromFile(meanPath);
        int3 dims = meanHeader.Dimensions;
        float writtenPixelSize = (float)(pixelSize > 0 ? pixelSize : meanHeader.PixelSize.X);
        int batch = BatchSize(dims.Elements(), memoryBudgetBytes, gateMeans.Count);
        float[][] component = null;
        for (int first = 0; first < gateMeans.Count; first += batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(batch, gateMeans.Count - first);
            var maps = new float[count][][];
            maps[0] = Read(meanPath, dims, null);
            for (int b = 1; b < count; b++)
                maps[b] = maps[0].Select(slice => (float[])slice.Clone()).ToArray();
            for (int k = 0; k < componentPaths.Count; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                component = Read(componentPaths[k], dims, component);
                for (int b = 0; b < count; b++)
                {
                    double z = gateMeans[first + b][k];
                    if (z == 0)
                        continue;
                    float[][] map = maps[b];
                    for (int s = 0; s < map.Length; s++)
                    {
                        float[] slice = map[s], add = component[s];
                        for (int i = 0; i < slice.Length; i++)
                            slice[i] += (float)(z * add[i]);
                    }
                }
            }
            for (int b = 0; b < count; b++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteMap(outputPaths[first + b], maps[b], dims, writtenPixelSize);
                maps[b] = null;
            }
        }
    }

    /// <summary>
    /// Writes each gate's reference map, the structure <c>S(z) = m + Σ_g h_g·(Σ_k z[g·K + k]·V_k)</c> at its reference
    /// latent z (D values; null for the mean itself). One site: exactly <see cref="Write(string, IReadOnlyList{string},
    /// IReadOnlyList{double[]}, IReadOnlyList{string}, double, long, CancellationToken)"/>. With symmetry, premixed
    /// when the K component maps fit the budget beside a batch of B ≥ 1 outputs and one scratch map
    /// (<c>(K + B + 1)·N³·4 ≤ budget</c>): they are read once, and for every gate and site with a nonzero coefficient
    /// one scratch map <c>W = Σ_k z[g·K + k]·V_k</c> is rotated into the output. Otherwise outputs go in batches as
    /// for one site, each component map read once per batch and rotated into every output per (gate, site). Exact
    /// operators gather voxels; the others interpolate trilinearly, reading zero outside the box. Maps must be cubic.
    /// </summary>
    /// <returns>The sites rotated exactly and by trilinear interpolation.</returns>
    public static (int Exact, int Trilinear) Write(string meanPath, IReadOnlyList<string> componentPaths, Pca3DLatentLayout layout,
        IReadOnlyList<double[]> referenceLatents, IReadOnlyList<string> outputPaths, double pixelSize,
        long memoryBudgetBytes = DefaultBudgetBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(componentPaths);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(referenceLatents);
        ArgumentNullException.ThrowIfNull(outputPaths);
        int K = componentPaths.Count, G = layout.Sites;
        if (layout.Generators != K)
            throw new ArgumentException($"The layout has {layout.Generators} generators, but there are {K} component maps.", nameof(layout));
        if (referenceLatents.Count != outputPaths.Count)
            throw new ArgumentException("Every selection needs one output path.", nameof(outputPaths));
        if (referenceLatents.Any(z => z != null && z.Length != layout.Dimension))
            throw new ArgumentException($"Every selection's reference latent needs {layout.Dimension} values.", nameof(referenceLatents));
        int exact = layout.Exact.Count(e => e), trilinear = G - exact;
        if (G == 1)
        {
            Write(meanPath, componentPaths, referenceLatents.Select(z => z ?? new double[K]).ToArray(), outputPaths, pixelSize,
                memoryBudgetBytes, cancellationToken);
            return (exact, trilinear);
        }
        if (referenceLatents.Count == 0)
            return (exact, trilinear);

        var meanHeader = MapHeader.ReadFromFile(meanPath);
        int3 dims = meanHeader.Dimensions;
        if (dims.X != dims.Y || dims.X != dims.Z)
            throw new InvalidDataException($"With symmetry the maps must be cubic, but the mean is {dims.X}×{dims.Y}×{dims.Z}.");
        int n = dims.X;
        float writtenPixelSize = (float)(pixelSize > 0 ? pixelSize : meanHeader.PixelSize.X);
        var plans = Enumerable.Range(0, G).Select(g => Pca3DSymmetry.PrepareRotation(layout.Operators[g], n, layout.Exact[g])).ToArray();
        long mapBytes = Math.Max(1, dims.Elements() * sizeof(float));
        long premixedBatch = memoryBudgetBytes / mapBytes - K - 1;
        int gates = referenceLatents.Count;

        if (premixedBatch >= 1)
        {
            int batch = (int)Math.Min(premixedBatch, gates);
            var components = new float[K][][];
            for (int k = 0; k < K; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                components[k] = Read(componentPaths[k], dims, null);
            }
            var scratch = Enumerable.Range(0, n).Select(_ => new float[n * n]).ToArray();
            for (int first = 0; first < gates; first += batch)
            {
                int count = Math.Min(batch, gates - first);
                var maps = new float[count][][];
                maps[0] = Read(meanPath, dims, null);
                for (int b = 1; b < count; b++)
                    maps[b] = maps[0].Select(slice => (float[])slice.Clone()).ToArray();
                for (int b = 0; b < count; b++)
                {
                    var z = referenceLatents[first + b];
                    if (z == null) continue;
                    for (int g = 0; g < G; g++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        bool any = false;
                        for (int k = 0; k < K; k++)
                            any |= z[g * K + k] != 0;
                        if (!any) continue;
                        for (int s = 0; s < n; s++)
                        {
                            float[] target = scratch[s];
                            for (int i = 0; i < target.Length; i++)
                            {
                                double sum = 0;
                                for (int k = 0; k < K; k++)
                                    sum += z[g * K + k] * components[k][s][i];
                                target[i] = (float)sum;
                            }
                        }
                        Pca3DSymmetry.GatherAdd(maps[b], scratch, plans[g], 1.0);
                    }
                }
                for (int b = 0; b < count; b++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteMap(outputPaths[first + b], maps[b], dims, writtenPixelSize);
                    maps[b] = null;
                }
            }
            return (exact, trilinear);
        }

        // Too little memory to keep the components: R2's batches, one gather-add per (gate, site, component).
        int fallback = BatchSize(dims.Elements(), memoryBudgetBytes, gates);
        float[][] component = null;
        for (int first = 0; first < gates; first += fallback)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(fallback, gates - first);
            var maps = new float[count][][];
            maps[0] = Read(meanPath, dims, null);
            for (int b = 1; b < count; b++)
                maps[b] = maps[0].Select(slice => (float[])slice.Clone()).ToArray();
            for (int k = 0; k < K; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                component = Read(componentPaths[k], dims, component);
                for (int b = 0; b < count; b++)
                {
                    var z = referenceLatents[first + b];
                    if (z == null) continue;
                    for (int g = 0; g < G; g++)
                        if (z[g * K + k] != 0)
                            Pca3DSymmetry.GatherAdd(maps[b], component, plans[g], z[g * K + k]);
                }
            }
            for (int b = 0; b < count; b++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteMap(outputPaths[first + b], maps[b], dims, writtenPixelSize);
                maps[b] = null;
            }
        }
        return (exact, trilinear);
    }

    /// <summary>A map's slices, into <paramref name="reuse"/> when given; every map must have the mean's dimensions.</summary>
    private static float[][] Read(string path, int3 dims, float[][] reuse)
    {
        var header = MapHeader.ReadFromFile(path);
        if (header.Dimensions != dims)
            throw new InvalidDataException(
                $"{Path.GetFileName(path)} is {header.Dimensions.X}×{header.Dimensions.Y}×{header.Dimensions.Z}, but the mean is {dims.X}×{dims.Y}×{dims.Z}.");
        return IOHelper.ReadMapFloat(path, reuseBuffer: reuse);
    }

    /// <summary>A float32 MRC with its value range in the header, as <see cref="Image.WriteMRC(string, float, bool, HeaderMRC)"/>
    /// writes it with statistics, but straight from the slices.</summary>
    private static void WriteMap(string path, float[][] slices, int3 dims, float pixelSize)
    {
        float min = float.MaxValue, max = float.MinValue;
        foreach (float[] slice in slices)
        {
            var (sliceMin, sliceMax) = Image.MinMax(slice);
            min = MathF.Min(min, sliceMin);
            max = MathF.Max(max, sliceMax);
        }
        var header = new HeaderMRC
        {
            PixelSize = new float3(pixelSize),
            Dimensions = dims,
            MinValue = min,
            MaxValue = max,
        };
        IOHelper.WriteMapFloat(path, header, slices);
    }
}
