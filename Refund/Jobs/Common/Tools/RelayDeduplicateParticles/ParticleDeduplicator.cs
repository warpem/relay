using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Refund.Utils.Star;

namespace Refund.Jobs.Common.Tools.RelayDeduplicateParticles;

/// <summary>
/// Finds and removes duplicate particles in RELION/Warp particle STAR files.
/// <para>
/// Positions are in Å, re-centred on the refined shifts (position − origin), and compared in 3D whenever the file has a
/// Z coordinate. Two conventions are read:
/// <list type="bullet">
/// <item>RELION 5 tomography: <c>rlnCenteredCoordinateX/Y/ZAngst</c>, already in Å.</item>
/// <item>Everything else, including Warp's tilt-series exports: <c>rlnCoordinateX/Y(/Z)</c> in pixels of the
/// coordinate pixel size.</item>
/// </list>
/// Particles are grouped by <c>rlnTomoName</c>, else <c>rlnMicrographName</c>, else per file.
/// </para>
/// Unlike <c>relion_star_handler --remove_duplicates</c>, which drops the earlier particle of every close pair (so chains
/// lose more than one particle and Z is ignored for pixel coordinates), keeping the worse particle is greedy: the best
/// particle is kept, its neighbours are dropped, then the best of the rest, and so on.
/// </summary>
public static class ParticleDeduplicator
{
    public sealed record Options(
        double DistanceAngstrom,
        bool DropBoth,
        IReadOnlyList<string> ScoreCandidates,
        bool ScoreRequired,
        bool LowerIsBetter,
        double? CoordinatePixelSize);

    /// <summary>What one file contributed: totals, the score column used and every particle's nearest neighbour.</summary>
    public sealed class FileResult
    {
        public int Particles, Kept, Groups;
        public bool Is3D, ByTomogram;
        public string ScoreColumn;
        public double? PixelSizeFromStar;
        public List<double> NearestNeighbours = [];
    }

    private sealed class Table
    {
        public StreamingStar Star;
        public StreamingStar.Block Block;
        public double[] X, Y, Z, Score;
        public string[] Group;
    }

    /// <summary>
    /// Deduplicates one STAR file into <paramref name="output"/>, copying every other block and the kept rows' text
    /// unchanged. Writes to a temporary file and moves it into place.
    /// </summary>
    public static FileResult ProcessFile(string input, string output, Options options, CancellationToken token)
    {
        var result = new FileResult();
        var table = Read(input, options, result, token);
        int n = table.X.Length;
        result.Particles = n;

        bool[] keep = new bool[n];
        var groups = table.Group.Select((g, i) => (g, i)).GroupBy(t => t.g, t => t.i).Select(g => g.ToArray()).ToArray();
        result.Groups = groups.Length;
        var neighbours = new double[groups.Length][];
        Parallel.For(0, groups.Length, new ParallelOptions { CancellationToken = token }, k =>
        {
            int[] members = groups[k];
            var points = members.Select(i => (table.X[i], table.Y[i], table.Z[i])).ToArray();
            double[] scores = table.Score == null ? null : members.Select(i => table.Score[i]).ToArray();
            bool[] kept = Deduplicate(points, scores, options.DistanceAngstrom, options.DropBoth);
            for (int j = 0; j < members.Length; j++)
                keep[members[j]] = kept[j];
            neighbours[k] = NearestNeighbours(points);
        });
        foreach (var d in neighbours)
            result.NearestNeighbours.AddRange(d.Where(double.IsFinite));
        result.Kept = keep.Count(k => k);

        Write(table, keep, output, token);
        return result;
    }

    private static Table Read(string path, Options options, FileResult result, CancellationToken token)
    {
        var star = new StreamingStar(path, token);
        var block = FindParticleBlock(star, path);
        var columns = block.Columns;
        int Col(string name) => columns.IndexOf(name);

        bool centred = Col("rlnCenteredCoordinateXAngst") >= 0;
        string prefix = centred ? "rlnCenteredCoordinate" : "rlnCoordinate";
        string suffix = centred ? "Angst" : "";
        int cx = Col(prefix + "X" + suffix), cy = Col(prefix + "Y" + suffix), cz = Col(prefix + "Z" + suffix);
        if (cx < 0 || cy < 0)
            throw new InvalidDataException($"{path}: the particles have no {prefix}X{suffix}/Y{suffix} coordinates.");
        result.Is3D = cz >= 0;

        int ox = Col("rlnOriginXAngst"), oy = Col("rlnOriginYAngst"), oz = Col("rlnOriginZAngst");
        int pxOx = Col("rlnOriginX"), pxOy = Col("rlnOriginY"), pxOz = Col("rlnOriginZ");
        bool pixelOrigins = ox < 0 && oy < 0 && oz < 0 && (pxOx >= 0 || pxOy >= 0 || pxOz >= 0);

        int tomo = Col("rlnTomoName"), mic = Col("rlnMicrographName");
        int group = tomo >= 0 ? tomo : mic;
        result.ByTomogram = tomo >= 0;

        int optics = Col("rlnOpticsGroup");
        var opticsPixelSizes = ReadOpticsPixelSizes(star, token);

        // Coordinate pixel size: the caller's, else per optics group from the file as RELION does (micrograph pixel size
        // if recorded, else the extracted images'). Centred coordinates are already in Å.
        double coordinatePixelSize = 1;
        Func<string, double> coordinateScale = _ => 1;
        if (!centred)
        {
            if (options.CoordinatePixelSize is { } known)
                coordinatePixelSize = known;
            else if (opticsPixelSizes.Count > 0)
            {
                coordinateScale = g => opticsPixelSizes.TryGetValue(g ?? "", out var p) ? p.Micrograph ?? p.Image
                    : opticsPixelSizes.Values.First().Micrograph ?? opticsPixelSizes.Values.First().Image;
                result.PixelSizeFromStar = coordinateScale(null);
                coordinatePixelSize = double.NaN;
            }
            else
                throw new InvalidDataException($"{path}: the coordinates' pixel size is unknown; set the coordinate pixel size.");
        }
        Func<string, double> originScale = g =>
            opticsPixelSizes.TryGetValue(g ?? "", out var p) ? p.Image
            : opticsPixelSizes.Count > 0 ? opticsPixelSizes.Values.First().Image : double.NaN;
        if (pixelOrigins && opticsPixelSizes.Count == 0)
            throw new InvalidDataException($"{path}: pixel shifts (rlnOriginX/Y) need an optics table with rlnImagePixelSize.");

        string scoreColumn = null;
        int sc = -1;
        if (options.ScoreCandidates is { Count: > 0 })
        {
            scoreColumn = options.ScoreCandidates.FirstOrDefault(columns.Contains);
            if (scoreColumn == null && options.ScoreRequired)
                throw new InvalidDataException($"{path}: no column _{options.ScoreCandidates[0]} in the particle loop.");
            sc = scoreColumn == null ? -1 : Col(scoreColumn);
        }
        result.ScoreColumn = scoreColumn;

        int n = checked((int)block.RowCount);
        var table = new Table
        {
            Star = star, Block = block,
            X = new double[n], Y = new double[n], Z = new double[n],
            Score = sc >= 0 ? new double[n] : null,
            Group = new string[n]
        };
        int r = 0;
        star.ReadRows(block, row =>
        {
            string opticsGroup = optics >= 0 ? StreamingStar.Value(row[optics]) : null;
            double scale = double.IsNaN(coordinatePixelSize) ? coordinateScale(opticsGroup) : coordinatePixelSize;
            double Number(int column) => column < 0 ? 0 : Parse(row[column], path, columns[column], r);
            double Shift(int angst, int pixel) => angst >= 0 ? Number(angst)
                : pixelOrigins && pixel >= 0 ? Number(pixel) * originScale(opticsGroup) : 0;
            table.X[r] = Number(cx) * scale - Shift(ox, pxOx);
            table.Y[r] = Number(cy) * scale - Shift(oy, pxOy);
            table.Z[r] = cz >= 0 ? Number(cz) * scale - Shift(oz, pxOz) : 0;
            table.Group[r] = group >= 0 ? StreamingStar.Value(row[group]) : "";
            if (sc >= 0)
            {
                bool parsed = double.TryParse(StreamingStar.Value(row[sc]), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                              && double.IsFinite(v);
                // Higher is better after this; unparseable scores rank below everything.
                table.Score[r] = !parsed ? double.NegativeInfinity : options.LowerIsBetter ? -v : v;
            }
            r++;
        }, token);
        star.EnsureUnchanged();
        return table;
    }

    private static double Parse(string raw, string path, string column, int row)
    {
        if (double.TryParse(StreamingStar.Value(raw), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
            return v;
        throw new InvalidDataException($"{path}: row {row + 1} has an invalid _{column} value '{raw}'.");
    }

    private readonly record struct OpticsPixelSize(double Image, double? Micrograph);

    private static Dictionary<string, OpticsPixelSize> ReadOpticsPixelSizes(StreamingStar star, CancellationToken token)
    {
        var result = new Dictionary<string, OpticsPixelSize>();
        var optics = star.FindBlock("optics");
        if (optics is not { IsLoop: true })
            return result;
        int id = optics.Columns.IndexOf("rlnOpticsGroup");
        int image = optics.Columns.IndexOf("rlnImagePixelSize");
        int micrograph = optics.Columns.IndexOf("rlnMicrographPixelSize");
        if (id < 0 || image < 0)
            return result;
        star.ReadRows(optics, row =>
        {
            double? Read(int c) => c >= 0 && double.TryParse(StreamingStar.Value(row[c]), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double v) && v > 0 ? v : null;
            if (Read(image) is { } imagePixelSize)
                result[StreamingStar.Value(row[id])] = new(imagePixelSize, Read(micrograph));
        }, token);
        return result;
    }

    /// <summary><c>data_particles</c>, or the file's one loop with coordinates.</summary>
    internal static StreamingStar.Block FindParticleBlock(StreamingStar star, string path)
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

    private static void Write(Table table, bool[] keep, string output, CancellationToken token)
    {
        string temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = File.OpenRead(table.Star.Path))
            using (var destination = File.Create(temporary))
            {
                CopyRange(source, destination, 0, table.Block.Start);
                using (var writer = new StreamWriter(destination, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" })
                {
                    if (!table.Block.StartsAtLineStart)
                        writer.WriteLine();
                    int r = 0;
                    table.Star.ReadRows(table.Block, row =>
                    {
                        if (keep[r++])
                            StreamingStar.WriteRow(writer, row);
                    }, token);
                    writer.WriteLine();
                }
                CopyRange(source, destination, table.Block.End, source.Length);
            }
            table.Star.EnsureUnchanged();
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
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

    #region Geometry

    /// <summary>
    /// Which particles of one micrograph or tomogram to keep. Pairs at most <paramref name="distance"/> apart are
    /// duplicates. With <paramref name="dropBoth"/>, every particle with a duplicate goes. Otherwise particles are taken
    /// best score first (file order among equals, or throughout without scores) and kept unless a kept particle is
    /// within the distance.
    /// </summary>
    public static bool[] Deduplicate(IReadOnlyList<(double X, double Y, double Z)> points, double[] scores, double distance,
        bool dropBoth)
    {
        int n = points.Count;
        var keep = new bool[n];
        double d2 = distance * distance;
        if (dropBoth)
        {
            var grid = new Grid(points, distance);
            for (int i = 0; i < n; i++)
                keep[i] = !grid.AnyWithin(points[i], d2, except: i);
            return keep;
        }

        int[] order = Enumerable.Range(0, n).ToArray();
        if (scores != null)
            order = order.OrderByDescending(i => scores[i]).ThenBy(i => i).ToArray();
        var kept = new Grid(distance);
        foreach (int i in order)
        {
            if (kept.AnyWithin(points[i], d2, except: -1))
                continue;
            keep[i] = true;
            kept.Add(i, points[i]);
        }
        return keep;
    }

    /// <summary>Distance from each particle to its nearest other particle; infinity if it is alone.</summary>
    public static double[] NearestNeighbours(IReadOnlyList<(double X, double Y, double Z)> points)
    {
        int n = points.Count;
        var result = new double[n];
        if (n < 2)
        {
            Array.Fill(result, double.PositiveInfinity);
            return result;
        }
        // A cell size near the mean spacing keeps each search to a few rings.
        double minX = points.Min(p => p.X), maxX = points.Max(p => p.X);
        double minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
        double minZ = points.Min(p => p.Z), maxZ = points.Max(p => p.Z);
        var extents = new[] { maxX - minX, maxY - minY, maxZ - minZ }.Where(e => e > 0).ToArray();
        double cell = extents.Length == 0 ? 1 : Math.Pow(extents.Aggregate(1.0, (a, e) => a * e) / n, 1.0 / extents.Length);
        if (!(cell > 0) || !double.IsFinite(cell))
            cell = 1;
        var grid = new Grid(points, cell);
        // Rings grow as r³; isolated particles far from everything are rare and searched exhaustively instead.
        const int maxRing = 4;
        double reach2 = maxRing * cell * maxRing * cell;
        for (int i = 0; i < n; i++)
        {
            double best = grid.NearestSquared(points[i], i, maxRing);
            if (best > reach2)
                for (int j = 0; j < n; j++)
                    if (j != i)
                        best = Math.Min(best, Grid.Distance2(points[i], points[j]));
            result[i] = Math.Sqrt(best);
        }
        return result;
    }

    /// <summary>Uniform hash grid over particle positions.</summary>
    private sealed class Grid
    {
        private readonly double _cell;
        private readonly Dictionary<(long, long, long), List<(int Index, (double X, double Y, double Z) Point)>> _cells = new();

        public Grid(double cell) => _cell = cell;

        public Grid(IReadOnlyList<(double X, double Y, double Z)> points, double cell) : this(cell)
        {
            for (int i = 0; i < points.Count; i++)
                Add(i, points[i]);
        }

        private (long, long, long) Key((double X, double Y, double Z) p) =>
            ((long)Math.Floor(p.X / _cell), (long)Math.Floor(p.Y / _cell), (long)Math.Floor(p.Z / _cell));

        public void Add(int index, (double X, double Y, double Z) point)
        {
            var key = Key(point);
            if (!_cells.TryGetValue(key, out var list))
                _cells[key] = list = [];
            list.Add((index, point));
        }

        public static double Distance2((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        /// <summary>Whether a point other than <paramref name="except"/> is at most √<paramref name="d2"/> away. The
        /// cell size must be at least that distance.</summary>
        public bool AnyWithin((double X, double Y, double Z) p, double d2, int except)
        {
            var (kx, ky, kz) = Key(p);
            for (long x = kx - 1; x <= kx + 1; x++)
            for (long y = ky - 1; y <= ky + 1; y++)
            for (long z = kz - 1; z <= kz + 1; z++)
                if (_cells.TryGetValue((x, y, z), out var list))
                    foreach (var (index, q) in list)
                        if (index != except && Distance2(p, q) <= d2)
                            return true;
            return false;
        }

        /// <summary>Squared distance to the nearest other point, searching rings of cells outward.</summary>
        public double NearestSquared((double X, double Y, double Z) p, int self, int maxRing)
        {
            var (kx, ky, kz) = Key(p);
            double best = double.PositiveInfinity;
            for (int ring = 0; ring <= maxRing; ring++)
            {
                for (long x = kx - ring; x <= kx + ring; x++)
                for (long y = ky - ring; y <= ky + ring; y++)
                for (long z = kz - ring; z <= kz + ring; z++)
                {
                    if (Math.Max(Math.Abs(x - kx), Math.Max(Math.Abs(y - ky), Math.Abs(z - kz))) != ring)
                        continue;
                    if (_cells.TryGetValue((x, y, z), out var list))
                        foreach (var (index, q) in list)
                            if (index != self)
                                best = Math.Min(best, Distance2(p, q));
                }
                // Anything in a further ring is more than ring × cell away.
                double reach = ring * _cell;
                if (best <= reach * reach)
                    break;
            }
            return best;
        }
    }

    #endregion

    #region Report

    /// <summary>The report the Bakery job card reads; field names match Beam's <c>deduplicate --report</c>.</summary>
    public sealed class Report
    {
        [JsonPropertyName("particles")] public long Particles { get; set; }
        [JsonPropertyName("kept")] public long Kept { get; set; }
        [JsonPropertyName("removed")] public long Removed { get; set; }
        [JsonPropertyName("distance_angstrom")] public double DistanceAngstrom { get; set; }
        [JsonPropertyName("drop")] public string Drop { get; set; }
        [JsonPropertyName("score")] public string Score { get; set; }
        [JsonPropertyName("lower_is_better")] public bool LowerIsBetter { get; set; }
        [JsonPropertyName("groups")] public long Groups { get; set; }
        [JsonPropertyName("group_kind")] public string GroupKind { get; set; }
        [JsonPropertyName("nearest_neighbour_angstrom")] public NeighbourHistogram NearestNeighbourAngstrom { get; set; }
    }

    public sealed class NeighbourHistogram
    {
        [JsonPropertyName("particles")] public long Particles { get; set; }
        [JsonPropertyName("bin_width")] public double BinWidth { get; set; }
        [JsonPropertyName("counts")] public long[] Counts { get; set; } = [];
        [JsonPropertyName("quantiles")] public Dictionary<string, double> Quantiles { get; set; } = new();
    }

    /// <summary>Histogram of nearest-neighbour distances in fine bins up to well past the threshold and the 95th percentile.</summary>
    public static NeighbourHistogram Histogram(List<double> distances, double threshold)
    {
        var result = new NeighbourHistogram { Particles = distances.Count };
        if (distances.Count == 0)
            return result;
        distances.Sort();
        double Quantile(double q) => distances[(int)Math.Min(distances.Count - 1, Math.Floor(q * (distances.Count - 1) + 0.5))];
        result.Quantiles = new() { ["p05"] = Quantile(0.05), ["p50"] = Quantile(0.5), ["p95"] = Quantile(0.95) };
        double upper = Math.Max(result.Quantiles["p95"], 1.25 * threshold) * 1.5;
        const int bins = 600;
        result.BinWidth = upper / bins;
        result.Counts = new long[bins];
        foreach (double d in distances)
        {
            int b = (int)(d / result.BinWidth);
            if (b < bins)
                result.Counts[b]++;
        }
        return result;
    }

    #endregion
}
