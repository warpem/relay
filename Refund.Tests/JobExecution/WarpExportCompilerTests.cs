using System.Reflection;
using System.Text.Json;
using Refund.Jobs.Fs.Warp;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Utils;
using Serilog;
using Warp;
using Warp.Tools;
using static Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.JobExecution;

public sealed class WarpExportCompilerTests
{
    [Fact]
    public async Task ParticleExportUsesCapturedLimitsOriginalStackIndicesAndPhysicalSampling()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp session export " + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root, new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2, InnerDiameter = 60, ParticleBounds = new(.5, 1, 0, 10) }.In(path: root));
        string processing = Path.Combine(root, "unique_movie name.eer");
        var metadata = new Movie(processing, root, [])
        {
            CTF = new CTF { Defocus = 1.5m, DefocusDelta = .2m, DefocusAngle = 23, PhaseShift = .1m },
            CTFResolutionEstimate = 3,
            OptionsMovement = new ProcessingOptionsMovieMovement(),
            OptionsCTF = new ProcessingOptionsMovieCTF { Dimensions = new float3(1000, 1000, 1) },
            GridCTFDefocus = new CubicGrid(new int3(1), [1.5f])
        };
        metadata.SaveMeta();
        Directory.CreateDirectory(metadata.AverageDir);
        IOHelper.WriteMapFloat(metadata.AveragePath, new global::Warp.Headers.HeaderMRC { Dimensions = new int3(64, 48, 1), PixelSize = new float3(2) }, new float[64 * 48]);
        File.WriteAllBytes(processing, []);
        string stack = Path.Combine(root, "particle stack.mrcs");
        File.WriteAllBytes(stack, []);
        string picked = Path.Combine(root, "picked.star");
        File.WriteAllText(picked, "data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n12 18 0.2 4\n24 32 0.9 9\n40 50 0.8 30\n");
        // Extraction kept the one pick within the bounds, as the first image of the stack.
        File.WriteAllText(Path.ChangeExtension(stack, ".star"), "data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n24 32 0.9 9\n");
        var row = new WarpMovie
        {
            Index = 0, Id = "unique", Name = "movie name.eer", InputPath = processing, ProcessingPath = processing,
            MetadataPath = metadata.XMLPath, AveragePath = metadata.AveragePath, ParticleStarPath = picked, ParticleStackPath = stack,
            EnhancedPixelSize = 5, EnhancedPixelSizeY = 5, PixelSize = 2, Ctf = 3, Motion = 1, Astigmatism = .2, Ice = 100, Picks = 3, Particles = 1, Done = WarpStage.All,
            Completed = new(WarpTestSettings.StageKeysOf(session))
        };
        Field<List<WarpMovie>>(session, "_movies").Add(row);
        session.SetDisposition([0], WarpDisposition.Auto);
        try
        {
            string exportDirectory = Path.Combine(root, "export job");
            var export = await session.ExportAsync(true, exportDirectory, root);
            Assert.Equal(Path.Combine(exportDirectory, "particles.star"), export.StarPath);
            // Three files, whose rows refer to the session's own movie metadata, stack and link to the raw movie, relative
            // to the space (here the session's folder) so they hold when it moves.
            Assert.Equal(["movies.txt", "particles.star", "processed_items.json"], Directory.GetFileSystemEntries(exportDirectory).Select(Path.GetFileName).Order().ToArray());
            Assert.Equal(root, export.ProcessingDirectory);
            Assert.Equal(Path.Combine(exportDirectory, "movies.txt"), export.InputListPath);
            Assert.Equal([Path.Combine("input", Path.GetFileName(processing))], File.ReadAllLines(export.InputListPath));
            var table = new Star(export.StarPath, "particles");
            Assert.Equal(1, table.RowCount);
            Assert.Equal("000001@particle stack.mrcs", Assert.Single(table.GetColumn("rlnImageName")));
            // A particle names its movie in the processing folder, as Warp does: its metadata is the same name ending in .xml.
            Assert.Equal("unique_movie name.eer", Assert.Single(table.GetColumn("rlnMicrographName")));
            Assert.Equal("1", Assert.Single(table.GetColumn("rlnOpticsGroup")));
            Assert.Null(table.GetColumn("rlnImagePixelSize")); // Optics columns are in the optics table.
            var optics = new Star(export.StarPath, "optics");
            Assert.Equal(1, optics.RowCount);
            Assert.Equal(["2", "2", "256", "2", "0"], new[] { "rlnImagePixelSize", "rlnMicrographPixelSize", "rlnImageSize", "rlnImageDimensionality", "rlnCtfDataAreCtfPremultiplied" }.Select(c => Assert.Single(optics.GetColumn(c))).ToArray());
            Assert.Equal(60, double.Parse(Assert.Single(table.GetColumn("rlnCoordinateX")), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(80, double.Parse(Assert.Single(table.GetColumn("rlnCoordinateY")), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(16000, double.Parse(Assert.Single(table.GetColumn("rlnDefocusU")), System.Globalization.CultureInfo.InvariantCulture), 2);
            var (merged, isRelion3) = Star.LoadRelion3Particles(export.StarPath);
            Assert.True(isRelion3);
            Assert.Equal(2m, Assert.Single(merged.GetRelionCTF()).PixelSize);
            Assert.True(export.HasParticleData);
            Assert.Equal(1, export.ParticleCount);
            var mini = JsonSerializer.Deserialize<List<Refund.Utils.WarpTools.MiniJsonFsItem>>(File.ReadAllText(export.ProcessedItemsJson))!;
            Assert.Equal("unique_movie name.eer", Assert.Single(mini).Path);
            // The export job's card shows the captured micrograph with its particle, in the average's pixels.
            var items = JsonSerializer.Deserialize<List<WarpTools.MiniJsonFsItem>>(File.ReadAllText(export.ProcessedItemsJson))!;
            var card = WarpExportCard.Create(export, items, export.StarPath);
            var sample = Assert.Single(card.Samples);
            Assert.Equal((64, 48), (sample.Width, sample.Height));
            Assert.Equal([60f], sample.X); Assert.Equal([80f], sample.Y);
            Assert.EndsWith(".png", sample.Thumbnail);
            Assert.Equal(3, card.MedianResolution);
            // Its log says what was captured and by which limits.
            var log = WarpExportJob.Describe(export, 7, card).ToArray();
            Assert.Contains(log, line => line.StartsWith("Exported from Warp session J7") && line.Contains("1 particles from 1 accepted micrographs"));
            Assert.Contains(log, line => line.StartsWith("Accepted: movies marked Keep, or passing the filters (CTF fit 0–5 Å, CTF signal ≥ 5 σ"));
            Assert.Contains(log, line => line.StartsWith("Particles: picks with correlation 0.5–1 and local power 0–10"));
            Assert.Contains(log, line => line.Contains("ring 140 Å outer, 60 Å inner"));
            Assert.Contains(log, line => line == "Wrote particles.star (1 particles), processed_items.json and movies.txt.");
            Assert.NotNull(export.Filters);
            // New bounds outdate the extraction: no particles to export until it is redone, and earlier exports stay as they were.
            session.Apply(session.Settings with { ParticleBounds = new() });
            Assert.Equal(0, session.CountExportable(true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExportAsync(true, Path.Combine(root, "second"), root));
            Assert.Equal(1, new Star(export.StarPath, "particles").RowCount);
            // Exporting again into the same directory replaces its links and metadata copies.
            var micrographs = await session.ExportAsync(false, exportDirectory, root);
            micrographs = await session.ExportAsync(false, exportDirectory, root);
            Assert.Equal(1, new Star(micrographs.StarPath, "micrographs").RowCount);
            // Micrographs are the averages, which tools reading a micrograph STAR open.
            Assert.Equal(Path.Combine("average", "unique_movie name.mrc"), Assert.Single(new Star(micrographs.StarPath, "micrographs").GetColumn("rlnMicrographName")));
            Assert.Equal("2", Assert.Single(new Star(micrographs.StarPath, "optics").GetColumn("rlnMicrographPixelSize")));
            Assert.False(micrographs.HasParticleData);
            Assert.True(File.Exists(metadata.AveragePath));
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }
    [Fact]
    public async Task EachParticleGetsTheDefocusOfItsPlaceInTheMicrograph()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-local-defocus-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root, new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2, ParticleBounds = new(.5, 1, 0, 10) }.In(path: root));
        string processing = Path.Combine(root, "tilted.eer");
        // A 2×2 local defocus grid over a 1000 × 800 Å micrograph: the spline through two nodes per axis is bilinear.
        float[] nodes = [1.40f, 1.70f, 1.55f, 2.05f];
        var metadata = new Movie(processing, root, [])
        {
            CTF = new CTF { Defocus = 1.5m, DefocusDelta = .2m, DefocusAngle = 23, PhaseShift = 0 },
            CTFResolutionEstimate = 3,
            OptionsMovement = new ProcessingOptionsMovieMovement(),
            OptionsCTF = new ProcessingOptionsMovieCTF { Dimensions = new float3(1000, 800, 1) },
            GridCTFDefocus = new CubicGrid(new int3(2, 2, 1), nodes)
        };
        metadata.SaveMeta();
        Directory.CreateDirectory(metadata.AverageDir);
        IOHelper.WriteMapFloat(metadata.AveragePath, new global::Warp.Headers.HeaderMRC { Dimensions = new int3(200, 200, 1), PixelSize = new float3(5, 4, 1) }, new float[200 * 200]);
        File.WriteAllBytes(processing, []);
        string stack = Path.Combine(root, "stack.mrcs");
        File.WriteAllBytes(stack, []);
        string picks = "data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n20 30 0.9 5\n170 150 0.8 6\n";
        string picked = Path.Combine(root, "picked.star");
        File.WriteAllText(picked, picks);
        File.WriteAllText(Path.ChangeExtension(stack, ".star"), picks);
        var row = new WarpMovie
        {
            Index = 0, Id = "tilted", Name = "tilted.eer", InputPath = processing, ProcessingPath = processing,
            MetadataPath = metadata.XMLPath, AveragePath = metadata.AveragePath, ParticleStarPath = picked, ParticleStackPath = stack,
            EnhancedPixelSize = 5, EnhancedPixelSizeY = 4, PixelSize = 2, Ctf = 3, Motion = 1, Astigmatism = .2, Ice = 100, Picks = 2, Particles = 2, Done = WarpStage.All,
            Completed = new(WarpTestSettings.StageKeysOf(session))
        };
        Field<List<WarpMovie>>(session, "_movies").Add(row);
        session.SetDisposition([0], WarpDisposition.Auto);
        try
        {
            var export = await session.ExportAsync(true, Path.Combine(root, "export"), root);
            var table = new Star(export.StarPath, "particles");
            Assert.Equal(2, table.RowCount);
            static double Bilinear(float[] v, double u, double w) => v[0] * (1 - u) * (1 - w) + v[1] * u * (1 - w) + v[2] * (1 - u) * w + v[3] * u * w;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var (r, x, y) in new[] { (0, 20 * 5.0, 30 * 4.0), (1, 170 * 5.0, 150 * 4.0) })
            {
                double local = Bilinear(nodes, x / 1000, y / 800);
                Assert.Equal((local + .1) * 1e4, double.Parse(table.GetRowValue(r, "rlnDefocusU"), culture), 0);
                Assert.Equal((local - .1) * 1e4, double.Parse(table.GetRowValue(r, "rlnDefocusV"), culture), 0);
                Assert.Equal(x / 2, double.Parse(table.GetRowValue(r, "rlnCoordinateX"), culture), 3);
                Assert.Equal(y / 2, double.Parse(table.GetRowValue(r, "rlnCoordinateY"), culture), 3);
            }
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ExportsPutMicrographsInOpticsGroupsByEpuBeamShift()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-epu-export-" + Guid.NewGuid());
        string data = Path.Combine(root, "epu", "Images-Disc1", "GridSquare_1", "Data");
        Directory.CreateDirectory(data);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root, new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2 }.In(path: data));
        // Two shots of one hole, one of another hole, and one movie whose EPU XML is missing.
        (double X, double Y)?[] shifts = [(0, 0), (.1, 0), (.02, 0), null];
        var xmls = AddEpuMovies(session, root, data, shifts.Length);
        for (int i = 0; i < shifts.Length; i++) if (shifts[i] is { } shift) WriteXml(xmls[i], shift);
        session.SetDisposition([0, 1, 2, 3], WarpDisposition.Keep);
        try
        {
            var export = await session.ExportAsync(false, Path.Combine(root, "export"), root);
            var optics = new Star(export.StarPath, "optics");
            Assert.Equal(["1", "2", "3"], optics.GetColumn("rlnOpticsGroup"));
            Assert.Equal(["beamShift1", "beamShift2", "noEpuMetadata"], optics.GetColumn("rlnOpticsGroupName"));
            Assert.Equal(["1", "2", "1", "3"], new Star(export.StarPath, "micrographs").GetColumn("rlnOpticsGroup"));
            Assert.Equal(new WarpOpticsGroups(true, 3, 1), export.OpticsGroups);
            // Beam shifts read once are kept with the movies.
            Assert.Equal(.1, session.Movies[1].BeamShift!.X); Assert.Null(session.Movies[3].BeamShift);
            Assert.Contains(WarpExportJob.Describe(export, 1, new(4, 0, null, null, null, null, [])),
                line => line == "Optics groups: 3 by EPU beam shift, each within 0.05 of its group's mean; noEpuMetadata holds the 1 micrographs without EPU metadata.");

            // An export of part of the session numbers its groups 1..n but names them as the whole session does.
            session.SetDisposition([0, 2], WarpDisposition.Exclude);
            var part = await session.ExportAsync(false, Path.Combine(root, "part"), root);
            Assert.Equal(["beamShift2", "noEpuMetadata"], new Star(part.StarPath, "optics").GetColumn("rlnOpticsGroupName"));
            Assert.Equal(["1", "2"], new Star(part.StarPath, "micrographs").GetColumn("rlnOpticsGroup"));

            // Changing only the grouping keeps every result; with grouping off there is one group.
            Assert.Empty(WarpTestSettings.ImpactOf(session, session.Settings with { EpuOpticsGroups = false }).Redo);
            session.Apply(session.Settings with { EpuOpticsGroups = false });
            var single = await session.ExportAsync(false, Path.Combine(root, "single"), root);
            Assert.Equal(["opticsGroup1"], new Star(single.StarPath, "optics").GetColumn("rlnOpticsGroupName"));
            Assert.Equal(new WarpOpticsGroups(false, 1, 0), single.OpticsGroups);
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EachFolderHasOpticsGroupsOfItsOwn()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-epu-folders-" + Guid.NewGuid());
        string[] data = [Path.Combine(root, "epu1", "Images-Disc1", "GridSquare_1", "Data"), Path.Combine(root, "epu2", "Images-Disc1", "GridSquare_1", "Data")];
        foreach (string d in data) Directory.CreateDirectory(d);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var settings = new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2 }.In(path: data[0]);
        var session = Session(manager, root, settings with { Folders = [settings.Folders[0], settings.Folders[0] with { Number = 2, Path = data[1] }] });
        // Both folders have the same two beam shifts; folder 2's second movie has no EPU XML.
        (int Folder, (double X, double Y)? Shift)[] movies = [(1, (0, 0)), (1, (.1, 0)), (2, (0, 0)), (2, null)];
        for (int i = 0; i < movies.Length; i++)
        {
            var (folder, shift) = movies[i];
            string stem = $"FoilHole_{folder}_Data_2_{i}_20250101_12000{i}";
            var row = AddMovie(session, root, i, Path.Combine(data[folder - 1], stem + "_EER.eer"));
            row.Folder = folder; row.Completed = new(WarpTestSettings.StageKeysOf(session, row.Name, folder));
            if (shift is { } s) WriteXml(Path.Combine(data[folder - 1], stem + ".xml"), s);
        }
        session.SetDisposition([0, 1, 2, 3], WarpDisposition.Keep);
        try
        {
            var export = await session.ExportAsync(false, Path.Combine(root, "export"), root);
            Assert.Equal(["folder1_beamShift1", "folder1_beamShift2", "folder2_beamShift1", "folder2_noEpuMetadata"], new Star(export.StarPath, "optics").GetColumn("rlnOpticsGroupName"));
            Assert.Equal(["1", "2", "3", "4"], new Star(export.StarPath, "micrographs").GetColumn("rlnOpticsGroup"));

            // An export of one folder names its groups as the whole session does.
            session.SetDisposition([0, 1], WarpDisposition.Exclude);
            var part = await session.ExportAsync(false, Path.Combine(root, "part"), root);
            Assert.Equal(["folder2_beamShift1", "folder2_noEpuMetadata"], GroupNames(part.StarPath));

            // Without EPU grouping, one group per folder.
            session.SetDisposition([0, 1], WarpDisposition.Keep);
            session.Apply(session.Settings with { EpuOpticsGroups = false });
            var single = await session.ExportAsync(false, Path.Combine(root, "single"), root);
            Assert.Equal(["folder1", "folder1", "folder2", "folder2"], GroupNames(single.StarPath));
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OpticsGroupsGivenOutStayWhenAnEarlierMoviesBeamShiftIsReadOnlyLater()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-epu-late-" + Guid.NewGuid());
        string data = Path.Combine(root, "epu", "Images-Disc1", "GridSquare_1", "Data");
        Directory.CreateDirectory(data);
        (double X, double Y)[] shifts = [(.2, 0), (0, 0), (.1, 0), (.02, 0)];
        string[] late = ["beamShift3", "beamShift1", "beamShift2", "beamShift1"];
        try
        {
            using (var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger))
            {
                var session = Session(manager, root, new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2 }.In(path: data));
                var xmls = AddEpuMovies(session, root, data, shifts.Length);
                session.SetDisposition([0, 1, 2, 3], WarpDisposition.Keep);
                // The first movie's EPU XML is not there yet (still being copied, say).
                for (int i = 1; i < shifts.Length; i++) WriteXml(xmls[i], shifts[i]);
                var first = await session.ExportAsync(false, Path.Combine(root, "first"), root);
                Assert.Equal(["noEpuMetadata", "beamShift1", "beamShift2", "beamShift1"], GroupNames(first.StarPath));
                // Once its shift is read, the movie gets a group of its own here; the groups given out before stay as they were.
                WriteXml(xmls[0], shifts[0]);
                Assert.Equal(late, GroupNames((await session.ExportAsync(false, Path.Combine(root, "second"), root)).StarPath));
            }
            // Restored from its checkpoint, the session still knows which shifts were read late: taken in acquisition
            // order instead, the first movie would start the first group and renumber the others.
            using (var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger))
            {
                var restored = manager.GetOrCreate(new LiveSessionIdentity(1, 1, 1, root, Path.Combine(root, "tasks")));
                Assert.Equal(late, GroupNames((await restored.ExportAsync(false, Path.Combine(root, "third"), root)).StarPath));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MicrographExportsCountParticlesOnlyWhereExtractionIsCurrent()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-counts-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            // Current extraction; extraction outdated (new score bounds, say); picking and extraction not run yet (waiting
            // for the first denoiser, say).
            AddMovie(session, root, 0, particles: 4);
            AddMovie(session, root, 1, particles: 7).Completed["extract"] = 1;
            var waiting = AddMovie(session, root, 2);
            waiting.Completed.Remove("pick"); waiting.Completed.Remove("extract");
            session.SetDisposition([0, 1, 2], WarpDisposition.Keep);
            var export = await session.ExportAsync(false, Path.Combine(root, "export"), root);
            Assert.Equal(3, export.MovieCount);
            var items = JsonSerializer.Deserialize<List<WarpTools.MiniJsonFsItem>>(File.ReadAllText(export.ProcessedItemsJson))!;
            Assert.Equal(new int?[] { 4, null, null }, items.Select(i => i.ParticleCount));
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExportsFailOnMetadataWarpCannotReadRatherThanWriteItsDefaultCtf()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-unreadable-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            var row = AddMovie(session, root, 0);
            session.SetDisposition([0], WarpDisposition.Keep);
            string complete = File.ReadAllText(row.MetadataPath), directory = Path.Combine(root, "export");
            // A worker killed while rewriting the XML leaves it half written, which Warp reads as an empty movie: no motion
            // or CTF fit, and a default CTF of 1 µm.
            File.WriteAllText(row.MetadataPath, complete[..(complete.Length / 2)]);
            var error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(false, directory, root));
            Assert.Equal([row.Name], error.Unreadable);
            // Nor is metadata taken that a later stage saved from such a read: its CTF is fitted again, its motion is gone.
            new Movie(row.ProcessingPath, root, []) { CTF = new CTF { Defocus = 1.5m }, CTFResolutionEstimate = 3, OptionsCTF = new ProcessingOptionsMovieCTF { Dimensions = new float3(1000, 1000, 1) } }.SaveMeta();
            error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(false, directory, root));
            Assert.Equal([row.Name], error.Unreadable);
            File.WriteAllText(row.MetadataPath, complete);
            var export = await session.ExportAsync(false, directory, root);
            Assert.Equal(15000, double.Parse(Assert.Single(new Star(export.StarPath, "micrographs").GetColumn("rlnDefocusU")), System.Globalization.CultureInfo.InvariantCulture), 2);
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AMovieWithoutAResolutionEstimateIsExportedAsUnknownNotAsAPerfectFit()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-resolution-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            // Warp estimates 0 when its fit is good over no full CTF oscillation: spectra without Thon rings.
            var unknown = AddMovie(session, root, 0, resolution: 0, particles: 1);
            AddMovie(session, root, 1, resolution: 3.2m, particles: 1);
            // Read as CTF estimation's result: no estimate, not a perfect fit, so it fails the default 0–5 Å filter.
            ReadResult(session, unknown, "ctf");
            Assert.True(double.IsNaN(unknown.Ctf));
            Assert.False(session.PassesFilters(unknown));
            session.SetDisposition([0, 1], WarpDisposition.Keep);
            var micrographs = await session.ExportAsync(false, Path.Combine(root, "micrographs"), root);
            Assert.Equal(["999", "3.2"], new Star(micrographs.StarPath, "micrographs").GetColumn("rlnCtfMaxResolution"));
            var particles = await session.ExportAsync(true, Path.Combine(root, "particles"), root);
            Assert.Equal(["999", "3.2"], new Star(particles.StarPath, "particles").GetColumn("rlnCtfMaxResolution"));
            var items = JsonSerializer.Deserialize<List<WarpTools.MiniJsonFsItem>>(File.ReadAllText(micrographs.ProcessedItemsJson))!;
            Assert.Equal(new double?[] { null, 3.2 }, items.Select(i => i.Resolution));
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AFailedExportNamesEveryMovieWhoseResultsAreGoneAndWritesNothing()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-gone-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            var rows = Enumerable.Range(0, 12).Select(i => AddMovie(session, root, i, particles: 2)).ToArray();
            session.SetDisposition(Enumerable.Range(0, 12), WarpDisposition.Keep);
            foreach (var row in rows[1..]) File.Delete(row.AveragePath);
            File.Delete(rows[0].ParticleStackPath);
            string directory = Path.Combine(root, "export");
            // Micrographs need each movie's metadata and average; particles also its extracted particles.
            var error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(false, directory, root));
            Assert.Equal(rows[1..].Select(r => r.Name), error.Gone);
            // The message, shown on the job, names the first ten; the error log (the exception's ToString) every one.
            Assert.Contains("11 movies", error.Message); Assert.Contains("and 1 more", error.Message); Assert.DoesNotContain(rows[11].Name, error.Message);
            Assert.All(rows[1..], row => Assert.Contains(row.Name, error.ToString()));
            error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(true, directory, root));
            Assert.Equal(rows.Select(r => r.Name), error.Gone);
            Assert.False(Directory.Exists(directory));
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MetadataBeingRewrittenIsExportedOnceItIsWhole()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-rewritten-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            var row = AddMovie(session, root, 0);
            session.SetDisposition([0], WarpDisposition.Keep);
            string complete = File.ReadAllText(row.MetadataPath);
            // A worker is part way through saving it when the export reads it.
            File.WriteAllText(row.MetadataPath, complete[..(complete.Length / 2)]);
            var saved = Task.Run(async () => { await Task.Delay(150); File.WriteAllText(row.MetadataPath, complete); });
            var export = await session.ExportAsync(false, Path.Combine(root, "export"), root);
            await saved;
            Assert.Equal(15000, double.Parse(Assert.Single(new Star(export.StarPath, "micrographs").GetColumn("rlnDefocusU")), System.Globalization.CultureInfo.InvariantCulture), 2);
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OneExportNamesEveryMovieWhoseMetadataCannotBeReadAndWaitsForThemOnce()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-unreadable-many-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            // A lost node leaves the XMLs it was saving truncated; the movie between them is whole.
            var rows = Enumerable.Range(0, 5).Select(i => AddMovie(session, root, i)).ToArray();
            session.SetDisposition([0, 1, 2, 3, 4], WarpDisposition.Keep);
            var truncated = rows.Where(r => r.Index != 2).ToArray();
            foreach (var row in truncated) { string xml = File.ReadAllText(row.MetadataPath); File.WriteAllText(row.MetadataPath, xml[..(xml.Length / 2)]); }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(false, Path.Combine(root, "export"), root));
            Assert.Equal(truncated.Select(r => r.Name), error.Unreadable);
            Assert.Empty(error.Gone);
            Assert.All(truncated, row => Assert.Contains(row.Name, error.Message));
            // The wait for a worker to finish saving (1.5 s) is spent once, not once per movie.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4.5), $"{watch.Elapsed} for {truncated.Length} unreadable movies");
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ResultsGoneWhileTheExportRunsAreNamedAsGone()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-gone-late-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            var rows = Enumerable.Range(0, 3).Select(i => AddMovie(session, root, i, particles: 2)).ToArray();
            session.SetDisposition([0, 1, 2], WarpDisposition.Keep);
            // The first movie's metadata is being saved, which holds the export while the other two movies' metadata and
            // extracted list are deleted (a purge, say): they were there when the export looked for them first.
            string xml = File.ReadAllText(rows[0].MetadataPath);
            File.WriteAllText(rows[0].MetadataPath, xml[..(xml.Length / 2)]);
            var purge = Task.Run(async () => { await Task.Delay(500); File.Delete(rows[1].MetadataPath); File.Delete(rows[2].ExtractedStarPath); });
            var error = await Assert.ThrowsAsync<WarpExportMoviesException>(() => session.ExportAsync(true, Path.Combine(root, "export"), root));
            await purge;
            Assert.Equal([rows[1].Name, rows[2].Name], error.Gone);
            Assert.DoesNotContain(rows[1].Name, error.Unreadable);
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public void LaterStagesFailOnMetadataThatLostItsMotionOrCtfFit()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-stage-metadata-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var manager = new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(Log.Logger);
        var session = Session(manager, root);
        try
        {
            var row = AddMovie(session, root, 0, particles: 2);
            ReadResult(session, row, "extract");
            Assert.Equal(2, row.Particles);
            // Saved again by extraction from a half-written XML read as an empty movie: the CTF is there, the motion not.
            File.Delete(row.MetadataPath);
            new Movie(row.ProcessingPath, root, []) { CTF = new CTF { Defocus = 1.5m }, CTFResolutionEstimate = 3, OptionsCTF = new ProcessingOptionsMovieCTF { Dimensions = new float3(1000, 1000, 1) } }.SaveMeta();
            var error = Assert.Throws<TargetInvocationException>(() => ReadResult(session, row, "extract"));
            Assert.IsType<InvalidDataException>(error.InnerException);
        }
        finally { manager.Dispose(); Directory.Delete(root, true); }
    }

    private static void ReadResult(WarpSession session, WarpMovie row, string stage) =>
        typeof(WarpSession).GetMethod("ReadResult", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(session, [row, stage]);

    [Fact]
    public void TheParticleCardKeepsOnlyItsSampleMicrographsPositionsFromTheStar()
    {
        string root = Path.Combine(Path.GetTempPath(), "warp-export-card-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            // The first micrograph has nearly all particles, the second none; the samples, a third and two thirds into
            // those with particles, are the last two.
            string[] names = ["m0.eer", "m1.eer", "m2 c.eer", "m3.eer"];
            foreach (string name in names)
            {
                string average = Path.Combine(root, Movie.ToAveragePath(name));
                Directory.CreateDirectory(Path.GetDirectoryName(average)!);
                IOHelper.WriteMapFloat(average, new global::Warp.Headers.HeaderMRC { Dimensions = new int3(8, 6, 1), PixelSize = new float3(2) }, new float[48]);
            }
            var items = new List<WarpTools.MiniJsonFsItem> { new() { Path = names[0], ParticleCount = 1 }, new() { Path = names[1], ParticleCount = 0 },
                new() { Path = names[2], ParticleCount = 2 }, new() { Path = names[3], ParticleCount = 2 } };
            string Row(double x, double y, int index, string name) => string.Join(" ", x.ToString(System.Globalization.CultureInfo.InvariantCulture), y.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Star.QuoteValue($"{index:D6}@particles/{Path.GetFileNameWithoutExtension(name)}_warp.mrcs"), Star.QuoteValue("processing/" + name), "1") + "\n";
            (WarpExportCard Card, long Allocated) Card(int many)
            {
                string star = Path.Combine(root, $"particles {many}.star");
                using (var writer = new StreamWriter(star))
                {
                    writer.Write("data_optics\n\nloop_\n_rlnOpticsGroup #1\n_rlnOpticsGroupName #2\n1 opticsGroup1\n\n" +
                        "data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnImageName #3\n_rlnMicrographName #4\n_rlnOpticsGroup #5\n");
                    for (int i = 0; i < many; i++) writer.Write(Row(i % 8, i % 6, i + 1, names[0]));
                    writer.Write(Row(1, 2, 1, names[2]) + Row(3, 4, 2, names[2]) + Row(5, 6, 1, names[3]) + Row(7, 5.5, 2, names[3]));
                }
                var manifest = new WarpExportManifest(star, true, 4, many + 4, new(), root, DateTime.UtcNow, Path.Combine(root, "processed_items.json"), true, root,
                    Path.Combine(root, "input"), new(), Path.Combine(root, "movies.txt"), new(false, 1, 0), "*.eer", "", false);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var card = WarpExportCard.Create(manifest, items, star);
                return (card, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            var small = Card(1_000);
            var large = Card(200_000);
            foreach (var card in new[] { small.Card, large.Card })
            {
                Assert.Equal(2, card.Samples.Length);
                Assert.EndsWith("m2 c.png", card.Samples[0].Thumbnail);
                Assert.Equal([1f, 3f], card.Samples[0].X); Assert.Equal([2f, 4f], card.Samples[0].Y);
                Assert.EndsWith("m3.png", card.Samples[1].Thumbnail);
                Assert.Equal([5f, 7f], card.Samples[1].X); Assert.Equal([6f, 5.5f], card.Samples[1].Y);
            }
            // The other micrographs' rows are read and dropped: 199,000 more of them cost next to nothing.
            Assert.True(large.Allocated - small.Allocated < 1 << 20, $"{large.Allocated - small.Allocated:N0} bytes more for 199,000 more rows");
        }
        finally { Directory.Delete(root, true); }
    }

    private static WarpSession Session(LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> manager, string root, WarpSettings? settings = null)
    {
        var session = manager.GetOrCreate(new LiveSessionIdentity(1, 1, 1, root, Path.Combine(root, "tasks")));
        session.Apply(settings ?? new WarpSettings { OutputPath = root, Pixel = 1, TargetPixelSize = 2 }.In(path: root));
        return session;
    }

    /// <summary>
    /// A movie whose every stage is current, with what workers leave: metadata with motion and CTF fits (defocus 1.5 µm),
    /// an average, and with <paramref name="particles"/> its extracted list and stack.
    /// </summary>
    private static WarpMovie AddMovie(WarpSession session, string root, int index, string? input = null, decimal resolution = 3, int particles = 0)
    {
        input ??= Path.Combine(root, $"movie{index}.eer");
        File.WriteAllBytes(input, []);
        string name = Path.GetFileName(input), processing = Path.Combine(root, "processing", $"{index}_{name}");
        var metadata = new Movie(processing, root, [])
        {
            CTF = new CTF { Defocus = 1.5m }, CTFResolutionEstimate = resolution, OptionsMovement = new ProcessingOptionsMovieMovement(),
            OptionsCTF = new ProcessingOptionsMovieCTF { Dimensions = new float3(1000, 1000, 1) }
        };
        metadata.SaveMeta();
        Directory.CreateDirectory(metadata.AverageDir);
        IOHelper.WriteMapFloat(metadata.AveragePath, new global::Warp.Headers.HeaderMRC { Dimensions = new int3(8, 8, 1), PixelSize = new float3(2) }, new float[64]);
        string stack = Path.Combine(root, "processing", "particles", metadata.RootName + "_warp.mrcs");
        if (particles > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stack)!);
            File.WriteAllBytes(stack, []);
            File.WriteAllText(Path.ChangeExtension(stack, ".star"), "data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n" +
                string.Concat(Enumerable.Range(0, particles).Select(i => $"{10 + i} 20 0.5 1\n")));
        }
        var row = new WarpMovie
        {
            Index = index, Id = $"m{index}", Name = name, InputPath = input, ProcessingPath = processing, MetadataPath = metadata.XMLPath, AveragePath = metadata.AveragePath,
            ParticleStackPath = stack, EnhancedPixelSize = 2, EnhancedPixelSizeY = 2, PixelSize = 2, Ctf = (double)resolution, Motion = 1, Particles = particles, Done = WarpStage.All,
            Completed = new(WarpTestSettings.StageKeysOf(session))
        };
        Field<List<WarpMovie>>(session, "_movies").Add(row);
        return row;
    }

    /// <summary>Movies named as EPU names them, in <paramref name="data"/>; returns where each one's EPU XML goes.</summary>
    private static string[] AddEpuMovies(WarpSession session, string root, string data, int count) => Enumerable.Range(0, count).Select(i =>
    {
        string stem = $"FoilHole_1_Data_2_{i}_20250101_12000{i}";
        AddMovie(session, root, i, Path.Combine(data, stem + "_EER.eer"));
        return Path.Combine(data, stem + ".xml");
    }).ToArray();
    private static void WriteXml(string path, (double X, double Y) shift) => File.WriteAllText(path, Refund.Tests.Warp.WarpEpuTests.Xml(shift.X, shift.Y));

    /// <summary>Each micrograph's optics group, by name.</summary>
    private static string[] GroupNames(string starPath)
    {
        var optics = new Star(starPath, "optics");
        var names = optics.GetColumn("rlnOpticsGroup").Zip(optics.GetColumn("rlnOpticsGroupName")).ToDictionary(p => p.First, p => p.Second);
        return new Star(starPath, "micrographs").GetColumn("rlnOpticsGroup").Select(n => names[n]).ToArray();
    }

}
