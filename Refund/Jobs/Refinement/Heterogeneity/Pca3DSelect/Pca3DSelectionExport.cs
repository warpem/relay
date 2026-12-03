using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Refund.Utils;
using Refund.Utils.Star;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

/// <summary>What one export reads and where it writes.</summary>
/// <param name="ParticlesStarPath">pca3d_particles.star, a row per embedding row.</param>
/// <param name="EmbeddingPath">pca3d_embedding.npz.</param>
/// <param name="ComponentPaths">Component (generator) maps 1 to K.</param>
/// <param name="PixelSize">Voxel size of the references in Å; 0 keeps the mean's.</param>
/// <param name="OutputDirectory">Where the <c>.partial</c> outputs go.</param>
public sealed record Pca3DSelectionExportInput(string ParticlesStarPath, string EmbeddingPath, string MeanPath,
    IReadOnlyList<string> ComponentPaths, double PixelSize, Pca3DSelection Selection, string OutputDirectory)
{
    /// <summary>Rows per matching site, re-posed (the default), or one per particle; the same with one site.</summary>
    public Pca3DPoses Poses { get; init; } = Pca3DPoses.Repose;

    /// <summary>The sites G the selection was made on; 0 takes the embedding's (results collected before sites existed).</summary>
    public int Sites { get; init; }

    /// <summary>The sum axes' sign characters the selection was made with (K·G values of ±1); null for all +1.</summary>
    public IReadOnlyList<int> Characters { get; init; }

    /// <summary>The result format the pca3d job recorded ("closure" or "copies"); null when unknown.</summary>
    public string Format { get; init; }

    /// <summary>The point group's name, for the log and selection.json.</summary>
    public string Group { get; init; }

    /// <summary>Memory the reference maps may take.</summary>
    public long ReferenceBudgetBytes { get; init; } = Pca3DReferenceBuilder.DefaultBudgetBytes;
}

/// <summary>What an export counted and wrote.</summary>
/// <param name="Counts">Relay's counts, as the explorer counts (contract §2.4).</param>
/// <param name="GateMeans">Per gate, the mean latent of its rows (float32 latents summed in float64 per relabelling,
/// then relabelled; §2.5); null for a gate without rows.</param>
/// <param name="RowsRead">STAR (and embedding) rows read, legacy symmetry copies included.</param>
/// <param name="DroppedColumns">The source's bmPca3d* columns, which the outputs leave out, then any partial angle
/// priors Selected leaves out.</param>
public sealed record Pca3DSelectionExportResult(Pca3DShownCounts Counts, double[][] GateMeans, long RowsRead,
    long SelectedRows, long ComplementRows, IReadOnlyList<string> DroppedColumns)
{
    /// <summary>Per gate, the latent its reference map shows (null without rows): the mean, or its group average
    /// when the export keeps the original poses.</summary>
    public double[][] ReferenceLatents { get; init; } = [];

    public Pca3DLatentLayout Layout { get; init; }
    public Pca3DPoses Poses { get; init; }

    /// <summary>Per gate, whether it is invariant (one row per particle).</summary>
    public IReadOnlyList<bool> InvariantGates { get; init; } = [];

    /// <summary>Selected rows written at another pose (relabelling w > 0).</summary>
    public long ReposedRows { get; init; }

    /// <summary>Selected rows whose rlnTomoParticleName got a /symN suffix.</summary>
    public long TomoNamesSuffixed { get; init; }

    public IReadOnlyList<string> SelectedColumns { get; init; } = [];
    public IReadOnlyList<string> ComplementColumns { get; init; } = [];

    /// <summary>Columns Selected adds after the source's: rlnClassNumber, then rlnTomoParticleName.</summary>
    public IReadOnlyList<string> AppendedColumns { get; init; } = [];

    /// <summary>What the log warned about.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Sites whose operator rotates reference maps exactly and by trilinear interpolation.</summary>
    public int ExactSites { get; init; }
    public int TrilinearSites { get; init; }
}

/// <summary>
/// Exports a latent-space selection of a pca3d result in one streaming pass over <c>pca3d_particles.star</c> and
/// <c>pca3d_embedding.npz</c> in lockstep, in constant memory whatever the particle count: one STAR row buffer, blocks
/// of 4096 embedding rows, the gates' partial sums per relabelling, then the reference maps in memory-budgeted
/// batches.
/// </summary>
/// <remarks>
/// Membership is <see cref="Pca3DSelectionEvaluator"/>'s, the browser's rules exactly (contract §2.3, §2.4). Rows are
/// copied token for token, without the bmPca3d* columns; with more than one gate Selected rows' rlnClassNumber is the
/// gate number (appended to Selected when the input has none; the complement keeps the input's columns). With symmetry
/// and re-posed rows, a row of relabelling w > 0 has its angles (and a complete prior triple) re-posed so that site
/// becomes site 1, partial priors are left out of Selected, and tilt-series particles get rlnTomoParticleName
/// <c>&lt;name&gt;/sym{w+1}</c>. Selected holds the gates' rows, Complement the eligible particles without one; invalid
/// particles, particles outside the filters and legacy symmetry copies are in neither. Outputs are written as
/// <c>.partial</c> files; <see cref="Commit"/> renames them and <see cref="Discard"/> deletes them.
/// </remarks>
public static class Pca3DSelectionExport
{
    public const string PartialSuffix = ".partial";

    private static readonly string[] AngleColumns = ["rlnAngleRot", "rlnAngleTilt", "rlnAnglePsi"];
    private static readonly string[] PriorColumns = ["rlnAngleRotPrior", "rlnAngleTiltPrior", "rlnAnglePsiPrior"];
    private static readonly string[] SubtomogramColumns = ["rlnTomoSubtomogramRot", "rlnTomoSubtomogramTilt", "rlnTomoSubtomogramPsi"];

    /// <summary>Final names of every output an export of <paramref name="gateCount"/> gates writes.</summary>
    public static IReadOnlyList<string> OutputNames(int gateCount) =>
        new[] { Pca3DSelect.SelectedStarName, Pca3DSelect.ComplementStarName }
            .Concat(Enumerable.Range(1, gateCount).Select(Pca3DSelect.ReferenceName)).ToArray();

    /// <param name="shownCounts">The explorer's counts, when known: if Relay counts differently, the export stops after
    /// the particle pass and builds no reference map (the caller discards the <c>.partial</c> STARs).</param>
    public static Pca3DSelectionExportResult Run(Pca3DSelectionExportInput input, TextWriter log, CancellationToken token,
        Pca3DShownCounts shownCounts = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Selection);
        log ??= TextWriter.Null;
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(input.OutputDirectory);
        int gateCount = input.Selection.Gates?.Count ?? 0;
        if (gateCount < 1)
            throw new InvalidOperationException("The selection has no selections.");
        try
        {
            return Export(input, log, token, watch, shownCounts);
        }
        catch
        {
            Discard(input.OutputDirectory, gateCount);
            throw;
        }
    }

    /// <summary>
    /// The layout of the embedding (contract §2.1) checked against the component maps and what the selection was made
    /// on: the format, G·K = D, site-major columns, the operators' group and the frozen sign characters.
    /// </summary>
    internal static Pca3DLatentLayout Layout(Pca3DEmbeddingReader embedding, Pca3DSelectionExportInput input)
    {
        string name = System.IO.Path.GetFileName(embedding.Path);
        int K = input.ComponentPaths.Count, D = embedding.LatentCount;
        string format = embedding.Format;
        if (input.Format is { } recorded &&
            (recorded == "closure") != (format == "closure"))
            throw new InvalidDataException($"The PCA 3D job recorded {Describe(recorded)}, but {name} holds {Describe(format)}. " +
                                           "The results changed; export the selection again from the explorer.");
        if (format != "closure")
        {
            if (D != K)
                throw new InvalidDataException($"{name} has {D} components, but there are {K} component maps.");
            if (input.Sites > 1)
                throw new InvalidDataException($"The selection was made on {input.Sites} symmetry sites, but {name} has one.");
            if (input.Characters != null && input.Characters.Any(c => c != 1))
                throw new InvalidDataException($"The selection has signed site sums, but {name} has one site.");
            return Pca3DLatentLayout.Single(K, format);
        }
        if (embedding.Operators == null)
            throw new InvalidDataException($"{name} labels its latent columns by site, but has no 'operators': Relay cannot tell its sites apart.");
        int G = embedding.Operators.Length;
        if (D != G * K)
            throw new InvalidDataException($"{name} has {D} latent columns, but {G} site{(G == 1 ? "" : "s")} × {K} generator{(K == 1 ? "" : "s")} make {G * K}.");
        for (int j = 0; j < D; j++)
        {
            if (embedding.LatentSite != null && (embedding.LatentSite.Length != D || embedding.LatentSite[j] != j / K))
                throw new InvalidDataException($"{name}: latent column {j + 1} is not site {j / K + 1}; Relay reads site-major latents only.");
            if (embedding.LatentGenerator != null && (embedding.LatentGenerator.Length != D || embedding.LatentGenerator[j] != j % K))
                throw new InvalidDataException($"{name}: latent column {j + 1} is not generator {j % K + 1}; Relay reads site-major latents only.");
        }
        if (input.Sites > 0 && input.Sites != G && !(input.Sites <= 1 && G == 1))
            throw new InvalidDataException($"The selection was made on {input.Sites} symmetry sites, but {name} has {G}. " +
                                           "The results changed; export the selection again from the explorer.");
        if (input.Characters != null && input.Characters.Count != K * G)
            throw new InvalidDataException($"The selection's site-sum signs list {input.Characters.Count} values, but {G} sites × {K} generators need {K * G}.");
        try
        {
            return Pca3DLatentLayout.FromOperators(embedding.Operators, K, "closure", input.Characters, input.Group);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{name}: {ex.Message}", ex);
        }
    }

    private static string Describe(string format) => format switch
    {
        "closure" => "generator-closure results (one row per particle)",
        "copies" => "results with a row per symmetry copy",
        _ => "results without symmetry sites",
    };

    private static Pca3DSelectionExportResult Export(Pca3DSelectionExportInput input, TextWriter log, CancellationToken token,
        Stopwatch watch, Pca3DShownCounts shownCounts)
    {
        string embeddingName = Path.GetFileName(input.EmbeddingPath), starName = Path.GetFileName(input.ParticlesStarPath);
        var embeddingBefore = Pca3DFileFingerprint.Of(input.EmbeddingPath);
        using var embedding = Pca3DEmbeddingReader.Open(input.EmbeddingPath);
        var layout = Layout(embedding, input);
        var evaluator = input.Selection.Compile(layout);
        int gates = evaluator.GateCount, G = layout.Sites, D = layout.Dimension;
        var poses = G > 1 ? input.Poses : Pca3DPoses.Original;
        bool reposing = poses == Pca3DPoses.Repose && G > 1;
        long rows = embedding.RowCount;
        var invariant = evaluator.Invariant.ToArray();

        var star = new StreamingStar(input.ParticlesStarPath, token);
        var block = star.FindBlock("particles") ?? star.FindBlock("")
            ?? throw new InvalidDataException($"{starName} has no data_particles block.");
        if (!block.IsLoop)
            throw new InvalidDataException($"{starName}: data_particles is not a loop.");
        if (block.RowCount != rows)
            throw new InvalidDataException($"{starName} has {block.RowCount} particle rows, but {embeddingName} has {rows}.");

        var columns = block.Columns;
        int[] angles = AngleColumns.Select(name => columns.IndexOf(name)).ToArray();
        int[] priors = PriorColumns.Select(name => columns.IndexOf(name)).ToArray();
        int[] subtomogram = SubtomogramColumns.Select(name => columns.IndexOf(name)).ToArray();
        if (reposing && angles.Any(c => c < 0))
            throw new InvalidOperationException("Re-posing needs rlnAngleRot, rlnAngleTilt and rlnAnglePsi; export with 'Keep original poses' instead.");
        int priorCount = priors.Count(c => c >= 0);
        bool reposePriors = reposing && priorCount == 3;
        var dropPriors = reposing && priorCount is > 0 and < 3
            ? priors.Where(c => c >= 0).ToHashSet()
            : [];
        int tomoColumn = columns.IndexOf("rlnTomoName"), nameColumn = columns.IndexOf("rlnTomoParticleName");
        int idColumn = columns.IndexOf("rlnTomoParticleId");
        bool tilt = tomoColumn >= 0;
        bool renaming = reposing && tilt;
        if (renaming && nameColumn < 0 && idColumn < 0)
            throw new InvalidOperationException("Re-posed tilt-series particles need rlnTomoParticleName or rlnTomoParticleId to be told " +
                                                "apart; export with 'Keep original poses' instead.");
        bool checkSubtomogram = renaming && subtomogram.All(c => c >= 0);

        var output = new List<int>();
        var outputNames = new List<string>();
        var dropped = new List<string>();
        for (int c = 0; c < columns.Count; c++)
            if (columns[c].StartsWith("bmPca3d", StringComparison.Ordinal))
                dropped.Add(columns[c]);
            else
            {
                output.Add(c);
                outputNames.Add(columns[c]);
            }
        // Selected: the source's columns without the partial priors; then the class, then the tomo names.
        var selectedOutput = output.Where(c => !dropPriors.Contains(c)).ToList();
        var selectedNames = selectedOutput.Select(c => columns[c]).ToList();
        dropped.AddRange(dropPriors.Order().Select(c => columns[c]));
        bool setClass = gates > 1;
        int classColumn = columns.IndexOf("rlnClassNumber");
        var appended = new List<string>();
        if (setClass && classColumn < 0)
        {
            selectedOutput.Add(-1);
            selectedNames.Add("rlnClassNumber");
            appended.Add("rlnClassNumber");
        }
        bool appendName = renaming && nameColumn < 0;
        if (appendName)
        {
            selectedOutput.Add(-2);
            selectedNames.Add("rlnTomoParticleName");
            appended.Add("rlnTomoParticleName");
        }
        int copyColumn = columns.IndexOf(Refund.JobResources.Pca3DModel.SymmetryCopyColumn);
        int validColumn = columns.IndexOf("bmPca3dValid");
        int subsetColumn = embedding.HasHalf ? columns.IndexOf("rlnRandomSubset") : -1;
        bool legacyCopies = layout.Format == "copies";

        string N0(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        log.WriteLine($"Reading {N0(rows)} rows of {starName} and {embeddingName} " +
                      $"({layout.Describe()}, {gates} selection{(gates == 1 ? "" : "s")}).");
        if (G > 1)
            log.WriteLine(reposing
                ? "Rows: one per matching site, re-posed so that site becomes site 1 (symmetry expansion)."
                : "Rows: one per particle, at its original pose.");
        var warnings = new List<string>();
        void Warn(string text)
        {
            warnings.Add(text);
            log.WriteLine("Warning: " + text);
        }
        if (dropPriors.Count > 0)
            log.WriteLine($"Dropped {string.Join(", ", dropPriors.Order().Select(c => columns[c]))}: partial angle priors cannot be re-posed.");

        var counts = new Pca3DSelectionCounts(gates);
        var gateMeans = new Pca3DGateMeans(layout, gates, poses);
        long selected = 0, complement = 0, reposed = 0, suffixed = 0;
        bool subtomogramAngles = false;
        var classes = new byte[G];
        var planned = new (int W, int Gate)[G];
        byte[] text = new byte[64];

        double Angle(StarRowBuffer values, long r, int column)
        {
            var raw = values.Value(column);
            if (Utf8Parser.TryParse(raw, out double value, out int consumed) && consumed == raw.Length && double.IsFinite(value))
                return value;
            throw new InvalidDataException($"{starName} row {(r + 1).ToString(CultureInfo.InvariantCulture)}: {columns[column]} " +
                                           $"is not a finite number ('{Encoding.UTF8.GetString(raw)}').");
        }

        // A source row's pose (and prior) matrices, made once for all its re-posed rows.
        double[] poseMatrix = new double[9], priorMatrix = new double[9];
        long matrixRow = -1;

        void Repose(StarRowBuffer values, long r, int[] triple, double[] matrix, double[] h)
        {
            if (matrixRow != r)
            {
                Pca3DSymmetry.EulerToMatrix(Angle(values, r, angles[0]), Angle(values, r, angles[1]), Angle(values, r, angles[2]), poseMatrix);
                if (reposePriors)
                    Pca3DSymmetry.EulerToMatrix(Angle(values, r, priors[0]), Angle(values, r, priors[1]), Angle(values, r, priors[2]), priorMatrix);
                matrixRow = r;
            }
            var (rot, tilt, psi) = Pca3DSymmetry.Repose(matrix, h);
            values.Replace(triple[0], text.AsSpan(0, Pca3DSymmetry.FormatAngle(rot, text)));
            values.Replace(triple[1], text.AsSpan(0, Pca3DSymmetry.FormatAngle(tilt, text)));
            values.Replace(triple[2], text.AsSpan(0, Pca3DSymmetry.FormatAngle(psi, text)));
        }

        void Row(long r, StarRowBuffer values, StarRowSink sink)
        {
            if ((r & (Pca3DEmbeddingReader.BlockRows - 1)) == 0)
                token.ThrowIfCancellationRequested();
            if (!embedding.Next())
                throw new InvalidDataException($"{embeddingName} ended before {starName} row {r + 1}.");
            long copy = embedding.Copy;
            bool valid = embedding.Valid;
            int half = embedding.Half;
            if (copyColumn >= 0 && !(TryInteger(values.Value(copyColumn), out long starCopy) && starCopy - 1 == copy))
                throw Mismatch(r, starName, embeddingName, Refund.JobResources.Pca3DModel.SymmetryCopyColumn);
            if (validColumn >= 0 && !(TryInteger(values.Value(validColumn), out long starValid) && starValid is 0 or 1 && (starValid == 1) == valid))
                throw Mismatch(r, starName, embeddingName, "bmPca3dValid");
            if (subsetColumn >= 0 && !(TryInteger(values.Value(subsetColumn), out long subset) && subset - 1 == half))
                throw Mismatch(r, starName, embeddingName, "rlnRandomSubset");
            if (copy < 0)
                throw new InvalidDataException($"{embeddingName} row {r + 1} has symmetry copy {copy}.");
            if (checkSubtomogram && !subtomogramAngles)
                foreach (int column in subtomogram)
                    if (!(Utf8Parser.TryParse(values.Value(column), out double angle, out int used) && used == values.Value(column).Length && angle == 0))
                        subtomogramAngles = true;
            // Legacy results: a particle is its copy-0 row; later copies are in neither output and not counted.
            if (legacyCopies && copy != 0)
                return;
            bool eligible = evaluator.IsEligible(embedding.Amplitude, half, valid);
            int n = 0;
            if (eligible)
            {
                evaluator.Classify(embedding.Latents, classes);
                n = Pca3DSelectionEvaluator.PlanRows(classes, invariant, poses, planned);
            }
            counts.Add(eligible, half, planned.AsSpan(0, n));
            if (!eligible)
                return;
            if (n == 0)
            {
                complement++;
                sink.Emit(1);
                return;
            }
            gateMeans.Add(embedding.Latents, planned.AsSpan(0, n));
            for (int i = 0; i < n; i++)
            {
                var (w, gate) = planned[i];
                values.RestoreAll();
                if (setClass)
                {
                    Utf8Formatter.TryFormat(gate, text, out int written);
                    if (classColumn >= 0) values.Replace(classColumn, text.AsSpan(0, written));
                    else values.SetAppended(0, text.AsSpan(0, written));
                }
                if (reposing && w > 0)
                {
                    double[] h = layout.Operators[w];
                    Repose(values, r, angles, poseMatrix, h);
                    if (reposePriors)
                        Repose(values, r, priors, priorMatrix, h);
                    reposed++;
                }
                if (renaming && (w > 0 || appendName))
                {
                    string name = nameColumn >= 0
                        ? Encoding.UTF8.GetString(values.Value(nameColumn))
                        : Encoding.UTF8.GetString(values.Value(tomoColumn)) + "/" + Encoding.UTF8.GetString(values.Value(idColumn));
                    if (w > 0)
                    {
                        name += "/sym" + (w + 1).ToString(CultureInfo.InvariantCulture);
                        suffixed++;
                    }
                    byte[] quoted = Encoding.UTF8.GetBytes(StreamingStar.Quote(name));
                    if (nameColumn >= 0) values.Replace(nameColumn, quoted);
                    else values.SetAppended(1, quoted);
                }
                selected++;
                sink.Emit(0);
            }
        }

        string directory = input.OutputDirectory;
        using (var selectedStream = Create(Partial(directory, Pca3DSelect.SelectedStarName)))
        using (var complementStream = Create(Partial(directory, Pca3DSelect.ComplementStarName)))
        {
            Stream[] destinations = [selectedStream, complementStream];
            foreach (var other in star.Blocks)
                if (other != block)
                    foreach (var destination in destinations)
                        star.CopyBlock(other, destination, token);
            string blockName = block.Name.Length == 0 ? "particles" : block.Name;
            StreamingStar.WriteLoopHeader(selectedStream, blockName, selectedNames);
            StreamingStar.WriteLoopHeader(complementStream, blockName, outputNames);
            star.FanOutRows(block, destinations, [selectedOutput, output], Row, token);
            selectedStream.Flush(true);
            complementStream.Flush(true);
        }

        if (embedding.RowsRead != rows || embedding.Next())
            throw new InvalidDataException($"{embeddingName} has more rows than {starName}.");
        try { star.EnsureUnchanged(); }
        catch (IOException) { throw new IOException($"{starName} changed while it was exported."); }
        if (Pca3DFileFingerprint.Of(input.EmbeddingPath) != embeddingBefore)
            throw new IOException($"{embeddingName} changed while it was exported.");

        // Gate means (§2.5): each relabelling's partial sums relabelled back, w ascending.
        var shown = Pca3DShownCounts.From(counts);
        var means = gateMeans.Means(counts.PerGate);
        var references = gateMeans.References(means);

        log.WriteLine($"Read {N0(rows)} rows: {N0(counts.Rows)} particles, {N0(counts.Eligible)} eligible.");
        for (int g = 0; g < gates; g++)
        {
            string halves = $"{N0(counts.PerGateByHalf[g][0])} / {N0(counts.PerGateByHalf[g][1])} by half";
            log.WriteLine(G > 1
                ? $"Selection {g + 1} ({input.Selection.Gates[g].Name}{(invariant[g] ? ", whole particle" : "")}): {N0(counts.PerGate[g])} rows " +
                  $"from {N0(counts.PerGateParticles[g])} particles ({halves})."
                : $"Selection {g + 1} ({input.Selection.Gates[g].Name}): {N0(counts.PerGate[g])} particles ({halves}).");
        }
        log.WriteLine(G > 1
            ? $"Selected {N0(selected)} rows from {N0(counts.UnionParticles)} particles ({N0(reposed)} re-posed), complement {N0(complement)}."
            : $"Selected {N0(selected)}, complement {N0(complement)}.");
        if (reposing)
            Warn($"Each image can appear up to {G} times: refine without symmetry and do not deduplicate these rows.");
        if (renaming)
            Warn("Re-posed copies are new particles named <name>/symN: per-particle data keyed by the old names " +
                 "(RELION 5 per-particle motion, Warp/M trajectories) does not follow them and must be re-refined. " +
                 "'Keep original poses' keeps the original names.");
        if (subtomogramAngles)
            Warn("rlnTomoSubtomogramRot/Tilt/Psi are not all 0: Beam ignores them, and Relay re-posed rlnAngleRot/Tilt/Psi as Beam reads them.");

        var result = new Pca3DSelectionExportResult(shown, means, rows, selected, complement, dropped)
        {
            ReferenceLatents = references,
            Layout = layout,
            Poses = poses,
            InvariantGates = invariant,
            ReposedRows = reposed,
            TomoNamesSuffixed = suffixed,
            SelectedColumns = selectedNames,
            ComplementColumns = outputNames,
            AppendedColumns = appended,
            Warnings = warnings,
            ExactSites = layout.Exact.Count(e => e),
            TrilinearSites = layout.Exact.Count(e => !e),
        };
        if (shownCounts != null && shown.FirstDifference(shownCounts) is { } difference)
        {
            log.WriteLine($"The counts differ from the explorer's ({difference}); no reference map was built.");
            return result;
        }

        log.WriteLine($"Writing {gates} reference map{(gates == 1 ? "" : "s")}.");
        if (G > 1 && result.TrilinearSites > 0)
            Warn($"References use trilinear rotation for {result.TrilinearSites} of {G} sites (slightly smoothed).");
        Pca3DReferenceBuilder.Write(input.MeanPath, input.ComponentPaths, layout, references,
            Enumerable.Range(1, gates).Select(g => Partial(directory, Pca3DSelect.ReferenceName(g))).ToArray(),
            input.PixelSize, input.ReferenceBudgetBytes, token);
        log.WriteLine($"Done in {watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s.");
        return result with { Warnings = warnings.ToArray() };
    }

    /// <summary>Renames an export's <c>.partial</c> outputs to their final names, replacing older ones.</summary>
    public static void Commit(string directory, int gateCount)
    {
        foreach (string name in OutputNames(gateCount))
            File.Move(Partial(directory, name), Path.Combine(directory, name), overwrite: true);
    }

    /// <summary>Deletes an export's <c>.partial</c> outputs, those that exist.</summary>
    public static void Discard(string directory, int gateCount)
    {
        foreach (string name in OutputNames(gateCount))
        {
            try { File.Delete(Partial(directory, name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string Partial(string directory, string name) => Path.Combine(directory, name + PartialSuffix);

    private static FileStream Create(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan);

    private static InvalidDataException Mismatch(long row, string starName, string embeddingName, string column) =>
        new($"{starName} row {(row + 1).ToString(CultureInfo.InvariantCulture)} does not match {embeddingName} ({column}).");

    /// <summary>An integer STAR value, written as an integer or an integral decimal ("2" or "2.0").</summary>
    internal static bool TryInteger(ReadOnlySpan<byte> text, out long value)
    {
        if (Utf8Parser.TryParse(text, out value, out int consumed) && consumed == text.Length)
            return true;
        if (Utf8Parser.TryParse(text, out double number, out consumed) && consumed == text.Length &&
            Math.Abs(number) < 9007199254740992 && number == Math.Floor(number))
        {
            value = (long)number;
            return true;
        }
        value = 0;
        return false;
    }
}

/// <summary>selection.json: what an export job made and how its counts compare with the explorer's.</summary>
public sealed record Pca3DSelectionReport
{
    public const int CurrentFormat = 2;

    [JsonPropertyName("format")] public int Format { get; init; } = CurrentFormat;
    [JsonPropertyName("sourceJobId")] public int SourceJobId { get; init; }
    [JsonPropertyName("sourceResultStamp")] public string SourceResultStamp { get; init; } = "";
    [JsonPropertyName("embedding")] public Pca3DFileFingerprint Embedding { get; init; }
    [JsonPropertyName("particles")] public Pca3DFileFingerprint Particles { get; init; }
    [JsonPropertyName("selection")] public Pca3DSelection Selection { get; init; }

    /// <summary>"repose" or "original".</summary>
    [JsonPropertyName("poses")] public string Poses { get; init; } = Pca3DSelect.PosesOriginal;

    [JsonPropertyName("sites")] public int Sites { get; init; } = 1;
    [JsonPropertyName("generators")] public int Generators { get; init; }
    [JsonPropertyName("group")] public string Group { get; init; }

    /// <summary>The sum axes' sign characters (K·G, [k·G + g]); null with one site.</summary>
    [JsonPropertyName("characters")] public IReadOnlyList<int> Characters { get; init; }

    [JsonPropertyName("counts")] public Pca3DShownCounts Counts { get; init; }
    [JsonPropertyName("shownCounts")] public Pca3DShownCounts ShownCounts { get; init; }
    [JsonPropertyName("countsMatch")] public bool CountsMatch { get; init; }
    [JsonPropertyName("rowsRead")] public long RowsRead { get; init; }
    [JsonPropertyName("selectedRows")] public long SelectedRows { get; init; }
    [JsonPropertyName("complementRows")] public long ComplementRows { get; init; }

    /// <summary>Selected rows written at another site's pose.</summary>
    [JsonPropertyName("reposedRows")] public long ReposedRows { get; init; }

    /// <summary>Selected rows whose rlnTomoParticleName got a /symN suffix.</summary>
    [JsonPropertyName("tomoNamesSuffixed")] public long TomoNamesSuffixed { get; init; }

    [JsonPropertyName("droppedColumns")] public IReadOnlyList<string> DroppedColumns { get; init; } = [];
    [JsonPropertyName("appendedColumns")] public IReadOnlyList<string> AppendedColumns { get; init; } = [];
    [JsonPropertyName("warnings")] public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Sites rotated exactly and trilinearly in the reference maps.</summary>
    [JsonPropertyName("referenceRotation")] public Pca3DReferenceRotation ReferenceRotation { get; init; }

    [JsonPropertyName("gates")] public IReadOnlyList<Pca3DSelectionReportGate> Gates { get; init; } = [];
}

/// <summary>How many sites the reference maps rotate exactly and by trilinear interpolation.</summary>
public sealed record Pca3DReferenceRotation
{
    [JsonPropertyName("exact")] public int Exact { get; init; }
    [JsonPropertyName("trilinear")] public int Trilinear { get; init; }
}

/// <summary>One gate of selection.json.</summary>
public sealed record Pca3DSelectionReportGate
{
    /// <summary>1-based; the class number of its rows when there are several gates.</summary>
    [JsonPropertyName("number")] public int Number { get; init; }
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";

    /// <summary>Whether the gate reads sum axes with trivial characters only (one row per particle).</summary>
    [JsonPropertyName("invariant")] public bool Invariant { get; init; }

    /// <summary>Selected rows of the gate.</summary>
    [JsonPropertyName("rows")] public long Rows { get; init; }

    /// <summary>Distinct particles among them.</summary>
    [JsonPropertyName("particles")] public long Particles { get; init; }

    /// <summary>The mean latent of its rows (D values), null without rows.</summary>
    [JsonPropertyName("meanLatent")] public IReadOnlyList<double> MeanLatent { get; init; } = [];

    /// <summary>The latent its reference map shows (D values), null without rows.</summary>
    [JsonPropertyName("referenceLatent")] public IReadOnlyList<double> ReferenceLatent { get; init; } = [];

    /// <summary>File name of its reference map, beside selection.json.</summary>
    [JsonPropertyName("reference")] public string Reference { get; init; } = "";
}
