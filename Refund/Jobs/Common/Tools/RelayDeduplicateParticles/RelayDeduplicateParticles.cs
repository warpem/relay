using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Common.Tools.DeduplicateParticles;
using Refund.UIFields;
using Refund.Utils;
using Warp.Tools;

namespace Refund.Jobs.Common.Tools.RelayDeduplicateParticles;

/// <summary>
/// Removes particles closer together than a minimum distance within each micrograph or tomogram, in-process with
/// <see cref="ParticleDeduplicator"/>: a stand-in for the Beam-based Deduplicate particles job that needs no external
/// module. Reads Warp's pixel coordinates and RELION 5's centred Å coordinates, compares in 3D, and keeps the
/// best-scoring particle of each cluster. Several connected particle sets are merged first; a folder of per-micrograph
/// or per-tomogram STAR files stays a folder. Writes the same report as Beam, so the job card is shared.
/// </summary>
[GenerateReadOnly]
public class RelayDeduplicateParticles : Job, ILocalJob
{
    public override int2 CardSquareCount { get; set; } = new(2, 1);
    public override string TypeGuid => "9d4a6e2f-0b71-4c38-8e5a-2f6c1d93b7e4";
    public override string TypeCategory => "Common.Tools.Deduplicate particles (Relay)";
    public override string TypeName => "Deduplicate particles (Relay)";
    public override string TypeNameShort => "Dedup (Relay)";
    public override string TypeDescription => "Remove particles closer together than a minimum distance, without external tools";
    public override JobQueueType QueueType => JobQueueType.Local;
    public override int GpuCount => 0;
    public override bool IsIterative => false;
    public override Type ExpandedViewType => null;

    public const string PortInParticles = "Particles";
    public const string PortOutParticles = "Particles";

    /// <summary>Score columns tried, in order, by <see cref="DuplicateScore.Auto"/>; higher is better.</summary>
    public static readonly string[] AutoScoreColumns =
        ["bmSignalScale", "rlnLogLikeliContribution", "rlnMaxValueProbDistribution", "rlnAutopickFigureOfMerit", "rlnLCCmax"];

    #region Parameters

    [UiFieldGroup("Parameters", 0)]
    [UiDecimal("", "Minimum distance", min: 0.1, max: 10000, stepSize: 1, unit: "Å",
        helpText: "Particles at most this far apart, after re-centring on their refined shifts, are duplicates. " +
                  "Distances are 3D for tomograms.")]
    [RelayProperty]
    public decimal Distance { get; set; } = 20;

    [UiEnum("", "Remove", typeof(DuplicateRemoval),
        helpText: "Remove the worse-scoring particle of each duplicate, keeping the best of a cluster, or every particle that has a duplicate.")]
    [RelayProperty]
    public DuplicateRemoval Removal { get; set; } = DuplicateRemoval.Worse;

    [UiEnum("", "Score", typeof(DuplicateScore),
        helpText: "Automatic uses the first column present of bmSignalScale, rlnLogLikeliContribution, " +
                  "rlnMaxValueProbDistribution, rlnAutopickFigureOfMerit and rlnLCCmax, higher being better. " +
                  "Without a score, the particle listed first is kept.",
        ConditionalOnField = nameof(Removal), ConditionalOnValue = DuplicateRemoval.Worse)]
    [RelayProperty]
    public DuplicateScore Score { get; set; } = DuplicateScore.Auto;

    public bool UsesScoreColumn => Removal == DuplicateRemoval.Worse && Score == DuplicateScore.Column;

    [UiString("", "Score column", helpText: "STAR column ranking duplicates, e.g. rlnAutopickFigureOfMerit.",
        ConditionalOnField = nameof(UsesScoreColumn), ConditionalOnValue = true)]
    [RelayProperty]
    public string ScoreColumn { get; set; } = "";

    [UiBool("", "Lower is better", helpText: "Keep the particle with the lowest value in the score column.",
        ConditionalOnField = nameof(UsesScoreColumn), ConditionalOnValue = true)]
    [RelayProperty]
    public bool LowerIsBetter { get; set; }

    [UiDecimalNullable("", "Coordinate pixel size", min: 0, stepSize: 0.001, unit: "Å", isAdvanced: true,
        helpText: "Pixel size of rlnCoordinateX/Y/Z (for Warp exports, the export's output pixel size). Leave empty to " +
                  "use the particle set's own, or, if it doesn't know it, the STAR file's optics table. Not used for " +
                  "RELION 5's centred Å coordinates.")]
    [RelayProperty]
    public decimal? CoordinatePixelSize { get; set; }

    #endregion

    /// <summary>Particles left after deduplication, or -1 until the run has published them.</summary>
    [RelayProperty, Clearable] public int KeptParticleCount { get; set; } = -1;

    public string ResParticlesStar => Path.Combine(DirectoryPath, "particles.star");
    public string ResParticlesDirectory => Path.Combine(DirectoryPath, "particles");
    public string ResOptimisationSetStar => Path.Combine(DirectoryPath, "optimisation_set.star");
    /// <summary>Summary of the run in Beam's report format, written last; its presence means the output is complete.</summary>
    public string ResReport => Path.Combine(DirectoryPath, "deduplication.json");

    public RelayDeduplicateParticles()
    {
        PortsIn = new(new Dictionary<string, PortIn>
        {
            [PortInParticles] = new(this, typeof(ParticleSet), PortInParticles, "Particles", 1, int.MaxValue)
        });
        PortsOut = new(new Dictionary<string, PortOut>
        {
            [PortOutParticles] = new(this, typeof(ParticleSet), PortOutParticles, "Particles", GetParticles)
        });
    }

    private ParticleSet InputParticles() => ParticleInputs.Describe(PortsIn[PortInParticles]);

    private static bool IsFolder(ParticleSet particles) => !particles.HasSingleStar && particles.HasMultiStar;

    private ParticleSet GetParticles(int iteration)
    {
        var input = InputParticles();
        var result = input?.Copy();
        if (result == null)
            return null;

        if (IsFolder(input))
        {
            string directory = ResParticlesDirectory;
            var toInputPath = input.ToMultiStarPath;
            result.ParticlesMultiStarDirectory = directory;
            result.ToMultiStarPath = toInputPath == null ? null : path => Path.Combine(directory, Path.GetFileName(toInputPath(path)));
        }
        else
        {
            result.ParticlesSingleStarPath = ResParticlesStar;
            if (!string.IsNullOrEmpty(input.OptimisationSetStarPath))
                result.OptimisationSetStarPath = ResOptimisationSetStar;
        }
        result.ItemCount = KeptParticleCount >= 0 ? KeptParticleCount : null;
        return result;
    }

    public override Dictionary<string, List<string>> ValidatePortInputs()
    {
        var errors = base.ValidatePortInputs();
        foreach (var (_, particles) in ParticleInputs.Sources(PortsIn[PortInParticles]))
        {
            if (particles == null)
                continue;
            if (!particles.HasSingleStar && !particles.HasMultiStar)
                AddPortValidationError(errors, PortInParticles, "The particles have neither a STAR file nor a folder of them.");
            if (particles.HasNormalizedCoords)
                AddPortValidationError(errors, PortInParticles,
                    "Normalized coordinates (e.g. straight from template matching) aren't supported; extract the particles first.");
        }
        return errors;
    }

    public override Dictionary<string, string> ValidateInputs()
    {
        var errors = base.ValidateInputs();
        if (Distance <= 0)
            errors[nameof(Distance)] = "The minimum distance must be positive.";
        if (UsesScoreColumn && string.IsNullOrWhiteSpace(ScoreColumn))
            errors[nameof(ScoreColumn)] = "Name the STAR column to rank duplicates by.";
        else if (UsesScoreColumn && ScoreColumn.Trim().Any(char.IsWhiteSpace))
            errors[nameof(ScoreColumn)] = "A STAR column name can't contain spaces.";
        if (CoordinatePixelSize is <= 0)
            errors[nameof(CoordinatePixelSize)] = "The coordinate pixel size must be positive or empty.";
        return errors;
    }

    /// <summary>The field if set, otherwise the particle set's if it knows it; null leaves it to the STAR file.</summary>
    public decimal? EffectiveCoordinatePixelSize(ParticleSet particles) =>
        CoordinatePixelSize ?? (particles.HasCoordPixelSize ? particles.CoordPixelSize : null);

    public ParticleDeduplicator.Options ComposeOptions(ParticleSet particles)
    {
        bool worse = Removal == DuplicateRemoval.Worse;
        IReadOnlyList<string> candidates = !worse || Score == DuplicateScore.None ? []
            : Score == DuplicateScore.Column ? [ScoreColumn.Trim()] : AutoScoreColumns;
        return new ParticleDeduplicator.Options(
            (double)Distance,
            DropBoth: !worse,
            candidates,
            ScoreRequired: UsesScoreColumn,
            LowerIsBetter: UsesScoreColumn && LowerIsBetter,
            CoordinatePixelSize: EffectiveCoordinatePixelSize(particles) is { } p ? (double)p : null);
    }

    public override void Stage()
    {
        base.Stage();
        // Only particles are rewritten. A RELION optimisation set must name the deduplicated file; the tomograms are
        // unchanged and stay where they are.
        var particles = InputParticles();
        if (particles != null && !IsFolder(particles) && !string.IsNullOrEmpty(particles.OptimisationSetStarPath))
        {
            Directory.CreateDirectory(DirectoryPath);
            ExpandSymmetry.ExpandSymmetry.AdaptOptimisationSet(particles.OptimisationSetStarPath, ResOptimisationSetStar,
                Space.GetRelativePath(ResParticlesStar));
        }
    }

    public void RunLocal(CancellationToken token)
    {
        var errors = ValidateInputs();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("\n", errors.Values));
        var particles = InputParticles() ?? throw new InvalidOperationException("Connect input particles.");
        if (particles.HasNormalizedCoords)
            throw new InvalidOperationException("Normalized coordinates aren't supported; extract the particles first.");

        Directory.CreateDirectory(RelayResultsDirectoryPath);
        using var log = File.CreateText(LogFilePath(0));
        log.AutoFlush = true;
        var options = ComposeOptions(particles);
        log.WriteLine($"Removing particles within {Distance.ToString(CultureInfo.InvariantCulture)} Å of each other, " +
                      (options.DropBoth ? "both of each pair." : "keeping the better."));
        if (options.CoordinatePixelSize is { } pixelSize)
            log.WriteLine($"Coordinate pixel size: {pixelSize.ToString(CultureInfo.InvariantCulture)} Å.");

        // (input, output) pairs; a folder is written beside its final name and moved into place once complete.
        bool folder = IsFolder(particles);
        string outputDirectory = folder ? ResParticlesDirectory + "." + Guid.NewGuid().ToString("N") + ".tmp" : null;
        List<(string Input, string Output)> files;
        if (folder)
        {
            string inputDirectory = Path.GetFullPath(particles.ParticlesMultiStarDirectory, Space.RootDirectory);
            Directory.CreateDirectory(outputDirectory);
            files = Directory.GetFiles(inputDirectory, "*.star").Order(StringComparer.Ordinal)
                .Select(f => (f, Path.Combine(outputDirectory, Path.GetFileName(f)))).ToList();
            log.WriteLine($"Reading {files.Count} STAR files in {inputDirectory}.");
        }
        else
        {
            string input = Path.GetFullPath(particles.ParticlesSingleStarPath, Space.RootDirectory);
            files = [(input, ResParticlesStar)];
            log.WriteLine($"Reading {input}.");
        }

        var report = new ParticleDeduplicator.Report
        {
            DistanceAngstrom = (double)Distance,
            Drop = options.DropBoth ? "both" : "worse",
            LowerIsBetter = options.LowerIsBetter
        };
        var neighbours = new List<double>();
        var scoreColumns = new HashSet<string>();
        bool is3D = false, byTomogram = false, anyUnscored = false;
        try
        {
            foreach (var (input, output) in files)
            {
                token.ThrowIfCancellationRequested();
                var result = ParticleDeduplicator.ProcessFile(input, output, options, token);
                report.Particles += result.Particles;
                report.Kept += result.Kept;
                report.Groups += result.Groups;
                neighbours.AddRange(result.NearestNeighbours);
                is3D |= result.Is3D;
                byTomogram |= result.ByTomogram;
                if (result.ScoreColumn != null) scoreColumns.Add(result.ScoreColumn);
                else anyUnscored = true;
                if (result.PixelSizeFromStar is { } fromStar)
                    log.WriteLine($"{Path.GetFileName(input)}: coordinate pixel size {fromStar.ToString(CultureInfo.InvariantCulture)} Å from the optics table.");
                if (folder && files.Count > 1)
                    continue;
                log.WriteLine($"{Path.GetFileName(input)}: kept {result.Kept:N0} of {result.Particles:N0} in {result.Groups:N0} " +
                              (result.ByTomogram || result.Is3D ? "tomograms" : "micrographs") + (result.Is3D ? ", in 3D." : ", in 2D."));
            }
            if (folder)
            {
                if (Directory.Exists(ResParticlesDirectory))
                    Directory.Delete(ResParticlesDirectory, recursive: true);
                Directory.Move(outputDirectory, ResParticlesDirectory);
            }
        }
        finally
        {
            if (outputDirectory != null && Directory.Exists(outputDirectory))
                Directory.Delete(outputDirectory, recursive: true);
        }

        report.Removed = report.Particles - report.Kept;
        report.GroupKind = byTomogram || is3D ? "tilt series" : "micrograph";
        if (!options.DropBoth && options.ScoreCandidates.Count > 0)
        {
            if (scoreColumns.Count == 0)
                log.WriteLine("No score column found; the particle listed first was kept.");
            else
            {
                report.Score = string.Join(", ", scoreColumns.Order(StringComparer.Ordinal));
                log.WriteLine($"Ranked duplicates by {report.Score}" + (anyUnscored ? " where present, file order elsewhere." : "."));
            }
        }
        report.NearestNeighbourAngstrom = ParticleDeduplicator.Histogram(neighbours, (double)Distance);
        if (report.NearestNeighbourAngstrom.Particles > 0)
            log.WriteLine($"Median nearest-neighbour distance: {report.NearestNeighbourAngstrom.Quantiles["p50"]:F1} Å.");
        log.WriteLine($"Kept {report.Kept:N0} of {report.Particles:N0} particles; removed {report.Removed:N0}" +
                      (folder ? $" across {files.Count} files." : "."));

        string temporary = ResReport + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(report));
        File.Move(temporary, ResReport, overwrite: true);
    }

    public override Action TrackProgressLogs()
    {
        var stderrUpdate = base.TrackProgressLogs();
        if (LogsAvailableIteration >= 0 || !File.Exists(LogFilePath(0)))
            return stderrUpdate;
        return () => { stderrUpdate?.Invoke(); LogsAvailableIteration = 0; };
    }

    public override Action TrackProgressResults()
    {
        if (KeptParticleCount >= 0 && VisAvailableIteration >= 0)
            return null;
        ParticleDeduplicator.Report report;
        try
        {
            report = JsonSerializer.Deserialize<ParticleDeduplicator.Report>(File.ReadAllText(ResReport));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (report == null)
            return null;

        bool baked = false;
        if (VisAvailableIteration < 0)
        {
            Directory.CreateDirectory(RelayResultsDirectoryPath);
            try
            {
                if (!File.Exists(VisCard(0)))
                    BakeryWrapper.DeduplicateParticlesJobCard(ResReport, VisCard(0));
                baked = true;
            }
            // The particles are there without their card, which then shows the log.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                WriteToLifecycleLog($"The job card could not be made: {ex.Message}").GetAwaiter().GetResult();
            }
        }

        int kept = checked((int)report.Kept);
        if (KeptParticleCount == kept && !baked)
            return null;
        return () =>
        {
            KeptParticleCount = kept;
            if (baked)
                VisAvailableIteration = 0;
        };
    }
}
