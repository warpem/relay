using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Refinement.Classes3D.BeamClass3D;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Jobs.Refinement.Refinement3D.BeamRefine3D;
using Refund.UIFields;
using Refund.Utils;
using Warp;
using Warp.Tools;

namespace Refund.Jobs.Refinement.InitialModel.BeamInit3D;

[GenerateReadOnly]
public class BeamInit3D : BeamParticleJob
{
    public override string TypeGuid => "ac4616e4-0c29-4597-a78d-08b2fc776f4b";
    public override string TypeCategory => "💥 Beam.💥 Initial model";
    public override string TypeName => "💥 3D initial model";
    public override string TypeNameShort => "💥 Init3D";
    public override string TypeDescription => "Generate one or more initial 3D models from particle images or raw particle tilt series";
    public override string CommandName => "beam init3d";
    public override bool SupportsAlignment => false;
    public override bool UsesInitialResolution => false;
    public override bool ShowGlobalTranslationRange => true;
    public override Type ExpandedViewType => typeof(BeamClass3DExpandedView);
    public override int2 CardSquareCount { get => Class3DCardLayout.SquareCount(NClasses); set { } }

    [UiFieldGroup("Initial model", -1)]
    [UiInt("classes", "Number of classes", min: 1, max: 1000,
        helpText: "Number of initial models generated side by side. More classes can separate distinct species or conformations but split the particles between them.")]
    [RelayProperty] public int NClasses { get; set; } = 1;

    protected override int SymmetryClassCount => NClasses;

    [UiInt("updates", "Updates", min: 1, max: 10000,
        helpText: "Number of online-EM updates of the models. Snapshot interval sets how often you see intermediate models.")]
    [RelayProperty] public int Updates { get; set; } = 200;

    [UiInt("initial-minibatch", "Initial particles per update", min: 2, max: int.MaxValue,
        helpText: "Particles in each update at the start, summed over half-sets and classes. Unrelated to the GPU batch size.")]
    [RelayProperty] public int InitialMinibatch { get; set; } = 1500;

    [UiInt("final-minibatch", "Final particles per update", min: 2, max: int.MaxValue,
        helpText: "Particles in each update at the end, summed over half-sets and classes. At least Initial particles per update.")]
    [RelayProperty] public int FinalMinibatch { get; set; } = 20000;

    [UiInt("snapshot-interval", "Snapshot interval", min: 1, max: 10000, unit: "updates", isAdvanced: true,
        helpText: "Show intermediate models every this many updates.")]
    [RelayProperty] public int SnapshotInterval { get; set; } = 50;

    [UiDecimal("resolution", "Resolution", min: 1, max: 1000, unit: "Å", stepSize: 0.1,
        helpText: "The one resolution of the whole run. Particles are Fourier-cropped to a working pixel size of at most a third of it.")]
    [RelayProperty] public decimal Resolution { get; set; } = 12;

    [UiBool("ctf-intact-first-peak", "Keep first CTF peak intact", isAdvanced: true,
        helpText: "Set the CTF to 1 below its first peak, as in RELION.",
        ConditionalOnField = nameof(IsTiltSeries), ConditionalOnValue = false)]
    [RelayProperty] public bool CtfIntactFirstPeak { get; set; }

    [UiIntNullable("maximum-particles", "Maximum particles", min: 2, max: int.MaxValue, isAdvanced: true,
        helpText: "Optional random subset for quick trials. With particle assignment, the particle output contains only this subset.")]
    [RelayProperty] public int? MaximumParticles { get; set; }

    [UiDecimal("class-similarity", "Class similarity", min: 0, max: 1, stepSize: 0.05, isAdvanced: true,
        helpText: "Early class-assignment sharing between initial models, faded out over the first 30% of updates. 0 disables sharing; 1 maximizes sharing.")]
    [RelayProperty] public decimal ClassSimilarity { get; set; } = 0.5m;

    [UiBool("assign-particles", "Assign particles", isAdvanced: true,
        helpText: "After the last update, assign every particle to a class and pose, and publish maps reconstructed from that assignment. Needed for class selection; slow for millions of particles. Without it, the particle output is the input particles.")]
    [RelayProperty] public bool AssignParticles { get; set; }

    [RelayProperty, Clearable] public bool FinalOutputsAvailable { get; set; }
    [RelayProperty, Clearable] public bool ParticleAssignmentAvailable { get; set; }
    public override Refund.Services.Storage.IntermediateRule IntermediateRule => Refund.Services.Storage.IntermediateRules.BeamInit3D;
    public override string IterationMetadataDirectory(int iteration) => Path.Combine(BeamDirectory, "warp_metadata");
    public string ParticleStar => Path.Combine(BeamDirectory, "initial_model_data.star");
    public string SummaryFile => Path.Combine(BeamDirectory, "summary.json");
    private int PreviewInterval => Math.Max(1, SnapshotInterval);
    private int FinalIteration => IterationForUpdate(Updates);
    private int OutputIndex(int i) => i < 0 ? Math.Max(LastCommittedIteration, VisAvailableIteration) : i;
    public int UpdateForIteration(int i) => Math.Min(OutputIndex(i) * PreviewInterval, Updates);
    public int IterationForUpdate(int update) => (update + PreviewInterval - 1) / PreviewInterval;
    public bool IsFinalUpdate(int i) => FinalOutputsAvailable && OutputIndex(i) == FinalIteration;
    public bool HasParticleAssignment(int i) => ParticleAssignmentAvailable && IsFinalUpdate(i);
    public string VisMap3d(int i, int c) => MapFile(UpdateForIteration(i), c, IsFinalUpdate(i));
    private string MapFile(int i, int c, bool final) => Path.Combine(BeamDirectory,
        $"{(final ? "" : $"it{i:D3}_")}initial_model_class{c:D3}.mrc");
    public string VisFilteredSlices(int i, int c) => Figure(i, c, "slices");
    public string VisAngularDistribution(int i, int c) => Figure(i, c, "angles");
    public string VisFourierSampling(int i, int c) => Figure(i, c, "sampling");
    public string VisClassStats(int i) => Path.Combine(RelayResultsDirectoryPath, $"classes_it{UpdateForIteration(i):D4}.json");
    private string Figure(int i, int c, string name) => Path.Combine(RelayResultsDirectoryPath, $"{name}_it{UpdateForIteration(i):D4}_class{c:D3}.png");

    public BeamInit3D()
    {
        PortsIn = new(PortsIn.Where(p => p.Key is not ("Reference" or "Mask")).ToDictionary(p => p.Key, p => p.Value));
        var outputs = PortsOut.ToDictionary(p => p.Key, p => p.Value);
        outputs["Reference"] = new(this, typeof(MapList), "Reference", "Initial models", GetMaps);
        PortsOut = new(outputs);
        PortsOut["Reference"].ClassIdsDelegate = () => Enumerable.Range(1, NClasses).ToList();
        PortsOut["Particles"].ClassMaps = PortsOut["Reference"];
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (NClasses < 1) errors[nameof(NClasses)] = "At least one class is required.";
        if (Updates < 1) errors[nameof(Updates)] = "Updates must be positive.";
        if (SnapshotInterval < 1) errors[nameof(SnapshotInterval)] = "Snapshot interval must be positive.";
        if (InitialMinibatch < 2) errors[nameof(InitialMinibatch)] = "Initial particles per update must be at least two.";
        if (FinalMinibatch < 2 || FinalMinibatch < InitialMinibatch)
            errors[nameof(FinalMinibatch)] = "Final particles per update must be at least two and at least the initial count.";
        if (ClassSimilarity is < 0 or > 1) errors[nameof(ClassSimilarity)] = "Class similarity must be between 0 and 1.";
        if (Resolution <= 0) errors[nameof(Resolution)] = "Resolution must be positive.";
        if (TranslationRange <= 0) errors[nameof(TranslationRange)] = "Translation range must be positive.";
        if (IsTiltSeries && CtfIntactFirstPeak) errors[nameof(CtfIntactFirstPeak)] = "First-peak override is only supported for single-tilt images.";
        if (MaximumParticles is < 2) errors[nameof(MaximumParticles)] = "Maximum particles must be at least two or empty.";
        if (!errors.ContainsKey(nameof(AdditionalArguments)))
        {
            var custom = BeamWrapper.ParseArguments(AdditionalArguments);
            if (custom.ContainsKey("classes") || custom.ContainsKey("updates") || custom.ContainsKey("snapshot-interval"))
                errors[nameof(AdditionalArguments)] = "Set classes, updates and snapshot interval using the job fields.";
        }
        return errors;
    }

    protected override void AddReferenceArguments(Dictionary<string, string> args) { }
    protected override void AddRunArguments(Dictionary<string, string> args) { }
    protected override IEnumerable<string> RequiredIterationFiles(int i) =>
        Enumerable.Range(1, NClasses).Select(c => MapFile(UpdateForIteration(i), c, false));

    // Beam writes summary.json after every other output of the run.
    private bool HasFinalOutputs() => File.Exists(SummaryFile) &&
        Enumerable.Range(1, NClasses).All(c => File.Exists(MapFile(Updates, c, true)));

    private bool HasParticleOutputs() => HasFinalOutputs() && File.Exists(ParticleStar) &&
        (!IsTiltSeries || Directory.Exists(IterationMetadataDirectory(Updates)));

    internal override int[] CommittedIterations()
    {
        if (!Directory.Exists(BeamDirectory)) return [];
        var snapshots = Directory.EnumerateFiles(BeamDirectory, "it*_initial_model_class001.mrc")
            .Select(Path.GetFileName).Select(name => Regex.Match(name!, @"^it(\d+)_initial_model_class001\.mrc$"))
            .Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Where(update => Enumerable.Range(1, NClasses).All(c => File.Exists(MapFile(update, c, false))))
            .Select(IterationForUpdate);
        return snapshots.Concat(HasFinalOutputs() ? [FinalIteration] : Array.Empty<int>()).Distinct().Order().ToArray();
    }

    protected override bool HasPublishedTiltMetadata(int iteration) => iteration == FinalIteration && HasParticleOutputs();

    protected override int? LogIteration(string line)
    {
        // The progress bar appears before the first completed update. Mark the
        // first preview block active immediately, just like a refinement header.
        if (line.StartsWith("Ab initio updates:", StringComparison.Ordinal)) return 1;
        var match = Regex.Match(line, @"^update\s+(\d+)\b");
        if (!match.Success) return null;
        int update = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return update > 0 ? IterationForUpdate(update) : null;
    }

    protected override ParticleSet GetParticles(int iteration)
    {
        if (!IsFinalUpdate(iteration)) return null;
        if (!HasParticleAssignment(iteration)) return ParticleInputs.Describe(PortsIn["Particles"]);
        var result = base.GetParticles(iteration);
        if (result == null) return null;
        result.ParticlesSingleStarPath = ParticleStar;
        result.HasClasses = true;
        return result;
    }

    protected override TiltSeriesSet GetTiltSeries(int iteration)
    {
        if (!IsFinalUpdate(iteration)) return null;
        if (!HasParticleAssignment(iteration))
            return IsTiltSeries ? PortsIn["TiltSeries"].GetSingleResource<TiltSeriesSet>()?.Copy() : null;
        var result = base.GetTiltSeries(iteration);
        if (result != null) result.HasReferenceBasedRefinements = PortsIn["TiltSeries"].GetSingleResource<TiltSeriesSet>().HasReferenceBasedRefinements;
        return result;
    }

    protected override MapList GetMaps(int iteration) => new(Enumerable.Range(1, NClasses).Select(c => new Map(
        averageVolumePath: VisMap3d(iteration, c), classId: c, visualizationPaths: new()
        {
            [Map.VisTypes.OrthoSlices] = VisFilteredSlices(iteration, c),
            [Map.VisTypes.Statistics] = VisClassStats(iteration),
            [Map.VisTypes.AngularDistribution] = HasParticleAssignment(iteration) ? VisAngularDistribution(iteration, c) : null,
            [Map.VisTypes.FourierSampling] = HasParticleAssignment(iteration) ? VisFourierSampling(iteration, c) : null,
            // Class previews are rendered from the final maps only.
            [Map.VisTypes.Projections] = iteration < 0 ? ClassPreviewPath(c) : null
        })).ToList());

    public override Action TrackProgressResults()
    {
        Directory.CreateDirectory(RelayResultsDirectoryPath);
        bool final = HasFinalOutputs();
        bool assigned = HasParticleOutputs();
        int latest = VisAvailableIteration;
        foreach (int i in CommittedIterations())
        {
            using var figureBatch = BakeryWrapper.BeginBatch();
            bool finalUpdate = final && i == FinalIteration;
            bool assignedUpdate = assigned && i == FinalIteration;
            for (int c = 1; c <= NClasses; c++)
            {
                if (!BeamRefine3D.FigureFilesReady(VisFilteredSlices(i, c)))
                    BakeryWrapper.MapOrthosliceAtlas(MapFile(UpdateForIteration(i), c, finalUpdate), 1, VisFilteredSlices(i, c), svg: true);
                if (assignedUpdate && (!BeamRefine3D.FigureFilesReady(VisAngularDistribution(i, c)) || !BeamRefine3D.FigureFilesReady(VisFourierSampling(i, c))))
                {
                    string group = AssignedSymmetry(c);
                    BakeryWrapper.OrientationAndFourierSamplingHexBin(ParticleStar, VisAngularDistribution(i, c), VisFourierSampling(i, c),
                        group == "C1" ? null : group, svg: true, classNumber: c,
                        projectionDirectionsFile: IsTiltSeries ? Path.Combine(BeamDirectory, $"initial_model_class{c:D3}_projection_directions.npy") : null);
                }
            }
            if (!File.Exists(VisClassStats(i)))
            {
                double[] mass = finalUpdate ? FinalClassMass() : [];
                double total = mass.Sum();
                var stats = Enumerable.Range(1, NClasses).Select(c => new Class3DModel
                { Id = c, Distribution = total > 0 ? (float)(mass[c - 1] / total) : null }).ToArray();
                File.WriteAllText(VisClassStats(i), JsonSerializer.Serialize(stats));
            }
            if (!File.Exists(VisCard(i))) BakeryWrapper.Class3DJobCard(
                Enumerable.Range(1, NClasses).Take(20).Select(c => MapFile(UpdateForIteration(i), c, finalUpdate)).ToArray(),
                Enumerable.Range(1, NClasses).Take(20).ToArray(), VisCard(i));
            if (assignedUpdate && IsTiltSeries && !File.Exists(TiltProcessedItems(i))) CollectTiltSeriesItems(i);
            latest = i;
        }
        int committed = CommittedIterations().DefaultIfEmpty(-1).Max();
        bool finished = File.Exists(PathSuccess);
        if (latest == VisAvailableIteration && committed == LastCommittedIteration && finished == HasRunToCompletion &&
            final == FinalOutputsAvailable && assigned == ParticleAssignmentAvailable) return null;
        return () =>
        {
            VisAvailableIteration = latest; LastCommittedIteration = committed; HasRunToCompletion = finished;
            FinalOutputsAvailable = final; ParticleAssignmentAvailable = assigned;
        };
    }

    // The requested groups are a multiset that Beam matches to classes during the run;
    // summary.json records the group each class received.
    internal string AssignedSymmetry(int c)
    {
        using var summary = JsonDocument.Parse(File.ReadAllText(SummaryFile));
        return summary.RootElement.GetProperty("class_symmetries")[c - 1].GetString();
    }

    private double[] FinalClassMass()
    {
        using var summary = JsonDocument.Parse(File.ReadAllText(SummaryFile));
        return summary.RootElement.GetProperty("class_distribution").EnumerateArray().Select(v => v.GetDouble()).ToArray();
    }
}
