using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

/// <summary>
/// The particles and reference maps of latent-space gates drawn in a <c>beam pca3d</c> result's explorer. The explorer
/// creates it when the user exports a selection, with the selection, the pose mode, the sites and sign characters of
/// its layout and the counts it showed frozen into the job; the job then streams the result's particle STAR and
/// embedding once (constant memory, any particle count) and writes the gates' rows (Selected), the eligible particles
/// outside every gate (Complement) and one reference map per gate, the structure at the gate's reference latent. With
/// symmetry, re-posed exports write a row per matching site, re-posed so that site becomes site 1 (symmetry
/// expansion); 'original' exports a row per particle at its original pose. Results from an older Beam (a row per
/// symmetry copy) write each particle once, as its first copy. It fails, writing nothing, when its counts differ from
/// the explorer's or the results changed since the selection was made.
/// </summary>
/// <remarks>
/// Self-contained: the outputs live in this job's folder and refer only to the input's particle images, so clearing
/// the pca3d job does not break a finished export.
/// </remarks>
[GenerateReadOnly]
[HideFromMenu]
public class Pca3DSelect : Job, ILocalJob
{
    public const string GuidString = "c18e98bf-b2aa-48fe-be76-6ffb0f5506e9";

    public const string PortInModel = "Model";
    public const string PortOutSelected = "Selected";
    public const string PortOutComplement = "Complement";
    public const string PortOutReferences = "References";
    public const string PortOutTiltSeries = "TiltSeries";

    public const string SelectedStarName = "particles_selected.star";
    public const string ComplementStarName = "particles_complement.star";
    public const string ReportName = "selection.json";

    /// <summary>A row per matching site, re-posed so that site becomes site 1.</summary>
    public const string PosesRepose = "repose";

    /// <summary>A row per particle at its original pose.</summary>
    public const string PosesOriginal = "original";

    /// <summary>A pose mode's name parsed, null when it is neither.</summary>
    internal static Pca3DPoses? ParsePoses(string poses) => poses switch
    {
        PosesRepose => Pca3DPoses.Repose,
        PosesOriginal => Pca3DPoses.Original,
        _ => null,
    };

    internal static string PosesName(Pca3DPoses poses) => poses == Pca3DPoses.Repose ? PosesRepose : PosesOriginal;

    /// <summary>File name of a gate's reference map; gates are numbered from 1.</summary>
    internal static string ReferenceName(int gate) => $"reference_{gate.ToString("D3", CultureInfo.InvariantCulture)}.mrc";

    public override string TypeGuid => GuidString;
    public override string TypeCategory => "💥 Beam.💥 PCA 3D selection";
    public override string TypeName => "💥 PCA 3D selection";
    public override string TypeNameShort => "Pca3DSelect";
    public override string TypeDescription => "Particles and references of latent-space selections on a Beam PCA 3D result";
    public override JobQueueType QueueType => JobQueueType.Local;
    public override int GpuCount => 0;
    public override Type ExpandedViewType => typeof(Pca3DSelectExpandedView);

    public override int2 CardSquareCount
    {
        get => Class3DCardLayout.SquareCount(GateCount);
        set { }
    }

    // ---- Frozen when the explorer creates the job ----

    /// <summary>The gates and filters, exactly as the explorer counted them.</summary>
    [RelayProperty] public Pca3DSelection Selection { get; set; }

    /// <summary>K of the result the selection was made on.</summary>
    [RelayProperty] public int ComponentCount { get; set; }

    /// <summary>The symmetry sites G of the layout the selection was made on; 0 in exports made before sites (one site).</summary>
    [RelayProperty] public int Sites { get; set; }

    /// <summary>"repose" or "original"; null in exports made before pose modes ("original").</summary>
    [RelayProperty] public string Poses { get; set; }

    /// <summary>
    /// The sum axes' sign characters the gates were drawn with (K·Sites values of ±1, [k·G + g]); empty with one site or
    /// in exports made before them (all +1).
    /// </summary>
    [RelayProperty] public int[] Characters { get; set; } = [];

    /// <summary>The frozen characters, null for all +1.</summary>
    private int[] FrozenCharacters => Characters is { Length: > 0 } characters ? characters : null;

    /// <summary>The pca3d job's <c>ResultStamp</c> when the selection was made.</summary>
    [RelayProperty] public long SourceResultStamp { get; set; }

    [RelayProperty] public Pca3DFileFingerprint EmbeddingFingerprint { get; set; }

    [RelayProperty] public Pca3DFileFingerprint ParticlesFingerprint { get; set; }

    /// <summary>The counts the explorer showed; the export fails unless it counts the same.</summary>
    [RelayProperty] public Pca3DShownCounts ShownCounts { get; set; }

    public int GateCount => Selection?.Gates?.Count ?? 0;

    /// <summary>Particles in the Selected output, once the finished job counted them.</summary>
    public long? SelectedCount => OutputItemCounts.TryGetValue(PortOutSelected, out long count) ? count : null;

    /// <summary>Particles in the Complement output, once the finished job counted them.</summary>
    public long? ComplementCount => OutputItemCounts.TryGetValue(PortOutComplement, out long count) ? count : null;

    public string SelectedStarPath => Path.Combine(DirectoryPath, SelectedStarName);
    public string ComplementStarPath => Path.Combine(DirectoryPath, ComplementStarName);
    public string ReportPath => Path.Combine(DirectoryPath, ReportName);

    /// <summary>Path of a gate's reference map; gates are numbered from 1.</summary>
    public string ReferencePath(int gate) => Path.Combine(DirectoryPath, ReferenceName(gate));

    public Pca3DSelect()
    {
        PortsIn = new(new Dictionary<string, PortIn>
        {
            [PortInModel] = new(this, typeof(Pca3DModel), PortInModel, "PCA 3D model", 1, 1),
        });
        PortsOut = new(new Dictionary<string, PortOut>
        {
            [PortOutSelected] = new(this, typeof(ParticleSet), PortOutSelected, "Selected particles", _ => GetParticles(SelectedStarPath, true)),
            [PortOutComplement] = new(this, typeof(ParticleSet), PortOutComplement, "Complement particles", _ => GetParticles(ComplementStarPath, false)),
            [PortOutReferences] = new(this, typeof(MapList), PortOutReferences, "Selection references", _ => GetReferences()),
            [PortOutTiltSeries] = new(this, typeof(TiltSeriesSet), PortOutTiltSeries, "Tilt-series metadata",
                _ => PortsIn[PortInModel].GetSingleResource<Pca3DModel>()?.TiltSeries?.Copy()),
        });
        // With several gates, a selected particle's class is its gate.
        PortsOut[PortOutSelected].ClassMaps = PortsOut[PortOutReferences];
    }

    private Pca3DModel Model => PortsIn[PortInModel].GetSingleResource<Pca3DModel>();

    /// <summary>The particles as pca3d wrote them, but in this job's subset STAR. Reads no files.</summary>
    private ParticleSet GetParticles(string path, bool selected)
    {
        var particles = Model?.Particles?.Copy();
        if (particles == null) return null;
        particles.ParticlesSingleStarPath = path;
        particles.ParticlesMultiStarDirectory = "";
        particles.ToMultiStarPath = null;
        particles.TomogramsStarPath = particles.OptimisationSetStarPath = null;
        particles.ItemCount = null;
        // With several gates, a particle's class is its gate.
        particles.HasClasses = (selected && GateCount > 1) || particles.HasClasses;
        return particles;
    }

    private MapList GetReferences()
    {
        if (GateCount == 0) return null;
        return new MapList(Enumerable.Range(1, GateCount)
            .Select(gate => new Map(averageVolumePath: ReferencePath(gate), classId: gate,
                visualizationPaths: new() { [Map.VisTypes.Projections] = ClassPreviewPath(gate) }))
            .ToList());
    }

    /// <summary>The frozen pose mode; "original" for exports made before pose modes.</summary>
    private Pca3DPoses FrozenPoses => ParsePoses(Poses ?? PosesOriginal) ?? Pca3DPoses.Original;

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        Pca3DLatentLayout layout = null;
        if (ComponentCount < 1)
            errors[nameof(ComponentCount)] = "The selection does not record how many components its results have.";
        else if (Sites < 0)
            errors[nameof(Sites)] = "The selection records a negative number of symmetry sites.";
        else
        {
            try
            {
                // Without the operators: enough for axis ranges, canonical gates and invariance.
                layout = Pca3DLatentLayout.Structure(Math.Max(1, Sites), ComponentCount, FrozenCharacters);
            }
            catch (InvalidDataException ex)
            {
                errors[nameof(Characters)] = ex.Message;
            }
        }
        if (Poses != null && ParsePoses(Poses) == null)
            errors[nameof(Poses)] = "The pose mode must be 'repose' or 'original'.";
        if (layout != null)
        {
            try
            {
                CheckSelection(Selection, layout);
            }
            catch (InvalidOperationException ex)
            {
                errors[nameof(Selection)] = ex.Message;
            }
            if (!errors.ContainsKey(nameof(Selection)))
            {
                try { CheckCounts(ShownCounts, Selection, FrozenPoses, layout.Sites); }
                catch (InvalidOperationException ex) { errors[nameof(ShownCounts)] = ex.Message; }
            }
        }
        else if (!errors.ContainsKey(nameof(Characters)) && Selection == null)
            errors[nameof(Selection)] = "The export request holds no selection.";
        if (SourceResultStamp <= 0)
            errors[nameof(SourceResultStamp)] = "The selection does not record which PCA 3D results it was made on.";
        if (EmbeddingFingerprint == null || ParticlesFingerprint == null)
            errors[nameof(EmbeddingFingerprint)] = "The selection does not record the files it was made on.";
        return errors;
    }

    public override Dictionary<string, List<string>> ValidatePortInputs()
    {
        var errors = base.ValidatePortInputs();
        var model = Model;
        if (model != null && model.ComponentCount != ComponentCount)
            AddPortValidationError(errors, PortInModel,
                $"The selection was made on {ComponentCount} components, but the model has {model.ComponentCount}.");
        else if (model != null && SitesDiffer(model))
            AddPortValidationError(errors, PortInModel,
                $"The selection was made on {Math.Max(1, Sites)} symmetry sites, but the model has {model.LatentSites}.");
        return errors;
    }

    /// <summary>Whether the model's known sites differ from the selection's (0 and 1 both mean one site).</summary>
    private bool SitesDiffer(Pca3DModel model) => model.LatentSites > 0 && Math.Max(1, model.LatentSites) != Math.Max(1, Sites);

    public void RunLocal(CancellationToken token)
    {
        Directory.CreateDirectory(DirectoryPath);
        Directory.CreateDirectory(RelayResultsDirectoryPath);
        // Flushed line by line: the log view shows it while a long export runs, and a crash keeps what was written.
        using var log = File.CreateText(LogFilePath(0));
        log.AutoFlush = true;
        try
        {
            Export(log, token);
        }
        catch (Exception ex)
        {
            log.WriteLine($"An error occurred: {ex.Message}");
            throw;
        }
        VisAvailableIteration = 0;
    }

    private void Export(TextWriter log, CancellationToken token)
    {
        var parent = GetParents().OfType<BeamPca3D.BeamPca3D>().SingleOrDefault()
            ?? throw new InvalidOperationException("Connect the Model output of the PCA 3D job the selection was made on.");
        var model = Model ?? throw new InvalidOperationException("The PCA 3D job has no model.");
        const string changed = "The PCA 3D results changed or were removed after this selection was made. " +
                               "Export the selection again from the explorer.";
        if (model.ComponentCount != ComponentCount)
            throw new InvalidOperationException($"The selection was made on {ComponentCount} components, but the model has {model.ComponentCount}.");
        if (SitesDiffer(model))
            throw new InvalidOperationException(changed);
        if (ComponentCount < 1 || Sites < 0 || (Poses != null && ParsePoses(Poses) == null))
            throw new InvalidOperationException("The selection's frozen layout is incomplete; export it again from the explorer.");
        Pca3DLatentLayout frozen;
        try { frozen = Pca3DLatentLayout.Structure(Math.Max(1, Sites), ComponentCount, FrozenCharacters); }
        catch (InvalidDataException ex) { throw new InvalidOperationException(ex.Message); }
        CheckSelection(Selection, frozen);
        CheckCounts(ShownCounts, Selection, FrozenPoses, frozen.Sites);
        Pca3DFileFingerprint embedding, particles;
        try
        {
            embedding = Pca3DFileFingerprint.Of(model.EmbeddingPath);
            particles = Pca3DFileFingerprint.Of(model.ParticlesPath);
        }
        catch (FileNotFoundException) { throw new InvalidOperationException(changed); }
        if (parent.ResultStamp != SourceResultStamp || embedding != EmbeddingFingerprint || particles != ParticlesFingerprint)
            throw new InvalidOperationException(changed);

        log.WriteLine($"Exporting {GateCount} selection{(GateCount == 1 ? "" : "s")} of J{parent.Id} ({parent.AliasOrId}).");
        var input = new Pca3DSelectionExportInput(model.ParticlesPath, model.EmbeddingPath, model.MeanPath,
            Enumerable.Range(1, ComponentCount).Select(model.ComponentPath).ToArray(), (double)model.PixelSize, Selection,
            DirectoryPath)
        {
            Poses = FrozenPoses,
            Sites = Sites,
            Characters = FrozenCharacters,
            Format = model.ResultFormat,
            Group = model.Symmetry,
        };
        // With the shown counts, a mismatch stops the export before it builds any reference map.
        var result = Pca3DSelectionExport.Run(input, log, token, ShownCounts);

        string difference = result.Counts.FirstDifference(ShownCounts);
        var report = Report(parent.Id, result, difference == null);
        if (difference != null)
        {
            Pca3DSelectionExport.Discard(DirectoryPath, GateCount);
            foreach (string name in Pca3DSelectionExport.OutputNames(GateCount))
                File.Delete(Path.Combine(DirectoryPath, name));
            WriteReport(report);
            throw new InvalidOperationException($"Relay's counts differ from the explorer's ({difference}), so nothing was exported. " +
                                                "The files may have changed, or this is a bug.");
        }
        log.WriteLine("The counts match the explorer's.");
        Pca3DSelectionExport.Commit(DirectoryPath, GateCount);
        WriteReport(report);
        BakeCard(log);
    }

    private Pca3DSelectionReport Report(int sourceJobId, Pca3DSelectionExportResult result, bool countsMatch) => new()
    {
        SourceJobId = sourceJobId,
        SourceResultStamp = SourceResultStamp.ToString(CultureInfo.InvariantCulture),
        Embedding = EmbeddingFingerprint,
        Particles = ParticlesFingerprint,
        Selection = Selection,
        Poses = PosesName(result.Poses),
        Sites = result.Layout.Sites,
        Generators = result.Layout.Generators,
        Group = result.Layout.Group,
        Characters = result.Layout.Sites > 1 ? result.Layout.Characters.ToArray().Select(c => (int)c).ToArray() : null,
        Counts = result.Counts,
        ShownCounts = ShownCounts,
        CountsMatch = countsMatch,
        RowsRead = result.RowsRead,
        SelectedRows = result.SelectedRows,
        ComplementRows = result.ComplementRows,
        ReposedRows = result.ReposedRows,
        TomoNamesSuffixed = result.TomoNamesSuffixed,
        DroppedColumns = result.DroppedColumns,
        AppendedColumns = result.AppendedColumns,
        Warnings = result.Warnings,
        ReferenceRotation = new Pca3DReferenceRotation { Exact = result.ExactSites, Trilinear = result.TrilinearSites },
        Gates = Selection.Gates.Select((gate, g) => new Pca3DSelectionReportGate
        {
            Number = g + 1,
            Id = gate.Id,
            Name = gate.Name,
            Color = gate.Color,
            Invariant = result.InvariantGates.ElementAtOrDefault(g),
            Rows = result.Counts.PerGate[g],
            Particles = result.Counts.PerGateParticles?.ElementAtOrDefault(g) ?? result.Counts.PerGate[g],
            MeanLatent = result.GateMeans[g],
            ReferenceLatent = result.ReferenceLatents.ElementAtOrDefault(g),
            Reference = ReferenceName(g + 1),
        }).ToArray(),
    };

    private void WriteReport(Pca3DSelectionReport report)
    {
        string partial = ReportPath + Pca3DSelectionExport.PartialSuffix;
        File.WriteAllText(partial, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(partial, ReportPath, overwrite: true);
    }

    /// <summary>The card shows the references' orthoslices; without it the card shows the log, so failing only logs.</summary>
    private void BakeCard(TextWriter log)
    {
        try
        {
            int shown = Math.Min(20, GateCount);
            BakeryWrapper.Class3DJobCard(
                volumeFiles: Enumerable.Range(1, shown).Select(ReferencePath).ToArray(),
                classNumbers: Enumerable.Range(1, shown).ToArray(),
                outputImageFile: VisCard(0));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.WriteLine($"The job card could not be made: {ex.Message}");
        }
    }

    /// <summary>Marks the log available once; a local job writes it in one go.</summary>
    public override Action TrackProgressLogs()
    {
        if (LogsAvailableIteration < 0)
            return () => LogsAvailableIteration = 0;
        return null;
    }

    /// <summary>
    /// Checks an export request from the explorer against a one-site result of <paramref name="componentCount"/>
    /// components and returns the export job's alias.
    /// </summary>
    internal static string ValidateRequest(Pca3DExportRequest request, int componentCount) =>
        ValidateRequest(request, Pca3DLatentLayout.Single(Math.Max(1, componentCount)));

    /// <summary>
    /// Checks an export request from the explorer against the layout of the results (sites, generators, sign
    /// characters) and returns the export job's alias. Throws <see cref="InvalidOperationException"/> with a message for
    /// the user.
    /// </summary>
    internal static string ValidateRequest(Pca3DExportRequest request, Pca3DLatentLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (request == null) throw new InvalidOperationException("The export request is empty.");
        if (string.IsNullOrWhiteSpace(request.ResultStamp)) throw new InvalidOperationException("The export request does not say which results it is for.");
        int G = layout.Sites;
        Pca3DPoses poses;
        if (request.Poses == null && G == 1)
            poses = Pca3DPoses.Original;
        else
            poses = ParsePoses(request.Poses) ?? throw new InvalidOperationException(
                "The export request must say whether to write re-posed copies ('repose') or keep the original poses ('original').");
        if (request.Sites is { } sites ? sites != G && !(G == 1 && sites is 0 or 1) : G > 1)
            throw new InvalidOperationException(
                $"The explorer loaded {request.Sites?.ToString(CultureInfo.InvariantCulture) ?? "no"} symmetry sites, but the results have {G}; reload the explorer.");
        const string signs = "The site-sum signs differ from this job's results; reload the explorer.";
        if (G > 1)
        {
            var characters = layout.Characters;
            if (request.Characters is not { } sent || sent.Count != characters.Length)
                throw new InvalidOperationException(signs);
            for (int i = 0; i < characters.Length; i++)
                if (sent[i] != characters[i])
                    throw new InvalidOperationException(signs);
        }
        else if (request.Characters is { } sent && sent.Any(c => c != 1))
            throw new InvalidOperationException(signs);
        CheckSelection(request.Selection, layout);
        CheckCounts(request.Counts, request.Selection, poses, G);
        string alias = request.Alias?.Trim() ?? "";
        if (alias.Length > Pca3DExportLimits.MaxAliasLength)
            throw new InvalidOperationException($"The name is longer than {Pca3DExportLimits.MaxAliasLength} characters.");
        if (HasControlCharacters(alias))
            throw new InvalidOperationException("The name must not contain line breaks, tabs or other control characters.");
        if (alias.Length == 0)
        {
            alias = string.Join(" + ", request.Selection.Gates.Select(gate => gate.Name.Trim()));
            if (alias.Length > Pca3DExportLimits.MaxAliasLength)
                alias = alias[..(Pca3DExportLimits.MaxAliasLength - 1)].TrimEnd() + "…";
        }
        return alias;
    }

    private static readonly Regex ColorPattern = new("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);

    /// <summary>Gate ids as the explorer makes them ("g" and 8 hex digits), within a bound any id must keep.</summary>
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

    /// <summary>The largest count a request may carry, rows included: the browser counts in doubles, exact up to 2^53,
    /// so sums of up to <see cref="Pca3DExportLimits.MaxGates"/> of them (at most 2^58) cannot overflow.</summary>
    private const long MaxCount = 1L << 53;

    private static bool HasControlCharacters(string text) => text.Any(char.IsControl);

    /// <summary>The selection's gates within the export limits, compiling against a one-site layout of K components.</summary>
    internal static void CheckSelection(Pca3DSelection selection, int componentCount) =>
        CheckSelection(selection, Pca3DLatentLayout.Single(Math.Max(1, componentCount)));

    /// <summary>The selection's gates within the export limits, compiling against the layout (axes, canonical gates).</summary>
    internal static void CheckSelection(Pca3DSelection selection, Pca3DLatentLayout layout)
    {
        if (selection?.Gates == null)
            throw new InvalidOperationException("The export request holds no selection.");
        var gates = selection.Gates;
        if (gates.Count == 0)
            throw new InvalidOperationException("Draw at least one selection to export.");
        if (gates.Count > Pca3DExportLimits.MaxGates)
            throw new InvalidOperationException($"An export holds at most {Pca3DExportLimits.MaxGates} selections; this one has {gates.Count}.");
        // The explorer always sends both; the evaluator would read missing ones as defaults.
        if (selection.Combine != "union")
            throw new InvalidOperationException("The selection must combine its selections by union.");
        if (selection.Filters == null)
            throw new InvalidOperationException("The export request holds no filters.");
        if (selection.Filters.Halves is { } halves &&
            (halves.Count is 0 or > 2 || halves.Any(half => half is not (0 or 1)) || halves.Distinct().Count() != halves.Count))
            throw new InvalidOperationException("The halves filter must name half 1, half 2 or both, each once.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int vertices = 0;
        foreach (var gate in gates)
        {
            if (gate == null)
                throw new InvalidOperationException("The selection holds an empty selection.");
            if (string.IsNullOrEmpty(gate.Id) || !ids.Add(gate.Id))
                throw new InvalidOperationException("Every selection needs an id of its own.");
            if (!IdPattern.IsMatch(gate.Id))
                throw new InvalidOperationException("Selection ids are 1 to 32 letters, digits, '-' or '_'.");
            string name = gate.Name?.Trim() ?? "";
            if (name.Length is 0 or > Pca3DExportLimits.MaxNameLength)
                throw new InvalidOperationException($"Selection names must be 1 to {Pca3DExportLimits.MaxNameLength} characters long.");
            if (HasControlCharacters(name))
                throw new InvalidOperationException("Selection names must not contain line breaks, tabs or other control characters.");
            if (gate.Color == null || !ColorPattern.IsMatch(gate.Color))
                throw new InvalidOperationException($"Selection '{name}' has no valid colour.");
            // The explorer never sends one; the symmetry rules (invariance, the canonical check) would read it.
            if (gate.Shape == Pca3DGateShape.Slab && gate.AxisY != null)
                throw new InvalidOperationException($"Selection '{name}' is a slab, which has no axisY.");
            if (gate.Points is { } points)
            {
                if (points.Count > Pca3DExportLimits.MaxPolygonVertices)
                    throw new InvalidOperationException(
                        $"Selection '{name}' has {points.Count} vertices; a lasso has at most {Pca3DExportLimits.MaxPolygonVertices}.");
                vertices += points.Count;
            }
        }
        if (vertices > Pca3DExportLimits.MaxTotalVertices)
            throw new InvalidOperationException(
                $"The lassos have {vertices} vertices together; an export holds at most {Pca3DExportLimits.MaxTotalVertices}.");
        try
        {
            selection.Compile(layout);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"The selection is not valid: {ex.Message}");
        }
    }

    /// <summary>The counts of a one-site selection (rows are particles).</summary>
    internal static void CheckCounts(Pca3DShownCounts counts, Pca3DSelection selection) =>
        CheckCounts(counts, selection, Pca3DPoses.Original, 1);

    /// <summary>
    /// The explorer's counts are complete and consistent (contract §2.4) for the pose mode and the sites G, and every
    /// gate holds rows of its own. With symmetry the particle counts are required; one site takes counts without them
    /// (exports made before they existed), where rows are particles.
    /// </summary>
    internal static void CheckCounts(Pca3DShownCounts counts, Pca3DSelection selection, Pca3DPoses poses, int sites)
    {
        if (counts == null)
            throw new InvalidOperationException("The export request does not say what the explorer counted.");
        int gates = selection?.Gates?.Count ?? 0;
        static bool Pair(IReadOnlyList<long> halves) => halves is { Count: 2 } && halves[0] >= 0 && halves[1] >= 0;
        bool particles = counts.HasParticleCounts;
        if (counts.PerGate == null || counts.PerGate.Count != gates || counts.PerGateByHalf == null ||
            counts.PerGateByHalf.Count != gates || counts.PerGateByHalf.Any(halves => !Pair(halves)) ||
            !Pair(counts.UnionByHalf) || !Pair(counts.ComplementByHalf) ||
            counts.Rows < 0 || counts.Eligible < 0 || counts.Union < 0 || counts.Complement < 0 || counts.PerGate.Any(n => n < 0) ||
            (sites > 1 && !particles) ||
            (particles && (counts.UnionParticles < 0 || counts.PerGateParticles!.Count != gates || counts.PerGateParticles.Any(n => n < 0) ||
                           !Pair(counts.UnionParticlesByHalf))))
            throw new InvalidOperationException("The explorer's counts are incomplete.");
        // Bounded before anything is summed, so a forged count cannot overflow: particle counts by the particles, row
        // counts by the particles times the sites, and every count by 2^53 (the browser's exact integers; at most 32
        // of them are summed).
        long rows = counts.Rows;
        long rowLimit = rows > MaxCount || sites > 60 ? 0 : Math.Min(MaxCount, rows * Math.Max(1, sites));
        bool Bounded(long n) => n <= rows;
        bool RowBounded(long n) => n <= rowLimit;
        if (rows > MaxCount || sites > 60 || !Bounded(counts.Eligible) || !RowBounded(counts.Union) || !Bounded(counts.Complement) ||
            !counts.PerGate.All(RowBounded) || !counts.UnionByHalf.All(RowBounded) || !counts.ComplementByHalf.All(Bounded) ||
            !counts.PerGateByHalf.All(halves => halves.All(RowBounded)) ||
            (particles && (!Bounded(counts.UnionParticles!.Value) || !counts.PerGateParticles!.All(Bounded) ||
                           !counts.UnionParticlesByHalf!.All(Bounded))))
            throw new InvalidOperationException("The explorer's counts do not add up.");
        long unionParticles = particles ? counts.UnionParticles!.Value : counts.Union;
        bool rowsAreParticles = poses == Pca3DPoses.Original || sites == 1;
        if (counts.Union != counts.PerGate.Sum() || counts.Eligible != unionParticles + counts.Complement || counts.Rows < counts.Eligible ||
            unionParticles > counts.Union ||
            counts.UnionByHalf.Sum() > counts.Union || counts.ComplementByHalf.Sum() > counts.Complement ||
            Enumerable.Range(0, gates).Any(g => counts.PerGateByHalf[g].Sum() > counts.PerGate[g]))
            throw new InvalidOperationException("The explorer's counts do not add up.");
        if (particles &&
            (counts.UnionParticlesByHalf!.Sum() > unionParticles ||
             Enumerable.Range(0, gates).Any(g => counts.PerGateParticles![g] > counts.PerGate[g]) ||
             (rowsAreParticles && (counts.Union != unionParticles ||
                                   Enumerable.Range(0, gates).Any(g => counts.PerGateParticles![g] != counts.PerGate[g])))))
            throw new InvalidOperationException("The explorer's counts do not add up.");
        if (counts.Union < 1)
            throw new InvalidOperationException("The selection holds no particles.");
        string own = sites > 1 ? "rows" : "particles";
        for (int g = 0; g < gates; g++)
            if (counts.PerGate[g] < 1 || (particles && counts.PerGateParticles![g] < 1))
                throw new InvalidOperationException(
                    $"Selection '{selection.Gates[g].Name?.Trim()}' holds no {own} of its own: it is empty or covered by earlier selections.");
    }
}
