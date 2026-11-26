using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.UIFields;
using Refund.Utils;
using Refund.Utils.Star;
using Warp.Tools;

namespace Refund.Jobs.Common.Tools.RelionDeduplicateParticles;

public enum RelionDuplicateScore
{
    [Display(Name = "Automatic")] Auto,
    [Display(Name = "STAR column")] Column,
    [Display(Name = "None (file order)")] None
}

/// <summary>
/// Removes particles closer together than a minimum distance within each micrograph or tomogram, with
/// <c>relion_star_handler --remove_duplicates</c>: a stand-in for the Beam-based Deduplicate particles job that needs
/// only RELION.
/// <para>
/// RELION compares every pair within a micrograph (rlnMicrographName) or tomogram (rlnTomoName), re-centring coordinates
/// on rlnOriginX/Y(/Z)Angst, and of each pair closer than the threshold it drops the one listed <em>earlier</em>. So that
/// the better particle survives, <see cref="Stage"/> writes a copy of the input sorted by score, worst first. RELION's
/// rule is pairwise rather than greedy: in a chain A–B–C where only neighbours are close, both A and B are dropped
/// even if A and C are far apart. RELION also writes the dropped rows to <c>particles_removed.star</c>.
/// </para>
/// Several connected particle sets are merged first; folders of per-micrograph STAR files are not supported.
/// </summary>
[GenerateReadOnly]
public class RelionDeduplicateParticles : RelionJob, IClusterJob
{
    public override int2 CardSquareCount { get; set; } = new(2, 1);
    public override string TypeGuid => "3b9e5d21-8f4a-4c7e-a2d6-1e0f7b6c94d8";
    public override string TypeCategory => "Common.Tools.Deduplicate particles (RELION)";
    public override string TypeName => "Deduplicate particles (RELION)";
    public override string TypeNameShort => "Dedup (RELION)";
    public override string TypeDescription => "Remove particles closer together than a minimum distance using relion_star_handler";
    public override JobQueueType QueueType => JobQueueType.CPU;
    public override int GpuCount => 0;
    public override int CoreCount => 1;
    public override int ProcessCount => 1;
    public override int MemoryGb => Memory;
    public override bool IsIterative => false;
    public override Type ExpandedViewType => null;
    public override string CommandName => "relion_star_handler";

    public const string PortInParticles = "Particles";
    public const string PortOutParticles = "Particles";

    /// <summary>Score columns tried, in order, by <see cref="RelionDuplicateScore.Auto"/>; higher is better.</summary>
    public static readonly string[] AutoScoreColumns =
        ["rlnLogLikeliContribution", "rlnMaxValueProbDistribution", "rlnAutopickFigureOfMerit", "rlnLCCmax"];

    #region Parameters

    [UiFieldGroup("Parameters", 0)]
    [UiDecimal("", "Minimum distance", min: 0.1, max: 10000, stepSize: 1, unit: "Å",
        helpText: "Particles closer than this, after re-centring on their refined shifts, are duplicates.")]
    [RelayProperty]
    public decimal Distance { get; set; } = 20;

    [UiEnum("", "Keep", typeof(RelionDuplicateScore),
        helpText: "Which particle of a duplicate pair survives. Automatic keeps the higher value of the first column " +
                  "present among rlnLogLikeliContribution, rlnMaxValueProbDistribution, rlnAutopickFigureOfMerit and " +
                  "rlnLCCmax, or falls back to file order. File order keeps the particle listed later, as RELION does.")]
    [RelayProperty]
    public RelionDuplicateScore Score { get; set; } = RelionDuplicateScore.Auto;

    public bool UsesScoreColumn => Score == RelionDuplicateScore.Column;

    [UiString("", "Score column", helpText: "STAR column ranking duplicates, e.g. rlnAutopickFigureOfMerit.",
        ConditionalOnField = nameof(UsesScoreColumn), ConditionalOnValue = true)]
    [RelayProperty]
    public string ScoreColumn { get; set; } = "";

    [UiBool("", "Lower is better", helpText: "Keep the particle with the lowest value in the score column.",
        ConditionalOnField = nameof(UsesScoreColumn), ConditionalOnValue = true)]
    [RelayProperty]
    public bool LowerIsBetter { get; set; }

    [UiDecimalNullable("", "Coordinate pixel size", min: 0, stepSize: 0.001, unit: "Å", isAdvanced: true,
        helpText: "Pixel size of rlnCoordinateX/Y, passed as --image_angpix. Leave empty to use the particle set's own; " +
                  "if that is unknown too, RELION assumes the extracted images' pixel size, which is wrong for binned " +
                  "extraction. Ignored for tomograms' centred Å coordinates.")]
    [RelayProperty]
    public decimal? CoordinatePixelSize { get; set; }

    [UiFieldGroup("Compute", 1)]
    [UiInt("", "Host memory", min: 1, max: 4096, unit: "GB")]
    [RelayProperty]
    public int Memory { get; set; } = 8;

    #endregion

    /// <summary>Particles left after deduplication, or -1 until the run has published them.</summary>
    [RelayProperty, Clearable] public int KeptParticleCount { get; set; } = -1;

    public string ResParticlesStar => Path.Combine(DirectoryPath, "particles.star");
    /// <summary>RELION's name for the dropped rows: the output name with <c>_removed</c> appended.</summary>
    public string ResRemovedStar => Path.Combine(DirectoryPath, "particles_removed.star");
    public string ResOptimisationSetStar => Path.Combine(DirectoryPath, "optimisation_set.star");
    /// <summary>The input reordered worst-first by score, written in <see cref="Stage"/> when a score is used.</summary>
    public string SortedInputStar => Path.Combine(DirectoryPath, "sorted_input.star");

    public RelionDeduplicateParticles()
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

    private ParticleSet GetParticles(int iteration)
    {
        var input = InputParticles();
        var result = input?.Copy();
        if (result == null)
            return null;
        result.ParticlesSingleStarPath = ResParticlesStar;
        result.ParticlesMultiStarDirectory = "";
        result.ToMultiStarPath = null;
        if (!string.IsNullOrEmpty(input.OptimisationSetStarPath))
            result.OptimisationSetStarPath = ResOptimisationSetStar;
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
            if (!particles.HasSingleStar)
                AddPortValidationError(errors, PortInParticles,
                    "relion_star_handler needs one particle STAR file; folders of per-micrograph STAR files aren't supported.");
            if (particles.HasNormalizedCoords)
                AddPortValidationError(errors, PortInParticles, "Normalized coordinates aren't supported; the coordinates need a pixel size.");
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
        if (Memory < 1)
            errors[nameof(Memory)] = "Host memory must be positive.";
        return errors;
    }

    /// <summary>The pixel size passed as --image_angpix: the field if set, else the particle set's if known.</summary>
    public decimal? EffectiveCoordinatePixelSize(ParticleSet particles) =>
        CoordinatePixelSize ?? (particles.HasCoordPixelSize ? particles.CoordPixelSize : null);

    /// <summary>Whether <see cref="Stage"/> sorts the input; RELION then reads <see cref="SortedInputStar"/>.</summary>
    private bool UsesScore => Score != RelionDuplicateScore.None;

    public override Dictionary<string, string> ComposeCommandArguments()
    {
        var errors = ValidateInputs();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("\n", errors.Values));
        var particles = InputParticles() ?? throw new InvalidOperationException("Connect input particles.");
        if (!particles.HasSingleStar)
            throw new InvalidOperationException("relion_star_handler needs one particle STAR file.");
        if (particles.HasNormalizedCoords)
            throw new InvalidOperationException("Normalized coordinates aren't supported; the coordinates need a pixel size.");

        // Stage() always writes the sorted copy when a score is used; with no score column found it is a plain copy.
        string input = UsesScore ? SortedInputStar : Path.GetFullPath(particles.ParticlesSingleStarPath, Space.RootDirectory);
        var args = new Dictionary<string, string>
        {
            ["i"] = Space.GetRelativePath(input),
            ["o"] = Space.GetRelativePath(ResParticlesStar),
            ["remove_duplicates"] = Distance.ToString(CultureInfo.InvariantCulture)
        };
        if (!particles.HasCenteredCoords && EffectiveCoordinatePixelSize(particles) is { } pixelSize)
            args["image_angpix"] = pixelSize.ToString(CultureInfo.InvariantCulture);
        return args;
    }

    public override void Stage()
    {
        base.Stage();
        var particles = InputParticles();
        if (particles == null)
            return;
        Directory.CreateDirectory(DirectoryPath);

        if (UsesScore)
        {
            string input = Path.GetFullPath(particles.ParticlesSingleStarPath, Space.RootDirectory);
            string used = SortWorstFirst(input, SortedInputStar,
                Score == RelionDuplicateScore.Column ? [ScoreColumn.Trim()] : AutoScoreColumns,
                Score == RelionDuplicateScore.Column && LowerIsBetter,
                required: Score == RelionDuplicateScore.Column);
            WriteToLifecycleLog(used == null
                    ? "No score column found; RELION keeps the particle listed later."
                    : $"Ranking duplicates by {used}.")
                .GetAwaiter().GetResult();
        }

        // RELION only rewrites particles. A RELION optimisation set must name the deduplicated file.
        if (!string.IsNullOrEmpty(particles.OptimisationSetStarPath))
            ExpandSymmetry.ExpandSymmetry.AdaptOptimisationSet(particles.OptimisationSetStarPath, ResOptimisationSetStar,
                Space.GetRelativePath(ResParticlesStar));
    }

    /// <summary>
    /// Copies a STAR file with its particle loop stably reordered so the best-scoring particle comes last, since RELION
    /// drops the earlier particle of each duplicate pair. Every other block is copied byte for byte. Values that don't
    /// parse as numbers rank worst. Returns the column used, or null (and a plain copy) if none of
    /// <paramref name="candidates"/> is present and <paramref name="required"/> is false.
    /// </summary>
    internal static string SortWorstFirst(string input, string output, IReadOnlyList<string> candidates, bool lowerIsBetter,
        bool required, CancellationToken cancellationToken = default)
    {
        var star = new StreamingStar(input, cancellationToken);
        var block = FindParticleBlock(star, input);
        string column = candidates.FirstOrDefault(block.Columns.Contains);
        if (column == null)
        {
            if (required)
                throw new InvalidDataException($"{input}: no column _{candidates[0]} in the particle loop.");
            File.Copy(input, output, overwrite: true);
            return null;
        }

        int scoreIndex = block.Columns.IndexOf(column);
        var rows = new List<string[]>(checked((int)block.RowCount));
        var scores = new List<double>(rows.Capacity);
        star.ReadRows(block, row =>
        {
            rows.Add((string[])row.Clone());
            bool parsed = double.TryParse(StreamingStar.Value(row[scoreIndex]), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                          && !double.IsNaN(v);
            // Ascending order puts the best last; unparseable values go first so they lose every comparison.
            scores.Add(!parsed ? double.NegativeInfinity : lowerIsBetter ? -v : v);
        }, cancellationToken);
        star.EnsureUnchanged();

        var order = Enumerable.Range(0, rows.Count).OrderBy(i => scores[i]).ThenBy(i => i);

        string temporary = output + ".tmp";
        using (var source = File.OpenRead(input))
        using (var destination = File.Create(temporary))
        {
            CopyRange(source, destination, 0, block.Start);
            using (var writer = new StreamWriter(destination, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" })
            {
                if (!block.StartsAtLineStart)
                    writer.WriteLine();
                foreach (int i in order)
                    StreamingStar.WriteRow(writer, rows[i]);
                writer.WriteLine();
            }
            CopyRange(source, destination, block.End, source.Length);
        }
        File.Move(temporary, output, overwrite: true);
        return column;
    }

    private static void CopyRange(Stream source, Stream destination, long start, long end)
    {
        source.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[1 << 16];
        for (long left = end - start; left > 0;)
        {
            int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read == 0)
                throw new EndOfStreamException();
            destination.Write(buffer, 0, read);
            left -= read;
        }
    }

    /// <summary><c>data_particles</c>, or the file's one loop with coordinates.</summary>
    private static StreamingStar.Block FindParticleBlock(StreamingStar star, string path)
    {
        var block = star.FindBlock("particles");
        if (block is { IsLoop: true })
            return block;
        var loops = star.Blocks.Where(b => b.IsLoop && (b.Columns.Contains("rlnCoordinateX") ||
                                                        b.Columns.Contains("rlnCenteredCoordinateXAngst"))).ToArray();
        if (loops.Length != 1)
            throw new InvalidDataException($"{path}: expected one particle loop.");
        return loops[0];
    }

    private long _lastLogSize = -1;

    public override Action TrackProgressLogs()
    {
        JobTools.EnsureResultsDirectory(RelayResultsDirectoryPath);
        if (!JobTools.HasLogFileChanged(PathStdOut, ref _lastLogSize))
            return null;
        var lines = JobTools.CleanProgressBarLines(File.ReadAllText(PathStdOut).Split('\n'));
        JobTools.WriteLogFile(string.Join('\n', lines), LogFilePath(0));
        return () => { LogsAvailableIteration = 0; };
    }

    public override Action TrackProgressResults()
    {
        // RELION writes particles.star in one go after deduplicating, then the success marker is touched.
        if (KeptParticleCount >= 0 || !File.Exists(PathSuccess))
            return null;
        int kept;
        try { kept = checked((int)DeduplicateParticles.DeduplicateParticles.CountParticles(ResParticlesStar)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        return () => KeptParticleCount = kept;
    }
}
