using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// Writes a series' .tomostar and its tilt-series metadata from its mdoc tilts and their Motion &amp; CTF results. The
/// tilt selection, zeroing, dose accumulation and angle inversion are WarpLib's (<see cref="TiltSeriesImport"/>); the
/// session's own filters for tilt motion and CTF fit come after its filters, and the minimum usable tilts after both.
/// </summary>
internal static class SeriesImport
{
    /// <summary>What the import reads of one processed tilt.</summary>
    internal sealed record TiltSource(string TiltId, string ProcessingPath, string AveragePath, double MotionAngstrom, double CtfAngstrom);

    /// <param name="Sources">The session tilt of each tilt that has one; every tilt not <paramref name="Dropped"/> has.</param>
    /// <param name="Dropped">Tilts left out as their movie failed or is missing; they still count for the dose of later tilts.</param>
    /// <param name="TomogramAngstrom">The tomogram's physical size.</param>
    internal sealed record Request(string Name, IReadOnlyList<WarpTomoSeriesTilt> Tilts, IReadOnlyDictionary<WarpTomoTiltIdentity, TiltSource> Sources,
        IReadOnlyDictionary<WarpTomoTiltIdentity, WarpTomoTiltExclusion> Dropped, IReadOnlySet<WarpTomoTiltIdentity> Deselected, decimal? TrimDegrees,
        WarpTomoImport Import, decimal DosePerTiltElectronsPerA2, (decimal X, decimal Y, decimal Z) TomogramAngstrom);

    /// <summary>Whether a tilt is beyond the series' trim, which keeps ±<paramref name="trimDegrees"/>.</summary>
    internal static bool Trimmed(WarpTomoTiltIdentity tilt, decimal? trimDegrees) => trimDegrees is { } trim && Math.Abs(tilt.AngleDegrees) > trim;

    /// <summary>A tilt's angle as the tomogram uses it, from its zeroed mdoc angle: negated with <see cref="WarpTomoImport.InvertTiltAngles"/>.</summary>
    internal static double TomogramAngle(WarpTomoImport import, double zeroedDegrees) => import.InvertTiltAngles ? 0 - zeroedDegrees : zeroedDegrees; // 0 − x keeps 0° positive

    /// <summary>
    /// What zeroing subtracts from the mdoc angles: the fixed offset, or, zeroed automatically, the angle of the tilt nearest
    /// 0° (the import takes the brightest of the 10 nearest, which needs their averages).
    /// </summary>
    internal static double ZeroingDegrees(WarpTomoImport import, IEnumerable<double> mdocDegrees) => import.TiltZeroing == WarpTomoTiltZeroing.Automatic
        ? mdocDegrees.DefaultIfEmpty(0).MinBy(Math.Abs) : (double)(import.TiltOffsetDegrees ?? 0);

    /// <summary>The import settings still missing before series can be imported, as a sentence; null when none is.</summary>
    internal static string MissingSettings(WarpTomoImport import) =>
        import.TomogramXPx is null || import.TomogramYPx is null || import.TomogramZPx is null ? "Set the tomogram size." : null;

    /// <summary>
    /// Selects the tilts and writes <paramref name="tomostarPath"/> and the metadata of the series at
    /// <paramref name="seriesPath"/> (its XML beside it), which names the .tomostar's folder as
    /// <paramref name="dataDirectoryName"/>. Returns every tilt of the series by mdoc angle, with why each left out is.
    /// Throws when a tilt has no time stamp or too few tilts remain, writing nothing.
    /// </summary>
    internal static IReadOnlyList<WarpTomoImportedTilt> Run(Request r, string tomostarPath, string seriesPath, string dataDirectoryName)
    {
        var import = r.Import;
        // Doses follow the acquisition order, which a tilt without a time stamp has no place in.
        if (r.Tilts.FirstOrDefault(t => t.AcquiredAt == default) is { } untimed)
            throw new InvalidDataException($"The mdoc gives {untimed.MovieName} no time stamp, so its dose and those after it are unknown.");
        var byName = r.Tilts.ToDictionary(t => t.MovieName, t => t.Identity, StringComparer.Ordinal);
        var entries = r.Tilts.Select(t => new MdocEntry
        {
            ZValue = t.ZValue, Name = t.MovieName, TiltAngle = t.AngleDegrees, AxisAngle = t.AxisAngleDegrees, Time = t.AcquiredAt
        }).ToList();
        TiltMovieInfo Resolve(string name)
        {
            var identity = byName[name];
            if (r.Dropped.ContainsKey(identity)) return new() { Unavailable = true };
            if (!r.Sources.TryGetValue(identity, out var source)) return null;
            return new()
            {
                MoviePath = source.ProcessingPath, AveragePath = source.AveragePath, MaskPercentage = -1,
                UnselectManual = r.Deselected.Contains(identity) || Trimmed(identity, r.TrimDegrees)
            };
        }
        // The minimum usable tilts applies after the session's filters too, so WarpLib's own minimum stays at 1.
        var (rows, exclusions) = TiltSeriesImport.Select(entries, Resolve, new TiltSeriesImportSettings
        {
            TiltExposure = (float)r.DosePerTiltElectronsPerA2,
            MaxTilt = (double)import.MaxTiltDegrees,
            MaxMask = 1,
            MinIntensity = (double)import.MinIntensityPercent / 100,
            AutoZero = import.TiltZeroing == WarpTomoTiltZeroing.Automatic,
            TiltOffset = import.TiltZeroing == WarpTomoTiltZeroing.ManualOffset ? (double?)import.TiltOffsetDegrees : null,
            MinNTilts = 1
        });

        var excluded = new Dictionary<WarpTomoTiltIdentity, WarpTomoTiltExclusion>();
        foreach (var e in exclusions)
        {
            var identity = byName[e.MdocName];
            excluded[identity] = e.Reason switch
            {
                TiltExclusionReason.Unavailable => r.Dropped[identity],
                TiltExclusionReason.Manual => r.Deselected.Contains(identity) ? WarpTomoTiltExclusion.Deselected : WarpTomoTiltExclusion.Trimmed,
                TiltExclusionReason.MaxTilt => WarpTomoTiltExclusion.MaxTilt,
                TiltExclusionReason.Mask => WarpTomoTiltExclusion.Mask,
                TiltExclusionReason.Intensity => WarpTomoTiltExclusion.Intensity,
                _ => throw new InvalidDataException("Unknown tilt exclusion " + e.Reason)
            };
        }
        // An unmeasured value never passes a limit.
        var used = new List<TiltImportRow>();
        foreach (var row in rows)
        {
            var identity = byName[row.MdocName]; var source = r.Sources[identity];
            if (import.MaxTiltMotionAngstrom is { } motion && !(source.MotionAngstrom <= (double)motion)) excluded[identity] = WarpTomoTiltExclusion.Motion;
            else if (import.WorstTiltCtfAngstrom is { } ctf && !(source.CtfAngstrom <= (double)ctf)) excluded[identity] = WarpTomoTiltExclusion.CtfFit;
            else used.Add(row);
        }
        if (used.Count < import.MinUsableTilts)
            throw new InvalidDataException($"{used.Count} usable {(used.Count == 1 ? "tilt remains" : "tilts remain")}; at least {import.MinUsableTilts} are needed.");

        Directory.CreateDirectory(Path.GetDirectoryName(tomostarPath)!);
        string writing = tomostarPath + ".writing";
        TiltSeriesImport.WriteTomostar(writing, used, !import.InvertTiltAngles);
        File.Move(writing, tomostarPath, true);

        // The metadata starts anew from the .tomostar: every series stage is redone after an import.
        Directory.CreateDirectory(Path.GetDirectoryName(seriesPath)!);
        File.Delete(Path.ChangeExtension(seriesPath, ".xml"));
        var series = new TiltSeries(seriesPath, Path.GetDirectoryName(tomostarPath))
        {
            VolumeDimensionsPhysical = new float3((float)r.TomogramAngstrom.X, (float)r.TomogramAngstrom.Y, (float)r.TomogramAngstrom.Z)
        };
        series.DataDirectoryName = dataDirectoryName;
        series.SaveMeta();

        var written = used.ToDictionary(row => byName[row.MdocName]);
        return r.Tilts.OrderBy(t => t.AngleDegrees).Select(t =>
        {
            string id = r.Sources.TryGetValue(t.Identity, out var source) ? source.TiltId : "";
            return written.TryGetValue(t.Identity, out var row)
                ? new WarpTomoImportedTilt { Identity = t.Identity, TiltId = id, AngleDegrees = (float)TomogramAngle(import, row.TiltAngle), DoseElectronsPerA2 = row.Dose, AverageIntensity = row.AverageIntensity }
                : new WarpTomoImportedTilt { Identity = t.Identity, TiltId = id, Excluded = excluded[t.Identity] };
        }).ToArray();
    }
}
