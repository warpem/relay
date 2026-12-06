using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>What a Warp Tomo export job writes of the session's series.</summary>
public enum WarpTomoExportKind
{
    /// <summary>The series' metadata after their CTF: .tomostar and XML for tilt-series jobs downstream.</summary>
    TiltSeries,
    /// <summary>The series' tomograms, with their metadata; denoised ones beside them when asked for.</summary>
    Tomograms,
    /// <summary>The particles the session exported within its score bounds, with their series' metadata.</summary>
    Particles
}

/// <summary>
/// Which series an export takes: imported ones not excluded, with the results <paramref name="Kind"/> needs, rated at
/// least <paramref name="MinRating"/> when it is set. <paramref name="Denoised"/> exports tomograms only with a current
/// denoised tomogram, which it exports beside the raw one.
/// </summary>
public sealed record WarpTomoExportSelection(WarpTomoExportKind Kind, int? MinRating = null, bool Denoised = false);

/// <summary>
/// What a Warp Tomo export job wrote: its series, their particles, the STAR file describing them for RELION, and the
/// session settings and folders their files come from. For particles, <see cref="Particles"/> says what each series'
/// were cut from. The job saves it with paths relative to the space (<see cref="RelativeTo"/>).
/// </summary>
public sealed record WarpTomoExportManifest(WarpTomoExportSelection Selection, DateTime Created, IReadOnlyList<string> Series, long ParticleCount,
    WarpTomoSettings Settings, string SeriesDirectory, string FrameSeriesDirectory, string InputDirectory, string StarPath,
    IReadOnlyList<WarpTomoExportedSeries> Particles)
{
    /// <summary>
    /// "template ribosome · within score ≥ 0.5 · depth 100–800 Å · 2 tomograms with their own minimum score": what the
    /// particles were cut from, by each series' origin; a template or score bounds that differ between series are each
    /// listed with their series.
    /// </summary>
    public string ParticleOrigins()
    {
        static string Listed<T>(IEnumerable<T> values, Func<T, string> text)
        {
            var groups = values.GroupBy(v => v).ToArray();
            return groups.Length == 1 ? text(groups[0].Key) : string.Join("; ", groups.Select(g => $"{text(g.Key)} ({g.Count():N0} series)"));
        }
        bool templates = Particles.Select(p => p.Origin.Template).Distinct().Count() > 1;
        string Template(WarpTomoTemplateIdentity t) => t == null ? "unknown" : t.Name + (t.Flipped ? ", flipped" : "") + (templates ? $", SHA-256 {t.Hash[..Math.Min(8, t.Hash.Length)]}" : "");
        var parts = new List<string>
        {
            "template " + Listed(Particles.Select(p => p.Origin.Template), Template),
            "within " + Listed(Particles.Select(p => p.Origin.Bounds.Text), t => t)
        };
        int own = Particles.Count(p => p.Origin.OwnMinimumScore != null);
        if (own > 0) parts.Add($"{own:N0} {(own == 1 ? "tomogram with its" : "tomograms with their")} own minimum score");
        return string.Join(" · ", parts);
    }

    public WarpTomoExportManifest RelativeTo(string root) => Map(path => WarpPaths.Relative(root, path));
    public WarpTomoExportManifest ResolvedIn(string root) => Map(path => WarpPaths.Resolve(root, path));
    private WarpTomoExportManifest Map(Func<string, string> map) => this with
    {
        SeriesDirectory = map(SeriesDirectory), FrameSeriesDirectory = map(FrameSeriesDirectory), InputDirectory = map(InputDirectory),
        StarPath = map(StarPath)
    };
}

/// <summary>
/// One series' particles in an export: those it kept, the picks within the bounds it left out as missing from more than
/// the maximum missing tilts, the key its export was made under, and what it was cut from.
/// </summary>
public sealed record WarpTomoExportedSeries(string Series, int Particles, int DroppedByMissingTilts, ulong ExportKey, WarpTomoExportOrigin Origin);

public sealed partial class WarpTomoSession
{
    internal LiveSessionExports.Lease BeginExportOperation() => _exports.Begin();

    public static string NothingToExport(WarpTomoExportSelection selection) => selection.Kind switch
    {
        WarpTomoExportKind.TiltSeries => "No series have current CTF results to export",
        WarpTomoExportKind.Tomograms when selection.Denoised => "No series have current denoised tomograms to export",
        WarpTomoExportKind.Tomograms => "No series have current tomograms to export",
        _ => "No series have exported particles"
    } + (selection.MinRating is { } rating ? $" with a rating of at least {rating}." : ".");

    /// <summary>
    /// The STAR file an export of <paramref name="kind"/> writes in its folder: particles.star for particles, and for
    /// tilt series and tomograms tomograms.star, RELION's tomograms table.
    /// </summary>
    internal static string ExportStarName(WarpTomoExportKind kind) => kind == WarpTomoExportKind.Particles ? "particles.star" : "tomograms.star";

    /// <summary>Under the lock: whether <paramref name="selection"/> takes the series now.</summary>
    private bool Exportable(WarpTomoSeries s, WarpTomoExportSelection selection, WarpTomoSettings settings) =>
        s.State == WarpTomoSeriesState.Imported && !s.Excluded && !(selection.MinRating is { } rating && !(s.Rating >= rating))
        && StageCurrent(s, "ctf", settings) && selection.Kind switch
        {
            WarpTomoExportKind.TiltSeries => true,
            WarpTomoExportKind.Tomograms => StageCurrent(s, "reconstruct", settings) && s.TomogramPath.Length > 0
                && (!selection.Denoised || StageCurrent(s, "denoise", settings) && s.DenoisedTomogramPath.Length > 0),
            _ => ExportCurrent(s, settings) && s.ExportedParticles > 0
        };

    /// <summary>The series an export would take now.</summary>
    public int CountExportable(WarpTomoExportSelection selection)
    {
        lock (_sync) return _series.Count(s => Exportable(s, selection, Settings));
    }
    private WarpTomoExportCounts _exportCounts = WarpTomoExportCounts.Empty;
    /// <summary>What each export would take now, as the stages were last decided.</summary>
    public WarpTomoExportCounts ExportCounts => _exportCounts;
    /// <summary>Under the lock: what each export would take now, by the lowest rating it takes.</summary>
    private WarpTomoExportCounts CountExports(WarpTomoSettings settings)
    {
        var c = new WarpTomoExportCounts(new int[6], new int[6], new int[6], new int[6], new long[6]);
        foreach (var s in _series)
            for (int rating = 0; rating <= 5; rating++)
            {
                int? min = rating == 0 ? null : rating;
                if (!Exportable(s, new(WarpTomoExportKind.TiltSeries, min), settings)) break;
                c.TiltSeries[rating]++;
                if (Exportable(s, new(WarpTomoExportKind.Tomograms, min), settings)) c.Tomograms[rating]++;
                if (Exportable(s, new(WarpTomoExportKind.Tomograms, min, Denoised: true), settings)) c.Denoised[rating]++;
                if (Exportable(s, new(WarpTomoExportKind.Particles, min), settings)) { c.ParticleSeries[rating]++; c.Particles[rating] += s.ExportedParticles!.Value; }
            }
        return c;
    }

    private sealed record ExportRow(string Name, string Tomostar, string Snapshot, string Tomogram, string Denoised, string Thumbnail, string ParticleFolder, string ParticleTable,
        WarpTomoExportedSeries Particles);

    /// <summary>
    /// Writes the series <paramref name="selection"/> takes now into <paramref name="directory"/>, replacing a previous
    /// export there: each series' .tomostar and its metadata after the CTF, naming the session's tilt movies, and
    /// processed_items.json; for tilt series and tomograms, tomograms.star; for tomograms, its own names for them under
    /// reconstruction/ (and its denoised/); for particles, the files of each series' particle export under particles/ and
    /// particles.star combining them, with its tomograms and optimisation set for tilt series. Its own names are hard links, or copies where the file
    /// system cannot link, so they hold once the session deletes its file, as it does a denoised tomogram that another
    /// denoiser version replaced. Paths in the files are relative to
    /// <paramref name="spaceRoot"/>, which jobs run in; the returned manifest's are absolute. While the lease is held, the
    /// session keeps the export folders it takes.
    /// </summary>
    internal async Task<WarpTomoExportManifest> ExportAsync(WarpTomoExportSelection selection, string directory, string spaceRoot,
        LiveSessionExports.Lease operation, CancellationToken token)
    {
        ExportRow[] rows; WarpTomoSettings settings;
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WarpTomoSession));
            _exports.Check(operation);
            settings = Settings;
            rows = _series.Where(s => Exportable(s, selection, settings)).OrderBy(s => s.ImportedAt).ThenBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new ExportRow(s.Name, s.TomostarPath, SnapshotPath(s.Name, "ctf"), s.TomogramPath, s.DenoisedTomogramPath, s.ThumbnailPath,
                    ExportFolder(s), s.ExportTablePath, selection.Kind == WarpTomoExportKind.Particles
                        ? new(s.Name, s.ExportedParticles!.Value, s.ExportDroppedByMissingTilts!.Value, s.Completed["export"], s.ExportOrigin) : null)).ToArray();
            if (rows.Length == 0) throw new InvalidOperationException(NothingToExport(selection));
        }
        return await Task.Run(() => WriteExport(selection, rows, settings, directory, spaceRoot, token), token);
    }

    private WarpTomoExportManifest WriteExport(WarpTomoExportSelection selection, ExportRow[] rows, WarpTomoSettings settings, string directory, string spaceRoot, CancellationToken token)
    {
        bool tomograms = selection.Kind == WarpTomoExportKind.Tomograms, particles = selection.Kind == WarpTomoExportKind.Particles;
        // Every series' files are looked for before anything is written, so an export that cannot be made names all the
        // series whose results are gone at once.
        var gone = rows.Where(r => !File.Exists(r.Tomostar) || !File.Exists(r.Snapshot)
            || tomograms && (!File.Exists(r.Tomogram) || selection.Denoised && !File.Exists(r.Denoised))
            || particles && !File.Exists(r.ParticleTable)).Select(r => r.Name).ToArray();
        if (gone.Length > 0) throw new InvalidOperationException($"The results of {string.Join(", ", gone)} are gone; export again once they are made anew.");

        Directory.CreateDirectory(directory);
        foreach (string old in Directory.EnumerateFiles(directory, "*.tomostar").Concat(Directory.EnumerateFiles(directory, "*.xml")).ToArray()) File.Delete(old);
        foreach (string old in new[] { TiltSeries.ReconstructionDirName, ParticlesDirName }.Select(name => Path.Combine(directory, name)).Where(Directory.Exists)) Directory.Delete(old, true);
        string dataDirectory = WarpPaths.Relative(spaceRoot, directory);
        decimal pixel = settings.Reconstruction.PixelSizeAngstrom;
        var items = new JsonArray(); var exported = new List<TiltSeries>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string tomostar = Path.Combine(directory, row.Name + ".tomostar"), from = Path.GetDirectoryName(Path.GetFullPath(row.Tomostar))!;
            // Tilt movies are named relative to the series' .tomostar, which moves into the export.
            string Moved(string movie) => Path.GetRelativePath(directory, Path.GetFullPath(Path.Combine(from, movie)));
            var table = new Star(row.Tomostar);
            table.ModifyAllValuesInColumn("wrpMovieName", Moved);
            table.Save(tomostar);
            File.Copy(row.Snapshot, Path.Combine(directory, row.Name + ".xml"), true);
            var series = new TiltSeries(tomostar);
            series.ThrowIfMetaUnreadable();
            series.TiltMoviePaths = [.. series.TiltMoviePaths.Select(Moved)];
            series.DataDirectoryName = dataDirectory;
            series.SaveMeta();
            items.Add(series.ToMiniJson(""));
            exported.Add(series);
            if (tomograms)
            {
                Link(row.Tomogram, TiltSeries.ToReconstructionTomogramPath(row.Name, pixel));
                if (row.Thumbnail.Length > 0 && File.Exists(row.Thumbnail)) Link(row.Thumbnail, TiltSeries.ToReconstructionSlabThumbnailPath(row.Name, pixel));
                if (selection.Denoised) Link(row.Denoised, TiltSeries.ToReconstructionDenoisedTomogramPath(row.Name, pixel));
            }
        }
        File.WriteAllText(Path.Combine(directory, "processed_items.json"), items.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        string star = particles ? WriteParticles(rows, settings, directory, token) : WriteTomograms(exported, settings, directory, tomograms, tomograms && selection.Denoised);
        return new(selection with { Denoised = tomograms && selection.Denoised }, DateTime.UtcNow, rows.Select(r => r.Name).ToArray(),
            particles ? rows.Sum(r => (long)r.Particles.Particles) : 0, settings, Path.GetFullPath(SeriesDirectory), Path.GetFullPath(FrameSeriesDirectory),
            Path.GetFullPath(InputLinkDirectory), star, particles ? rows.Select(r => r.Particles).ToArray() : []);

        void Link(string target, string relative)
        {
            string link = Path.Combine(directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            HardLinks.LinkOrCopy(target, link);
        }
    }

    /// <summary>
    /// Writes tomograms.star as the particle export writes its tomograms table: a global block with a row per series, and
    /// each series' per-tilt projections and CTF in a block named after its .tomostar, at the reconstruction's pixel size
    /// and over its volume, with the dummy tilt series RELION expects. With <paramref name="tomograms"/>, each row names
    /// the job's tomogram (and its denoised one). Paths are relative to the space, as the particle export's.
    /// </summary>
    private string WriteTomograms(IReadOnlyList<TiltSeries> exported, WarpTomoSettings settings, string directory, bool tomograms, bool denoised)
    {
        var o = SeriesOptions(settings); decimal pixel = settings.Reconstruction.PixelSizeAngstrom;
        o.Tasks.TomoSubReconstructPixel = pixel;
        var options = o.GetProcessingTomoSubReconstruction();
        string star = Path.Combine(directory, ExportStarName(WarpTomoExportKind.TiltSeries)), relativeTo = ParticlePathsRelativeTo;
        string Named(string relative) => global::Warp.Tools.Helper.MakePathRelativeTo(Path.Combine(directory, relative), relativeTo);
        string dummy = Path.Combine(directory, "dummy_tiltseries.mrc");
        using (var image = new Image(new int3(2, 2, 2))) image.WriteMRC16b(dummy);
        var rows = new List<Star>(); var tilts = new Dictionary<string, Star>();
        foreach (var series in exported)
        {
            var row = ParticleSeriesStar.TomogramGeneralTable(series, options, rows.Count + 1);
            if (tomograms) row.AddColumn("rlnTomoReconstructedTomogram", Named(TiltSeries.ToReconstructionTomogramPath(series.RootName, pixel)));
            if (denoised) row.AddColumn("rlnTomoReconstructedTomogramDenoised", Named(TiltSeries.ToReconstructionDenoisedTomogramPath(series.RootName, pixel)));
            rows.Add(row);
            tilts.Add(series.RootName + ".tomostar", ParticleSeriesStar.TomogramTiltSeriesTable(series, options));
        }
        var global = new Star(rows.ToArray());
        global.ModifyAllValuesInColumn("rlnTomoTiltSeriesName", _ => global::Warp.Tools.Helper.MakePathRelativeTo(dummy, relativeTo));
        var tables = new Dictionary<string, Star> { ["global"] = global };
        foreach (var (name, table) in tilts) tables.Add(name, table);
        Star.SaveMultitable(star, tables);
        return star;
    }

    /// <summary>The folder of an export job holding its own names for the series' particle files.</summary>
    internal const string ParticlesDirName = "particles";

    /// <summary>
    /// Gives the export job its own names for each series' particle export under particles/&lt;series&gt;/ (hard links,
    /// or copies), so the session's later exports leave them as they are, and combines them into particles.star as
    /// Extract particles writes its own: for tilt series, one optics group per series and the tomograms and optimisation
    /// set beside it, and Beam's tilt-stack geometry for raw stacks. Every path the series' tables give into its export
    /// folder names the job's file instead.
    /// </summary>
    private string WriteParticles(ExportRow[] rows, WarpTomoSettings settings, string directory, CancellationToken token)
    {
        var spec = ParticleExportSpec(settings); var options = ExportOptions(settings, spec);
        string star = Path.Combine(directory, "particles.star"), relativeTo = ParticlePathsRelativeTo;
        string Named(string path) => (relativeTo == null ? Path.GetFullPath(path) : Path.GetRelativePath(relativeTo, path)).Replace('\\', '/').TrimEnd('/') + "/";
        var tables = new List<Star>(); var series2D = new List<ParticleSeriesTables>(); var geometry = new List<string>(); int group = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string own = Path.Combine(directory, ParticlesDirName, row.Name);
            HardLinks.Mirror(row.ParticleFolder, own);
            string table = Path.Combine(own, Path.GetRelativePath(row.ParticleFolder, row.ParticleTable));
            string from = Named(row.ParticleFolder), to = Named(own);
            var moved = new Star(table);
            foreach (string column in moved.GetColumnNames()) moved.ModifyAllValuesInColumn(column, v => v.Contains(from, StringComparison.Ordinal) ? v.Replace(from, to, StringComparison.Ordinal) : v);
            // The job's name for the table is a link to the session's file until it is a file of its own.
            File.Delete(table); moved.Save(table);
            if (!spec.TiltSeries) { tables.Add(moved); continue; }
            var series = new TiltSeries(Path.Combine(own, row.Name + ".tomostar"));
            group++;
            series2D.Add(new(series.RootName, ParticleSeriesStar.ParticleTable(table, options, group, null), ParticleSeriesStar.OpticsTable(series, options, group),
                ParticleSeriesStar.TomogramGeneralTable(series, options, group), ParticleSeriesStar.TomogramTiltSeriesTable(series, options)));
            if (!spec.Raw) continue;
            string sidecar = ParticleSeriesExportManifest.SidecarPath(table);
            var record = JsonNode.Parse(File.ReadAllText(sidecar))!.AsObject();
            record["xml"] = Path.Combine(own, Path.GetRelativePath(row.ParticleFolder, record["xml"]!.GetValue<string>()));
            File.Delete(sidecar); File.WriteAllText(sidecar, record.ToJsonString());
            geometry.Add(sidecar);
        }
        if (!spec.TiltSeries) { ParticleSeriesStar.Write3D(tables, star); return star; }
        ParticleSeriesStar.Write2D(series2D, star, spec.MaxMissingTilts!.Value, relativeTo);
        if (spec.Raw) ParticleSeriesExportManifest.WriteCombined(star, geometry, options);
        return star;
    }
}
