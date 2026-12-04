using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;

namespace Refund.Tests.WarpTomo;

/// <summary>A series' .tomostar and metadata as the session writes them, read back with Warp's own readers.</summary>
public sealed class SeriesImportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "relay_warptomo_import_" + Guid.NewGuid().ToString("N"));
    string Session => Path.Combine(_root, "session");
    string Tomostar => Path.Combine(Session, "tomostar", "L03_Pos12.tomostar");
    string Metadata => Path.Combine(Session, "tiltseries", "L03_Pos12.tomostar");
    const string DataDirectory = "session/tomostar";
    static readonly DateTime T0 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    /// <summary>The mdoc's tilts, acquired dose-symmetrically from 0° in steps of 3°, 30 s apart; frames named .tif in the mdoc.</summary>
    static readonly float[] Acquired = [0, 3, -3, 6, -6, 9, -9, 12, -12, 15, -15, 18, -18, 21, -21];
    static IReadOnlyList<WarpTomoSeriesTilt> Tilts() => Acquired.Select((a, i) => new WarpTomoSeriesTilt
    {
        ZValue = i, MovieName = Name(a) + ".tif", AngleDegrees = a, AxisAngleDegrees = 85.3f, AcquiredAt = T0.AddSeconds(30 * i), FirstSeenAt = T0.AddSeconds(30 * i)
    }).ToArray();
    static string Name(float angle) => $"L03_Pos12_{Array.IndexOf(Acquired, angle):D3}_{angle.ToString("0.0", CultureInfo.InvariantCulture)}";
    static WarpTomoTiltIdentity Id(float angle) => WarpTomoTiltIdentity.Of(Name(angle) + ".tif", angle);

    /// <summary>
    /// A processed session tilt for each angle, named by a 64-digit id as the session's files are, with its raw movie an
    /// .eer; its average is uniform at 1000 × cos(angle), or as <paramref name="intensity"/> says.
    /// </summary>
    Dictionary<WarpTomoTiltIdentity, SeriesImport.TiltSource> Sources(IEnumerable<float> angles, Func<float, float> intensity = null, Func<float, double> motion = null, Func<float, double> ctf = null)
    {
        var sources = new Dictionary<WarpTomoTiltIdentity, SeriesImport.TiltSource>();
        foreach (float a in angles)
        {
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Name(a)))).ToLowerInvariant();
            string processing = Path.Combine(Session, "frameseries", $"{id}_{Name(a)}.eer"), average = Path.Combine(Session, "frameseries", "average", $"{id}_{Name(a)}.mrc");
            Directory.CreateDirectory(Path.GetDirectoryName(average)!);
            float value = intensity?.Invoke(a) ?? 1000 * MathF.Cos(a * MathF.PI / 180);
            using (var image = new Image(new[] { Enumerable.Repeat(value, 32 * 32).ToArray() }, new int3(32, 32, 1))) image.WriteMRC(average, 2, true);
            sources[Id(a)] = new(id, processing, average, motion?.Invoke(a) ?? 1, ctf?.Invoke(a) ?? 6);
        }
        return sources;
    }

    static SeriesImport.Request Request(Dictionary<WarpTomoTiltIdentity, SeriesImport.TiltSource> sources, WarpTomoImport import,
        Dictionary<WarpTomoTiltIdentity, WarpTomoTiltExclusion> dropped = null, IEnumerable<WarpTomoTiltIdentity> deselected = null, decimal? trim = null) =>
        new("L03_Pos12", Tilts(), sources, dropped ?? [], (deselected ?? []).ToHashSet(), trim, import, 2.5m);
    static readonly WarpTomoImport Dimensions = new() { TomogramXAngstrom = 4000, TomogramYAngstrom = 5000, TomogramZAngstrom = 1500, MinUsableTilts = 1 };

    // Every exclusion keeps its reason; WarpLib's selection comes first, the session's filters after it.
    [Fact]
    public void EveryTiltLeftOutKeepsItsReason()
    {
        var import = Dimensions with { MaxTiltDegrees = 13, MinIntensityPercent = 30, MaxTiltMotionAngstrom = 2, WorstTiltCtfAngstrom = 8, MinUsableTilts = 4, TiltOffsetDegrees = .5m };
        // -12° is too dark, so the walk outward stops there; 9° moves too much, -9° has no motion measured; 3° fits badly.
        var sources = Sources(Acquired.Where(a => a is not (21 or -21)), intensity: a => a == -12 ? 100 : 1000 * MathF.Cos(a * MathF.PI / 180),
            motion: a => a == 9 ? 5 : a == -9 ? double.NaN : 1, ctf: a => a == 3 ? 12 : 6);
        var dropped = new Dictionary<WarpTomoTiltIdentity, WarpTomoTiltExclusion> { [Id(21)] = WarpTomoTiltExclusion.MovieMissing, [Id(-21)] = WarpTomoTiltExclusion.MovieFailed };
        var tilts = SeriesImport.Run(Request(sources, import, dropped, [Id(6)], trim: 16), Tomostar, Metadata, DataDirectory);

        var reasons = tilts.ToDictionary(t => t.Identity.AngleHundredths / 100f, t => t.Excluded);
        Assert.Equal(new Dictionary<float, WarpTomoTiltExclusion?>
        {
            [-21] = WarpTomoTiltExclusion.MovieFailed, [-18] = WarpTomoTiltExclusion.Trimmed, [-15] = WarpTomoTiltExclusion.MaxTilt, [-12] = WarpTomoTiltExclusion.Intensity,
            [-9] = WarpTomoTiltExclusion.Motion, [-6] = null, [-3] = null, [0] = null, [3] = WarpTomoTiltExclusion.CtfFit, [6] = WarpTomoTiltExclusion.Deselected,
            [9] = WarpTomoTiltExclusion.Motion, [12] = null, [15] = WarpTomoTiltExclusion.MaxTilt, [18] = WarpTomoTiltExclusion.Trimmed, [21] = WarpTomoTiltExclusion.MovieMissing
        }, reasons);
        Assert.Equal(Acquired.Order(), tilts.Select(t => t.Identity.AngleHundredths / 100f));
        Assert.Equal("", tilts.Single(t => t.Identity == Id(21)).TiltId);
        Assert.All(tilts.Where(t => t.Excluded != null), t => Assert.True(float.IsNaN(t.AngleDegrees) && float.IsNaN(t.DoseElectronsPerA2)));

        // The .tomostar lists the used tilts by angle, the offset subtracted and the angles inverted; each tilt's dose is
        // the exposure of every tilt acquired before it.
        var table = new Star(Tomostar);
        var angles = table.GetColumn("wrpAngleTilt").Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        var doses = table.GetColumn("wrpDose").Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal([6.5f, 3.5f, .5f, -11.5f], angles);
        Assert.Equal([4 * 2.5f, 2 * 2.5f, 0, 7 * 2.5f], doses);
        Assert.Equal(tilts.Where(t => t.Excluded == null).Select(t => (t.AngleDegrees, t.DoseElectronsPerA2)), angles.Zip(doses));
        Assert.All(table.GetColumn("wrpAxisAngle"), v => Assert.Equal(85.3f, float.Parse(v, CultureInfo.InvariantCulture), 3));
        Assert.Equal(1000f, tilts.Single(t => t.Identity == Id(0)).AverageIntensity);

        // The metadata reads the same tilts, names each one's session movie through the .tomostar's folder relative to
        // the space, and has the tomogram's size.
        var series = new TiltSeries(Metadata);
        Assert.Equal(angles, series.Angles); Assert.Equal(doses, series.Dose); Assert.All(series.UseTilt, Assert.True);
        Assert.Equal(DataDirectory, series.DataDirectoryName);
        Assert.Equal(new[] { -6f, -3, 0, 12 }.Select(a => sources[Id(a)].ProcessingPath),
            series.TiltMoviePaths.Select(p => Path.GetFullPath(Path.Combine(_root, series.DataDirectoryName, p))));
        Assert.Matches("^\\.\\./frameseries/[0-9a-f]{64}_L03_Pos12_004_-6\\.0\\.eer$", series.TiltMoviePaths[0]);
        Assert.Equal(new float3(4000, 5000, 1500), series.VolumeDimensionsPhysical);
    }

    // A tilt whose movie failed or is missing was still acquired: the tilts after it carry its exposure.
    [Fact]
    public void DroppedTiltsCountForTheDoseOfLaterTilts()
    {
        var dropped = new Dictionary<WarpTomoTiltIdentity, WarpTomoTiltExclusion> { [Id(3)] = WarpTomoTiltExclusion.MovieFailed, [Id(-3)] = WarpTomoTiltExclusion.MovieMissing };
        var sources = Sources(Acquired.Where(a => a != -3));
        // The failed tilt's average is gone: an unavailable tilt is never read.
        File.Delete(sources[Id(3)].AveragePath);
        var tilts = SeriesImport.Run(Request(sources, Dimensions, dropped), Tomostar, Metadata, DataDirectory);
        Assert.Equal((WarpTomoTiltExclusion?)WarpTomoTiltExclusion.MovieFailed, tilts.Single(t => t.Identity == Id(3)).Excluded);
        Assert.Equal(sources[Id(3)].TiltId, tilts.Single(t => t.Identity == Id(3)).TiltId);
        Assert.Equal((WarpTomoTiltExclusion?)WarpTomoTiltExclusion.MovieMissing, tilts.Single(t => t.Identity == Id(-3)).Excluded);
        Assert.All(tilts.Where(t => t.Excluded == null), t => Assert.Equal(Array.IndexOf(Acquired, (float)t.Identity.AngleDegrees) * 2.5f, t.DoseElectronsPerA2));
        Assert.Equal(6 * 2.5f, tilts.Single(t => t.Identity == Id(-9)).DoseElectronsPerA2);
        Assert.Equal(13, new TiltSeries(Metadata).NTilts);
    }

    // Doses follow the acquisition order: a tilt without a time stamp fails the import.
    [Fact]
    public void ATiltWithoutATimeStampFailsTheImport()
    {
        var request = Request(Sources(Acquired), Dimensions);
        var tilts = request.Tilts.Select((t, i) => i == 4 ? t with { AcquiredAt = default } : t).ToArray();
        var ex = Assert.Throws<InvalidDataException>(() => SeriesImport.Run(request with { Tilts = tilts }, Tomostar, Metadata, DataDirectory));
        Assert.Contains(tilts[4].MovieName, ex.Message);
        Assert.False(File.Exists(Tomostar));
    }

    [Fact]
    public void TooFewUsableTiltsWriteNothing()
    {
        // Only the five tilts within ±6° move little enough.
        var import = Dimensions with { MaxTiltMotionAngstrom = 2, MinUsableTilts = 6 };
        var ex = Assert.Throws<InvalidDataException>(() => SeriesImport.Run(Request(Sources(Acquired, motion: a => Math.Abs(a) > 6 ? 3 : 1), import), Tomostar, Metadata, DataDirectory));
        Assert.Equal("5 usable tilts remain; at least 6 are needed.", ex.Message);
        Assert.False(File.Exists(Tomostar)); Assert.False(File.Exists(Path.ChangeExtension(Metadata, ".xml")));
        // With every tilt moving little, it imports.
        var sources = Sources(Acquired);
        Assert.Equal(15, SeriesImport.Run(Request(sources, import), Tomostar, Metadata, DataDirectory).Count(t => t.Excluded == null));
    }

    // An import over an earlier one starts the metadata anew from the new .tomostar.
    [Fact]
    public void AnotherImportReplacesTheMetadata()
    {
        var sources = Sources(Acquired);
        SeriesImport.Run(Request(sources, Dimensions), Tomostar, Metadata, DataDirectory);
        Assert.Equal(15, new TiltSeries(Metadata).NTilts);
        SeriesImport.Run(Request(sources, Dimensions, deselected: [Id(21), Id(-21)]), Tomostar, Metadata, DataDirectory);
        var series = new TiltSeries(Metadata);
        Assert.Equal(13, series.NTilts);
        Assert.DoesNotContain(series.TiltMoviePaths, p => p.Contains("_21.0") || p.Contains("_-21.0"));
        Assert.False(File.Exists(Tomostar + ".writing"));
    }

    // Without inversion the angles are the mdoc's; automatic zeroing takes the brightest low tilt as 0°.
    [Fact]
    public void ZeroingAndInversionFollowTheSettings()
    {
        var sources = Sources(Acquired, intensity: a => a == 3 ? 2000 : 1000);
        var tilts = SeriesImport.Run(Request(sources, Dimensions with { InvertTiltAngles = false, TiltZeroing = WarpTomoTiltZeroing.Automatic, TiltOffsetDegrees = 7 }), Tomostar, Metadata, DataDirectory);
        Assert.Equal(Acquired.Order().Select(a => a - 3), tilts.Select(t => t.AngleDegrees));
        Assert.Equal(Acquired.Order().Select(a => a - 3), new TiltSeries(Metadata).Angles);
    }

    [Fact]
    public void TheMissingSettingsAreTheTomogramDimensions()
    {
        Assert.NotNull(SeriesImport.MissingSettings(new()));
        Assert.NotNull(SeriesImport.MissingSettings(Dimensions with { TomogramZAngstrom = null }));
        Assert.Null(SeriesImport.MissingSettings(Dimensions));
        Assert.True(SeriesImport.Trimmed(Id(-18), 16)); Assert.False(SeriesImport.Trimmed(Id(15), 16)); Assert.False(SeriesImport.Trimmed(Id(21), null));
    }
}
