using System.Collections.Concurrent;
using System.Collections.Immutable;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The session's tilt series: each mdoc is read as it grows, its series is found complete (<see cref="SeriesCompletion"/>)
/// and, once its movies are processed, imported into a .tomostar and its metadata (<see cref="SeriesImport"/>).
/// </summary>
public sealed partial class WarpTomoSession
{
    private readonly List<WarpTomoSeries> _series = [];
    private readonly Dictionary<string, WarpTomoSeries> _seriesByMdoc = new(StringComparer.Ordinal);
    private ImmutableList<WarpTomoSeries> _seriesView = ImmutableList<WarpTomoSeries>.Empty;
    /// <summary>A series changed in what is saved; and anything about one changed, which is published.</summary>
    private bool _seriesChanged, _seriesViewDirty;
    public IReadOnlyList<WarpTomoSeries> Series => _seriesView;
    /// <summary>The clock completion runs on: when mdocs change, and how long they have been quiet.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>Where the series' .tomostar files are written.</summary>
    internal string TomostarDirectory => Path.Combine(Identity.SessionDirectory, "tomostar");
    /// <summary>Where the series are processed: their metadata, and later their stacks and tomograms.</summary>
    internal string SeriesDirectory => Path.Combine(Identity.SessionDirectory, "tiltseries");

    /// <summary>How often an mdoc whose series is not complete is looked at, and read again even when it looks unchanged.</summary>
    internal static readonly TimeSpan MdocLookInterval = TimeSpan.FromSeconds(2), MdocRereadInterval = TimeSpan.FromSeconds(30);
    /// <summary>How often other mdocs are looked at; an mdoc is read once unchanged this long.</summary>
    private static readonly TimeSpan MdocQuietLookInterval = TimeSpan.FromSeconds(30), MdocSettle = TimeSpan.FromSeconds(2);
    /// <summary>The wait before an import that could not write its files is tried again.</summary>
    private static readonly TimeSpan ImportRetryInterval = TimeSpan.FromSeconds(60);
    private const int MdocReadsPerTick = 64, ImportsPerTick = 4;

    /// <summary>What the loop last saw of an mdoc, and when it last read it; not saved.</summary>
    private sealed class MdocLook
    {
        public FileStats? Stats; public DateTime Since, NextLook, ReadAt; public FileStats? ReadStats;
    }
    // On the processing loop only.
    private readonly Dictionary<string, MdocLook> _mdocLooks = new(StringComparer.Ordinal);
    /// <summary>Under the lock: imports whose files could not be written, by when they are tried again, when they were first tried and how often they failed.</summary>
    private readonly Dictionary<WarpTomoSeries, (DateTime At, DateTime FirstTry, int Failed)> _importRetry = new(ReferenceEqualityComparer.Instance);

    private bool Skips(string mdocName) => (Settings.Input.SkipMdocsContaining ?? []).Any(part => part.Length > 0 && mdocName.Contains(part, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Looks at the listed mdocs that are due and reads those that changed, or whose series is still collecting, once
    /// unchanged for 2 s; outside the lock. Marks mdocs found gone, which a <c>-unsorted</c> one does as its series ends.
    /// </summary>
    private void ReadMdocs(CancellationToken token)
    {
        DateTime now = Clock();
        List<(WarpTomoMdoc Mdoc, MdocLook Look, bool Skipped, bool Collecting)> due = [];
        lock (_sync)
        {
            if (_relookMdocs) { _mdocLooks.Clear(); _relookMdocs = false; }
            foreach (var m in _mdocs)
            {
                if (!_mdocLooks.TryGetValue(m.Path, out var look)) _mdocLooks[m.Path] = look = new();
                if (look.NextLook > now) continue;
                bool collecting = !_seriesByMdoc.TryGetValue(m.Path, out var s) || s.CompletedBy == WarpTomoCompletionSignal.None;
                due.Add((m, look, Skips(m.Name), collecting));
                if (due.Count >= MdocReadsPerTick) break;
            }
        }
        foreach (var (m, look, skipped, collecting) in due)
        {
            token.ThrowIfCancellationRequested();
            var stats = FileStats.Of(new FileInfo(m.Path));
            // Looked at often while it can still change what is decided: a series' mdoc while the series collects, and a
            // -unsorted marker until it is gone. A gone mdoc is found again by the listing if it comes back.
            bool marker = SeriesCompletion.EndMarker(m.Name) is { Kind: EndMarkerKind.Disappears };
            look.NextLook = now + (stats != null && (skipped ? marker : collecting) ? MdocLookInterval : MdocQuietLookInterval);
            lock (_sync)
            {
                var gone = stats == null ? m.GoneAt ?? now : (DateTime?)null;
                if (gone != m.GoneAt) { m.GoneAt = gone; _mdocsChanged = true; }
                // A series whose mdoc is gone keeps the tilts it last listed.
                if (stats == null && !skipped) Observed(m.Path, now);
            }
            if (stats == null || skipped) { look.Stats = stats; continue; }
            if (stats != look.Stats) { look.Stats = stats; look.Since = now; look.NextLook = now + MdocSettle; continue; }
            if (now - look.Since < MdocSettle) { look.NextLook = look.Since + MdocSettle; continue; }
            if (look.ReadStats == stats && !(collecting && now - look.ReadAt >= MdocRereadInterval)) continue;

            List<MdocEntry> entries; string problem = "";
            try { entries = File.ReadAllText(m.Path).Contains("[ZValue", StringComparison.Ordinal) ? TiltSeriesImport.ParseMdoc(m.Path, null) : []; }
            catch (Exception ex) when (ex is not OperationCanceledException) { entries = null; problem = ex.Message; }
            // A read that overlapped a write is taken from the next look.
            if (FileStats.Of(new FileInfo(m.Path)) != stats) { look.Stats = null; continue; }
            look.ReadStats = stats; look.ReadAt = now;
            lock (_sync)
            {
                if (!_mdocByPath.TryGetValue(m.Path, out var row) || row != m) continue;
                if (m.Problem != problem) { m.Problem = problem; _mdocsChanged = true; }
                if (entries != null) TakeRead(m, entries, now);
            }
        }
    }

    // Under the lock: when each mdoc was first looked at in this run, read or found gone.
    private readonly Dictionary<string, DateTime> _observedThisRun = new(StringComparer.Ordinal);
    /// <summary>
    /// Under the lock: the mdoc is observed in this run. A series completes and imports only from an mdoc observed in
    /// the run, so tilts written while the session was stopped are read first. Nothing is observed while it is
    /// stopped, so the quiet time of a collecting series, and the wait for a missing movie, count from its mdoc's
    /// first look in the run (or from when the tilt was first read, if later), not across the downtime. A tilt the
    /// series' import left out as missing stays out while its movie is missing.
    /// </summary>
    private void Observed(string mdocPath, DateTime now)
    {
        if (!_observedThisRun.TryAdd(mdocPath, now) || !_seriesByMdoc.TryGetValue(mdocPath, out var s) || s.CompletedBy != WarpTomoCompletionSignal.None) return;
        s.FingerprintChangedAt = now; _seriesChanged = _seriesViewDirty = true;
    }

    /// <summary>Under the lock: the series of a read mdoc, made on its first tilts and following its fingerprint.</summary>
    private void TakeRead(WarpTomoMdoc m, IReadOnlyList<MdocEntry> entries, DateTime now)
    {
        Observed(m.Path, now);
        if (!_seriesByMdoc.TryGetValue(m.Path, out var s))
        {
            var (first, _) = SeriesCompletion.Observe([], entries, now);
            if (first.Count == 0) return;
            string name = SeriesCompletion.SeriesName(m.Name);
            for (int n = 2; _series.Any(other => other.Name == name); n++) name = SeriesCompletion.SeriesName(m.Name) + "_" + n;
            s = new() { Name = name, MdocPath = m.Path, DiscoveredAt = now, Tilts = first, FingerprintChangedAt = now };
            _series.Add(s); _seriesByMdoc[m.Path] = s; _seriesChanged = _seriesViewDirty = true;
            return;
        }
        var (tilts, changed) = SeriesCompletion.Observe(s.Tilts, entries, now);
        // An mdoc listing no tilt now is being written over: the series keeps what it had.
        if (tilts.Count == 0) return;
        if (!changed)
        {
            // The same tilts, perhaps rewritten in another order or with other times.
            if (!tilts.SequenceEqual(s.Tilts)) { s.Tilts = tilts; _seriesChanged = _seriesViewDirty = true; }
            return;
        }
        // Import now applies to the tilts it was given for.
        if (s.Override == WarpTomoCompletionOverride.ImportNow) s.Override = WarpTomoCompletionOverride.None;
        if (s.ImportedFingerprint == null) Uncomplete(s);
        else
            switch (SeriesCompletion.Compare(s.ImportedFingerprint, tilts.Select(t => t.Identity)))
            {
                // Tilts were appended: the series collects again, and its deselections stay.
                case WarpTomoSeriesChange.Appended: Uncomplete(s); break;
                // Imported tilts were replaced: still complete, it is imported again with the new ones.
                case WarpTomoSeriesChange.Replaced: break;
                // Other files under the mdoc's name: what was decided for the old series goes.
                case WarpTomoSeriesChange.NewSeries:
                    Uncomplete(s); s.Deselected = []; s.TrimDegrees = null; s.TiltEdits++;
                    s.ImportedFingerprint = null; s.ImportedTilts = []; s.ImportedAt = null; s.Completed = new Dictionary<string, ulong>();
                    s.Error = ""; s.FailedKey = null; ClearSeriesResults(s);
                    break;
            }
        s.Tilts = tilts; s.FingerprintChangedAt = now; _seriesChanged = _seriesViewDirty = true;
    }
    private static void Uncomplete(WarpTomoSeries s) { s.CompletedBy = WarpTomoCompletionSignal.None; s.CompletedAt = null; }

    // Under the lock: session tilt rows by their movie's name without extension, rebuilt as rows are added.
    private Dictionary<string, List<WarpTomoTilt>> _tiltsByStem = new(StringComparer.Ordinal);
    private int _tiltsByStemCount = -1;
    /// <summary>
    /// Under the lock: the session tilt of a series' tilt, by its movie's name. With movies of one name in several folders,
    /// the one beside the mdoc, else the latest found.
    /// </summary>
    private WarpTomoTilt TiltOf(WarpTomoSeries s, WarpTomoSeriesTilt tilt)
    {
        if (_tiltsByStemCount != _tilts.Count)
        {
            _tiltsByStem = _tilts.GroupBy(t => Path.GetFileNameWithoutExtension(t.Name), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            _tiltsByStemCount = _tilts.Count;
        }
        if (!_tiltsByStem.TryGetValue(tilt.Identity.Stem, out var rows)) return null;
        if (rows.Count == 1) return rows[0];
        string folder = Path.GetDirectoryName(s.MdocPath);
        return rows.FirstOrDefault(t => Path.GetDirectoryName(t.InputPath) == folder) ?? rows.MaxBy(t => t.DiscoveredAt);
    }
    /// <summary>
    /// The session tilt of each of the series' mdoc tilts, in their order; null where its movie has not been found. Made
    /// once per publish and series.
    /// </summary>
    public IReadOnlyList<WarpTomoTilt> TiltsOf(string series)
    {
        var cache = _tiltsOf;
        if (cache.Version == Interlocked.Read(ref _publishVersion) && cache.Series.TryGetValue(series, out var hit)) return hit;
        lock (_sync)
        {
            if (_tiltsOf.Version != _publishVersion) _tiltsOf = new(_publishVersion, new(StringComparer.Ordinal));
            var s = SeriesNamed(series); var view = _view;
            var tilts = s.Tilts.Select(t => TiltOf(s, t) is { } row && row.Index < view.Count && view[row.Index].Id == row.Id ? view[row.Index] : null).ToArray();
            _tiltsOf.Series[series] = tilts;
            return tilts;
        }
    }
    private sealed record TiltsOfCache(long Version, ConcurrentDictionary<string, IReadOnlyList<WarpTomoTilt>> Series);
    private volatile TiltsOfCache _tiltsOf = new(-1, new(StringComparer.Ordinal));
    /// <summary>A tilt is processed for its series once the stages its import reads are current.</summary>
    private TiltMovieState MovieState(WarpTomoTilt t) =>
        t == null ? TiltMovieState.Missing : t.Failed ? TiltMovieState.Failed : ImportedTiltStages.All(stage => Current(t, stage)) ? TiltMovieState.Processed : TiltMovieState.Pending;

    /// <summary>Under the lock: when an end marker was seen for each series, by the mdoc's folder and series name.</summary>
    private Dictionary<(string Folder, string Series), DateTime> EndMarkers()
    {
        var markers = new Dictionary<(string, string), DateTime>();
        foreach (var m in _mdocs)
        {
            if (SeriesCompletion.EndMarker(m.Name) is not { } marker) continue;
            if ((marker.Kind == EndMarkerKind.Appears ? m.DiscoveredAt : m.GoneAt) is not { } at) continue;
            var key = (Path.GetDirectoryName(m.Path) ?? "", marker.Series);
            if (!markers.TryGetValue(key, out var earlier) || at < earlier) markers[key] = at;
        }
        return markers;
    }

    /// <summary>
    /// Under the lock: where each series stands at <paramref name="now"/>, latching a signal that fired, and the key of
    /// the import of a series ready for it.
    /// </summary>
    private void DecideSeries(DateTime now)
    {
        if (_series.Count > 0) DecideCompletion(now);
        DecideStages(now);
    }
    private void DecideCompletion(DateTime now)
    {
        var spans = _series.Select(s => (s.Name, Times: s.Tilts.Select(t => t.AcquiredAt).Where(t => t != default).ToArray())).Where(s => s.Times.Length > 0)
            .Select(s => new SeriesSpan(s.Name, s.Times.Min(), s.Times.Max())).ToArray();
        var markers = EndMarkers();
        string missingSettings = SeriesImport.MissingSettings(Settings.Import);
        var runningTilts = ClaimedTasks().Select(x => x.Task).OfType<TiltTask>().Select(t => t.Tilt).ToHashSet();
        foreach (var s in _series)
        {
            var rows = s.Tilts.Select(t => TiltOf(s, t)).ToArray();
            // Not yet observed in the run, no missing movie has been waited for.
            var watchedFrom = _observedThisRun.TryGetValue(s.MdocPath, out var observedAt) ? observedAt : now;
            var givenUp = s.ImportedTilts.Where(t => t.Excluded == WarpTomoTiltExclusion.MovieMissing).Select(t => t.Identity).ToHashSet();
            var observed = s.Tilts.Select((t, i) => new ObservedTilt(t.Identity, t.AcquiredAt,
                givenUp.Contains(t.Identity) || t.FirstSeenAt > watchedFrom ? t.FirstSeenAt : watchedFrom, MovieState(rows[i]))).ToArray();
            DateTime? marker = markers.TryGetValue((Path.GetDirectoryName(s.MdocPath) ?? "", SeriesCompletion.SeriesName(Path.GetFileName(s.MdocPath))), out var at) ? at : null;
            var completion = SeriesCompletion.Evaluate(new(s.Name, observed, s.FingerprintChangedAt, marker, s.Override, s.CompletedBy), spans, Settings.Completion, now);
            if (s.CompletedBy == WarpTomoCompletionSignal.None && completion.Complete)
            {
                if (_observedThisRun.ContainsKey(s.MdocPath)) { s.CompletedBy = completion.Signal; s.CompletedAt = now; _seriesChanged = true; }
                else completion = completion with { Signal = WarpTomoCompletionSignal.None, Ready = false };
            }
            ulong? key = null, hand = null;
            if (completion.Ready)
            {
                if (missingSettings != null) completion = completion with { Ready = false, Waits = [.. completion.Waits, new(WarpTomoWaitKind.ImportSettings)] };
                else (key, hand) = ImportKey(Settings, s, rows, completion.Dropped);
            }
            s.Completion = completion; s.ImportKey = key; s.HandKey = hand;
            s.TiltMovies = (rows.Count(r => r is { ActiveStage.Length: > 0 }), rows.Count(r => r != null && runningTilts.Contains(r.Index)), observed.Count(t => t.Movie == TiltMovieState.Failed));
            s.State = key is { } k && s.Completed.TryGetValue("import", out var done) && done == k ? WarpTomoSeriesState.Imported
                : key is { } failed && s.FailedKey == failed ? WarpTomoSeriesState.Failed
                : s.ImportedFingerprint != null ? (completion.Complete ? WarpTomoSeriesState.Outdated : WarpTomoSeriesState.Reopened)
                : completion.Complete ? WarpTomoSeriesState.Waiting : WarpTomoSeriesState.Collecting;
        }
        _seriesViewDirty = true;
    }

    /// <summary>
    /// The import's key: the import settings and dose, and for each tilt (in identity order) its mdoc entry and either
    /// why it is dropped or the session tilt and stage results it is read from; with the deselection and trim. The
    /// tilts' results are <paramref name="tiltKeys"/>' (their recorded keys by default). Also the series' hand
    /// fingerprint, all the checkpoint's defocus handedness takes of a member: the import settings and dose, the mdoc
    /// entries, why tilts are dropped, and each used tilt with the settings its CTF is fitted with; not its motion,
    /// average or references, nor the series' tilt edits.
    /// </summary>
    private static (ulong Key, ulong Hand) ImportKey(WarpTomoSettings settings, WarpTomoSeries s, WarpTomoTilt[] rows,
        IReadOnlyList<(WarpTomoTiltIdentity Tilt, WarpTomoTiltExclusion Reason)> dropped, Func<WarpTomoTilt, string, ulong> tiltKeys = null)
    {
        var (key, hand, _) = ImportKeys(settings, s, rows, dropped, tiltKeys ?? ((t, stage) => t.Completed[stage]));
        return (key, hand);
    }
    /// <summary><see cref="ImportKey"/>, with the import's key without the tilt edits, which checkpoint states of version 1 fingerprinted members by.</summary>
    private static (ulong Key, ulong Hand, ulong DataV1) ImportKeys(WarpTomoSettings settings, WarpTomoSeries s, WarpTomoTilt[] rows,
        IReadOnlyList<(WarpTomoTiltIdentity Tilt, WarpTomoTiltExclusion Reason)> dropped, Func<WarpTomoTilt, string, ulong> tiltKeys)
    {
        var import = settings.Import;
        var droppedBy = dropped.ToDictionary(d => d.Tilt, d => d.Reason);
        ulong ctf = TiltCtfFingerprint(settings);
        var ordered = s.Tilts.Select((t, i) => (Tilt: t, Row: rows[i], Dropped: droppedBy.TryGetValue(t.Identity, out var reason) ? reason.ToString() : null))
            .OrderBy(x => x.Tilt.Identity.Stem, StringComparer.Ordinal).ThenBy(x => x.Tilt.Identity.AngleHundredths).ToArray();
        var tilts = ordered.Select(x => new
        {
            x.Tilt.MovieName, x.Tilt.AngleDegrees, x.Tilt.AxisAngleDegrees, x.Tilt.AcquiredAt, Dropped = x.Dropped ?? "",
            Tilt = x.Dropped != null ? null : new { x.Row.Id, Keys = ImportedTiltStages.Select(stage => tiltKeys(x.Row, stage)).ToArray(), x.Row.AverageRevision, x.Row.CtfRevision }
        }).ToArray();
        var importSettings = new
        {
            import.InvertTiltAngles, import.TiltZeroing, Offset = import.TiltZeroing == WarpTomoTiltZeroing.ManualOffset ? import.TiltOffsetDegrees : null,
            import.MaxTiltDegrees, import.MinIntensityPercent, import.MaxTiltMotionAngstrom, import.WorstTiltCtfAngstrom, import.MinUsableTilts,
            import.TomogramXAngstrom, import.TomogramYAngstrom, import.TomogramZAngstrom
        };
        var identities = s.Tilts.Select(t => t.Identity).ToHashSet();
        decimal dose = settings.Microscope.DosePerTiltElectronsPerA2;
        ulong key = StageKey.Fingerprint(new
        {
            s.Name, Import = importSettings, DosePerTiltElectronsPerA2 = dose, Tilts = tilts,
            Deselected = s.Deselected.Where(identities.Contains).OrderBy(t => t.Stem, StringComparer.Ordinal).ThenBy(t => t.AngleHundredths).ToArray(),
            s.TrimDegrees
        });
        ulong hand = StageKey.Fingerprint(new
        {
            Import = importSettings, Dose = dose,
            Tilts = ordered.Select(x => new
            {
                x.Tilt.MovieName, x.Tilt.AngleDegrees, x.Tilt.AxisAngleDegrees, x.Tilt.AcquiredAt, Dropped = x.Dropped ?? "",
                Tilt = x.Dropped != null ? null : new { x.Row.Id, Ctf = ctf }
            }).ToArray()
        });
        return (key, hand, StageKey.Fingerprint(new { s.Name, Import = importSettings, DosePerTiltElectronsPerA2 = dose, Tilts = tilts }));
    }

    /// <summary>Imports the series that are ready and not imported with their current inputs, outside the lock.</summary>
    private void ImportSeries(CancellationToken token)
    {
        List<(WarpTomoSeries Series, ulong Key, SeriesImport.Request Request, string Tomostar, string Metadata, DateTime At)> due = [];
        string dataDirectory = WarpPaths.Relative(Identity.SpaceDirectory, TomostarDirectory);
        lock (_sync)
        {
            DateTime now = Clock();
            foreach (var s in _series)
            {
                if (due.Count >= ImportsPerTick) break;
                if (s.ImportKey is not { } key || s.State is WarpTomoSeriesState.Imported or WarpTomoSeriesState.Failed || !_observedThisRun.ContainsKey(s.MdocPath)) continue;
                if (_importRetry.TryGetValue(s, out var retry) && retry.At > now) continue;
                // A series a worker is making stages of is imported anew once that task is collected; a waiting task is taken back.
                if (s.ActiveStage.Length > 0 && !WithdrawSeriesTasks(s)) continue;
                var dropped = s.Completion.Dropped.ToDictionary(d => d.Tilt, d => d.Reason);
                var sources = new Dictionary<WarpTomoTiltIdentity, SeriesImport.TiltSource>();
                foreach (var t in s.Tilts)
                    if (TiltOf(s, t) is { } row)
                        sources[t.Identity] = new(row.Id, row.ProcessingPath, row.AveragePath, row.MotionAngstrom, row.CtfAngstrom);
                var request = new SeriesImport.Request(s.Name, s.Tilts, sources, dropped, s.Deselected.ToHashSet(), s.TrimDegrees, Settings.Import, Settings.Microscope.DosePerTiltElectronsPerA2);
                due.Add((s, key, request, Path.Combine(TomostarDirectory, s.Name + ".tomostar"), Path.Combine(SeriesDirectory, s.Name + ".tomostar"), now));
            }
        }
        foreach (var (s, key, request, tomostar, metadata, issuedAt) in due)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<WarpTomoImportedTilt> imported = null; Exception failure = null;
            try { imported = SeriesImport.Run(request, tomostar, metadata, dataDirectory); SaveSnapshot(s.Name, "import"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failure = ex; }
            lock (_sync)
            {
                if (!_series.Contains(s)) continue;
                DateTime now = Clock();
                if (failure is IOException or UnauthorizedAccessException)
                {
                    // Files that could not be written are tried again; the inputs did not fail. The tries are one run, recorded once the import is made or fails.
                    s.Error = "The series' files could not be written: " + failure.Message;
                    _importRetry[s] = _importRetry.TryGetValue(s, out var tried) ? (now + ImportRetryInterval, tried.FirstTry, tried.Failed + 1) : (now + ImportRetryInterval, issuedAt, 1);
                    _logger.Warning(failure, "Warp Tomo could not write series {Series}", s.Name);
                    _seriesChanged = true; DecideSeries(now);
                    continue;
                }
                var (firstTry, retries) = _importRetry.Remove(s, out var retried) ? (retried.FirstTry, retried.Failed) : (issuedAt, 0);
                if (failure != null) { s.Error = failure.Message; s.FailedKey = key; }
                else
                {
                    // Recorded with the key it was made with: inputs that changed meanwhile leave it outdated. The later stages
                    // keep their results, outdated by the new key, until they are made anew; template matching's go now.
                    if (s.Completed.TryGetValue("import", out ulong previous) && previous != key) ForgetMatching(s);
                    s.Completed = new Dictionary<string, ulong>(s.Completed) { ["import"] = key }; s.ImportedFingerprint = request.Tilts.Select(t => t.Identity).ToArray();
                    s.ImportedTilts = imported; s.ImportedAt = now; s.TomostarPath = tomostar; s.MetadataPath = Path.ChangeExtension(metadata, ".xml");
                    s.Error = ""; s.FailedKey = null;
                }
                AddRun(s, new(["import"], "", firstTry, firstTry, now, failure == null ? WarpTomoRunOutcome.Done : WarpTomoRunOutcome.Failed, retries));
                _seriesChanged = true; DecideSeries(now);
            }
        }
    }

    private WarpTomoSeries SeriesNamed(string name) => _series.FirstOrDefault(s => s.Name == name) ?? throw new ArgumentException($"There is no series {name}.");
    /// <summary>Under the lock, after a command: decided anew, saved and published.</summary>
    private void Commanded() { DecideSeries(Clock()); Save(); }

    /// <summary>
    /// Import now completes a series at once and drops tilts whose movies are missing, without waiting for the timeout; on
    /// a series whose import failed it tries again. It holds until the mdoc lists other tilts. Keep waiting holds a
    /// series until it is set back to None, which returns it to the completion signals.
    /// </summary>
    public void SetCompletionOverride(string series, WarpTomoCompletionOverride value, string by = "")
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (value != WarpTomoCompletionOverride.None && s.State == WarpTomoSeriesState.Imported) throw new InvalidOperationException($"{series} is already imported.");
            // A series completed by Import now, or held, finds its completion anew.
            if (value == WarpTomoCompletionOverride.KeepWaiting || s.CompletedBy == WarpTomoCompletionSignal.ImportNow && s.Override == WarpTomoCompletionOverride.ImportNow) Uncomplete(s);
            if (value == WarpTomoCompletionOverride.ImportNow)
            {
                s.FailedKey = null; s.Error = "";
                if (_importRetry.TryGetValue(s, out var retry)) _importRetry[s] = retry with { At = DateTime.MinValue };
            }
            s.Override = value;
            RecordSeriesAction(by, value switch
            {
                WarpTomoCompletionOverride.ImportNow => $"Imported {series} now",
                WarpTomoCompletionOverride.KeepWaiting => $"Kept {series} waiting",
                _ => $"Returned {series} to the completion rule"
            }, WarpTomoImpact.None);
            Commanded();
        }
        Publish();
    }

    /// <summary>
    /// Sets the series' tilt edits: the tilts deselected, by identity, all others selected, and the trim keeping only
    /// tilts within ±<paramref name="keepDegrees"/> (null keeps all); the series is imported anew. An edit made from
    /// another <see cref="WarpTomoSeries.TiltEdits"/> than <paramref name="editVersion"/> is refused.
    /// </summary>
    public WarpTomoImpact SetTiltEdit(string series, int editVersion, IReadOnlyCollection<WarpTomoTiltIdentity> deselected, decimal? keepDegrees, string by = "")
    {
        WarpTomoImpact impact;
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.TiltEdits != editVersion) throw new InvalidOperationException($"The tilts of {series} were edited meanwhile; review the changes and apply again.");
            var edited = Edited(s, deselected, keepDegrees);
            var parts = new List<string>();
            if (edited.TrimDegrees != s.TrimDegrees) parts.Add(edited.TrimDegrees is { } keep ? $"trimmed to ±{keep:0.##}°" : "trim taken away");
            if (!edited.Deselected.ToHashSet().SetEquals(s.Deselected)) parts.Add(edited.Deselected.Count == 0 ? "every tilt selected" : $"{edited.Deselected.Count} {(edited.Deselected.Count == 1 ? "tilt" : "tilts")} deselected");
            if (parts.Count == 0) return WarpTomoImpact.None;
            impact = EditTilts(s, edited, by, $"Edited the tilts of {series}: {string.Join(", ", parts)}");
        }
        Publish();
        return impact;
    }

    /// <summary>Under the lock: the series' copies others read, made anew when any changed.</summary>
    private void PublishSeries()
    {
        if (!_seriesViewDirty) return;
        _seriesView = _series.Select((s, i) => s with { Number = i + 1 }).ToImmutableList(); _seriesViewDirty = false;
    }

    /// <summary>The steps of a series' progress as shown, in order.</summary>
    public static readonly IReadOnlyList<WarpTomoStep> Steps =
    [
        new("tilts", "Motion & CTF", []), new("import", "Import", []), new("align", "Alignment", ["stack", "align"]), new("miss", "MissAlignment", ["miss"]),
        new("ctf", "TS CTF", ["ctf"]), new("reconstruct", "Reconstruction", ["reconstruct", "thumbnail"]), new("denoise", "Denoising", ["denoise"]),
        new("match", "Template matching", ["match"]), new("export", "Particle export", ["export"])
    ];

    /// <summary>The name of a series stage, as its step shows it ("stack" is Alignment); "import" is the import.</summary>
    internal static string StageName(string stage) => Steps.FirstOrDefault(step => step.Key == stage || step.Stages.Contains(stage))?.Name ?? stage;
    /// <summary>What a lane's step is called: a step's or stage's name, or "handedness" and "training", the checkpoint's and the denoiser's own tasks.</summary>
    public static string TaskName(string step) => step switch
    {
        "handedness" => "Defocus handedness",
        "training" => "Denoiser training",
        _ => StageName(step)
    };
    /// <summary>The step a series stage is shown under, by key ("align" for the stack); "import" is the import's.</summary>
    internal static string StepOf(string stage) => Steps.FirstOrDefault(step => step.Key == stage || step.Stages.Contains(stage))?.Key ?? stage;

    /// <summary>
    /// Under the lock, once the stages are decided: each step's status. Motion &amp; CTF runs while a worker makes a tilt's,
    /// is queued while one is issued, waits for movies still to process or missing, and is done with a warning when a tilt
    /// movie failed or the import drops tilts whose movie did not come. A step of several stages shows the first, in
    /// pipeline order, without a result.
    /// </summary>
    internal static Dictionary<string, WarpTomoStageStatus> StepStatuses(WarpTomoSeries s)
    {
        var steps = new Dictionary<string, WarpTomoStageStatus>
        {
            ["tilts"] = s.TiltMovies.Running > 0 ? WarpTomoStageStatus.Running
                : s.TiltMovies.Issued > 0 ? WarpTomoStageStatus.Queued
                : s.Completion.Waits.Any(w => w.Kind is WarpTomoWaitKind.Movies or WarpTomoWaitKind.MissingMovies) || s.Tilts.Count == 0 ? WarpTomoStageStatus.Waiting
                : s.TiltMovies.Failed > 0 || s.Completion.Dropped.Count > 0 ? WarpTomoStageStatus.DoneWithWarning : WarpTomoStageStatus.Done,
            ["import"] = s.State switch
            {
                WarpTomoSeriesState.Imported => WarpTomoStageStatus.Done,
                WarpTomoSeriesState.Failed => WarpTomoStageStatus.Failed,
                WarpTomoSeriesState.Outdated or WarpTomoSeriesState.Reopened => WarpTomoStageStatus.Outdated,
                WarpTomoSeriesState.Waiting when s.ImportKey != null => WarpTomoStageStatus.Queued,
                _ => WarpTomoStageStatus.Waiting
            }
        };
        foreach (var step in Steps.Where(x => x.Stages.Count > 0))
        {
            var members = step.Stages.Select(stage => s.Stages.GetValueOrDefault(stage, WarpTomoStageStatus.Off)).ToArray();
            steps[step.Key] = members.All(m => m == WarpTomoStageStatus.Off) ? WarpTomoStageStatus.Off
                : members.Where(m => m is not (WarpTomoStageStatus.Done or WarpTomoStageStatus.DoneWithWarning or WarpTomoStageStatus.Off)).Cast<WarpTomoStageStatus?>().FirstOrDefault()
                  ?? (members.Contains(WarpTomoStageStatus.DoneWithWarning) ? WarpTomoStageStatus.DoneWithWarning : WarpTomoStageStatus.Done);
        }
        return steps;
    }
}
