using System.Globalization;
using System.Text;
using Refund.DataModel;
using Refund.JobResources;
using Refund.Utils.Star;

namespace Refund.Utils;

/// <summary>
/// Checks class selections on a job's inputs and stages the ones that cannot be a view: a particle
/// input without some classes needs its own STAR file, since the source's file lists every class.
/// </summary>
public static class ClassSelectionInputs
{
    public static IEnumerable<(PortIn Port, Edge Edge, string Message)> Errors(Job job) =>
        job.PortsIn.Values.Where(port => port.IsActive())
            .SelectMany(port => port.Edges.Select(edge =>
                (port, edge, Message: Edge.SelectionError(port, edge.Source, edge.ClassSelection))))
            .Where(error => error.Message != null);

    internal static void Stage(Job job, CancellationToken cancellationToken)
    {
        // Upstream settings may have changed the class lists since the job was queued.
        var errors = Errors(job).ToList();
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join("\n", errors.Select(e =>
                $"{e.Port.Alias}, J{e.Edge.Source.Job.Id} → {e.Edge.Source.Alias}: {e.Message}")));

        foreach (var edge in job.PortsIn.Values.Where(port => port.IsActive())
                     .SelectMany(port => port.Edges).Where(edge => edge.FiltersParticles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string label = $"J{edge.Source.Job.Id} → {edge.Source.Alias}";
            if (edge.Source.GetResource() is not ParticleSet source || !source.HasSingleStar)
                throw new InvalidDataException($"{label}: selecting classes requires a single particle STAR file.");

            string directory = edge.SelectedInputDirectory;
            Directory.CreateDirectory(directory);
            string particles = Path.Combine(directory, "particles.star");
            var selection = edge.ClassSelection;
            WriteAtomically(particles, temporary =>
                FilterParticles(source.ParticlesSingleStarPath, temporary, id => selection.CountFor(id) > 0, cancellationToken));

            if (!string.IsNullOrEmpty(source.OptimisationSetStarPath))
                WriteAtomically(Path.Combine(directory, "optimisation_set.star"), temporary =>
                    RewriteOptimisationSet(source.OptimisationSetStarPath, temporary,
                        Path.GetRelativePath(job.Space.RootDirectory, particles), cancellationToken));
        }
    }

    /// <summary>
    /// Copies a particle STAR file, keeping the particles whose rlnClassNumber passes the filter.
    /// Other tables are copied byte for byte. Returns the number of particles kept.
    /// </summary>
    public static long FilterParticles(string sourcePath, string destinationPath, Func<int, bool> include,
        CancellationToken cancellationToken)
    {
        var file = new StreamingStar(sourcePath, cancellationToken);
        var particles = file.FindBlock("particles")
            ?? throw new InvalidDataException($"{sourcePath}: missing data_particles.");
        int classColumn = particles.Columns.IndexOf("rlnClassNumber");
        if (!particles.IsLoop || classColumn < 0)
            throw new InvalidDataException($"{sourcePath}: the particle table has no _rlnClassNumber column.");

        long kept = 0;
        long length = new FileInfo(sourcePath).Length;
        using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        for (int b = 0; b < file.Blocks.Count; b++)
        {
            var block = file.Blocks[b];
            long end = b + 1 < file.Blocks.Count ? file.Blocks[b + 1].HeaderStart : length;
            if (block != particles)
            {
                source.Position = block.HeaderStart;
                CopyBytes(source, destination, end - block.HeaderStart, cancellationToken);
                continue;
            }

            using var writer = new StreamWriter(destination, new UTF8Encoding(false), 65536, leaveOpen: true);
            StreamingStar.WriteHeader(writer, block.Name, block.Columns);
            file.ReadRows(block, row =>
            {
                string value = StreamingStar.Value(row[classColumn]);
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int classId))
                    throw new InvalidDataException($"{sourcePath}: invalid class number '{value}'.");
                if (!include(classId))
                    return;
                StreamingStar.WriteRow(writer, row);
                kept++;
            }, cancellationToken);
            writer.WriteLine();
        }
        file.EnsureUnchanged();
        return kept;
    }

    private static void RewriteOptimisationSet(string sourcePath, string destinationPath, string particlesPath,
        CancellationToken cancellationToken)
    {
        var file = new StreamingStar(sourcePath, cancellationToken);
        using var writer = new StreamWriter(destinationPath, false, new UTF8Encoding(false));
        foreach (var block in file.Blocks)
        {
            if (block.IsLoop)
                throw new InvalidDataException($"{sourcePath}: optimisation set must contain scalar entries.");
            writer.WriteLine($"data_{block.Name}\n");
            for (int c = 0; c < block.Columns.Count; c++)
            {
                string raw = block.Columns[c] == "rlnTomoParticlesFile" ? StreamingStar.Quote(particlesPath) : block.Scalars[c];
                StreamingStar.WriteRow(writer, ["_" + block.Columns[c], raw]);
            }
            writer.WriteLine();
        }
    }

    private static void CopyBytes(Stream source, Stream destination, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read == 0)
                throw new IOException($"{source} ended early while copying STAR tables.");
            destination.Write(buffer, 0, read);
            count -= read;
        }
    }

    private static void WriteAtomically(string path, Action<string> write)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
