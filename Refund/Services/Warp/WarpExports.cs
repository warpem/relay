using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;

namespace Refund.Services.Warp;

public sealed partial class WarpSession
{
    internal LiveSessionExports.Lease BeginExportOperation()=>_exports.Begin();

    public static string NothingToExport(bool particles)=>particles
        ? "No accepted movies have current extracted particles to export." : "No accepted movies have current motion and CTF results to export.";
    private bool Exportable(WarpMovie m,bool particles)=>Passes(m)&&Current(m,"motion")&&Current(m,"average")&&Current(m,"ctf")&&
        (!particles||ParticlesCurrent(m));
    /// <summary>Whether the movie's particles (<see cref="WarpMovie.Particles"/>) are those of its current picking and extraction.</summary>
    private bool ParticlesCurrent(WarpMovie m)=>Current(m,"pick")&&Current(m,"extract");
    /// <summary>Movies an export would take now.</summary>
    public int CountExportable(bool particles)=>ExportCounts(particles).Movies;
    /// <summary>
    /// What an export would take now: accepted movies with the results it needs (motion and CTF; for particles also
    /// current picking and extraction), and their particles. Unlike <see cref="Accepted"/>, a movie outdated only in
    /// extraction still counts for micrographs.
    /// </summary>
    public (int Movies, long Particles) ExportCounts(bool particles)
    {
        lock(_sync)
        {
            int movies=0;long count=0;
            foreach(var m in _movies)if(Exportable(m,particles)){movies++;count+=m.Particles;}
            return (movies,count);
        }
    }

    /// <summary>
    /// Writes the accepted selection as it is now into <paramref name="directory"/>: particles.star or micrographs.star,
    /// processed_items.json and movies.txt, replacing a previous export there. Their paths are relative to
    /// <paramref name="spaceRoot"/>, which jobs run in, so they hold when the space moves; the returned manifest's are absolute.
    /// </summary>
    public async Task<WarpExportManifest> ExportAsync(bool particles,string directory,string spaceRoot,CancellationToken token=default)
    {
        using var operation=BeginExportOperation();
        return await ExportAsync(particles,directory,spaceRoot,operation,token);
    }
    internal async Task<WarpExportManifest> ExportAsync(bool particles,string directory,string spaceRoot,LiveSessionExports.Lease operation,CancellationToken token)
    {
        WarpMovie[] selected;
        HashSet<int> counted;
        WarpSettings settings;
        WarpFilters filters;
        (string InputPath, int Folder, WarpBeamShift BeamShift)[] all;
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WarpSession));
            _exports.Check(operation);
            selected = _movies.Where(m => Exportable(m, particles)).Select(m => m with { Completed = new Dictionary<string, ulong>(m.Completed) }).ToArray();
            if (selected.Length == 0) throw new InvalidOperationException(NothingToExport(particles));
            // A micrograph export also takes movies whose picking or extraction is outdated or has not run: their counts are unknown.
            counted = selected.Where(ParticlesCurrent).Select(m => m.Index).ToHashSet();
            settings = Settings; filters = _filters;
            all = _movies.Select(m => (m.InputPath, m.Folder, m.BeamShift)).ToArray();
        }
        // Selection, settings and filters are frozen above; worker files are read as they exist now.
        var found = new Dictionary<int, WarpBeamShift>();
        var manifest = await Task.Run(() => CompileExport(selected, counted, settings, filters, particles, directory, spaceRoot, all, found, token), token);
        // Beam shifts read for this export are kept, so later exports read only movies new since.
        if (found.Count > 0) Mutate(() => { foreach (var (index, shift) in found) if (index < _movies.Count && _movies[index].BeamShift == null) { _movies[index].BeamShift = shift; _changedRows.Add(index); } });
        return manifest;
    }

    /// <summary>The list of an export's movies, one path per line, beside its STAR.</summary>
    internal const string MoviesListName = "movies.txt";
    /// <summary>The optics group of every row when groups do not come from EPU.</summary>
    internal const string OpticsGroupName = "opticsGroup1";
    /// <summary>The optics group of micrographs without EPU metadata, when the others are grouped by beam shift.</summary>
    internal const string NoEpuGroupName = "noEpuMetadata";

    /// <summary>
    /// Each session movie's optics group by index: its folder, and its EPU beam-shift group within the folder
    /// (<see cref="WarpEpu.Group"/>), 0 without EPU metadata or with EPU grouping off. Beam shifts not read before are read
    /// into <paramref name="found"/>, each folder's from its own EPU metadata folder. Groups are formed over every movie the
    /// session received, so a group's number does not depend on which movies an export takes; folders never share one,
    /// as their sessions differ in beam tilt.
    /// </summary>
    private static (int Folder, int Group)[] OpticsGroups(WarpSettings settings, (string InputPath, int Folder, WarpBeamShift BeamShift)[] all, Dictionary<int, WarpBeamShift> found, CancellationToken token)
    {
        var groups = all.Select(m => (m.Folder, 0)).ToArray();
        if (!settings.EpuOpticsGroups) return groups;
        // Shifts read now are grouped after all read before, so one read late (an XML missing or unreadable at earlier
        // exports) changes none of the groups those exports gave out.
        int sequence = 1 + all.Select(m => m.BeamShift?.Sequence ?? 0).DefaultIfEmpty().Max();
        foreach (int folder in all.Select(m => m.Folder).Distinct())
        {
            var finder = new WarpEpu.Finder(settings.Folders.FirstOrDefault(f => f.Number == folder)?.EpuMetadataPath ?? "");
            int[] members = Enumerable.Range(0, all.Length).Where(i => all[i].Folder == folder).ToArray();
            var shifts = new WarpBeamShift[members.Length];
            for (int k = 0; k < members.Length; k++)
            {
                token.ThrowIfCancellationRequested();
                int i = members[k]; shifts[k] = all[i].BeamShift;
                if (shifts[k] == null && finder.Find(all[i].InputPath) is { } xml && WarpEpu.Read(xml) is { } shift) found[i] = shifts[k] = shift with { Sequence = sequence };
            }
            int[] grouped = WarpEpu.Group(shifts, (double)settings.EpuGroupRadius);
            for (int k = 0; k < members.Length; k++) groups[members[k]] = (folder, grouped[k]);
        }
        return groups;
    }

    /// <summary>
    /// Writes a RELION 3.1+ STAR (optics table, then particles or micrographs), processed_items.json and movies.txt,
    /// all referring to the session's own files: its averages, particle stacks, metadata and links to the raw movies.
    /// Nothing is copied or linked, so an export is three files however many movies it holds. movies.txt is the
    /// selection for WarpTools jobs downstream (--input_data), which would otherwise take every movie in the session.
    /// Paths are relative to <paramref name="spaceRoot"/>, the directory RELION and WarpTools jobs run in.
    /// </summary>
    private WarpExportManifest CompileExport(WarpMovie[] selected, IReadOnlySet<int> counted, WarpSettings settings, WarpFilters filters, bool particles, string directory,
        string spaceRoot, (string InputPath, int Folder, WarpBeamShift BeamShift)[] all, Dictionary<int, WarpBeamShift> found, CancellationToken token)
    {
        string Relative(string path) => WarpPaths.Relative(spaceRoot, path);
        // Every movie's results are looked for before anything is written, so an export that cannot be made names all
        // the movies whose results are gone at once, and writes nothing.
        var gone = new List<string>();
        foreach (var row in selected)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(row.MetadataPath) || !File.Exists(row.AveragePath) ||
                particles && row.Particles > 0 && (!File.Exists(row.ExtractedStarPath) || !File.Exists(row.ParticleStackPath))) gone.Add(row.Name);
        }
        if (gone.Count > 0) throw new WarpExportMoviesException(gone, []);
        // RELION numbers optics groups 1..n in table order: by folder, each folder's EPU groups in session order, then its
        // movies without EPU metadata. Names carry the folder whenever the session has several, so a group has the same name
        // in every export of the session, and exports combined later do not merge groups of different folders by name.
        var opticsOf = OpticsGroups(settings, all, found, token);
        (int Folder, int Group) GroupOf(WarpMovie row) => row.Index < opticsOf.Length ? opticsOf[row.Index] : (row.Folder, 0);
        var present = selected.Select(GroupOf).Distinct().OrderBy(g => g.Folder).ThenBy(g => g.Group == 0 ? int.MaxValue : g.Group).ToArray();
        bool fromEpu = present.Any(g => g.Group > 0), byFolder = settings.Folders.Count > 1;
        var number = present.Select((g, i) => (g, i)).ToDictionary(p => p.g, p => p.i + 1);
        string NumberOf(WarpMovie row) => number[GroupOf(row)].ToString(CultureInfo.InvariantCulture);
        string Name((int Folder, int Group) g) => !fromEpu ? byFolder ? $"folder{g.Folder}" : OpticsGroupName
            : (byFolder ? $"folder{g.Folder}_" : "") + (g.Group == 0 ? NoEpuGroupName : $"beamShift{g.Group}");
        var groups = present.Select(Name).ToArray();
        int withoutMetadata = settings.EpuOpticsGroups ? selected.Count(row => GroupOf(row).Group == 0) : 0;
        Directory.CreateDirectory(directory);
        // The session's processing folder: every movie's metadata, averages and stacks, and its links to the raw movies.
        string processing = Path.GetDirectoryName(selected[0].ProcessingPath)!, data = Path.Combine(processing, "input");
        string starPath = Path.Combine(directory, particles ? "particles.star" : "micrographs.star");
        string jsonPath = Path.Combine(directory, "processed_items.json"), listPath = Path.Combine(directory, MoviesListName);
        long count = 0;
        using var list = new StreamWriter(listPath, false, new UTF8Encoding(false));
        using var star = new StreamWriter(starPath, false, new UTF8Encoding(false));
        using var jsonStream = File.Create(jsonPath);
        using var mini = new Utf8JsonWriter(jsonStream);
        void Table(string name, string[] columns)
        {
            star.WriteLine($"data_{name}\n\nloop_");
            for (int c = 0; c < columns.Length; c++) star.WriteLine($"_{columns[c]} #{c + 1}");
        }
        // Coordinates are in micrograph pixels (rlnMicrographPixelSize); particle images are at rlnImagePixelSize.
        string[] optics = particles
            ? ["rlnOpticsGroup", "rlnOpticsGroupName", "rlnMicrographOriginalPixelSize", "rlnVoltage", "rlnSphericalAberration", "rlnAmplitudeContrast", "rlnMicrographPixelSize", "rlnImagePixelSize", "rlnImageSize", "rlnImageDimensionality", "rlnCtfDataAreCtfPremultiplied"]
            : ["rlnOpticsGroup", "rlnOpticsGroupName", "rlnMicrographOriginalPixelSize", "rlnVoltage", "rlnSphericalAberration", "rlnAmplitudeContrast", "rlnMicrographPixelSize"];
        Table("optics", optics);
        for (int g = 0; g < groups.Length; g++)
        {
            string[] group = [ Number(g + 1), groups[g], Number(settings.Pixel), Number(settings.Voltage), Number(settings.Cs), Number(settings.Amplitude), Number(settings.TargetPixelSize) ];
            star.WriteLine(string.Join(" ", particles ? group.Concat([Number(settings.ParticlePixelSize), Number(settings.ParticleBox), "2", "0"]) : group));
        }
        star.WriteLine();
        if (particles) Table("particles", ["rlnCoordinateX", "rlnCoordinateY", "rlnAutopickFigureOfMerit", "wrpAutopickPower", "rlnImageName", "rlnMicrographName", "rlnOpticsGroup", "rlnDefocusU", "rlnDefocusV", "rlnDefocusAngle", "rlnPhaseShift", "rlnCtfMaxResolution"]);
        else Table("micrographs", ["rlnMicrographName", "rlnOpticsGroup", "rlnDefocusU", "rlnDefocusV", "rlnDefocusAngle", "rlnPhaseShift", "rlnCtfMaxResolution"]);
        mini.WriteStartArray();
        // Movies whose metadata cannot be read, or whose files went since they were looked for above (the EPU lookup and
        // reading the movies before can take minutes in a large session): all are named once every movie was read.
        var unreadable = new List<string>();
        int waited = 0;
        foreach (var row in selected)
        {
            token.ThrowIfCancellationRequested();
            if (ReadExportMetadata(row, ref waited, token) is not { } metadata) { (File.Exists(row.MetadataPath) ? unreadable : gone).Add(row.Name); continue; }
            // Extraction kept only the picks within the score bounds; its list is in the stack's order.
            WarpParticle[] picks = [];
            if (particles && row.Particles > 0)
                try { picks = ReadParticles(row.ExtractedStarPath); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { gone.Add(row.Name); continue; }
            // The export fails after this loop; the movies left are only read to name those failing too.
            if (gone.Count + unreadable.Count > 0) continue;
            var summary = metadata.ToMiniJson();
            summary["Particles"] = counted.Contains(row.Index) ? row.Particles : (int?)null;
            summary.WriteTo(mini);
            list.WriteLine(Relative(Path.Combine(data, Path.GetFileName(row.ProcessingPath))));
            var ctf = metadata.CTF;
            double halfAstig = (double)ctf.DefocusDelta / 2;
            // Warp's 0 is no estimate (no fit over a full CTF oscillation, as for spectra without Thon rings), which RELION
            // would take for a perfect fit; 999 Å is the value Warp fills in when the resolution is unknown.
            string resolution = metadata.CTFResolutionEstimate > 0 ? Number(metadata.CTFResolutionEstimate) : UnknownResolution;
            string[] ctfTail = [Number(ctf.DefocusAngle), Number((double)ctf.PhaseShift * 180), resolution];
            if (!particles)
            {
                star.WriteLine(string.Join(" ", new[] { StarToken(Relative(row.AveragePath)), NumberOf(row), Number(((double)ctf.Defocus + halfAstig) * 1e4), Number(((double)ctf.Defocus - halfAstig) * 1e4) }.Concat(ctfTail)));
                continue;
            }
            var dimensions = metadata.OptionsCTF?.Dimensions ?? new float3(0);
            // A particle names its movie as Warp does: the movie's name in the processing folder, beside the metadata
            // (the same name ending in .xml), which leads to the average (average/) and the raw movie (its data folder).
            string stack = Relative(row.ParticleStackPath), movie = StarToken(Relative(row.ProcessingPath));
            foreach (var pick in picks)
            {
                double xAngstrom = pick.X * row.EnhancedPixelSize, yAngstrom = pick.Y * row.EnhancedPixelSizeY;
                double defocus = dimensions.X > 0 && dimensions.Y > 0 && metadata.GridCTFDefocus != null
                    ? metadata.GridCTFDefocus.GetInterpolated(new float3((float)(xAngstrom / dimensions.X), (float)(yAngstrom / dimensions.Y), .5f)) : (double)ctf.Defocus;
                star.WriteLine(string.Join(" ", new[] { Number(xAngstrom / (double)settings.TargetPixelSize), Number(yAngstrom / (double)settings.TargetPixelSize), Number(pick.Correlation), Number(pick.Power),
                    StarToken($"{pick.RowIndex + 1:D6}@{stack}"), movie, NumberOf(row), Number((defocus + halfAstig) * 1e4), Number((defocus - halfAstig) * 1e4) }
                    .Concat(ctfTail)));
                count++;
            }
        }
        if (gone.Count + unreadable.Count > 0) throw new WarpExportMoviesException(gone, unreadable);
        mini.WriteEndArray(); mini.Flush(); star.Flush(); list.Flush();
        var folders = selected.Select(row => row.Folder).Distinct().Select(n => settings.Folders.FirstOrDefault(f => f.Number == n)).Where(f => f != null).ToArray();
        string[] extensions = selected.Select(row => Path.GetExtension(row.InputPath).ToLowerInvariant()).Distinct().ToArray();
        string[] gains = settings.CorrectGain ? folders.Select(f => f.GainPath).Distinct(StringComparer.Ordinal).ToArray() : [];
        return new(starPath, particles, selected.Length, count, settings, Identity.SessionDirectory, DateTime.UtcNow, jsonPath, particles, processing, data, filters, listPath,
            new(fromEpu, groups.Length, withoutMetadata), extensions.Length == 1 ? "*" + extensions[0] : "*", gains.Length == 1 ? gains[0] : "", gains.Length > 1);
    }

    /// <summary>rlnCtfMaxResolution of a micrograph without a resolution estimate.</summary>
    internal const string UnknownResolution = "999";
    /// <summary>How long one export waits, in all, for metadata to become readable (100 ms, then twice as long each time).</summary>
    private const int MetadataRetryMilliseconds = 1500;

    /// <summary>
    /// The movie's metadata with the motion and CTF fits its current stages saved, or null when it is gone or still
    /// without them once <paramref name="waited"/> reaches <see cref="MetadataRetryMilliseconds"/>. Workers rewrite the
    /// XML in place, so an export running beside them may find it truncated or half written, which Warp reads as an empty
    /// movie with a default CTF (1 µm, no astigmatism): such a read is tried again rather than putting those defaults into
    /// the export. The wait is shared by the export's movies, so a lost node's many truncated XMLs cost it once.
    /// </summary>
    private static Movie ReadExportMetadata(WarpMovie row, ref int waited, CancellationToken token)
    {
        for (int wait = 100; ; wait *= 2)
        {
            if (!File.Exists(row.MetadataPath)) return null;
            try
            {
                var metadata = new Movie(row.ProcessingPath, null, []);
                if (metadata.OptionsMovement != null && metadata.OptionsCTF != null) return metadata;
            }
            // Warp's reader swallows these today; one that reports them is tried again all the same.
            catch (Exception ex) when (ex is IOException or XmlException or FormatException or InvalidDataException or UnauthorizedAccessException) { }
            if (waited + wait > MetadataRetryMilliseconds) return null;
            waited += wait;
            token.WaitHandle.WaitOne(wait);
            token.ThrowIfCancellationRequested();
        }
    }

    private static string Number<T>(T value) where T : IConvertible => value.ToString(CultureInfo.InvariantCulture);
    private static string StarToken(string value) => Star.QuoteValue(value);
}

/// <summary>
/// An export that cannot be made: movies whose results are gone, and movies whose metadata cannot be read or has lost its
/// motion or CTF fit. The message names the first few of each; <see cref="ToString"/>, which the job's error log gets,
/// names every one, so results lost in a purge of hundreds can be found again at once rather than ten at a time.
/// </summary>
public sealed class WarpExportMoviesException(IReadOnlyList<string> gone, IReadOnlyList<string> unreadable) : IOException(Describe(gone, unreadable, Named))
{
    private const int Named = 10;
    public IReadOnlyList<string> Gone { get; } = gone;
    public IReadOnlyList<string> Unreadable { get; } = unreadable;

    private static string Describe(IReadOnlyList<string> gone, IReadOnlyList<string> unreadable, int named) =>
        string.Join(" ", new[] { Sentence("Results are no longer available", gone, named), Sentence("Metadata cannot be read or has lost its motion or CTF fit", unreadable, named) }.Where(s => s.Length > 0));
    private static string Sentence(string problem, IReadOnlyList<string> movies, int named) => movies.Count switch
    {
        0 => "",
        1 => $"{problem} for {movies[0]}.",
        _ => $"{problem} for {movies.Count:N0} movies: {string.Join(", ", movies.Take(named))}{(movies.Count > named ? $" and {movies.Count - named:N0} more" : "")}."
    };

    public override string ToString() => Gone.Count <= Named && Unreadable.Count <= Named ? base.ToString()
        : $"{base.ToString()}{Environment.NewLine}{Describe(Gone, Unreadable, int.MaxValue)}";
}
