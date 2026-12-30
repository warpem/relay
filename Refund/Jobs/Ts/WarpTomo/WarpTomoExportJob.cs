using System.Globalization;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.LiveSession;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Jobs.Ts.WarpTomo;

/// <summary>
/// Exports a Warp Tomo session's series: imported, not excluded, rated at least <see cref="MinRating"/> when it is set,
/// with the results the export's kind needs.
/// </summary>
[GenerateReadOnly]
public abstract class WarpTomoExportJob : LiveSessionExportJob
{
    /// <summary>The lowest rating a series is exported with; null exports rated and unrated series alike.</summary>
    [RelayProperty] public int? MinRating { get; set; }
    /// <summary>
    /// What the last run wrote, with its files relative to the space (see <see cref="WarpTomoExportManifest.ResolvedIn"/>);
    /// null until the job has run.
    /// </summary>
    [RelayProperty, Clearable] public WarpTomoExportManifest Manifest { get; set; }

    internal abstract WarpTomoExportKind Kind { get; }
    public virtual WarpTomoExportSelection Selection => new(Kind, MinRating);
    /// <summary>The STAR file the export writes: particles.star for particles, tomograms.star otherwise.</summary>
    public string StarPath => Path.Combine(DirectoryPath, WarpTomoSession.ExportStarName(Kind));
    public override int2 CardSquareCount { get; set; } = new(3, 1);
    public override Type CardViewType => typeof(WarpTomoExportCardContent);
    protected override string SourceKind => "Warp Tomo";
    internal override bool IsSource(LiveSessionJob job) => job is WarpTomoJob;

    internal override async Task ExportAsync(ILiveSession session, Func<Action, Task> record, CancellationToken token)
    {
        var tomo = (WarpTomoSession)session;
        using var operation = tomo.BeginExportOperation();
        string root = Space.RootDirectory;
        var manifest = await tomo.ExportAsync(Selection, DirectoryPath, root, operation, token);
        foreach (string line in Describe(manifest, SourceWarpJobId)) await WriteToLifecycleLog(line);
        // Saved relative to the space, like the export's files, so the job's outputs hold when the space moves.
        await record(() => Manifest = manifest.RelativeTo(root));
    }

    /// <summary>
    /// What the export holds and how it was selected, for the job's log; for particles, what each series' were cut from:
    /// its score bounds, template, matching and export.
    /// </summary>
    internal static IEnumerable<string> Describe(WarpTomoExportManifest m, int sourceJobId)
    {
        string when = WarpTomoText.Local(m.Created).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string series = $"{m.Series.Count:N0} series";
        var s = m.Settings;
        yield return m.Selection.Kind switch
        {
            WarpTomoExportKind.TiltSeries => $"Exported from Warp Tomo session J{sourceJobId} on {when}: {series} with current CTF results.",
            WarpTomoExportKind.Tomograms => $"Exported from Warp Tomo session J{sourceJobId} on {when}: the tomograms of {series} at {s.Reconstruction.PixelSizeAngstrom:0.###} Å/px" +
                (m.Selection.Denoised ? ", with their denoised tomograms." : "."),
            _ => $"Exported from Warp Tomo session J{sourceJobId} on {when}: {m.ParticleCount:N0} particles from {series}, {m.ParticleOrigins()}."
        };
        yield return "Selected: imported series not excluded" + (m.Selection.MinRating is { } rating ? $", rated {rating} or higher." : ".");
        if (m.Selection.Kind != WarpTomoExportKind.Particles) yield break;
        var spec = WarpTomoSession.ParticleExportSpec(s);
        yield return (spec.TiltSeries ? $"Particles: tilt series in {(spec.Raw ? "Beam" : "RELION")} format" : "Particles: subtomograms") +
            $", {spec.BoxPx} px boxes at {spec.PixelAngstrom:0.###} Å/px, particle diameter {spec.DiameterAngstrom} Å" +
            (spec.MaxTilts is { } tilts ? $", the {tilts} least exposed tilts" : "") +
            (spec.MaxMissingTilts is { } missing ? $", missing from at most {missing} tilts." : ".");
        if (m.Particles.Sum(p => (long)p.DroppedByMissingTilts) is > 0 and var dropped)
            yield return $"{dropped:N0} picks within the bounds are left out as missing from more than {spec.MaxMissingTilts} tilts.";
        foreach (var p in m.Particles)
        {
            var o = p.Origin;
            yield return $"{p.Series}: {p.Particles:N0} of {o.Picks:N0} picks within {Bounds(o)}" +
                (p.DroppedByMissingTilts > 0 ? $" ({p.DroppedByMissingTilts:N0} missing from more than {spec.MaxMissingTilts} tilts)" : "") +
                $"; template {Template(o.Template)}" +
                $"; matching {o.MatchKey:x16}, export {p.ExportKey:x16}.";
        }
    }
    private static string Bounds(WarpTomoExportOrigin o)
    {
        var b = o.Bounds;
        static string Range(string name, double? min, double? max, string unit) => (min, max) switch
        {
            (null, null) => null,
            ({ } lo, null) => $"{name} ≥ {lo:0.###}{unit}",
            (null, { } hi) => $"{name} ≤ {hi:0.###}{unit}",
            ({ } lo, { } hi) => $"{name} {lo:0.###}–{hi:0.###}{unit}"
        };
        string[] limits = new[]
        {
            Range("score", o.OwnMinimumScore ?? b.MinScore, b.MaxScore, " σ") is { } score && o.OwnMinimumScore != null ? score + " (its own minimum)" : Range("score", b.MinScore, b.MaxScore, " σ"),
            Range("depth", b.MinDepthAngstrom, b.MaxDepthAngstrom, " Å"), Range("amplitude", b.MinAmplitude, b.MaxAmplitude, "")
        }.Where(l => l != null).ToArray();
        return limits.Length == 0 ? "open score bounds" : string.Join(", ", limits);
    }
    private static string Template(WarpTomoTemplateIdentity t) => t == null ? "unknown"
        : $"{t.Source} ({t.Name}, SHA-256 {t.Hash[..Math.Min(16, t.Hash.Length)]}, {t.PixelSizeAngstrom:0.###} Å/px{(t.Flipped ? ", flipped" : "")})";

    /// <summary>
    /// The tomogram thumbnail of an exported series: linked in the job's folder for tomogram exports, in the session's
    /// otherwise; null until the job has run.
    /// </summary>
    public string ThumbnailPath(string series) => ExportedTomograms(linked: Kind == WarpTomoExportKind.Tomograms)?.ToTomogramThumbnailPath(series);

    /// <summary>The exported series as tilt series: their metadata in the job's folder, their tilts and stacks in the session's.</summary>
    protected TiltSeriesSet ExportedTiltSeries()
    {
        // A manifest without the tomogram size describes no outputs.
        if (Manifest?.Settings.Import is not { TomogramXPx: { } x, TomogramYPx: { } y, TomogramZPx: { } z }) return null;
        var m = Manifest.ResolvedIn(Space.RootDirectory); var s = m.Settings; var mic = s.Microscope;
        decimal pixel = mic.PixelSizeAngstrom!.Value, target = mic.TargetPixelSizeAngstrom!.Value;
        string frames = m.FrameSeriesDirectory, series = m.SeriesDirectory;
        var (gain, defects) = WarpTomoSession.CameraReferences(s);
        var micrographs = new MicrographSet
        {
            DataSetFs = new DataSetFs
            {
                DataDirectory = m.InputDirectory, FileSearchPattern = s.Input.MoviePattern, DoRecursiveSearch = false,
                PixelSize = pixel, BinFactor = target / pixel, OverallExposure = mic.DosePerTiltElectronsPerA2,
                Voltage = mic.VoltageKv, Cs = mic.CsMillimeter, AmplitudeContrast = mic.AmplitudeContrast, EerFrames = mic.EerFrameGroups,
                GainPath = gain, DefectsPath = defects,
                GainFlipX = mic.GainFlipX, GainFlipY = mic.GainFlipY, GainTranspose = mic.GainTranspose
            },
            HasMovies = true, HasMotion = true, HasCtf = true, HasMetadata = true, MetadataDirectory = frames,
            AverageDirectory = Path.Combine(frames, Movie.AverageDirName), ToAveragePath = name => Path.Combine(frames, Movie.ToAveragePath(name)),
            PowerspectrumDirectory = Path.Combine(frames, Movie.PowerSpectrumDirName), ToPowerspectrumPath = name => Path.Combine(frames, Movie.ToPowerSpectrumPath(name)),
            ThumbnailDirectory = Path.Combine(frames, Movie.ThumbnailsDirName), ToThumbnailPath = name => Path.Combine(frames, Movie.ToThumbnailsPath(name))
        };
        return new TiltSeriesSet
        {
            ItemCount = m.Series.Count,
            DataSet = new DataSetTs
            {
                Micrographs = micrographs, DataDirectory = DirectoryPath, ItemCount = m.Series.Count,
                TomogramDimensions = new int3(x, y, z)
            },
            HasMetadata = true, LatestMetadataDirectory = DirectoryPath, HasReferenceFreeAlignments = true, HasCtf = true,
            ProcessedItemsJson = Path.Combine(DirectoryPath, "processed_items.json"),
            TiltStackDirectory = Path.Combine(series, TiltSeries.TiltStackDirName), ToTiltStackPath = name => Path.Combine(series, TiltSeries.ToTiltStackPath(name)),
            TiltStackThumbnailsDirectory = Path.Combine(series, TiltSeries.TiltStackDirName),
            ToTiltStackThumbnailPath = (name, tilt) => Path.Combine(series, TiltSeries.ToTiltStackThumbnailPath(name, tilt))
        };
    }

    /// <summary>
    /// The exported series' tomograms: links in the job's folder to the session's, and to its denoised ones when the
    /// export took them. <paramref name="linked"/> is false for tomograms the job did not link, which stay in the session.
    /// </summary>
    protected TomogramSet ExportedTomograms(bool linked)
    {
        if (ExportedTiltSeries() is not { } tiltSeries) return null;
        var m = Manifest; var r = m.Settings.Reconstruction; decimal pixel = r.PixelSizeAngstrom;
        string root = linked ? DirectoryPath : Manifest.ResolvedIn(Space.RootDirectory).SeriesDirectory;
        var set = new TomogramSet
        {
            ItemCount = m.Series.Count, TiltSeriesSet = tiltSeries, HasMetadata = true, LatestMetadataDirectory = DirectoryPath,
            ProcessedItemsJson = tiltSeries.ProcessedItemsJson, PixelSize = pixel, OnlyFullVoxelsKept = r.OnlyFullySampledVoxels,
            TomogramDirectory = Path.Combine(root, TiltSeries.ReconstructionDirName), ToTomogramPath = name => Path.Combine(root, TiltSeries.ToReconstructionTomogramPath(name, pixel)),
            TomogramThumbnailDirectory = Path.Combine(root, TiltSeries.ReconstructionDirName),
            ToTomogramThumbnailPath = name => Path.Combine(root, TiltSeries.ToReconstructionSlabThumbnailPath(name, pixel))
        };
        if (linked && m.Selection.Denoised)
        {
            set.TomogramDenoisedDirectory = Path.Combine(root, TiltSeries.ReconstructionDenoisedDirName);
            set.ToTomogramDenoisedPath = name => Path.Combine(root, TiltSeries.ToReconstructionDenoisedTomogramPath(name, pixel));
        }
        return set;
    }
}

[GenerateReadOnly]
[HideFromMenu]
public class WarpTomoTiltSeriesExportJob : WarpTomoExportJob
{
    public override string TypeGuid => "da63119a-9cb7-4ba7-971e-be663d9eafce";
    public override string TypeCategory => "Tilt-series.Export.Warp Tomo tilt series";
    public override string TypeName => "Warp Tomo tilt series";
    public override string TypeNameShort => "Warp Tomo tilt series";
    public override string TypeDescription => "A Warp Tomo session's tilt series with their current alignments and CTF, written when the job runs";
    internal override WarpTomoExportKind Kind => WarpTomoExportKind.TiltSeries;
    public WarpTomoTiltSeriesExportJob()
    {
        var output = new PortOut(this, typeof(TiltSeriesSet), "TiltSeries", "Tilt series", _ => ExportedTiltSeries());
        PortsOut = new(new Dictionary<string, PortOut> { [output.Name] = output });
    }
}

[GenerateReadOnly]
[HideFromMenu]
public class WarpTomoTomogramsExportJob : WarpTomoExportJob
{
    public override string TypeGuid => "c4a361fa-e90a-403a-aa95-19eab6248a94";
    public override string TypeCategory => "Tilt-series.Export.Warp Tomo tomograms";
    public override string TypeName => "Warp Tomo tomograms";
    public override string TypeNameShort => "Warp Tomo tomograms";
    public override string TypeDescription => "A Warp Tomo session's tomograms, optionally with their denoised versions, written when the job runs";
    internal override WarpTomoExportKind Kind => WarpTomoExportKind.Tomograms;
    /// <summary>Exports only series with a current denoised tomogram, with it beside the raw one; otherwise raw tomograms only.</summary>
    [RelayProperty] public bool Denoised { get; set; }
    public override WarpTomoExportSelection Selection => new(Kind, MinRating, Denoised);
    public WarpTomoTomogramsExportJob()
    {
        var output = new PortOut(this, typeof(TomogramSet), "Tomograms", "Tomograms", _ => ExportedTomograms(linked: true));
        PortsOut = new(new Dictionary<string, PortOut> { [output.Name] = output });
    }
}

[GenerateReadOnly]
[HideFromMenu]
public class WarpTomoParticlesExportJob : WarpTomoExportJob
{
    public override string TypeGuid => "e0a9482e-b251-46e4-8f38-e8f3cd4b3b94";
    public override string TypeCategory => "Tilt-series.Export.Warp Tomo particles";
    public override string TypeName => "Warp Tomo particles";
    public override string TypeNameShort => "Warp Tomo particles";
    public override string TypeDescription => "Particles picked in a Warp Tomo session, as subtomograms or tilt-series particles, written when the job runs";
    internal override WarpTomoExportKind Kind => WarpTomoExportKind.Particles;
    public WarpTomoParticlesExportJob()
    {
        var output = new PortOut(this, typeof(ParticleSet), "Particles", "Particles", _ => ExportedParticles());
        PortsOut = new(new Dictionary<string, PortOut> { [output.Name] = output });
    }

    /// <summary>The particles as Extract particles describes its own: positions in Å at the export pixel size, with angles and CTF.</summary>
    private ParticleSet ExportedParticles()
    {
        if (Manifest == null) return null;
        var spec = WarpTomoSession.ParticleExportSpec(Manifest.Settings);
        string name = Path.GetFileNameWithoutExtension(StarPath);
        return new ParticleSet
        {
            HasData = true, ParticlesSingleStarPath = StarPath, ItemCount = (int)Manifest.ParticleCount,
            TomogramsStarPath = spec.TiltSeries ? Path.Combine(DirectoryPath, name + "_tomograms.star") : null,
            OptimisationSetStarPath = spec.TiltSeries ? Path.Combine(DirectoryPath, name + "_optimisation_set.star") : null,
            DataDimensionality = spec.TiltSeries ? ParticleType.Tiltseries : ParticleType.Tomogram,
            Has3dCoords = true, HasPositions = true, HasNormalizedCoords = false, CoordPixelSize = spec.PixelAngstrom, HasAngles = true, HasCtf = true,
            Diameter = spec.DiameterAngstrom, PickedInTomograms = ExportedTomograms(linked: false)
        };
    }
}
