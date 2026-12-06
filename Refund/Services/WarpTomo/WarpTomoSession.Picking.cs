using Refund.Services.LiveSession;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The picks of template matching: histograms over every tomogram with current matching that is not excluded, of score
/// (σ), depth along Z in the tomogram (Å) and amplitude, each from 0, binned as Select particles bins them: score in
/// 0.1 σ bins over a range that grows by whole σ as larger scores come in, depth in one bin per tomogram voxel over the
/// tomogram's depth; amplitude over a range that doubles as larger values come in (<see cref="GrowingAxis"/>). A pick
/// without a finite score or amplitude, or
/// outside the volume, is not one. A tomogram's counts are kept once its matching is current, and added to the totals
/// while it is not excluded; they are subtracted when its matching is no longer current or it is excluded, so the
/// histograms always equal a count of the current picks tables of the series not excluded. Score bounds are drafted, then
/// applied: the picks within the applied bounds are counted per tomogram. Once the session's matching keys are other than
/// those the bounds were applied under, they are kept without being applied, until applied again. The draft is shared by
/// every viewer; each edit makes a new version of it, as does a change of the matchings counted, and Apply applies only
/// the version whose impact was shown. The picks tables processing needs are read as it runs; the others once a viewer
/// asks for them (<see cref="RequestPicks"/>).
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>The score histogram's bin width (σ), as Select particles bins scores.</summary>
    internal const double ScoreBinWidth = 0.1;
    internal const int AmplitudeBins = 64;
    /// <summary>The axes' first ranges: score σ and amplitude; depth is the tomogram's.</summary>
    internal const double FirstScoreMaximum = 8, FirstAmplitudeMaximum = 2;
    /// <summary>The score bins over 0 … <paramref name="maximum"/> σ, a whole number of σ.</summary>
    internal static int ScoreBins(double maximum) => (int)Math.Round(maximum / ScoreBinWidth);
    /// <summary>The depth bins over the tomogram's <paramref name="depthAngstrom"/>: one per reconstructed voxel.</summary>
    internal static int DepthBins(double depthAngstrom, WarpTomoSettings s) =>
        Math.Max(1, (int)Math.Round(depthAngstrom / (double)s.Reconstruction.PixelSizeAngstrom));
    private static readonly TimeSpan PicksRetryInterval = TimeSpan.FromSeconds(60);

    // Saved with the state; the totals are its members' sums. Under the lock.
    private WarpTomoPickingState _picking = new();
    private int[] _scoreCounts = new int[ScoreBins(FirstScoreMaximum)], _depthCounts = new int[1], _amplitudeCounts = new int[AmplitudeBins];
    /// <summary>The key a series' matching takes from the session alone (the template, settings and checkpoint); null while it has none.</summary>
    private ulong? _sessionMatchKey;
    /// <summary>The picks read of each series' matching, by series, with the key it was made under; not saved.</summary>
    private readonly Dictionary<string, (ulong Key, PickValues Picks)> _pickValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ulong Key, DateTime At)> _picksUnreadable = new(StringComparer.Ordinal);
    private WarpTomoPickingStatus _pickingStatus = WarpTomoPickingStatus.Empty;
    public WarpTomoPickingStatus Picking => _pickingStatus;
    /// <summary>Set while picks are read in the background.</summary>
    private int _picksReading;
    /// <summary>The fingerprints of picks within the applied bounds made under the lock; the others were known.</summary>
    internal long PickKeysMade => Interlocked.Read(ref _pickKeysMade);
    private long _pickKeysMade;

    /// <summary>Under the lock: the series' matching is current.</summary>
    private bool MatchCurrent(WarpTomoSeries s) => s.State == WarpTomoSeriesState.Imported && KeyCurrent(s, "match");
    /// <summary>
    /// Under the lock, as the stages are decided: once the session's matching key is other than the one the bounds were
    /// applied under, they are kept but no longer applied. A series matched anew on its own leaves them applied. Returns
    /// whether they were kept now; the stages' decision then counts the picks again (<see cref="ReconcilePicks"/>).
    /// </summary>
    private bool KeepBoundsIfMatchingChanged()
    {
        if (_picking.Applied == null || _sessionMatchKey is not { } key || key == _picking.AppliedMatchKey) return false;
        _picking.Kept = _picking.Applied; _picking.Applied = null; _picking.AppliedMatchKey = null;
        _picking.Version++; _seriesChanged = true;
        _logger.Information("Warp Tomo session {Session}: template matching is made anew; the score bounds are kept but no longer applied", Identity.Key);
        return true;
    }

    /// <summary>
    /// Under the lock, as the state is restored: the totals from the members kept, without a member whose counts are
    /// malformed or that repeats a series; without a range on every axis, no member, so all are counted anew.
    /// </summary>
    private void RestorePicking(WarpTomoPickingState saved)
    {
        _picking = saved ?? new();
        static bool Range(double maximum) => double.IsFinite(maximum) && maximum > 0;
        var named = new HashSet<string>(StringComparer.Ordinal);
        bool ranges = Range(_picking.ScoreMaximum) && Range(_picking.DepthMaximum) && Range(_picking.AmplitudeMaximum);
        int scoreBins = ranges ? ScoreBins(_picking.ScoreMaximum) : 0, depthBins = ranges ? DepthBins(_picking.DepthMaximum, Settings) : 0;
        _picking.Members = !ranges ? []
            : (_picking.Members ?? []).Where(m => m.Score?.Length == scoreBins && m.Depth?.Length == depthBins && m.Amplitude?.Length == AmplitudeBins && named.Add(m.Series)).ToList();
        if (ranges) { _scoreCounts = new int[scoreBins]; _depthCounts = new int[depthBins]; }
        foreach (var m in _picking.Members) Total(m, !Excluded(m.Series));
    }
    /// <summary>Under the lock: adds the member's counts to the totals, or subtracts them, unless they already are or are not in them.</summary>
    private void Total(WarpTomoPickMember m, bool counted)
    {
        if (m.InTotals == counted) return;
        int sign = counted ? 1 : -1;
        Add(_scoreCounts, m.Score, sign); Add(_depthCounts, m.Depth, sign); Add(_amplitudeCounts, m.Amplitude, sign);
        m.InTotals = counted;
    }
    private static void Add(int[] totals, int[] counts, int sign = 1)
    {
        for (int i = 0; i < totals.Length; i++) totals[i] += sign * counts[i];
    }
    private bool Excluded(string series) => _series.FirstOrDefault(s => s.Name == series)?.Excluded == true;
    /// <summary>Under the lock, once a series is excluded or taken back: its picks leave the totals or join them again.</summary>
    private void TotalExcluded(WarpTomoSeries s)
    {
        if (_picking.Members.FirstOrDefault(m => m.Series == s.Name) is not { } member || member.InTotals == !s.Excluded) return;
        Total(member, !s.Excluded); PublishPicking();
    }

    /// <summary>
    /// Brings the histograms and counts up to date: subtracts tomograms whose matching is no longer current, then adds
    /// those whose matching is, and counts picks within the applied bounds where they were counted with others. The picks
    /// tables of current matching not read yet are read outside the lock: those of tomograms not in the histograms or not
    /// counted within the applied bounds, and with <paramref name="all"/> every one, so the draft's counts and impact take
    /// every tomogram. One that cannot be read is tried again a minute later.
    /// </summary>
    private void UpdatePicking(CancellationToken token, bool all)
    {
        List<(WarpTomoSeries Series, ulong Key, string Table)> reads; float depth;
        lock (_sync)
        {
            ReconcilePicks();
            DateTime now = Clock();
            var members = _picking.Members.ToDictionary(m => m.Series, StringComparer.Ordinal);
            reads = _series.Where(s => PicksToRead(s, now) && (all || PicksNeeded(s, members))).Select(s => (s, s.Completed["match"], s.MatchTablePath)).ToList();
            if (reads.Count == 0) return;
            depth = PickDepthAngstrom(Settings);
        }
        var read = new List<(WarpTomoSeries Series, ulong Key, PickValues Picks, Exception Error)>();
        foreach (var (s, key, table) in reads)
        {
            token.ThrowIfCancellationRequested();
            try { read.Add((s, key, ReadPicks(table, depth), null)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { read.Add((s, key, null, ex)); }
        }
        lock (_sync)
        {
            DateTime now = Clock(); bool stored = false;
            foreach (var (s, key, picks, error) in read)
            {
                if (!MatchCurrent(s) || s.Completed["match"] != key) continue;
                if (error != null)
                {
                    _picksUnreadable[s.Name] = (key, now);
                    _logger.Warning(error, "Warp Tomo series {Series}: the picks of its matching cannot be read", s.Name);
                    continue;
                }
                _picksUnreadable.Remove(s.Name); _pickValues[s.Name] = (key, picks); stored = true;
            }
            ReconcilePicks();
            // The draft's counts take the picks read, also those of tomograms already counted.
            if (stored) PublishPicking();
        }
    }
    /// <summary>Under the lock: the series' current matching has picks not read yet, and not found unreadable within the last minute.</summary>
    private bool PicksToRead(WarpTomoSeries s, DateTime now) => MatchCurrent(s) && !(_pickValues.TryGetValue(s.Name, out var known) && known.Key == s.Completed["match"])
        && !(_picksUnreadable.TryGetValue(s.Name, out var failed) && failed.Key == s.Completed["match"] && now - failed.At < PicksRetryInterval);
    /// <summary>Under the lock: processing needs the series' picks: its matching is not in the histograms, or not counted within the applied bounds.</summary>
    private bool PicksNeeded(WarpTomoSeries s, IReadOnlyDictionary<string, WarpTomoPickMember> members) =>
        !members.TryGetValue(s.Name, out var m) || _picking.Applied is { } applied && !CountedWithin(m, applied);
    /// <summary>Reads every current matching's picks not read yet, in the background, one reading at a time.</summary>
    public void RequestPicks()
    {
        lock (_sync)
        {
            DateTime now = Clock();
            if (!_series.Any(s => PicksToRead(s, now))) return;
        }
        if (Interlocked.Exchange(ref _picksReading, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try { UpdatePicking(_lifetime.Token, true); Publish(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Warning(ex, "Warp Tomo session {Session}: the picks of template matching could not be read", Identity.Key); }
            finally { Volatile.Write(ref _picksReading, 0); }
        });
    }
    /// <summary>The series' picks counted within <paramref name="applied"/>, of its member in <paramref name="members"/>; null while none are.</summary>
    private static SeriesPicks PicksWithin(IReadOnlyDictionary<string, WarpTomoPickMember> members, string series, WarpTomoScoreBounds applied) =>
        applied != null && members.TryGetValue(series, out var m) && CountedWithin(m, applied) ? new(m.Key, m.WithinKey!.Value) : null;
    /// <summary>The member's picks within <paramref name="applied"/> are counted, with their fingerprint.</summary>
    private static bool CountedWithin(WarpTomoPickMember m, WarpTomoScoreBounds applied) => m.CountedFor == applied.For(m.Series) && m.WithinKey != null;

    /// <summary>
    /// Under the lock: subtracts the members whose matching is no longer current, adds the series with current matching
    /// whose picks were read, and counts them within the applied bounds; a series not counted under them yet has no count.
    /// A change of the matchings counted makes a new version of the draft. While bounds are kept, an export of an earlier
    /// matching whose picks within its bounds the current one has as well is of the current one (see <see cref="FollowExportOrigin"/>).
    /// </summary>
    private void ReconcilePicks()
    {
        bool changed = false, joined = false;
        var bySeries = _series.ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var m in _picking.Members.ToArray())
        {
            if (bySeries.TryGetValue(m.Series, out var s) && MatchCurrent(s) && s.Completed["match"] == m.Key) continue;
            Total(m, false); _picking.Members.Remove(m); changed = joined = true;
            if (s != null) { s.Picks = s.PicksWithinBounds = null; }
        }
        foreach (string name in _pickValues.Keys.Where(name => !bySeries.TryGetValue(name, out var s) || !MatchCurrent(s) || s.Completed["match"] != _pickValues[name].Key).ToArray())
        {
            _pickValues.Remove(name); _draftPicks.Remove(name); _referencePicks.Remove(name);
        }
        if (_picking.Members.Count == 0)
        {
            var i = Settings.Import;
            double depth = Settings.Microscope.PixelSizeAngstrom == null || i.TomogramXAngstrom == null || i.TomogramYAngstrom == null || i.TomogramZAngstrom == null
                ? 1 : Math.Max(1, PickDepthAngstrom(Settings));
            int depthBins = DepthBins(depth, Settings);
            if (_picking.ScoreMaximum != FirstScoreMaximum || _picking.DepthMaximum != depth || _depthCounts.Length != depthBins || _picking.AmplitudeMaximum != FirstAmplitudeMaximum)
            {
                _picking.ScoreMaximum = FirstScoreMaximum; _picking.DepthMaximum = depth; _picking.AmplitudeMaximum = FirstAmplitudeMaximum; changed = true;
                _scoreCounts = new int[ScoreBins(FirstScoreMaximum)]; _depthCounts = new int[depthBins]; _amplitudeCounts = new int[AmplitudeBins];
            }
        }
        var members = _picking.Members.ToDictionary(m => m.Series, StringComparer.Ordinal);
        foreach (var s in _series.Where(MatchCurrent))
        {
            bool read = _pickValues.TryGetValue(s.Name, out var known) && known.Key == s.Completed["match"];
            if (!members.TryGetValue(s.Name, out var member))
            {
                if (!read) continue;
                member = Join(s, known.Key, known.Picks); members[s.Name] = member; changed = joined = true;
            }
            if (_picking.Applied is not { } applied)
            {
                if (read && _picking.Kept != null) changed |= FollowKeptExport(s, member, known.Picks);
                if (member.CountedFor == null && member.WithinKey == null) continue;
                member.CountedFor = member.WithinKey = null; s.PicksWithinBounds = null; changed = true;
            }
            else if (CountedWithin(member, applied)) continue;
            else if (read)
            {
                int[] within = Within(applied, s.Name, known.Picks);
                member.CountedFor = applied.For(s.Name); member.WithinKey = WithinKeyOf(s, member.Key, within, known.Picks); s.PicksWithinBounds = within.Length; changed = true;
            }
            else if (s.PicksWithinBounds != null) { s.PicksWithinBounds = null; changed = true; }
        }
        if (joined) _picking.Version++;
        if (changed) { _seriesChanged = _seriesViewDirty = true; PublishPicking(); }
    }
    /// <summary>Each series' picks last counted within the applied bounds, of the matching made under its key, with their fingerprint.</summary>
    private readonly Dictionary<string, (ulong Key, int[] Within, ulong WithinKey)> _countedPicks = new(StringComparer.Ordinal);
    /// <summary>
    /// Under the lock: the fingerprint of the series' picks <paramref name="within"/> bounds, of the matching made under
    /// <paramref name="key"/>; made only when they are other picks than those last counted and those its export was cut from.
    /// </summary>
    private ulong WithinKeyOf(WarpTomoSeries s, ulong key, int[] within, PickValues picks)
    {
        ulong withinKey;
        if (_countedPicks.TryGetValue(s.Name, out var last) && last.Key == key && last.Within.AsSpan().SequenceEqual(within)) withinKey = last.WithinKey;
        else if (s.ExportOrigin is { WithinKey: { } exported } origin && origin.MatchKey == key && Within(origin.BoundsFor(s.Name), s.Name, picks).AsSpan().SequenceEqual(within))
            withinKey = exported;
        else { withinKey = WithinKey(within, picks); Interlocked.Increment(ref _pickKeysMade); }
        _countedPicks[s.Name] = (key, within, withinKey);
        return withinKey;
    }
    /// <summary>The matching each series' export was last compared with while bounds are kept.</summary>
    private readonly Dictionary<string, ulong> _keptExportsCompared = new(StringComparer.Ordinal);
    /// <summary>
    /// Under the lock, while bounds are kept: the series' export current within them, of an earlier matching, is of its
    /// current matching once that has the same picks within the export's bounds. Each matching is compared once.
    /// </summary>
    private bool FollowKeptExport(WarpTomoSeries s, WarpTomoPickMember m, PickValues picks)
    {
        if (s.ExportOrigin is not { WithinKey: { } exported } origin || origin.MatchKey == m.Key || !ExportCurrent(s, Settings)
            || _keptExportsCompared.TryGetValue(s.Name, out ulong compared) && compared == m.Key) return false;
        _keptExportsCompared[s.Name] = m.Key;
        Interlocked.Increment(ref _pickKeysMade);
        if (WithinKey(Within(origin.BoundsFor(s.Name), s.Name, picks), picks) != exported) return false;
        s.ExportOrigin = origin with { MatchKey = m.Key, Template = WarpTomoTemplateIdentity.Of(_template) };
        return true;
    }
    /// <summary>
    /// The picks within the bounds for <paramref name="series"/> (indices into <paramref name="p"/>, in table order), and
    /// their fingerprint: of each one's row and every value of it the export takes or counts, so picks that did not change
    /// keep it.
    /// </summary>
    internal static (int[] Within, ulong Key) WithinPicks(WarpTomoScoreBounds bounds, string series, PickValues p)
    {
        int[] within = Within(bounds, series, p);
        return (within, WithinKey(within, p));
    }
    /// <summary>The fingerprint of the picks <paramref name="within"/> (indices into <paramref name="p"/>; see <see cref="WithinPicks"/>).</summary>
    private static ulong WithinKey(int[] within, PickValues p)
    {
        float[] Take(float[] values) => [.. within.Select(i => values[i])];
        return StageKey.Fingerprint(new
        {
            Rows = within.Select(i => p.Rows[i]).ToArray(), Score = Take(p.Score), Depth = Take(p.Depth), Amplitude = Take(p.Amplitude),
            X = Take(p.X), Y = Take(p.Y), Z = Take(p.Z), Rot = Take(p.Rot), Tilt = Take(p.Tilt), Psi = Take(p.Psi)
        });
    }
    /// <summary>The picks within the bounds for <paramref name="series"/>, as indices into <paramref name="p"/>.</summary>
    private static int[] Within(WarpTomoScoreBounds bounds, string series, PickValues p) =>
        Enumerable.Range(0, p.Score.Length).Where(i => bounds.Contains(series, p.Score[i], p.Depth[i], p.Amplitude[i])).ToArray();
    /// <summary>
    /// Under the lock: adds a series' picks, first extending the score range by whole σ until its largest score fits, with
    /// empty bins appended to the members' counts, and doubling the amplitude range until its largest value fits, the
    /// members' counts with it; depths are counted over the tomogram's.
    /// </summary>
    /// <summary>The <paramref name="values"/> (those at <paramref name="only"/>, when given) in <paramref name="bins"/> bins over 0 … <paramref name="maximum"/>.</summary>
    private static int[] Binned(float[] values, int[] only, double maximum, int bins)
    {
        var counts = new int[bins];
        if (only == null) foreach (float v in values) counts[GrowingAxis.Bin(v, maximum, bins)]++;
        else foreach (int i in only) counts[GrowingAxis.Bin(values[i], maximum, bins)]++;
        return counts;
    }
    private WarpTomoPickMember Join(WarpTomoSeries s, ulong key, PickValues picks)
    {
        var p = _picking;
        double topScore = picks.Score.DefaultIfEmpty(0).Max();
        if (topScore >= p.ScoreMaximum)
        {
            p.ScoreMaximum = Math.Floor(topScore) + 1;
            int bins = ScoreBins(p.ScoreMaximum);
            Array.Resize(ref _scoreCounts, bins);
            foreach (var m in p.Members) { var c = m.Score; Array.Resize(ref c, bins); m.Score = c; }
        }
        double amplitudeMax = p.AmplitudeMaximum, topAmplitude = picks.Amplitude.DefaultIfEmpty(0).Max();
        int times = 0;
        while (topAmplitude >= amplitudeMax) { amplitudeMax *= 2; times++; }
        if (times > 0)
        {
            _amplitudeCounts = GrowingAxis.Doubled(_amplitudeCounts, AmplitudeBins, 1, times);
            foreach (var m in p.Members) m.Amplitude = GrowingAxis.Doubled(m.Amplitude, AmplitudeBins, 1, times);
            p.AmplitudeMaximum = amplitudeMax;
        }
        if (picks.Rejected > 0)
            _logger.Warning("Warp Tomo series {Series}: {Rejected} of its matching's picks have no finite score or amplitude, or lie outside the volume, and are left out", s.Name, picks.Rejected);
        var member = new WarpTomoPickMember
        {
            Series = s.Name, Key = key, Picks = picks.Score.Length,
            Score = Binned(picks.Score, null, p.ScoreMaximum, _scoreCounts.Length), Depth = Binned(picks.Depth, null, p.DepthMaximum, _depthCounts.Length),
            Amplitude = Binned(picks.Amplitude, null, p.AmplitudeMaximum, AmplitudeBins)
        };
        Total(member, !s.Excluded); _picking.Members.Add(member); s.Picks = member.Picks;
        return member;
    }

    /// <summary>
    /// A member's picks within the draft (indices into its picks, in table order) and within the bounds in effect (null
    /// without them), binned over the session's axes as its own counts are; made for these draft, bounds and axes.
    /// </summary>
    private sealed record DraftPicks(ulong Key, WarpTomoScoreBounds Draft, WarpTomoScoreBounds Reference, (double, double, int, double) Axes, int[] Within, int[] WithinReference,
        int[] Score, int[] Depth, int[] Amplitude);
    private readonly Dictionary<string, DraftPicks> _draftPicks = new(StringComparer.Ordinal);
    /// <summary>Each member's picks within the bounds in effect, for the bounds and matching they were found for.</summary>
    private readonly Dictionary<string, (ulong Key, WarpTomoScoreBounds Bounds, int[] Within)> _referencePicks = new(StringComparer.Ordinal);

    /// <summary>Under the lock: the member's picks within the draft; null while its picks are not read.</summary>
    private DraftPicks DraftPicksOf(WarpTomoPickMember m)
    {
        if (!_pickValues.TryGetValue(m.Series, out var known) || known.Key != m.Key) return null;
        var p = _picking; var reference = p.Applied ?? p.Kept; var axes = (p.ScoreMaximum, p.DepthMaximum, _depthCounts.Length, p.AmplitudeMaximum);
        if (_draftPicks.TryGetValue(m.Series, out var cached) && cached.Key == m.Key && ReferenceEquals(cached.Draft, p.Draft) && ReferenceEquals(cached.Reference, reference)
            && cached.Axes == axes) return cached;
        var picks = known.Picks;
        int[] within = Within(p.Draft, m.Series, picks);
        var draft = new DraftPicks(m.Key, p.Draft, reference, axes, within, reference == null ? null : ReferencePicksOf(m, reference, picks),
            Binned(picks.Score, within, p.ScoreMaximum, _scoreCounts.Length), Binned(picks.Depth, within, p.DepthMaximum, _depthCounts.Length),
            Binned(picks.Amplitude, within, p.AmplitudeMaximum, AmplitudeBins));
        _draftPicks[m.Series] = draft;
        return draft;
    }
    /// <summary>Under the lock: the member's picks within <paramref name="bounds"/>.</summary>
    private int[] ReferencePicksOf(WarpTomoPickMember m, WarpTomoScoreBounds bounds, PickValues picks)
    {
        if (_referencePicks.TryGetValue(m.Series, out var cached) && cached.Key == m.Key && ReferenceEquals(cached.Bounds, bounds)) return cached.Within;
        int[] within = Within(bounds, m.Series, picks);
        _referencePicks[m.Series] = (m.Key, bounds, within);
        return within;
    }

    /// <summary>
    /// Under the lock: the totals are of the series not excluded. What applying the draft does to a series' particle
    /// export is decided from the picks the export was cut from: one current stays as it is when it was cut from the same
    /// matching's picks the draft keeps, and is redone otherwise; without applied bounds, one not current is started.
    /// </summary>
    private void PublishPicking()
    {
        var p = _picking; var reference = p.Applied ?? p.Kept; var settings = Settings;
        var totalled = p.Members.Where(m => m.InTotals).ToArray();
        var numbers = new Dictionary<string, (WarpTomoSeries Series, int Number)>(StringComparer.Ordinal);
        for (int i = 0; i < _series.Count; i++) numbers[_series[i].Name] = (_series[i], i + 1);
        int[] score = new int[_scoreCounts.Length], depth = new int[_depthCounts.Length], amplitude = new int[AmplitudeBins];
        long? withinDraft = 0, withinReference = reference == null ? null : 0;
        int redo = 0, start = 0;
        bool exporting = !StageOff(settings, "export");
        var rows = new List<WarpTomoTomogramPicking>();
        foreach (var m in p.Members)
        {
            if (!numbers.TryGetValue(m.Series, out var x)) continue;
            var s = x.Series; var d = DraftPicksOf(m);
            rows.Add(new(s.Name, x.Number, m.Key, m.Picks, d?.Within.Length, d?.WithinReference?.Length, p.Draft.OwnMinimumScore(s.Name), reference?.OwnMinimumScore(s.Name),
                s.Excluded, s.Stages.GetValueOrDefault("export"), s.ThumbnailPath));
            if (!m.InTotals || d == null) continue;
            Add(score, d.Score); Add(depth, d.Depth); Add(amplitude, d.Amplitude);
            withinDraft += d.Within.Length; withinReference += d.WithinReference?.Length;
            if (!exporting) continue;
            // A current export is within the bounds in effect: applied, or kept with its own bounds.
            if (ExportCurrent(s, settings)) { if (s.ExportOrigin.MatchKey != m.Key || !d.Within.AsSpan().SequenceEqual(d.WithinReference)) redo++; }
            else if (p.Applied == null) start++;
        }
        var counted = p.Members.Select(m => m.Series).ToHashSet(StringComparer.Ordinal);
        int unread = totalled.Count(m => DraftPicksOf(m) == null) + _series.Count(s => !s.Excluded && MatchCurrent(s) && !counted.Contains(s.Name));
        if (totalled.Any(m => DraftPicksOf(m) == null)) withinDraft = withinReference = null;
        rows.Sort((a, b) => a.Number.CompareTo(b.Number));
        _pickingStatus = new()
        {
            Score = new(p.ScoreMaximum, (int[])_scoreCounts.Clone()), Depth = new(p.DepthMaximum, (int[])_depthCounts.Clone()), Amplitude = new(p.AmplitudeMaximum, (int[])_amplitudeCounts.Clone()),
            DraftScore = score, DraftDepth = depth, DraftAmplitude = amplitude, Tomograms = totalled.Length, Picks = totalled.Sum(m => (long)m.Picks),
            Draft = p.Draft, DraftVersion = p.Version, Applied = p.Applied, Kept = p.Kept, KeptBy = p.Kept == null ? [] : SinceApplied(),
            PicksWithinBounds = CountedWithinBounds(totalled), PicksWithinDraft = withinDraft, PicksWithinReference = withinReference,
            ExcludedTomograms = p.Members.Count - totalled.Length, TomogramRows = rows, Impact = new(redo, start, unread)
        };
    }
    private (WarpTomoSettings Under, WarpTomoSettings Now, ulong? Key, int History, IReadOnlyList<WarpTomoNetChange> Changes) _sinceApplied;
    /// <summary>Under the lock: the settings changed since the bounds were last applied that, set back alone, give another session matching key (<see cref="NetChanges"/>).</summary>
    private IReadOnlyList<WarpTomoNetChange> SinceApplied()
    {
        var then = _picking.AppliedUnder; var now = Settings; ulong? key = _sessionMatchKey;
        if (then == null) return [];
        if (ReferenceEquals(_sinceApplied.Under, then) && ReferenceEquals(_sinceApplied.Now, now) && _sinceApplied.Key == key && _sinceApplied.History == _history.Count)
            return _sinceApplied.Changes;
        var c = _checkpoint; ulong hand = HandInputs(c, s => s.HandKey);
        ulong? KeyUnder(WarpTomoSettings s) => SessionMatchKey(s, CheckpointAxis(s.Checkpoint, c), CheckpointFlipped(s.Checkpoint, c, hand) ?? c.KeptFlipped, TemplateFingerprint(s));
        var changes = NetChanges(then, now, setBack => KeyUnder(setBack) != key);
        _sinceApplied = (then, now, key, _history.Count, changes);
        return changes;
    }
    /// <summary>Under the lock: the picks within the applied bounds of the members given, once each is counted under them; null otherwise.</summary>
    private long? CountedWithinBounds(IEnumerable<WarpTomoPickMember> members)
    {
        if (_picking.Applied is not { } applied) return null;
        long within = 0;
        foreach (var m in members)
        {
            if (!CountedWithin(m, applied) || _series.FirstOrDefault(s => s.Name == m.Series)?.PicksWithinBounds is not { } counted) return null;
            within += counted;
        }
        return within;
    }

    /// <summary>One tomogram's histograms over the session's axes; null when its matching is not counted.</summary>
    public (WarpTomoPickAxis Score, WarpTomoPickAxis Depth, WarpTomoPickAxis Amplitude)? TomogramPicking(string series)
    {
        lock (_sync)
            return _picking.Members.FirstOrDefault(m => m.Series == series) is { } m
                ? (new(_picking.ScoreMaximum, (int[])m.Score.Clone()), new(_picking.DepthMaximum, (int[])m.Depth.Clone()), new(_picking.AmplitudeMaximum, (int[])m.Amplitude.Clone()))
                : null;
    }
    /// <summary>
    /// One tomogram's picks for Inspect picking (see <see cref="WarpTomoTomogramPicks"/>); its picks within the draft are
    /// empty while its picks are not read; null when its matching is not counted.
    /// </summary>
    public WarpTomoTomogramPicks InspectTomogram(string series)
    {
        lock (_sync)
        {
            if (_picking.Members.FirstOrDefault(m => m.Series == series) is not { } m) return null;
            var (score, depth, amplitude) = TomogramPicking(series)!.Value;
            if (DraftPicksOf(m) is not { } d) return new(score, depth, amplitude, new int[score.Counts.Length], new int[depth.Counts.Length], new int[AmplitudeBins], null, null);
            var picks = _pickValues[series].Picks;
            int[] kept = d.WithinReference == null ? d.Within : d.Within.Intersect(d.WithinReference).ToArray();
            int[] gained = d.WithinReference == null ? [] : d.Within.Except(d.WithinReference).ToArray();
            return new(score, depth, amplitude, (int[])d.Score.Clone(), (int[])d.Depth.Clone(), (int[])d.Amplitude.Clone(), PicksOf(picks, kept), PicksOf(picks, gained));
        }
    }
    private static WarpTomoPicks PicksOf(PickValues p, int[] indices)
    {
        float[] Take(float[] values) => [.. indices.Select(i => values[i])];
        return new(Take(p.X), Take(p.Y), Take(p.Z), Take(p.Rot), Take(p.Tilt), Take(p.Psi), Take(p.Score));
    }

    /// <summary>
    /// The series' picks within the applied bounds: positions as fractions of the volume along X, Y and Z, angles (rot,
    /// tilt, psi, °) and scores (σ); null while there are no applied bounds or its current matching's picks are not read.
    /// </summary>
    public WarpTomoPicks PicksWithinBounds(string series)
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (_picking.Applied is not { } applied || !MatchCurrent(s) || !_pickValues.TryGetValue(series, out var known) || known.Key != s.Completed["match"]) return null;
            return PicksOf(known.Picks, Within(applied, series, known.Picks));
        }
    }

    /// <summary>Replaces the draft score bounds, its tomograms' own minimum scores included. Returns the draft's new version.</summary>
    public int SetScoreBounds(WarpTomoScoreBounds draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return EditBounds(_ => draft);
    }
    /// <summary>Sets one metric's limits in the draft, null for an open one; the other metrics stay as they are. Returns the draft's new version.</summary>
    public int SetScoreRange(WarpTomoPickMetric metric, double? min, double? max) => EditBounds(d => d.With(metric, min, max));
    /// <summary>Sets a tomogram's own minimum score in the draft; null takes the session's again. Returns the draft's new version.</summary>
    public int SetTomogramMinimumScore(string series, double? minimum)
    {
        if (minimum is { } m && !double.IsFinite(m)) throw new ArgumentException("A minimum score must be a number.");
        return EditBounds(d =>
        {
            var own = new Dictionary<string, double>(d.TomogramMinimumScores);
            if (minimum is { } value) own[series] = value; else own.Remove(series);
            return d with { TomogramMinimumScores = own };
        });
    }
    /// <summary>Takes the draft back to the bounds in effect: the applied ones, or the kept ones; open without either. Returns the draft's new version.</summary>
    public int RevertScoreBounds() => EditBounds(_ => _picking.Applied ?? _picking.Kept ?? new());
    /// <summary>Under the lock: makes the draft anew from the one now; the picks not read yet are read to count it.</summary>
    private int EditBounds(Func<WarpTomoScoreBounds, WarpTomoScoreBounds> edit)
    {
        int version;
        lock (_sync)
        {
            var draft = edit(_picking.Draft);
            if (BoundsProblem(draft) is { } problem) throw new ArgumentException(problem);
            if (draft.TomogramMinimumScores.Keys.FirstOrDefault(name => _series.All(s => s.Name != name)) is { } unknown) throw new ArgumentException($"There is no series {unknown}.");
            _picking.Draft = draft with { TomogramMinimumScores = new Dictionary<string, double>(draft.TomogramMinimumScores) };
            version = ++_picking.Version; PublishPicking(); _stateFile.MarkChanged();
        }
        RequestPicks(); Publish();
        return version;
    }
    /// <summary>
    /// Applies the draft score bounds of <paramref name="version"/>, the one whose impact was shown, under the session's
    /// current matching key; a draft edited since, matchings counted since, or bounds kept since, are refused. The picks
    /// within them are counted per tomogram from the picks read; tables not read yet are read by processing, or in the
    /// background. Kept in the history with the particle exports it redoes or starts, the tomograms whose picks are not
    /// read yet among them.
    /// </summary>
    public WarpTomoImpact ApplyScoreBounds(int version, string by = "")
    {
        WarpTomoImpact impact;
        lock (_sync)
        {
            if (_seriesChanged) DecideSeries(Clock());
            if (version != _picking.Version) throw new InvalidOperationException("The score bounds changed meanwhile; review them and apply again.");
            if (_picking.Members.Count == 0 || _sessionMatchKey == null) throw new InvalidOperationException("Score bounds apply once a tomogram is matched.");
            PublishPicking();
            var i = _pickingStatus.Impact;
            int exports = StageOff(Settings, "export") ? 0 : i.Redo + i.Start + i.Unread;
            impact = WarpTomoImpact.None with { Redo = exports > 0 ? [new("export", false, RunsOn("export"), exports)] : [], ReexportedSeries = exports };
            var bounds = _picking.Draft;
            _picking.Applied = bounds; _picking.AppliedMatchKey = _sessionMatchKey; _picking.AppliedUnder = Settings; _picking.Kept = null;
            _picking.Version++; _seriesChanged = true;
            RecordSeriesAction(by, $"Applied score bounds: {bounds.Text}", impact);
            ReconcilePicks(); PublishPicking(); Commanded(); PublishSetup();
        }
        RequestPicks(); Publish();
        return impact;
    }
    private static string BoundsProblem(WarpTomoScoreBounds b)
    {
        static bool Finite(double? v) => v is not { } x || double.IsFinite(x);
        if (!new[] { b.MinScore, b.MaxScore, b.MinDepthAngstrom, b.MaxDepthAngstrom, b.MinAmplitude, b.MaxAmplitude }.All(Finite)) return "Score bounds must be numbers.";
        if (b.MinScore > b.MaxScore || b.MinDepthAngstrom > b.MaxDepthAngstrom || b.MinAmplitude > b.MaxAmplitude) return "A lower bound cannot exceed its upper bound.";
        if (b.TomogramMinimumScores.FirstOrDefault(t => !double.IsFinite(t.Value) || t.Value > b.MaxScore) is { Key: not null } own)
            return $"{own.Key}'s minimum score cannot exceed the maximum score.";
        return null;
    }
}
