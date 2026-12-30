using System.Globalization;
using System.Text.Json;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Refinement.Refinement3D.BeamRefine3D;
using Refund.UIFields;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;

// Overrides of BeamParticleJob members live in this separate partial declaration: the read-only wrapper generator
// wraps the public properties of the [GenerateReadOnly] declaration only, and wrapping these would hide
// ReadOnlyBeamParticleJob's own accessors (CS0108). Those accessors call the same virtual members, so nothing changes.
public partial class BeamPca3D
{
    public override bool SupportsAlignment => false;
    // pca3d's own first-stage resolution is optional (StartResolution).
    public override bool UsesInitialResolution => false;
    // Only tilt series use it, for the overlap of neighboring tilts' samples.
    public override bool ShowParticleDiameter => IsTiltSeries;
}

/// <summary>
/// Continuous heterogeneity as 3-D principal components at the poses of a converged refinement, with
/// <c>beam pca3d</c>. There are no iterations: the run writes every result at its end into the flat folder beam/
/// (a symmetric mean and K generator maps, the half-set FSC, the particles with their latents, the per-particle
/// embedding and, unless skipped, the deconvolved population density), and <c>summary.json</c> last. Under a point
/// group of G operators each particle has G·K latents, one generator coordinate per symmetry site. The expanded view
/// explores the results in the browser.
/// </summary>
[GenerateReadOnly]
public partial class BeamPca3D : BeamParticleJob
{
    public const string PortOutModel = "Model";

    public override string TypeGuid => "5f2c9a71-3b84-4e0d-9c6a-2e81d7b4f053";
    public override string TypeCategory => "💥 Beam.💥 PCA 3D";
    public override string TypeName => "💥 3D principal components";
    public override string TypeNameShort => "💥 PCA3D";
    public override string TypeDescription => "Map continuous heterogeneity as 3D principal components at the poses of a converged refinement, with Beam";
    public override string CommandName => "beam pca3d";
    public override Type ExpandedViewType => typeof(BeamPca3DExpandedView);
    // The mean's orthoslice atlas, as for imported maps.
    public override int2 CardSquareCount { get; set; } = new(3, 1);
    public override bool IsIterative => false;
    // One flat set of final results: nothing to clean.
    public override Refund.Services.Storage.IntermediateRule IntermediateRule => null;

    /// <summary>
    /// Every attempt starts from an empty job folder (Relay resets it before staging), but a scheduler that requeues
    /// the script runs it again without Relay; Beam refuses to start beside earlier pca3d outputs, so the script
    /// removes them first.
    /// </summary>
    public override string CommandPrefix =>
        $"rm -f -- {ShellQuote(BeamDirectory)}/pca3d_* {ShellQuote(BeamDirectory)}/summary.json; " + base.CommandPrefix;

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    [UiFieldGroup("Principal components", -1)]
    [UiInt("components", "Components", min: 1, max: 100,
        helpText: "Number of principal components to fit.")]
    [RelayProperty] public int Components { get; set; } = 4;

    /// <summary>What the components and symmetry cost per particle (read-only; Beam's own warning comes with the run).</summary>
    [UiStatic("", "Latent coordinates",
        helpText: "Coordinates Beam fits for each particle: one per component at every symmetry-related copy. " +
                  "They are solved jointly with the particle's amplitude, so the cost per view, and the memory of the latent covariances, " +
                  "grow with the square of sites × components.")]
    public string LatentCoordinates => DescribeLatentCoordinates(Pca3DSymmetry.GroupOrder(Symmetry), Components, InputParticles());

    /// <summary>
    /// Particles the run will embed: the connected sets' count, capped by <see cref="MaximumParticles"/>; null while
    /// any set's count is unknown.
    /// </summary>
    private long? InputParticles()
    {
        long total = 0;
        foreach (var source in ParticleInputs.Sources(PortsIn["Particles"]))
        {
            if (source.Resource is not { ParticleCount: > 0 } particles) return null;
            total += particles.ParticleCount;
        }
        if (total == 0) return null;
        return MaximumParticles is { } maximum ? Math.Min(total, maximum) : total;
    }

    /// <summary>
    /// Host memory of Beam's per-particle latent covariances at the embedding's peak, in GB (2³⁰ bytes, as
    /// <see cref="BeamParticleJob.Memory"/>): 8 arrays of N·D² float64 values (beam.pca3d.closure.embedding_bytes).
    /// </summary>
    internal static double EmbeddingMemoryGb(int sites, int components, long particles)
    {
        double D = (double)sites * components;
        return 8 * particles * D * D * 8 / (1L << 30);
    }

    [UiDecimal("resolution", "Resolution", min: 1, max: 1000, stepSize: 0.1, unit: "Å",
        helpText: "Finest resolution the components describe. Particles are Fourier-cropped so that it lies at 2/3 of Nyquist.")]
    [RelayProperty] public decimal Resolution { get; set; } = 10;

    [UiBool("density", "Population density",
        helpText: "Deconvolve the population density of the latents: a Gaussian mixture sized by half-set cross-validation. Takes a few minutes.")]
    [RelayProperty] public bool Density { get; set; }

    [UiIntNullable("maximum-particles", "Maximum particles", min: 4, max: int.MaxValue, isAdvanced: true,
        helpText: "Optional random subset for quick trials. Particles outside it are in none of the outputs.")]
    [RelayProperty] public int? MaximumParticles { get; set; }

    [UiInt("seed", "Random seed", min: 0, max: int.MaxValue, isAdvanced: true,
        helpText: "Random seed for the half-sets, the particle subset, the random starts, the batch order and the density estimate.")]
    [RelayProperty] public int Seed { get; set; }

    [UiFieldGroup("Schedule", 2)]
    [UiDecimalNullable("initial-resolution", "Initial resolution", min: 1, max: 1000, stepSize: 0.1, unit: "Å", isAdvanced: true,
        helpText: "Resolution of the first stage; later stages go finer as the half-set FSC allows. Empty uses 30 Å, or Resolution if that is coarser.")]
    [RelayProperty] public decimal? StartResolution { get; set; }

    [UiInt("stages", "Maximum stages", min: 1, max: 1000, isAdvanced: true,
        helpText: "Most resolution stages. After at least four, fitting stops once two stages in a row did not reach a finer resolution.")]
    [RelayProperty] public int Stages { get; set; } = 12;

    [UiInt("stage-epochs", "Epochs per stage", min: 1, max: 1000, isAdvanced: true,
        helpText: "Passes over the particles in each stage.")]
    [RelayProperty] public int StageEpochs { get; set; } = 5;

    [UiInt("combined-epochs", "Full-set epochs", min: 1, max: 1000, isAdvanced: true,
        helpText: "Epochs of the final model, fitted to every particle under the Noise2Noise local prior.")]
    [RelayProperty] public int CombinedEpochs { get; set; } = 5;

    // ---- Results of a finished run, read once from summary.json ----

    /// <summary>Edge of the cubic working grid in pixels; 0 before the run has finished.</summary>
    [RelayProperty, Clearable] public int WorkingGridBox { get; set; }

    /// <summary>Voxel size of the working grid in Å; 0 before the run has finished.</summary>
    [RelayProperty, Clearable] public decimal WorkingPixelSize { get; set; }

    /// <summary>
    /// Operators of the symmetry's point group (G), as the finished run reports it; 0 before. Results of an older Beam
    /// have a row per symmetry copy, told apart by their copy column, never by striding by G.
    /// </summary>
    [RelayProperty, Clearable] public int SymmetryOperators { get; set; }

    /// <summary>Particle images embedded, after any random subset; 0 before the run has finished.</summary>
    [RelayProperty, Clearable] public int EmbeddedParticles { get; set; }

    /// <summary>Whether the finished run wrote the population density (summary.json says so and the file exists).</summary>
    [RelayProperty, Clearable] public bool HasDensityResult { get; set; }

    /// <summary>Half-set FSC 0.143 resolution in Å of the mean (first) and each component; null where unresolved.</summary>
    [RelayProperty, Clearable] public double?[] HalfSetResolutions { get; set; } = [];

    /// <summary>
    /// Last significant half-set FSC shell of the mean (first) and each component, -1 where unknown. Channels below
    /// <see cref="Pca3DModel.NullArtefactShell"/> likely describe noise.
    /// </summary>
    [RelayProperty, Clearable] public int[] HalfSetControlShells { get; set; } = [];

    /// <summary>Beam's own "resolved" flag per FSC channel (mean first); null where the summary has none.</summary>
    [RelayProperty, Clearable] public bool?[] HalfSetResolved { get; set; } = [];

    /// <summary>Whether a channel's resolution is limited by the final band ("≤ X Å"), mean first; null where unknown.</summary>
    [RelayProperty, Clearable] public bool?[] HalfSetBandLimited { get; set; } = [];

    /// <summary>
    /// The mask that measured each channel's FSC, mean first: "channel" (its own automatic mask) or "solvent"; null where
    /// the summary does not say (Beam before per-channel masks measured every channel in the solvent mask).
    /// </summary>
    [RelayProperty, Clearable] public string[] HalfSetMasks { get; set; } = [];

    /// <summary>That mask's effective share of the box per channel, mean first; null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] HalfSetMaskFractions { get; set; } = [];

    /// <summary>When the finished run wrote summary.json (UTC ticks), telling one run's files from the next's.</summary>
    [RelayProperty, Clearable] public long ResultStamp { get; set; }

    /// <summary>
    /// "closure" (one row per particle with G·K site-major latents) or "copies" (an older Beam: a row per symmetry
    /// copy); null for results collected before Relay read it (they are read again from summary.json once).
    /// </summary>
    [RelayProperty, Clearable] public string ResultFormat { get; set; }

    /// <summary>The sites G of the latent layout (1 for copies); 0 before.</summary>
    [RelayProperty, Clearable] public int LatentSites { get; set; }

    /// <summary>The run's own K (generator maps); 0 before. The editable <see cref="Components"/> can change later.</summary>
    [RelayProperty, Clearable] public int LatentGenerators { get; set; }

    /// <summary>The run's point group, as Beam reports it; null before.</summary>
    [RelayProperty, Clearable] public string SymmetryGroup { get; set; }

    /// <summary>Latent columns per particle D (G·K for closure results, K for copies); 0 before.</summary>
    [RelayProperty, Clearable] public int LatentDimension { get; set; }

    /// <summary>The run's symmetry operators, G·9 values (row-major), identity first; empty for copies.</summary>
    [RelayProperty, Clearable] public double[] SymmetryMatrices { get; set; } = [];

    /// <summary>Per generator, Beam's closure rank (eigenvalues ≥ 0.1·max of the orbit Gram); -1 where unknown.</summary>
    [RelayProperty, Clearable] public int[] ClosureRank { get; set; } = [];

    /// <summary>Per generator, cos(h_0 X, h_g X) for every site g: K·G values (generator-major); null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] ClosureGram { get; set; } = [];

    /// <summary>Per generator, the orbit Gram's normalised spectrum: K·G values; null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] ClosureSpectrum { get; set; } = [];

    /// <summary>Per generator, the largest |cos| with another generator's copies; null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] CrossClosureOverlap { get; set; } = [];

    /// <summary>
    /// Per generator, the largest |corr| with any generator at another site in the posterior moments (null without
    /// symmetry or where unknown). A diagnostic, never a measure of cooperativity.
    /// </summary>
    [RelayProperty, Clearable] public double?[] CrossSiteCorrelation { get; set; } = [];

    /// <summary>Per generator, its masked energy relative to the mean's; null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] MaskedEnergy { get; set; } = [];

    /// <summary>Beam's warnings, as it printed them.</summary>
    [RelayProperty, Clearable] public string[] BeamWarnings { get; set; } = [];

    /// <summary>Seconds per phase: band, Noise2Noise, combined, validation, writing, density, total; null where unknown.</summary>
    [RelayProperty, Clearable] public double?[] Timings { get; set; } = [];

    /// <summary>Particles with a valid embedding; -1 where unknown.</summary>
    [RelayProperty, Clearable] public int ValidEmbeddings { get; set; } = -1;

    /// <summary>Which latents the particle STAR holds ("population", ...); null where unknown.</summary>
    [RelayProperty, Clearable] public string StarLatents { get; set; }

    /// <summary>The run's particle modality as Beam names it ("tilt series", "single images"); null where unknown.</summary>
    [RelayProperty, Clearable] public string ResultModality { get; set; }

    /// <summary>Whether the results' particles are tilt series: Beam's modality once known, else the connected input
    /// when it is one; null when unknown.</summary>
    public bool? ResultTiltSeries => ResultModality is { } modality
        ? modality.Contains("tilt", StringComparison.OrdinalIgnoreCase)
        : IsTiltSeries ? true : null;

    /// <summary>The K of the results: the run's own once known, else the job's field.</summary>
    public int ResultGenerators => LatentGenerators > 0 ? LatentGenerators : Components;

    /// <summary>The point group of the results: the run's own once known, else the job's field.</summary>
    public string ResultSymmetry => string.IsNullOrEmpty(SymmetryGroup) ? Symmetry : SymmetryGroup;

    /// <summary>Whether the results were collected before Relay read their layout, and need summary.json read again.</summary>
    public bool NeedsResultsRead => HasRunToCompletion && ResultFormat == null;

    // ---- Beam's file names, in the flat output folder ----

    public string MapPath(int channel) => Path.Combine(BeamDirectory, Pca3DModel.MapName(channel));
    public string HalfMapPath(int half, int channel) => Path.Combine(BeamDirectory, Pca3DModel.HalfMapName(half, channel));
    public string MaskPath => Path.Combine(BeamDirectory, Pca3DModel.MaskName);
    public string FscPath => Path.Combine(BeamDirectory, Pca3DModel.FscName);
    public string ParticlesPath => Path.Combine(BeamDirectory, Pca3DModel.ParticlesName);
    public string EmbeddingPath => Path.Combine(BeamDirectory, Pca3DModel.EmbeddingName);
    public string DensityPath => Path.Combine(BeamDirectory, Pca3DModel.DensityName);
    public string SummaryPath => Path.Combine(BeamDirectory, Pca3DModel.SummaryName);

    /// <summary>Whether the explorer can open: the run published its results and Relay collected them.</summary>
    public bool HasResults => Status == JobStatus.Finished && HasRunToCompletion;

    public BeamPca3D()
    {
        BatchSize = 256;
        // One refined particle set with its consensus map and mask: poses from different refinements don't share a frame.
        PortsIn = new(new Dictionary<string, PortIn>
        {
            ["Particles"] = new(this, typeof(ParticleSet), "Particles", "Refined particles", 1, 1),
            ["Reference"] = new(this, typeof(MapList), "Reference", "Consensus map", 1, 1),
            ["Mask"] = new(this, typeof(Mask), "Mask", "Refinement mask", 1, 1),
            ["TiltSeries"] = new(this, typeof(TiltSeriesSet), "TiltSeries", "Tilt-series metadata", 0, 1)
        });
        PortsIn["Reference"].SingleClassDelegate = _ => true;
        PortsOut = new(new Dictionary<string, PortOut>
        {
            [PortOutModel] = new(this, typeof(Pca3DModel), PortOutModel, "Principal components", GetModel)
        });
    }

    /// <summary>The model and everything a particle selection needs, described without reading files.</summary>
    private Pca3DModel GetModel(int iteration)
    {
        var input = ParticleInputs.Describe(PortsIn["Particles"]);
        if (input == null) return null;
        var particles = input.Copy();
        particles.ParticlesSingleStarPath = ParticlesPath;
        particles.ParticlesMultiStarDirectory = "";
        particles.ToMultiStarPath = null;
        particles.TomogramsStarPath = particles.OptimisationSetStarPath = null;
        // Rows may be symmetry copies (older Beam), and a particle limit may have left particles out.
        particles.ItemCount = null;
        return new Pca3DModel
        {
            OutputDirectory = BeamDirectory,
            // The run's own K and group: the job's fields can be edited after it finished.
            ComponentCount = ResultGenerators,
            Symmetry = ResultSymmetry,
            SymmetryOperators = SymmetryOperators,
            ResultFormat = ResultFormat,
            LatentSites = LatentSites,
            LatentDimension = LatentDimension,
            Box = WorkingGridBox,
            PixelSize = WorkingPixelSize,
            HasDensity = HasDensityResult,
            ResultStamp = ResultStamp,
            Particles = particles,
            SourceParticles = input,
            TiltSeries = IsTiltSeries ? PortsIn["TiltSeries"].GetSingleResource<TiltSeriesSet>()?.Copy() : null
        };
    }

    // pca3d publishes no refined map; its one output is the model.
    protected override MapList GetMaps(int iteration) => null;

    public override Dictionary<string, List<string>> ValidatePortInputs()
    {
        var errors = base.ValidatePortInputs();
        foreach (var source in ParticleInputs.Sources(PortsIn["Particles"]))
            if (source.Resource is { } particles && (!particles.HasAngles || !particles.HasShifts))
                AddPortValidationError(errors, "Particles", "Principal components need the orientations and shifts of a converged refinement.");
        var maps = PortsIn["Reference"].GetSingleResource<MapList>();
        if (maps != null && (maps.Maps.Count != 1 || maps.Maps[0].GetAverageOrSimilar() == null))
            AddPortValidationError(errors, "Reference", "Connect the one consensus map of the same refinement.");
        return errors;
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (Components < 1) errors[nameof(Components)] = "At least one component is required.";
        if (Resolution <= 0) errors[nameof(Resolution)] = "Resolution must be positive.";
        if (StartResolution is { } start && (start <= 0 || start < Resolution))
            errors[nameof(StartResolution)] = "The initial resolution must be positive and no finer than the resolution.";
        if (MaximumParticles is < 4) errors[nameof(MaximumParticles)] = "Maximum particles must be at least four or empty.";
        if (Seed < 0) errors[nameof(Seed)] = "The random seed must not be negative.";
        if (Stages < 1 || StageEpochs < 1 || CombinedEpochs < 1)
            errors[nameof(Stages)] = "Stages and epochs must be positive.";
        if (IsTiltSeries && ParticleDiameter < 1) errors[nameof(ParticleDiameter)] = "Particle diameter must be positive.";
        if (!errors.ContainsKey(nameof(Memory)) && Components >= 1 && Pca3DSymmetry.GroupOrder(Symmetry) is { } sites &&
            InputParticles() is { } particles && EmbeddingMemoryGb(sites, Components, particles) is var embedding && embedding >= Memory)
            errors[nameof(Memory)] = $"The embedding's latent covariances alone take about {Math.Ceiling(embedding).ToString("N0", CultureInfo.InvariantCulture)} GB " +
                                     $"for {particles.ToString("N0", CultureInfo.InvariantCulture)} particles. Raise the host memory, or lower the components or the maximum particles.";
        if (!errors.ContainsKey(nameof(AdditionalArguments)))
        {
            var custom = BeamWrapper.ParseArguments(AdditionalArguments);
            if (custom.Keys.FirstOrDefault(name => name is "dry-run" or "quiet" or "h" or "help") is { } name)
                errors[nameof(AdditionalArguments)] = $"--{name} would leave the job without its results or log.";
            else if (custom.ContainsKey("components"))
                errors[nameof(AdditionalArguments)] = "Set the number of components using the job field.";
        }
        return errors;
    }

    protected override void AddReferenceArguments(Dictionary<string, string> args) =>
        args["reference"] = PortsIn["Reference"].GetSingleResource<MapList>()?.Maps.SingleOrDefault()?.GetAverageOrSimilar()
            ?? throw new InvalidOperationException("Connect the consensus map.");

    // The run's settings are fields; the base adds the mask, which pca3d requires.
    protected override void AddRunArguments(Dictionary<string, string> args)
    {
        if (PortsIn["Mask"].Count == 0) throw new InvalidOperationException("Connect the refinement's mask.");
    }

    // Everything the explorer and the model need; the half maps are there too but nothing in Relay reads them. Once
    // the results are collected, the run's own K, whatever the field says now.
    protected override IEnumerable<string> RequiredIterationFiles(int iteration) =>
        Enumerable.Range(0, ResultGenerators + 1).Select(MapPath).Concat([MaskPath, FscPath, ParticlesPath, EmbeddingPath, SummaryPath]);

    /// <summary>Whether pca3d has published every result (it writes summary.json last).</summary>
    /// <remarks>
    /// Read from a listing of the output folder: listing makes an NFS client revalidate the folder, which drops the
    /// "not found" it cached for summary.json while the run was writing. Looking a file up by name, even opening it,
    /// can keep returning that cached answer for up to a minute after the file appears.
    /// </remarks>
    internal bool HasFinalOutputs()
    {
        HashSet<string> present;
        try { present = Directory.EnumerateFiles(BeamDirectory).Select(Path.GetFileName).ToHashSet(); }
        catch (DirectoryNotFoundException) { return false; }
        return RequiredIterationFiles(0).All(path => present.Contains(Path.GetFileName(path)));
    }

    /// <summary>How long a successful run's last collection waits for its results to become visible.</summary>
    internal TimeSpan FinalOutputsWait { get; set; } = TimeSpan.FromSeconds(90);

    internal TimeSpan FinalOutputsPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    // pca3d writes every result in its last seconds, and a shared filesystem can show them to Relay later than that.
    public override async Task AwaitFinalOutputsAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + FinalOutputsWait;
        while (!HasRunToCompletion && !HasFinalOutputs() && DateTime.UtcNow < deadline)
            await Task.Delay(FinalOutputsPollInterval, cancellationToken);
    }

    // The one "iteration" is the final result.
    internal override int[] CommittedIterations() => HasFinalOutputs() ? [0] : [];

    // The input's tilt-series metadata passes through unchanged.
    protected override bool HasPublishedTiltMetadata(int iteration) => false;

    // One log: pca3d has stages and epochs, but no iterations.
    protected override int? LogIteration(string line) => null;

    // The results whose card failed, by stamp, so a failing Bakery runs once per set of results rather than on every
    // tick. Not saved: a restarted Relay or a manual finalization tries again.
    private long? _cardFailedStamp;

    public override Action TrackProgressResults()
    {
        // Results appear once, when the run ends: collect them once, then make the card once.
        if (HasRunToCompletion && VisAvailableIteration >= 0) return null;
        long stamp = ResultStamp;
        Action results = HasRunToCompletion ? null : CollectResults(out stamp);
        if (!HasRunToCompletion && results == null) return null;
        bool card = BakeCard(stamp);
        if (results == null && !card) return null;
        return () =>
        {
            results?.Invoke();
            if (card) VisAvailableIteration = 0;
        };
    }

    /// <summary>The update that records a finished run's results, or null before they are published.</summary>
    /// <param name="stamp">The results' <see cref="ResultStamp"/>.</param>
    private Action CollectResults(out long stamp)
    {
        stamp = 0;
        if (!HasFinalOutputs()) return null;
        var summary = Pca3DSummary.Read(SummaryPath);
        // D13: a rerun without density can leave an earlier density file behind; the summary says whether it is this run's.
        bool density = summary.HasDensity && File.Exists(DensityPath);
        long written = stamp = File.GetLastWriteTimeUtc(SummaryPath).Ticks;
        return () =>
        {
            ApplySummary(summary, density);
            ResultStamp = written;
            LastCommittedIteration = 0;
            HasRunToCompletion = true;
        };
    }

    /// <summary>
    /// Reads a finished run's summary.json (and whether its density is there) for <see cref="ApplyResultsRead"/>; null
    /// when the summary is gone. Reads files: call it outside the data lock.
    /// </summary>
    internal static (Pca3DSummary Summary, bool Density)? ReadResults(string summaryPath, string densityPath)
    {
        if (!File.Exists(summaryPath)) return null;
        var summary = Pca3DSummary.Read(summaryPath);
        return (summary, summary.HasDensity && File.Exists(densityPath));
    }

    /// <summary>
    /// Records a summary read again for results collected before Relay read their layout
    /// (<see cref="NeedsResultsRead"/>); false, changing nothing, for current results.
    /// </summary>
    internal bool ApplyResultsRead(Pca3DSummary summary, bool density)
    {
        if (!NeedsResultsRead) return false;
        ApplySummary(summary, density);
        return true;
    }

    /// <summary>Records what Relay keeps of a summary (not the stamp or the completion).</summary>
    private void ApplySummary(Pca3DSummary summary, bool density)
    {
        WorkingGridBox = summary.Box;
        WorkingPixelSize = summary.PixelSize;
        SymmetryOperators = summary.SymmetryOperators;
        EmbeddedParticles = summary.Particles;
        HalfSetResolutions = summary.HalfSetResolutions;
        HalfSetControlShells = summary.HalfSetControlShells;
        HalfSetResolved = summary.HalfSetResolved;
        HalfSetBandLimited = summary.HalfSetBandLimited;
        HalfSetMasks = summary.HalfSetMasks;
        HalfSetMaskFractions = summary.HalfSetMaskFractions;
        HasDensityResult = density;
        ResultFormat = summary.Format;
        LatentSites = summary.LatentSites;
        LatentGenerators = summary.LatentGenerators;
        SymmetryGroup = summary.Group;
        LatentDimension = summary.LatentDimension;
        SymmetryMatrices = summary.SymmetryMatrices;
        ClosureRank = summary.ClosureRank;
        ClosureGram = summary.ClosureGram;
        ClosureSpectrum = summary.ClosureSpectrum;
        CrossClosureOverlap = summary.CrossClosureOverlap;
        CrossSiteCorrelation = summary.CrossSiteCorrelation;
        MaskedEnergy = summary.MaskedEnergy;
        BeamWarnings = summary.Warnings;
        Timings = summary.Timings;
        ValidEmbeddings = summary.ValidEmbeddings;
        StarLatents = summary.StarLatents;
        ResultModality = summary.Modality;
    }

    /// <summary>
    /// The latent layout of the collected results: their sites, K, operators and the sign characters of their closure
    /// statistics (contract §2.2). Copies and one-site results have a one-site layout; closure results with several
    /// sites but no usable operators are an error, never quietly one site (contract §2.1).
    /// </summary>
    internal Pca3DLatentLayout ResultLayout() =>
        ResultLayout(ResultGenerators, LatentSites, ResultFormat, SymmetryMatrices, ClosureRank, ClosureGram, ResultSymmetry);

    /// <summary><see cref="ResultLayout()"/> of recorded results (a read-only job's, say). Throws
    /// <see cref="InvalidDataException"/> when the operators are missing, of the wrong shape or not a group.</summary>
    internal static Pca3DLatentLayout ResultLayout(int generators, int sites, string format, double[] matrices, int[] rank,
        double?[] gram, string group)
    {
        int K = Math.Max(1, generators);
        if (format != "closure" || sites <= 1)
            return Pca3DLatentLayout.Single(K, format is "copies" or "closure" ? format : "plain");
        if (matrices is not { Length: > 0 } m)
            throw new InvalidDataException($"summary.json gives {sites} symmetry sites but no usable symmetry operators.");
        if (m.Length != sites * 9)
            throw new InvalidDataException($"summary.json gives {sites} symmetry sites but {m.Length} operator values, not {sites * 9}.");
        if (!m.All(double.IsFinite))
            throw new InvalidDataException("summary.json holds a symmetry operator value that is not a finite number.");
        var operators = Enumerable.Range(0, sites).Select(g => m.AsSpan(g * 9, 9).ToArray()).ToArray();
        var structure = Pca3DLatentLayout.FromOperators(operators, K, "closure", group: group);
        var (characters, status) = Pca3DSymmetry.ClosureCharacters(structure.Table, sites, K, rank, gram);
        return Pca3DLatentLayout.FromOperators(operators, K, "closure", characters.Select(c => (int)c).ToArray(), group, status);
    }

    /// <summary>
    /// The read-only cost line: "2 sites × 3 components = 6 per particle; the cost per view grows as (1 + 6)² = 49;
    /// the explorer opens up to 67,108,864 particles", with the embedding's host memory when
    /// <paramref name="particles"/> is known and it takes at least 1 GB. <paramref name="sites"/> null: a group Relay
    /// cannot name the order of.
    /// </summary>
    internal static string DescribeLatentCoordinates(int? sites, int components, long? particles = null)
    {
        if (components < 1)
            return "";
        string Plural(int n, string word) => $"{n.ToString("N0", CultureInfo.InvariantCulture)} {word}{(n == 1 ? "" : "s")}";
        if (sites is not { } G)
            return $"{Plural(components, "component")} at every symmetry site; the cost per view grows with the square of sites × components";
        long D = (long)G * components;
        long cost = (1 + D) * (1 + D);
        long openable = 1610612736L / (4 * D);
        string text = G == 1
            ? $"{Plural(components, "component")} = {D.ToString("N0", CultureInfo.InvariantCulture)} per particle"
            : $"{Plural(G, "site")} × {Plural(components, "component")} = {D.ToString("N0", CultureInfo.InvariantCulture)} per particle";
        text += $"; the cost per view grows as (1 + {D.ToString("N0", CultureInfo.InvariantCulture)})² = {cost.ToString("N0", CultureInfo.InvariantCulture)}";
        if (particles is { } N && EmbeddingMemoryGb(G, components, N) is var memory && memory >= 1)
            text += $"; the embedding's latent covariances take about {memory.ToString("N0", CultureInfo.InvariantCulture)} GB " +
                    $"for {N.ToString("N0", CultureInfo.InvariantCulture)} particles";
        return text + $"; the explorer opens up to {openable.ToString("N0", CultureInfo.InvariantCulture)} particles";
    }

    /// <summary>
    /// The card shows the mean's orthoslices, made once per set of results (<paramref name="stamp"/>). Without it the
    /// card shows the log, so failing is not fatal.
    /// </summary>
    private bool BakeCard(long stamp)
    {
        if (File.Exists(VisCard(0))) return true;
        if (_cardFailedStamp == stamp) return false;
        Directory.CreateDirectory(RelayResultsDirectoryPath);
        try
        {
            BakeryWrapper.MapOrthosliceAtlas(MapPath(0), 1, VisCard(0));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _cardFailedStamp = stamp;
            WriteToLifecycleLog($"The job card could not be made: {ex.Message}").GetAwaiter().GetResult();
            return false;
        }
        if (File.Exists(VisCard(0))) return true;
        _cardFailedStamp = stamp;
        return false;
    }

    /// <summary>
    /// Runs once the scheduler reports success, after the run's last collection. A successful run whose results Relay
    /// did not collect must not end Finished without them, with nothing to explore and no way to collect them later.
    /// Failing instead lets the user finalize the job once the files are visible.
    /// </summary>
    public override Dictionary<string, long> CountOutputItems(CancellationToken cancellationToken = default)
    {
        if (!HasRunToCompletion)
            throw new InvalidOperationException($"Beam pca3d finished, but Relay could not see all its results within " +
                                                $"{FinalOutputsWait.TotalSeconds:0} s. If they are in {BeamDirectory}, " +
                                                "finalize the job.");
        return base.CountOutputItems(cancellationToken);
    }

    public override void FinalizeRun(Action<Job, Action<Job>> updateCallback)
    {
        // There are no intermediate results to fall back on.
        if (!HasFinalOutputs())
            throw new InvalidOperationException("Beam pca3d has not published its results, which it writes only when the run ends.");
        _cardFailedStamp = null; // A manual finalization tries the card again.
        base.FinalizeRun(updateCallback);
    }
}


/// <summary>
/// What Relay keeps of pca3d's summary.json, read tolerantly: missing or unexpected values read as unknown, and keys
/// Relay does not use (<c>canonical_site_operator</c>, <c>final_gauge.cross_site</c>, ...) are ignored.
/// </summary>
/// <remarks>
/// Format: "closure" when the summary has <c>latent_layout</c> or <c>plan.symmetry_sites</c> (one row per particle,
/// G·K site-major latents), else "copies" (an older Beam). G = <c>symmetry.sites</c> ?? <c>plan.symmetry_sites</c> ??
/// <c>plan.symmetry_copies</c> ?? 1, the point group's operator count; the latent layout has G sites for closure
/// results and one for copies. Per-generator statistics come from <c>components[]</c> by channel name.
/// </remarks>
internal sealed record Pca3DSummary
{
    /// <summary>The keys of <c>timings</c>, in the order of <see cref="BeamPca3D.Timings"/>.</summary>
    internal static readonly string[] TimingKeys = ["band", "noise2noise", "combined", "validation", "writing", "density", "total"];

    public int Box { get; init; }
    public decimal PixelSize { get; init; }

    /// <summary>The point group's operator count G, at least 1. Not a count of rows per particle.</summary>
    public int SymmetryOperators { get; init; } = 1;

    /// <summary>Particle images embedded (<c>embedded_particles</c>, else <c>plan.particles</c>).</summary>
    public int Particles { get; init; }

    public double?[] HalfSetResolutions { get; init; } = [];
    public int[] HalfSetControlShells { get; init; } = [];
    public bool?[] HalfSetResolved { get; init; } = [];
    public bool?[] HalfSetBandLimited { get; init; } = [];
    public string[] HalfSetMasks { get; init; } = [];
    public double?[] HalfSetMaskFractions { get; init; } = [];
    public string Format { get; init; } = "copies";
    public string Group { get; init; }
    public int LatentSites { get; init; } = 1;
    public int LatentGenerators { get; init; }
    public int LatentDimension { get; init; }
    public double[] SymmetryMatrices { get; init; } = [];
    public int[] ClosureRank { get; init; } = [];
    public double?[] ClosureGram { get; init; } = [];
    public double?[] ClosureSpectrum { get; init; } = [];
    public double?[] CrossClosureOverlap { get; init; } = [];
    public double?[] CrossSiteCorrelation { get; init; } = [];
    public double?[] MaskedEnergy { get; init; } = [];
    public string[] Warnings { get; init; } = [];
    public double?[] Timings { get; init; } = [];
    public int ValidEmbeddings { get; init; } = -1;
    public string StarLatents { get; init; }

    /// <summary><c>plan.modality</c>: "tilt series" or "single images"; null where unknown.</summary>
    public string Modality { get; init; }

    /// <summary>Whether the run wrote a density (<c>density</c> is an object; D13: the file alone is not proof).</summary>
    public bool HasDensity { get; init; }

    internal static Pca3DSummary Read(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return Read(document.RootElement);
    }

    internal static Pca3DSummary Read(JsonElement root)
    {
        static JsonElement Member(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
        static int? Integer(JsonElement element) =>
            element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value) ? value : null;
        static double? Number(JsonElement element) =>
            element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double value) && double.IsFinite(value) ? value : null;
        static bool? Boolean(JsonElement element) =>
            element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetBoolean() : null;
        static string Text(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        var plan = Member(root, "plan");
        var symmetry = Member(root, "symmetry");
        var layout = Member(root, "latent_layout");
        decimal pixelSize = Member(plan, "pixel_size") is { ValueKind: JsonValueKind.Number } size && size.TryGetDecimal(out decimal pixel)
            ? pixel : 0;

        // half_set_fsc lists {channel: "mean" | "componentNNN", control_shell, resolution: Å or null, resolved,
        // band_limited, fsc_mask: "channel" | "solvent", fsc_mask_fraction} per channel.
        var found = new SortedDictionary<int, (double? Resolution, int Shell, bool? Resolved, bool? BandLimited, string Mask, double? MaskFraction)>();
        if (Member(root, "half_set_fsc") is { ValueKind: JsonValueKind.Array } channels)
            foreach (var channel in channels.EnumerateArray())
            {
                if (ChannelIndex(Text(Member(channel, "channel"))) is not { } index)
                    continue;
                double? resolution = Number(Member(channel, "resolution")) is { } r && r > 0 ? r : null;
                string mask = Text(Member(channel, "fsc_mask")) is { } kind && kind is "channel" or "solvent" ? kind : null;
                double? fraction = Number(Member(channel, "fsc_mask_fraction")) is { } f && f > 0 && f <= 1 ? f : null;
                found[index] = (resolution, Integer(Member(channel, "control_shell")) ?? -1,
                    Boolean(Member(channel, "resolved")), Boolean(Member(channel, "band_limited")), mask, fraction);
            }
        int count = found.Count == 0 ? 0 : found.Keys.Max() + 1;
        var resolutions = new double?[count];
        var shells = Enumerable.Repeat(-1, count).ToArray();
        var resolved = new bool?[count];
        var bandLimited = new bool?[count];
        var masks = new string[count];
        var maskFractions = new double?[count];
        foreach (var (index, values) in found)
        {
            masks[index] = values.Mask;
            maskFractions[index] = values.MaskFraction;
            resolutions[index] = values.Resolution;
            shells[index] = values.Shell;
            resolved[index] = values.Resolved;
            bandLimited[index] = values.BandLimited;
        }

        bool closure = layout.ValueKind == JsonValueKind.Object || Integer(Member(plan, "symmetry_sites")) != null;
        int G = Math.Max(1, Integer(Member(symmetry, "sites")) ?? Integer(Member(plan, "symmetry_sites")) ??
                            Integer(Member(plan, "symmetry_copies")) ?? 1);
        int sites = closure ? G : 1;
        var components = Member(root, "components");
        int K = Integer(Member(layout, "generators")) ?? Integer(Member(plan, "components")) ??
                (components.ValueKind == JsonValueKind.Array ? components.GetArrayLength() : Math.Max(0, count - 1));
        K = Math.Max(0, K);
        int D = Integer(Member(layout, "dimension")) ?? Integer(Member(plan, "latent_dimension")) ?? sites * K;

        double[] matrices = [];
        if (closure && Member(symmetry, "operators") is { ValueKind: JsonValueKind.Array } operators && operators.GetArrayLength() == G)
        {
            var values = new List<double>();
            foreach (var h in operators.EnumerateArray())
                if (h.ValueKind == JsonValueKind.Array && h.GetArrayLength() == 3)
                    foreach (var row in h.EnumerateArray())
                        if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == 3)
                            foreach (var v in row.EnumerateArray())
                                values.Add(Number(v) ?? double.NaN);
            if (values.Count == G * 9 && values.All(double.IsFinite))
                matrices = values.ToArray();
        }

        // Per generator, by channel name; statistics of another length than the sites read as unknown.
        var rank = Enumerable.Repeat(-1, K).ToArray();
        var gram = new double?[closure ? K * sites : 0];
        var spectrum = new double?[closure ? K * sites : 0];
        var overlap = new double?[K];
        var crossSite = new double?[K];
        var energy = new double?[K];
        if (components.ValueKind == JsonValueKind.Array)
            foreach (var component in components.EnumerateArray())
            {
                if (ChannelIndex(Text(Member(component, "channel"))) is not { } channel || channel < 1 || channel > K)
                    continue;
                int k = channel - 1;
                rank[k] = Integer(Member(component, "closure_rank")) is { } r && r >= 0 ? r : -1;
                overlap[k] = Number(Member(component, "cross_closure_overlap"));
                crossSite[k] = Number(Member(component, "cross_site_correlation"));
                energy[k] = Number(Member(component, "masked_energy"));
                if (!closure) continue;
                foreach (var (key, target) in new[] { ("closure_gram", gram), ("closure_spectrum", spectrum) })
                    if (Member(component, key) is { ValueKind: JsonValueKind.Array } values && values.GetArrayLength() == sites)
                    {
                        int g = 0;
                        foreach (var v in values.EnumerateArray())
                            target[k * sites + g++] = Number(v);
                    }
            }

        var warnings = Member(root, "warnings") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(Text).Where(w => !string.IsNullOrWhiteSpace(w)).ToArray()
            : [];
        var timings = Member(root, "timings");
        return new Pca3DSummary
        {
            Box = Integer(Member(plan, "working_box")) ?? 0,
            PixelSize = pixelSize,
            SymmetryOperators = G,
            Particles = Integer(Member(root, "embedded_particles")) ?? Integer(Member(plan, "particles")) ?? 0,
            HalfSetResolutions = resolutions,
            HalfSetControlShells = shells,
            HalfSetResolved = resolved,
            HalfSetBandLimited = bandLimited,
            HalfSetMasks = masks,
            HalfSetMaskFractions = maskFractions,
            Format = closure ? "closure" : "copies",
            Group = Text(Member(symmetry, "group")) ?? Text(Member(plan, "symmetry")),
            LatentSites = sites,
            LatentGenerators = K,
            LatentDimension = Math.Max(0, D),
            SymmetryMatrices = matrices,
            ClosureRank = rank,
            ClosureGram = gram,
            ClosureSpectrum = spectrum,
            CrossClosureOverlap = overlap,
            CrossSiteCorrelation = crossSite,
            MaskedEnergy = energy,
            Warnings = warnings,
            Timings = timings.ValueKind == JsonValueKind.Object ? TimingKeys.Select(key => Number(Member(timings, key))).ToArray() : [],
            ValidEmbeddings = Integer(Member(root, "valid_embeddings")) is { } valid && valid >= 0 ? valid : -1,
            StarLatents = Text(Member(root, "star_latents")),
            Modality = Text(Member(plan, "modality")),
            HasDensity = Member(root, "density").ValueKind == JsonValueKind.Object,
        };
    }

    private static int? ChannelIndex(string name) =>
        name == "mean" ? 0 :
        name != null && name.StartsWith("component", StringComparison.Ordinal) &&
        int.TryParse(name.AsSpan("component".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int component) &&
        component > 0 ? component : null;
}
