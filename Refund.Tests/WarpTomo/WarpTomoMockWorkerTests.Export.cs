using System.Globalization;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.JobResources;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

// Particle export on the Live lane's mock worker, under the applied score bounds, and the export jobs' folders.
public sealed partial class WarpTomoMockWorkerTests
{
    /// <summary>
    /// Matching with the template's diameter, 40 Å, set on the export too: matching settings then leave the export's key
    /// as it is. A tilt-series particle must be in every tilt.
    /// </summary>
    static WarpTomoSettings Exporting(WarpTomoSettings s, WarpTomoParticleType type = WarpTomoParticleType.TiltSeries)
    {
        var m = Matching(s, FileTemplate());
        return m with { ParticleExport = m.ParticleExport with { ParticleType = type, DiameterAngstrom = 40, MaxMissingTilts = 0 } };
    }
    static bool Exported(WarpTomoSeries s) => s.Stages.GetValueOrDefault("export") == WarpTomoStageStatus.Done;
    static float[] Column(Star table, string column) => [.. table.GetColumn(column).Select(v => float.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture))];
    static string TomoName(string value) => Path.GetFileNameWithoutExtension(value);

    /// <summary>
    /// Each series' export, in the folder of its key, holds its picks within the applied bounds, in table order: their
    /// angles, and their positions in export pixels; its particle images are in that folder, named relative to the space.
    /// It records what it was cut from, and the picks it left out as missing from too many tilts: some in a series the
    /// mock shows only in part ("narrowview"), none in others.
    /// </summary>
    static void AssertExportsAreThePicksWithinTheBounds(Fixture f, params string[] series)
    {
        var applied = f.Session.Picking.Applied!; var settings = f.Session.Settings;
        // Picks are fractions of the volume, which the worker's options size in unbinned pixels.
        decimal unbinned = settings.Microscope.PixelSizeAngstrom!.Value, pixel = settings.ParticleExport.OutputPixelSizeAngstrom;
        var import = settings.Import;
        var scale = new[] { import.TomogramXAngstrom!.Value, import.TomogramYAngstrom!.Value, import.TomogramZAngstrom!.Value }
            .Select(a => (float)(Math.Round(a / unbinned) * unbinned / pixel)).ToArray();
        foreach (string name in series)
        {
            var s = Named(f, name);
            Assert.True(Exported(s), name);
            Assert.Equal(s.StageKeys["export"], s.Completed["export"]);
            Assert.Null(s.ExportFailure);
            string folder = f.Session.ExportFolder(name, s.Completed["export"]);
            Assert.StartsWith(folder + Path.DirectorySeparatorChar, s.ExportTablePath);
            var match = new Star(s.MatchTablePath); var export = new Star(s.ExportTablePath);
            var picks = Picks(s);
            var (within, _) = WarpTomoSession.WithinPicks(applied, name, picks);
            int[] rows = [.. within.Select(i => picks.Rows[i])];
            Assert.Equal(rows.Length, export.RowCount);
            var origin = s.ExportOrigin!;
            Assert.Equal((applied.For(name), s.Completed["match"], within.Length, WarpTomoTemplateIdentity.Of(f.Session.Template.Template!)),
                (origin.BoundsKey, origin.MatchKey, origin.Picks, origin.Template));
            Assert.Equal(applied.TomogramMinimumScores.TryGetValue(name, out double own) ? own : (double?)null, origin.OwnMinimumScore);
            Assert.Equal((applied.MinScore, applied.MaxScore, applied.MinDepthAngstrom, applied.MaxDepthAngstrom), (origin.Bounds.MinScore, origin.Bounds.MaxScore, origin.Bounds.MinDepthAngstrom, origin.Bounds.MaxDepthAngstrom));
            Assert.Equal(s.PicksWithinBounds, within.Length);
            Assert.Equal(within.Length - s.ExportedParticles, s.ExportDroppedByMissingTilts);
            if (name.Contains("narrowview")) Assert.InRange(s.ExportedParticles!.Value, 1, within.Length - 1);
            else Assert.Equal(0, s.ExportDroppedByMissingTilts);
            foreach (var (column, axis) in new[] { ("rlnCoordinateX", 0), ("rlnCoordinateY", 1), ("rlnCoordinateZ", 2) })
            {
                float[] fraction = Column(match, column), exported = Column(export, column);
                Assert.All(rows.Select((r, i) => (Expected: fraction[r] * scale[axis], Actual: exported[i])), p => Assert.Equal(p.Expected, p.Actual, .01f));
            }
            foreach (string column in new[] { "rlnAngleRot", "rlnAngleTilt", "rlnAnglePsi" })
            {
                float[] picked = Column(match, column), exported = Column(export, column);
                Assert.All(rows.Select((r, i) => (Expected: picked[r], Actual: exported[i])), p => Assert.Equal(p.Expected, p.Actual, .01f));
            }
            // A particle no tilt shows has no stack.
            string[] shown = export.HasColumn("rlnTomoVisibleFrames")
                ? [.. export.GetColumn("rlnImageName").Where((_, i) => export.GetRowValue(i, "rlnTomoVisibleFrames").Contains('1'))] : export.GetColumn("rlnImageName");
            AssertImagesAreUnder(f, folder, shown);
        }
    }

    /// <summary><paramref name="images"/> are files under <paramref name="folder"/>, named relative to the space.</summary>
    static void AssertImagesAreUnder(Fixture f, string folder, IEnumerable<string> images)
    {
        string under = Path.GetRelativePath(f.Root, folder) + "/";
        Assert.All(images, image => { Assert.StartsWith(under, image); Assert.True(File.Exists(Path.Combine(f.Root, image)), image); });
    }
    /// <summary>The folder an export job holds its own names for the session's particle files in.</summary>
    static string OwnParticles(WarpTomoExportJob job) => Path.Combine(job.DirectoryPath, WarpTomoSession.ParticlesDirName);

    static WarpTomoStageStatus[] ExportStages(Fixture f, params string[] series) => [.. series.Select(name => Named(f, name).Stages["export"])];

    /// <summary>Runs an export job of the session, as DataManager does, in a space at the fixture's root.</summary>
    static async Task<T> RunExportJob<T>(Fixture f, int id, Action<T>? configure = null) where T : WarpTomoExportJob, new()
    {
        JobRegistry.EnsurePopulated();
        var job = new T { Id = id, Space = new Space { RootDirectory = f.Root }, SourceWarpJobId = 1 };
        configure?.Invoke(job);
        Directory.CreateDirectory(job.DirectoryPath);
        await job.ExportAsync(f.Session, update => { update(); return Task.CompletedTask; }, CancellationToken.None);
        // What the job saved is what it publishes, whatever was in memory.
        var restored = new T(); restored.ReadFromJson(job.ToJson()); restored.Id = id; restored.Space = job.Space;
        Assert.Equal(job.Manifest.Series, restored.Manifest.Series);
        Assert.Equal(job.Manifest.Particles.Select(p => (p.Series, p.Particles, p.DroppedByMissingTilts, p.ExportKey, p.Origin.BoundsKey, p.Origin.OwnMinimumScore, p.Origin.Template, p.Origin.MatchKey, p.Origin.Picks, p.Origin.WithinKey)),
            restored.Manifest.Particles.Select(p => (p.Series, p.Particles, p.DroppedByMissingTilts, p.ExportKey, p.Origin.BoundsKey, p.Origin.OwnMinimumScore, p.Origin.Template, p.Origin.MatchKey, p.Origin.Picks, p.Origin.WithinKey)));
        Assert.Equal(job.Manifest.ParticleOrigins(), restored.Manifest.ParticleOrigins());
        Assert.Contains("Exported from Warp Tomo session J1", File.ReadAllText(job.LifecycleFilePath));
        return restored;
    }

    /// <summary>
    /// The job's folder holds exactly <paramref name="series"/>' metadata after the CTF, naming the session's tilt movies,
    /// and processed_items.json lists them; as a tilt-series set it is read where the job wrote it.
    /// </summary>
    /// <summary>
    /// The export's tomograms.star, read back: a global row per series at the reconstruction's pixel size and over the
    /// tomogram's volume (unequal along Z), a block of its tilts with their doses, the dummy tilt series it names, and
    /// for tomograms the job's own files, relative to the space.
    /// </summary>
    static void AssertTomogramsStar(Fixture f, WarpTomoExportJob job, TomogramSet tomograms, params string[] series)
    {
        Assert.Equal(Path.Combine(job.DirectoryPath, "tomograms.star"), job.StarPath);
        var settings = job.Manifest.Settings; decimal unbinned = settings.Microscope.PixelSizeAngstrom!.Value, pixel = settings.Reconstruction.PixelSizeAngstrom;
        var import = settings.Import;
        string[] size = [.. new[] { import.TomogramXAngstrom!.Value, import.TomogramYAngstrom!.Value, import.TomogramZAngstrom!.Value }
            .Select(a => ((int)Math.Round(Math.Round(a / unbinned) * unbinned / pixel)).ToString(CultureInfo.InvariantCulture))];
        Assert.NotEqual(size[0], size[2]);
        string Resolved(string path) => Path.GetFullPath(Path.Combine(f.Root, path));
        var global = new Star(job.StarPath, "global");
        Assert.Equal(series.Select(n => n + ".tomostar"), global.GetColumn("rlnTomoName"));
        Assert.All(global.GetColumn("rlnTomoTiltSeriesPixelSize"), v => Assert.Equal((float)pixel, float.Parse(v, CultureInfo.InvariantCulture)));
        Assert.All(global.GetColumn("rlnTomoTiltSeriesName"), v => Assert.True(File.Exists(Resolved(v)), v));
        for (int i = 0; i < series.Length; i++)
        {
            Assert.Equal(size, new[] { "rlnTomoSizeX", "rlnTomoSizeY", "rlnTomoSizeZ" }.Select(c => global.GetColumn(c)[i]));
            var exported = new TiltSeries(Path.Combine(job.DirectoryPath, series[i] + ".tomostar"));
            var tilts = new Star(job.StarPath, series[i] + ".tomostar");
            Assert.Equal(exported.NTilts.ToString(CultureInfo.InvariantCulture), global.GetColumn("rlnTomoFrameCount")[i]);
            Assert.Equal(exported.Dose, Column(tilts, "rlnMicrographPreExposure"), (a, b) => Math.Abs(a - b) < 1e-3f);
            Assert.All(Column(tilts, "rlnDefocusU"), d => Assert.True(d > 0, $"{series[i]}: defocus {d}"));
            if (tomograms == null) Assert.False(global.HasColumn("rlnTomoReconstructedTomogram"));
            else
            {
                Assert.Equal(tomograms.ToTomogramPath(series[i]), Resolved(global.GetColumn("rlnTomoReconstructedTomogram")[i]));
                Assert.Equal(tomograms.ToTomogramDenoisedPath?.Invoke(series[i]), global.HasColumn("rlnTomoReconstructedTomogramDenoised")
                    ? Resolved(global.GetColumn("rlnTomoReconstructedTomogramDenoised")[i]) : null);
            }
        }
    }

    static void AssertTiltSeriesExport(Fixture f, WarpTomoExportJob job, TiltSeriesSet set, params string[] series)
    {
        string dir = job.DirectoryPath;
        Assert.Equal(series, job.Manifest.Series);
        Assert.Equal(series.Order(), Directory.GetFiles(dir, "*.tomostar").Select(Path.GetFileNameWithoutExtension).Order());
        Assert.Equal(series.Order(), Directory.GetFiles(dir, "*.xml").Select(Path.GetFileNameWithoutExtension).Order());
        var items = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "processed_items.json")))!.AsArray();
        Assert.Equal(series.Length, items.Count);
        Assert.Equal((dir, dir, series.Length), (set.DataSet.DataDirectory, set.LatestMetadataDirectory, set.ItemCount));
        Assert.Equal(Path.Combine(dir, "processed_items.json"), set.ProcessedItemsJson);
        foreach (string name in series)
        {
            var exported = new TiltSeries(Path.Combine(dir, name + ".tomostar"));
            var ctf = Snapshot(f, name, "ctf");
            Assert.Equal(ctf.GridCTFDefocus.Values, exported.GridCTFDefocus.Values);
            Assert.Equal(ctf.Angles, exported.Angles);
            Assert.Equal(Path.GetRelativePath(f.Root, dir), exported.DataDirectoryName);
            // Tilt movies are named by their processing paths, where their metadata is.
            Assert.All(exported.TiltMoviePaths, movie => Assert.True(File.Exists(Path.ChangeExtension(Path.Combine(f.Root, exported.DataDirectoryName, movie), ".xml")), movie));
            Assert.Equal(ctf.TiltMoviePaths.Select(m => Path.GetFullPath(Path.Combine(f.Root, ctf.DataDirectoryName, m))),
                exported.TiltMoviePaths.Select(m => Path.GetFullPath(Path.Combine(f.Root, exported.DataDirectoryName, m))));
            // The tomostar names the same movies, relative to it.
            Assert.Equal(new Star(Named(f, name).TomostarPath).GetColumn("wrpMovieName").Select(m => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Named(f, name).TomostarPath)!, m))),
                new Star(Path.Combine(dir, name + ".tomostar")).GetColumn("wrpMovieName").Select(m => Path.GetFullPath(Path.Combine(dir, m))));
            // The tilt stacks stay in the session, a folder per series, where the set names them.
            Assert.Equal(Path.Combine(set.TiltStackDirectory, name, name + ".st"), set.ToTiltStackPath(name));
            Assert.True(File.Exists(set.ToTiltStackPath(name)), name);
        }
    }

    // Particle export waits for applied score bounds, then cuts each series' picks within them. Bounds changed for one
    // tomogram export only that one again; a matching made anew keeps the bounds without applying them, so finished
    // exports stay done, a new series waits, and the particles job says what its particles are. An excluded series leaves
    // the histograms and is not exported; the particles job takes the others' particles under names of its own, which a
    // later export leaves as they are. The version it took stays while an export job reads the session.
    [Fact]
    public async Task ParticlesAreExportedWithinTheAppliedBoundsAndOnlyWhereTheyChange()
    {
        const string C = "Cnarrowview";
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        await f.PassesAsync();
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal((WarpTomoStageStatus.Waiting, "waiting for score bounds", null), (s.Stages["export"], s.ExportReason, s.ExportedParticles));
            Assert.False(s.Completed.ContainsKey("export"));
        });
        Assert.False(Directory.Exists(f.Session.ExportDirectory));
        Assert.Equal(new WarpTomoParticleExportStatus(true, 0, 0, 0, 2, 0, true, null), f.Session.ParticleExport);
        // A draft exports nothing.
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        await f.PassesAsync();
        Assert.Equal([WarpTomoStageStatus.Waiting, WarpTomoStageStatus.Waiting], ExportStages(f, "A", "B"));

        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => f.Session.Series.All(Exported), 120);
        AssertExportsAreThePicksWithinTheBounds(f, "A", "B");
        Assert.All(f.Session.Series, s => Assert.Equal("", s.ExportReason));
        Assert.Equal(new WarpTomoParticleExportStatus(true, 2, f.Session.Series.Sum(s => (long)s.PicksWithinBounds!.Value), 0, 0, 0, false, null), f.Session.ParticleExport);

        // A's own minimum: only A is exported again, from the same matching and CTF, into a folder of its new key.
        var before = f.Session.Series.ToDictionary(s => s.Name, s => (Completed: s.Completed, Particles: s.ExportedParticles!.Value, Written: File.GetLastWriteTimeUtc(s.ExportTablePath)));
        f.Session.SetTomogramMinimumScore("A", .65);
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => Named(f, "A").Completed.GetValueOrDefault("export") is { } k && k != before["A"].Completed["export"] && Exported(Named(f, "A")), 120);
        await f.PassesAsync();
        AssertExportsAreThePicksWithinTheBounds(f, "A", "B");
        Assert.True(Named(f, "A").ExportedParticles < before["A"].Particles);
        Assert.Equal(before["A"].Completed.Where(c => c.Key != "export"), Named(f, "A").Completed.Where(c => c.Key != "export"));
        Assert.Equal(before["B"].Completed, Named(f, "B").Completed);
        Assert.Equal(before["B"].Written, File.GetLastWriteTimeUtc(Named(f, "B").ExportTablePath));
        // No export job reads the session: the version A had is gone.
        Assert.False(Directory.Exists(f.Session.ExportFolder("A", before["A"].Completed["export"])));

        // Matching made anew keeps the bounds without applying them: the finished exports stay done, the new series waits.
        var exports = f.Session.Series.ToDictionary(s => s.Name, s => (Key: s.Completed["export"], Table: s.ExportTablePath, Match: s.Completed["match"]));
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { TemplateMatching = f.Session.Settings.TemplateMatching with { DiameterAngstrom = 50 } });
        Assert.Equal((null, true), (f.Session.Picking.Applied, f.Session.Picking.Kept != null));
        f.WriteSeries(C);
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 3) && f.Session.Series.Where(s => s.Name != C).All(s => s.Completed["match"] != exports[s.Name].Match), 120);
        await f.PassesAsync();
        Assert.Equal([WarpTomoStageStatus.Done, WarpTomoStageStatus.Done, WarpTomoStageStatus.Waiting], ExportStages(f, "A", "B", C));
        Assert.All(new[] { "A", "B" }, name => Assert.Equal((exports[name].Key, exports[name].Table, true), (Named(f, name).Completed["export"], Named(f, name).ExportTablePath, File.Exists(exports[name].Table))));
        Assert.Equal("waiting for score bounds", Named(f, C).ExportReason);
        Assert.False(Directory.Exists(Path.Combine(f.Session.ExportDirectory, C)));
        var waiting = f.Session.ParticleExport;
        Assert.Equal((2, 1, 0, true), (waiting.Series, waiting.Waiting, waiting.Failed, waiting.WaitingForBounds));

        // The particles job then takes A's and B's particles, cut from the matching before under the bounds kept from it.
        // The new matching has the same picks within those bounds, so the particles are of it, and the log says so.
        var kept = await RunExportJob<WarpTomoParticlesExportJob>(f, 6);
        Assert.Equal(["A", "B"], kept.Manifest.Series);
        Assert.All(kept.Manifest.Particles, p =>
        {
            var s = Named(f, p.Series);
            Assert.NotEqual(exports[p.Series].Match, s.Completed["match"]);
            Assert.Equal((exports[p.Series].Key, s.Completed["match"], f.Session.Picking.Kept!.For(p.Series), WarpTomoTemplateIdentity.Of(f.Session.Template.Template!)),
                (p.ExportKey, p.Origin.MatchKey, p.Origin.BoundsKey, p.Origin.Template));
            Assert.Equal(WarpTomoSession.WithinPicks(p.Origin.BoundsFor(p.Series), p.Series, Picks(s)).Key, p.Origin.WithinKey);
        });
        Assert.Equal(.65, kept.Manifest.Particles.Single(p => p.Series == "A").Origin.OwnMinimumScore);
        string keptLog = File.ReadAllText(kept.LifecycleFilePath);
        // The provenance is the series' origins: one template, the kept bounds' values, and A's own minimum.
        string origins = kept.Manifest.ParticleOrigins();
        var sessionBounds = f.Session.Picking.Kept! with { TomogramMinimumScores = new Dictionary<string, double>() };
        Assert.Equal($"template {f.Session.Template.Template!.Name} · within {sessionBounds.Text} · 1 tomogram with its own minimum score", origins);
        Assert.Contains($"particles from 2 series, {origins}.", keptLog);
        Assert.Contains($"; matching {Named(f, "A").Completed["match"]:x16}, export {exports["A"].Key:x16}.", keptLog);
        Assert.Contains("score ≥ 0.65 σ (its own minimum)", keptLog);
        Assert.DoesNotContain("not the session's template now", keptLog);

        // B excluded leaves the histograms and their totals, and comes back to them included; its row keeps its picks.
        var counted = f.Session.Picking; var b = f.Session.TomogramPicking("B")!.Value; int bPicks = Named(f, "B").Picks!.Value;
        static int[] Less(int[] total, int[] member) => [.. total.Zip(member, (t, m) => t - m)];
        f.Session.SetSeriesExcluded("B", true);
        var without = f.Session.Picking;
        Assert.Equal((counted.Tomograms - 1, counted.Picks - bPicks), (without.Tomograms, without.Picks));
        Assert.Equal(Less(counted.Score.Counts, b.Score.Counts), without.Score.Counts);
        Assert.Equal(Less(counted.Depth.Counts, b.Depth.Counts), without.Depth.Counts);
        Assert.Equal(Less(counted.Amplitude.Counts, b.Amplitude.Counts), without.Amplitude.Counts);
        Assert.Equal((true, bPicks), (Named(f, "B").Excluded, Named(f, "B").Picks));
        f.Session.SetSeriesExcluded("B", false);
        var with = f.Session.Picking;
        Assert.Equal((counted.Tomograms, counted.Picks), (with.Tomograms, with.Picks));
        Assert.Equal(counted.Score.Counts, with.Score.Counts); Assert.Equal(counted.Depth.Counts, with.Depth.Counts); Assert.Equal(counted.Amplitude.Counts, with.Amplitude.Counts);
        f.Session.SetSeriesExcluded("B", true);

        // Excluded, B is not exported once the bounds are applied again, nor counted under them; the others are. Some of
        // C's picks are not in every tilt, and are left out.
        Assert.Equal((WarpTomoStageStatus.Off, "excluded"), (Named(f, "B").Stages["export"], Named(f, "B").ExportReason));
        DateTime excludedWritten = File.GetLastWriteTimeUtc(Named(f, "B").ExportTablePath);
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await CountedAsync(f);
        await f.UntilAsync(() => Exported(Named(f, "A")) && Exported(Named(f, C)) && Named(f, "A").ExportedParticles == Named(f, "A").PicksWithinBounds, 120);
        await f.PassesAsync();
        AssertExportsAreThePicksWithinTheBounds(f, "A", C);
        Assert.Equal(Named(f, "A").PicksWithinBounds + Named(f, C).PicksWithinBounds, f.Session.Picking.PicksWithinBounds);
        Assert.Equal(WarpTomoStageStatus.Off, Named(f, "B").Stages["export"]);
        Assert.Equal(excludedWritten, File.GetLastWriteTimeUtc(Named(f, "B").ExportTablePath));
        int dropped = Named(f, C).ExportDroppedByMissingTilts!.Value;
        Assert.Equal(new WarpTomoParticleExportStatus(true, 2, Named(f, "A").ExportedParticles!.Value + Named(f, C).ExportedParticles!.Value, dropped, 0, 0, false, null), f.Session.ParticleExport);

        // The particles job: A's and C's particles as tilt series, with their tomograms and optimisation set, in files of its own.
        var job = await RunExportJob<WarpTomoParticlesExportJob>(f, 7);
        string[] selected = ["A", C];
        Assert.Equal(selected, job.Manifest.Series);
        Assert.Equal([0, dropped], job.Manifest.Particles.Select(p => p.DroppedByMissingTilts));
        Assert.Equal(selected.Select(name => Named(f, name).Completed["export"]), job.Manifest.Particles.Select(p => p.ExportKey));
        string log = File.ReadAllText(job.LifecycleFilePath);
        Assert.Contains($"particles from 2 series, {job.Manifest.ParticleOrigins()}.", log);
        Assert.Contains($"{dropped:N0} picks within the bounds are left out as missing from more than 0 tilts.", log);
        Assert.Contains($"{C}: {Named(f, C).ExportedParticles:N0} of {Named(f, C).PicksWithinBounds:N0} picks within score ≥ 0.5 σ ({dropped:N0} missing from more than 0 tilts); template ", log);
        var particles = Assert.IsType<ParticleSet>(job.PortsOut["Particles"].GetResourceDescription());
        Assert.Equal((job.StarPath, ParticleType.Tiltseries, 2m, 40), (particles.ParticlesSingleStarPath, particles.DataDimensionality, particles.CoordPixelSize, particles.Diameter));
        var star = new Star(job.StarPath, "particles");
        Assert.Equal(job.Manifest.ParticleCount, star.RowCount);
        Assert.Equal(Named(f, "A").ExportedParticles + Named(f, C).ExportedParticles, (int)job.Manifest.ParticleCount);
        Assert.Equal(selected, star.GetColumn("rlnTomoName").Select(TomoName).Distinct());
        Assert.Equal(["1", "2"], star.GetColumn("rlnOpticsGroup").Distinct());
        AssertImagesAreUnder(f, OwnParticles(job), star.GetColumn("rlnImageName"));
        Assert.True(File.Exists(particles.TomogramsStarPath) && File.Exists(particles.OptimisationSetStarPath));
        Assert.Equal(selected, Star.ReadAllTables(particles.TomogramsStarPath).Keys.Where(k => k != "global").Select(TomoName));
        // Beam's raw tilt stacks carry their geometry beside the table, with each series' metadata.
        var beam = JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(job.StarPath, ".beam.json")))!;
        Assert.Equal(selected, beam["series"]!.AsObject().Select(e => TomoName(e.Key)));
        Assert.All(beam["series"]!.AsObject(), e => Assert.True(File.Exists(Path.Combine(job.DirectoryPath, e.Value!["xml"]!.GetValue<string>()))));
        // The tomograms they were picked in stay in the session.
        Assert.True(File.Exists(particles.PickedInTomograms.ToTomogramPath("A")), particles.PickedInTomograms.ToTomogramPath("A"));
        Assert.Equal(WarpTomoSession.NothingToExport(new(WarpTomoExportKind.Particles, 5)),
            (await Assert.ThrowsAsync<InvalidOperationException>(() => RunExportJob<WarpTomoParticlesExportJob>(f, 8, j => j.MinRating = 5))).Message);
        // The session's own tables still name its files.
        AssertExportsAreThePicksWithinTheBounds(f, "A", C);

        // A exported anew while an export job reads the session: the version it had stays until none does. The job's
        // particles are its own, as they were.
        string taken = f.Session.ExportFolder("A", Named(f, "A").Completed["export"]), written = File.ReadAllText(job.StarPath);
        var lease = f.Session.BeginExportOperation();
        f.Session.SetTomogramMinimumScore("A", .6);
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => Named(f, "A").Completed.GetValueOrDefault("export") is { } k && f.Session.ExportFolder("A", k) != taken && Exported(Named(f, "A")), 120);
        await f.PassesAsync();
        AssertExportsAreThePicksWithinTheBounds(f, "A", C);
        Assert.True(Directory.Exists(taken));
        lease.Dispose();
        await f.UntilAsync(() => !Directory.Exists(taken));
        Assert.Equal(written, File.ReadAllText(job.StarPath));
        AssertImagesAreUnder(f, OwnParticles(job), new Star(job.StarPath, "particles").GetColumn("rlnImageName"));
    }

    // An export whose table the worker did not leave is made anew a while later; missing again under the same key, the
    // export failed.
    [Fact]
    public async Task AnExportWhoseTableIsMissingAgainFails()
    {
        const string name = "lostexportA", missing = "The worker did not write the particle table.";
        await using var f = new Fixture(s => Exporting(s));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries(name);
        f.Session.StageRetryInterval = TimeSpan.FromSeconds(2);
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 1), 120);
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => Named(f, name).ExportFailure is { RetryAt: not null }, 120);
        var first = Named(f, name).ExportFailure!;
        Assert.Equal((missing, Named(f, name).StageKeys["export"]), (first.Error, first.Key));
        await f.UntilAsync(() => Named(f, name).ExportFailure is { RetryAt: null }, 60);
        var s = Named(f, name);
        Assert.Equal((first.Key, missing, WarpTomoStageStatus.Failed), (s.ExportFailure!.Key, s.ExportFailure.Error, s.Stages["export"]));
        Assert.False(s.Completed.ContainsKey("export"));
        Assert.Equal(1, f.Session.ParticleExport.Failed);
    }

    // Subtomograms are exported with the session's table of them. Each export job writes the series its selection takes,
    // rated or not, and replaces what it wrote before: tilt series as metadata, tomograms under its own names for the session's.
    [Fact]
    public async Task EachExportJobWritesTheSeriesItsSelectionTakes()
    {
        await using var f = new Fixture(s => Exporting(s, WarpTomoParticleType.Subtomograms));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 120);
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await f.UntilAsync(() => f.Session.Series.All(Exported), 120);
        AssertExportsAreThePicksWithinTheBounds(f, "A", "B");
        Assert.All(f.Session.Series, s => Assert.Equal(Path.Combine(f.Session.ExportFolder(s.Name, s.Completed["export"]), s.Name + "_subtomograms.star"), s.ExportTablePath));

        f.Session.SetSeriesRating("A", 4); f.Session.SetSeriesRating("B", 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Session.SetSeriesRating("A", 6));
        Assert.Equal((4, 2), (Named(f, "A").Rating, Named(f, "B").Rating));
        // The Exports cards count what each job takes, by the lowest rating.
        var counts = f.Session.ExportCounts;
        Assert.Equal([2, 2, 2, 1, 1, 0], Enumerable.Range(0, 6).Select(r => counts.Series(new(WarpTomoExportKind.TiltSeries, r == 0 ? null : r))));
        Assert.Equal((2, 0, 1), (counts.Series(new(WarpTomoExportKind.Tomograms)), counts.Series(new(WarpTomoExportKind.Tomograms, Denoised: true)), counts.Series(new(WarpTomoExportKind.Particles, 3))));
        Assert.Equal((f.Session.Series.Sum(s => (long)s.ExportedParticles!.Value), Named(f, "A").ExportedParticles!.Value), (counts.ParticlesOf(null), counts.ParticlesOf(3)));

        // Tilt series: both, then those rated 3 or more, in the same folder.
        var tiltSeries = await RunExportJob<WarpTomoTiltSeriesExportJob>(f, 7);
        AssertTiltSeriesExport(f, tiltSeries, Assert.IsType<TiltSeriesSet>(tiltSeries.PortsOut["TiltSeries"].GetResourceDescription()), "A", "B");
        AssertTomogramsStar(f, tiltSeries, null, "A", "B");
        tiltSeries = await RunExportJob<WarpTomoTiltSeriesExportJob>(f, 7, j => j.MinRating = 3);
        AssertTiltSeriesExport(f, tiltSeries, Assert.IsType<TiltSeriesSet>(tiltSeries.PortsOut["TiltSeries"].GetResourceDescription()), "A");
        AssertTomogramsStar(f, tiltSeries, null, "A");

        // Tomograms: the job's own names for the session's, read as a tomogram set, which hold when the session's file
        // is gone (as a denoised tomogram is once another denoiser version replaces it); denoised ones only where there are some.
        var tomograms = await RunExportJob<WarpTomoTomogramsExportJob>(f, 8);
        var set = Assert.IsType<TomogramSet>(tomograms.PortsOut["Tomograms"].GetResourceDescription());
        AssertTiltSeriesExport(f, tomograms, set.TiltSeriesSet, "A", "B");
        Assert.Null(set.ToTomogramDenoisedPath);
        AssertTomogramsStar(f, tomograms, set, "A", "B");
        foreach (var s in f.Session.Series)
        {
            string own = set.ToTomogramPath(s.Name), moved = s.TomogramPath + ".moved";
            Assert.StartsWith(tomograms.DirectoryPath + Path.DirectorySeparatorChar, own);
            Assert.Null(new FileInfo(own).LinkTarget);
            byte[] tomogram = File.ReadAllBytes(s.TomogramPath);
            File.Move(s.TomogramPath, moved);
            try { Assert.Equal(tomogram, File.ReadAllBytes(own)); }
            finally { File.Move(moved, s.TomogramPath); }
        }
        Assert.Equal(WarpTomoSession.NothingToExport(new(WarpTomoExportKind.Tomograms, Denoised: true)),
            (await Assert.ThrowsAsync<InvalidOperationException>(() => RunExportJob<WarpTomoTomogramsExportJob>(f, 9, j => j.Denoised = true))).Message);

        // Subtomograms: one table of both series' particles, read where they are.
        var job = await RunExportJob<WarpTomoParticlesExportJob>(f, 10);
        var particles = Assert.IsType<ParticleSet>(job.PortsOut["Particles"].GetResourceDescription());
        Assert.Equal((ParticleType.Tomogram, (string?)null, (string?)null), (particles.DataDimensionality, particles.TomogramsStarPath, particles.OptimisationSetStarPath));
        var star = new Star(job.StarPath);
        Assert.Equal(f.Session.Series.Sum(s => s.ExportedParticles!.Value), star.RowCount);
        Assert.Equal(["A", "B"], star.GetColumn("rlnMicrographName").Select(TomoName).Distinct());
        AssertImagesAreUnder(f, OwnParticles(job), star.GetColumn("rlnImageName").Concat(star.GetColumn("rlnCtfImage")));
        Assert.Equal(counts.ParticlesOf(null), job.Manifest.ParticleCount);

        // Excluded, A is in no count and no export, rated as it is.
        f.Session.SetSeriesExcluded("A", true);
        counts = f.Session.ExportCounts;
        Assert.Equal([1, 1, 1, 0, 0, 0], Enumerable.Range(0, 6).Select(r => counts.Series(new(WarpTomoExportKind.TiltSeries, r == 0 ? null : r))));
        Assert.Equal((1, 1, Named(f, "B").ExportedParticles!.Value), (counts.Series(new(WarpTomoExportKind.Tomograms)), counts.Series(new(WarpTomoExportKind.Particles)), counts.ParticlesOf(null)));
        Assert.Equal(["B"], (await RunExportJob<WarpTomoTiltSeriesExportJob>(f, 11)).Manifest.Series);
        var withoutA = await RunExportJob<WarpTomoParticlesExportJob>(f, 12);
        Assert.Equal(["B"], withoutA.Manifest.Series);
        Assert.Equal(counts.ParticlesOf(null), withoutA.Manifest.ParticleCount);
    }
}
