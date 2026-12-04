using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>How far a tilt's movie is.</summary>
internal enum TiltMovieState { Processed, Pending, Failed, Missing }

/// <summary>
/// One tilt of a series as the detector sees it: its acquisition time (mdoc clock), since when the session has watched
/// for its movie (Relay's clock), and its movie.
/// </summary>
internal readonly record struct ObservedTilt(WarpTomoTiltIdentity Identity, DateTime AcquiredAt, DateTime WatchedSince, TiltMovieState Movie);

/// <param name="EndMarkerAt">When an end marker was seen for the series (Relay's clock), null for none.</param>
/// <param name="CompletedBy">The signal the series was found complete by before; None while it is collecting.</param>
internal sealed record SeriesObservation(string Name, IReadOnlyList<ObservedTilt> Tilts, DateTime FingerprintChangedAt, DateTime? EndMarkerAt,
    WarpTomoCompletionOverride Override, WarpTomoCompletionSignal CompletedBy);

/// <summary>Another series' acquisition, by its mdoc's time stamps, for succession.</summary>
internal readonly record struct SeriesSpan(string Name, DateTime FirstAcquiredAt, DateTime LastAcquiredAt);

/// <summary>An mdoc whose name marks the end of another series' acquisition.</summary>
internal enum EndMarkerKind
{
    /// <summary>A <c>_unsorted</c> sibling: the series ends when it appears.</summary>
    Appears,
    /// <summary>A <c>-unsorted</c> sibling: the series ends when it disappears again.</summary>
    Disappears
}

/// <summary>
/// Decides when a tilt series is complete, from what its mdoc lists, when that last changed on Relay's clock, the state of
/// its movies and the other series, without any I/O: every time is passed in.
/// </summary>
internal static class SeriesCompletion
{
    /// <summary>The wait after an end marker, and after the expected tilt count is reached, for the mdoc's last write.</summary>
    internal static readonly TimeSpan EndMarkerSettle = TimeSpan.FromSeconds(60), ExpectedCountQuiet = TimeSpan.FromSeconds(60);
    /// <summary>The quiet time after which a newer series makes this one complete.</summary>
    internal static readonly TimeSpan SuccessionQuiet = TimeSpan.FromMinutes(2);

    /// <summary>A series' name for an mdoc file name: x.mdoc and x.mrc.mdoc are both x, as their .tomostar is named.</summary>
    internal static string SeriesName(string mdocName) => Path.GetFileNameWithoutExtension(TiltSeriesImport.TomostarName(mdocName));

    /// <summary>The series an mdoc marks the end of, by its name; null when it marks none.</summary>
    internal static (string Series, EndMarkerKind Kind)? EndMarker(string mdocName)
    {
        foreach (var (marker, kind) in new[] { ("_unsorted", EndMarkerKind.Appears), ("-unsorted", EndMarkerKind.Disappears) })
        {
            int at = mdocName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) return (SeriesName(mdocName.Remove(at, marker.Length)), kind);
        }
        return null;
    }

    /// <summary>
    /// The series acquired in parallel with this one share the name up to <c>_ts_</c> or <c>_Pos</c>, as multi-target
    /// acquisitions name them; null for a name with neither.
    /// </summary>
    internal static string ParallelGroup(string seriesName)
    {
        int at = new[] { "_ts_", "_Pos" }.Select(m => seriesName.IndexOf(m, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        return at >= 0 ? seriesName[..at] : null;
    }

    /// <summary>
    /// The series' tilts after a read of its mdoc, keeping when each was first seen, and whether the fingerprint changed.
    /// The last entry, when it has no frame file or time stamp yet, is still being written and is left for a later read;
    /// an earlier entry without a time stamp is a tilt of unknown acquisition time (<see cref="WarpTomoSeriesTilt.AcquiredAt"/>
    /// is default). Entries without a frame file name no movie and are passed over; a frame file listed twice is taken once.
    /// </summary>
    internal static (IReadOnlyList<WarpTomoSeriesTilt> Tilts, bool Changed) Observe(IReadOnlyList<WarpTomoSeriesTilt> previous, IReadOnlyList<MdocEntry> entries, DateTime now)
    {
        var seen = previous.ToDictionary(t => t.Identity, t => t.FirstSeenAt);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var tilts = new List<WarpTomoSeriesTilt>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (string.IsNullOrEmpty(e.Name) || i == entries.Count - 1 && e.Time == default || !names.Add(e.Name)) continue;
            var identity = WarpTomoTiltIdentity.Of(e.Name, e.TiltAngle);
            tilts.Add(new() { ZValue = e.ZValue, MovieName = e.Name, AngleDegrees = e.TiltAngle, AxisAngleDegrees = e.AxisAngle, AcquiredAt = e.Time,
                FirstSeenAt = seen.TryGetValue(identity, out var first) ? first : now });
        }
        return (tilts, !tilts.Select(t => t.Identity).ToHashSet().SetEquals(previous.Select(t => t.Identity)));
    }

    /// <summary>How a series' fingerprint <paramref name="now"/> compares with the one it was <paramref name="imported"/> with.</summary>
    internal static WarpTomoSeriesChange Compare(IEnumerable<WarpTomoTiltIdentity> imported, IEnumerable<WarpTomoTiltIdentity> now)
    {
        var before = imported.ToHashSet(); var after = now.ToHashSet();
        if (before.SetEquals(after)) return WarpTomoSeriesChange.Same;
        if (after.IsSupersetOf(before)) return WarpTomoSeriesChange.Appended;
        return before.Overlaps(after) ? WarpTomoSeriesChange.Replaced : WarpTomoSeriesChange.NewSeries;
    }

    /// <summary>
    /// The quiet time the adaptive signal waits: <c>k</c> × the median gap between consecutive tilts' time stamps, at least
    /// the floor and at most the cap. Tilts without a time stamp are passed over; with fewer than two tilts left there is no
    /// gap, and the floor applies.
    /// </summary>
    internal static TimeSpan AdaptiveQuiet(IEnumerable<DateTime> acquired, WarpTomoCompletion s)
    {
        var times = acquired.Where(t => t != default).Order().ToArray();
        TimeSpan floor = TimeSpan.FromMinutes((double)s.QuietFloorMinutes), cap = TimeSpan.FromMinutes((double)s.QuietCapMinutes);
        if (times.Length < 2) return floor < cap ? floor : cap;
        var gaps = times.Zip(times.Skip(1), (a, b) => (b - a).TotalSeconds).Order().ToArray();
        double median = gaps.Length % 2 == 1 ? gaps[gaps.Length / 2] : (gaps[gaps.Length / 2 - 1] + gaps[gaps.Length / 2]) / 2;
        var quiet = TimeSpan.FromSeconds(Math.Max(0, median) * (double)s.QuietFactorMedianGaps);
        if (quiet < floor) quiet = floor;
        return quiet > cap ? cap : quiet;
    }

    /// <summary>
    /// Where the series stands at <paramref name="now"/>. It is complete once it has the minimum tilts and a signal has
    /// fired, fastest first: (a) an end marker, 60 s after it and after the last change; (b) the expected tilt count,
    /// after 60 s quiet; (c) a newer series outside its parallel group that started after its last tilt, after 2 min
    /// quiet; (d) the adaptive quiet time. It stays complete while its fingerprint does. It is ready to import once
    /// complete and every movie is processed, failed (the tilt is dropped) or missing past the missing-movie timeout
    /// (dropped, or waited for, as After timeout says). Import now completes it at once and drops missing movies without
    /// waiting for the timeout; Keep waiting holds it while it is collecting.
    /// </summary>
    /// <param name="others">The other series; this one among them is passed over.</param>
    internal static WarpTomoCompletionState Evaluate(SeriesObservation series, IReadOnlyList<SeriesSpan> others, WarpTomoCompletion s, DateTime now)
    {
        var waits = new List<WarpTomoCompletionWait>();
        var signal = series.CompletedBy;
        if (signal == WarpTomoCompletionSignal.None)
        {
            if (series.Override == WarpTomoCompletionOverride.ImportNow) signal = WarpTomoCompletionSignal.ImportNow;
            else if (series.Override == WarpTomoCompletionOverride.KeepWaiting) waits.Add(new(WarpTomoWaitKind.KeepWaiting));
            else
            {
                var (fired, earliest, first) = Signals(series, others, s, now);
                if (series.Tilts.Count < s.MinimumTilts) waits.Add(new(WarpTomoWaitKind.MinimumTilts, s.MinimumTilts - series.Tilts.Count));
                else if (fired != WarpTomoCompletionSignal.None) signal = fired;
                if (fired == WarpTomoCompletionSignal.None) waits.Add(new(WarpTomoWaitKind.Signal, Until: earliest, Signal: first));
            }
        }

        var dropped = new List<(WarpTomoTiltIdentity, WarpTomoTiltExclusion)>();
        int pending = 0, missing = 0; DateTime? missingUntil = null; bool indefinitely = false;
        var timeout = TimeSpan.FromMinutes((double)s.MissingMovieTimeoutMinutes);
        foreach (var t in series.Tilts)
            switch (t.Movie)
            {
                case TiltMovieState.Pending: pending++; break;
                case TiltMovieState.Failed: dropped.Add((t.Identity, WarpTomoTiltExclusion.MovieFailed)); break;
                case TiltMovieState.Missing:
                    bool timedOut = now - t.WatchedSince >= timeout;
                    if (series.Override == WarpTomoCompletionOverride.ImportNow || timedOut && s.AfterTimeout == WarpTomoAfterTimeout.DropMissingTilts)
                        dropped.Add((t.Identity, WarpTomoTiltExclusion.MovieMissing));
                    else
                    {
                        // Waited for until the last one times out, and indefinitely after its timeout.
                        missing++;
                        if (timedOut) indefinitely = true; else missingUntil = Max(missingUntil, t.WatchedSince + timeout);
                    }
                    break;
            }
        if (pending > 0) waits.Add(new(WarpTomoWaitKind.Movies, pending));
        if (missing > 0) waits.Add(new(WarpTomoWaitKind.MissingMovies, missing, indefinitely ? null : missingUntil));
        bool ready = signal != WarpTomoCompletionSignal.None && pending == 0 && missing == 0;
        return new(signal, ready, waits, dropped);
    }

    /// <summary>The signal that has fired (fastest first), else none, with the time the earliest one can fire and which it is.</summary>
    private static (WarpTomoCompletionSignal Fired, DateTime Earliest, WarpTomoCompletionSignal First) Signals(SeriesObservation series, IReadOnlyList<SeriesSpan> others, WarpTomoCompletion s, DateTime now)
    {
        var quietSince = series.FingerprintChangedAt;
        var candidates = new List<(WarpTomoCompletionSignal Signal, DateTime At)>();
        if (series.EndMarkerAt is { } marker) candidates.Add((WarpTomoCompletionSignal.EndMarker, Max(marker, quietSince) + EndMarkerSettle));
        if (s.ExpectedTilts is { } expected && series.Tilts.Count >= expected) candidates.Add((WarpTomoCompletionSignal.ExpectedCount, quietSince + ExpectedCountQuiet));
        if (series.Tilts.Any(t => t.AcquiredAt != default))
        {
            DateTime last = series.Tilts.Max(t => t.AcquiredAt); string group = ParallelGroup(series.Name);
            if (others.Any(o => o.Name != series.Name && o.FirstAcquiredAt > last && (group == null || ParallelGroup(o.Name) != group)))
                candidates.Add((WarpTomoCompletionSignal.Succession, quietSince + SuccessionQuiet));
        }
        candidates.Add((WarpTomoCompletionSignal.AdaptiveQuiet, quietSince + AdaptiveQuiet(series.Tilts.Select(t => t.AcquiredAt), s)));
        // Ties go to the earlier signal in the list, which is the order above.
        var first = candidates.Select((c, i) => (c, i)).OrderBy(x => x.c.At).ThenBy(x => x.i).First().c;
        return (first.At <= now ? first.Signal : WarpTomoCompletionSignal.None, first.At, first.Signal);
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime? Max(DateTime? a, DateTime b) => a is { } x && x > b ? x : b;
}
