using Refund.Services.LiveSession;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The picks of template matching: histograms over every tomogram with current matching, of score (σ), depth along Z
/// (voxels) and amplitude, each from 0: score and amplitude over a range that doubles as larger values come in
/// (<see cref="GrowingAxis"/>), depth over the matching volume's. A pick without a finite score or amplitude, or outside
/// the volume, is not one. A tomogram's counts are added once its matching is current and subtracted when it no longer
/// is, from the counts kept for it, so the histograms always equal a count of the current picks tables. Score bounds are
/// drafted, then applied: the picks within the applied bounds are counted per tomogram. Once the session's matching keys
/// are other than those the bounds were applied under, they are kept without being applied, until applied again.
/// </summary>
public sealed partial class WarpTomoSession
{
    internal const int PickBins = 64;
    /// <summary>The axes' first ranges: score σ and amplitude; depth is the matching volume's.</summary>
    internal const double FirstScoreMaximum = 8, FirstAmplitudeMaximum = 2;
    private static readonly TimeSpan PicksRetryInterval = TimeSpan.FromSeconds(60);

    // Saved with the state; the totals are its members' sums. Under the lock.
    private WarpTomoPickingState _picking = new();
    private int[] _scoreCounts = new int[PickBins], _depthCounts = new int[PickBins], _amplitudeCounts = new int[PickBins];
    /// <summary>The key a series' matching takes from the session alone (the template, settings and checkpoint); null while it has none.</summary>
    private ulong? _sessionMatchKey;
    /// <summary>The picks read of each series' matching, by series, with the key it was made under; not saved.</summary>
    private readonly Dictionary<string, (ulong Key, PickValues Picks)> _pickValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ulong Key, DateTime At)> _picksUnreadable = new(StringComparer.Ordinal);
    private WarpTomoPickingStatus _pickingStatus = WarpTomoPickingStatus.Empty;
    public WarpTomoPickingStatus Picking => _pickingStatus;

    /// <summary>Under the lock: the series' matching is current.</summary>
    private bool MatchCurrent(WarpTomoSeries s) => s.State == WarpTomoSeriesState.Imported && KeyCurrent(s, "match");
    /// <summary>
    /// Under the lock, as the stages are decided: once the session's matching key is other than the one the bounds were
    /// applied under, they are kept but no longer applied. A series matched anew on its own leaves them applied.
    /// </summary>
    private void KeepBoundsIfMatchingChanged()
    {
        if (_picking.Applied == null || _sessionMatchKey is not { } key || key == _picking.AppliedMatchKey) return;
        _picking.Kept = _picking.Applied; _picking.Applied = null; _picking.AppliedMatchKey = null; _seriesChanged = true;
        _logger.Information("Warp Tomo session {Session}: template matching is made anew; the score bounds are kept but no longer applied", Identity.Key);
        ReconcilePicks();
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
        _picking.Members = !Range(_picking.ScoreMaximum) || !Range(_picking.DepthMaximum) || !Range(_picking.AmplitudeMaximum) ? []
            : (_picking.Members ?? []).Where(m => m.Score?.Length == PickBins && m.Depth?.Length == PickBins && m.Amplitude?.Length == PickBins && named.Add(m.Series)).ToList();
        foreach (var m in _picking.Members) Count(m, 1);
    }
    private void Count(WarpTomoPickMember m, int sign)
    {
        for (int i = 0; i < PickBins; i++) { _scoreCounts[i] += sign * m.Score[i]; _depthCounts[i] += sign * m.Depth[i]; _amplitudeCounts[i] += sign * m.Amplitude[i]; }
    }

    /// <summary>
    /// Brings the histograms and counts up to date: subtracts tomograms whose matching is no longer current, then adds
    /// those whose matching is, and counts picks within the applied bounds where they were counted with others. Picks
    /// tables not read yet are read outside the lock; one that cannot be read is tried again a minute later.
    /// </summary>
    private void UpdatePicking(CancellationToken token)
    {
        List<(WarpTomoSeries Series, ulong Key, string Table)> reads; int depth;
        lock (_sync)
        {
            ReconcilePicks();
            DateTime now = Clock();
            reads = _series.Where(s => MatchCurrent(s) && NeedsPicks(s) && !(_pickValues.TryGetValue(s.Name, out var known) && known.Key == s.Completed["match"])
                    && !(_picksUnreadable.TryGetValue(s.Name, out var failed) && failed.Key == s.Completed["match"] && now - failed.At < PicksRetryInterval))
                .Select(s => (s, s.Completed["match"], s.MatchTablePath)).ToList();
            if (reads.Count == 0) return;
            depth = MatchDepthVoxels(Settings);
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
            DateTime now = Clock();
            foreach (var (s, key, picks, error) in read)
            {
                if (!MatchCurrent(s) || s.Completed["match"] != key) continue;
                if (error != null)
                {
                    _picksUnreadable[s.Name] = (key, now);
                    _logger.Warning(error, "Warp Tomo series {Series}: the picks of its matching cannot be read", s.Name);
                    continue;
                }
                _picksUnreadable.Remove(s.Name); _pickValues[s.Name] = (key, picks);
            }
            ReconcilePicks();
        }
    }
    /// <summary>Under the lock: the series' picks are needed, to join the histograms or to count them within the applied bounds.</summary>
    private bool NeedsPicks(WarpTomoSeries s) => _picking.Members.FirstOrDefault(m => m.Series == s.Name) is not { } member
        || _picking.Applied is { } applied && member.CountedFor != applied.For(s.Name);

    /// <summary>
    /// Under the lock: subtracts the members whose matching is no longer current, adds the series with current matching
    /// whose picks were read, and counts them within the applied bounds; a series not counted under them yet has no count.
    /// </summary>
    private void ReconcilePicks()
    {
        bool changed = false;
        var bySeries = _series.ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var m in _picking.Members.ToArray())
        {
            if (bySeries.TryGetValue(m.Series, out var s) && MatchCurrent(s) && s.Completed["match"] == m.Key) continue;
            Count(m, -1); _picking.Members.Remove(m); changed = true;
            if (s != null) { s.Picks = s.PicksWithinBounds = null; }
        }
        foreach (string name in _pickValues.Keys.Where(name => !bySeries.TryGetValue(name, out var s) || !MatchCurrent(s) || s.Completed["match"] != _pickValues[name].Key).ToArray())
            _pickValues.Remove(name);
        if (_picking.Members.Count == 0)
        {
            var i = Settings.Import;
            double depth = Settings.Microscope.PixelSizeAngstrom == null || i.TomogramXAngstrom == null || i.TomogramYAngstrom == null || i.TomogramZAngstrom == null
                ? 1 : Math.Max(1, MatchDepthVoxels(Settings));
            if (_picking.ScoreMaximum != FirstScoreMaximum || _picking.DepthMaximum != depth || _picking.AmplitudeMaximum != FirstAmplitudeMaximum)
            {
                _picking.ScoreMaximum = FirstScoreMaximum; _picking.DepthMaximum = depth; _picking.AmplitudeMaximum = FirstAmplitudeMaximum; changed = true;
            }
        }
        var members = _picking.Members.ToDictionary(m => m.Series, StringComparer.Ordinal);
        foreach (var s in _series.Where(MatchCurrent))
        {
            bool read = _pickValues.TryGetValue(s.Name, out var known) && known.Key == s.Completed["match"];
            if (!members.TryGetValue(s.Name, out var member))
            {
                if (!read) continue;
                member = Join(s, known.Key, known.Picks); members[s.Name] = member; changed = true;
            }
            ulong? bounds = _picking.Applied?.For(s.Name);
            if (member.CountedFor == bounds) continue;
            if (_picking.Applied is not { } applied) { member.CountedFor = null; s.PicksWithinBounds = null; changed = true; }
            else if (read) { member.CountedFor = bounds; s.PicksWithinBounds = Within(applied, s.Name, known.Picks); changed = true; }
            else if (s.PicksWithinBounds != null) { s.PicksWithinBounds = null; changed = true; }
        }
        if (changed) { _seriesChanged = _seriesViewDirty = true; PublishPicking(); }
    }
    private static int Within(WarpTomoScoreBounds bounds, string series, PickValues p)
    {
        int within = 0;
        for (int i = 0; i < p.Score.Length; i++) if (bounds.Contains(series, p.Score[i], p.Depth[i], p.Amplitude[i])) within++;
        return within;
    }
    /// <summary>
    /// Under the lock: adds a series' picks, first doubling the score and amplitude ranges until their largest value fits,
    /// the members' counts with them; depths are counted over the matching volume's.
    /// </summary>
    private WarpTomoPickMember Join(WarpTomoSeries s, ulong key, PickValues picks)
    {
        int[] Fit(float[] values, Func<double> maximum, Action<double> setMaximum, ref int[] totals, Func<WarpTomoPickMember, int[]> get, Action<WarpTomoPickMember, int[]> set)
        {
            double max = maximum(), incoming = values.DefaultIfEmpty(0).Max();
            int times = 0;
            while (incoming >= max) { max *= 2; times++; }
            if (times > 0)
            {
                totals = GrowingAxis.Doubled(totals, PickBins, 1, times);
                foreach (var m in _picking.Members) set(m, GrowingAxis.Doubled(get(m), PickBins, 1, times));
                setMaximum(max);
            }
            return Counts(values, max);
        }
        static int[] Counts(float[] values, double maximum)
        {
            var counts = new int[PickBins];
            foreach (float v in values) counts[GrowingAxis.Bin(v, maximum, PickBins)]++;
            return counts;
        }
        if (picks.Rejected > 0)
            _logger.Warning("Warp Tomo series {Series}: {Rejected} of its matching's picks have no finite score or amplitude, or lie outside the volume, and are left out", s.Name, picks.Rejected);
        var p = _picking;
        var member = new WarpTomoPickMember
        {
            Series = s.Name, Key = key, Picks = picks.Score.Length,
            Score = Fit(picks.Score, () => p.ScoreMaximum, v => p.ScoreMaximum = v, ref _scoreCounts, m => m.Score, (m, c) => m.Score = c),
            Depth = Counts(picks.Depth, p.DepthMaximum),
            Amplitude = Fit(picks.Amplitude, () => p.AmplitudeMaximum, v => p.AmplitudeMaximum = v, ref _amplitudeCounts, m => m.Amplitude, (m, c) => m.Amplitude = c)
        };
        Count(member, 1); _picking.Members.Add(member); s.Picks = member.Picks;
        return member;
    }

    /// <summary>Under the lock.</summary>
    private void PublishPicking()
    {
        var p = _picking;
        _pickingStatus = new(new(p.ScoreMaximum, (int[])_scoreCounts.Clone()), new(p.DepthMaximum, (int[])_depthCounts.Clone()), new(p.AmplitudeMaximum, (int[])_amplitudeCounts.Clone()),
            p.Members.Count, p.Members.Sum(m => (long)m.Picks), p.Draft, p.Applied, p.Kept, CountedWithinBounds());
    }
    /// <summary>Under the lock: the picks within the applied bounds, once every tomogram is counted under them; null otherwise.</summary>
    private long? CountedWithinBounds()
    {
        if (_picking.Applied is not { } applied) return null;
        long within = 0;
        foreach (var m in _picking.Members)
        {
            if (m.CountedFor != applied.For(m.Series) || _series.FirstOrDefault(s => s.Name == m.Series)?.PicksWithinBounds is not { } counted) return null;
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

    /// <summary>Replaces the draft score bounds, its tomograms' own minimum scores included.</summary>
    public void SetScoreBounds(WarpTomoScoreBounds draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (BoundsProblem(draft) is { } problem) throw new ArgumentException(problem);
        lock (_sync)
        {
            if (draft.TomogramMinimumScores.Keys.FirstOrDefault(name => _series.All(s => s.Name != name)) is { } unknown) throw new ArgumentException($"There is no series {unknown}.");
            _picking.Draft = draft with { TomogramMinimumScores = new Dictionary<string, double>(draft.TomogramMinimumScores) };
            _seriesChanged = true; PublishPicking(); Commanded();
        }
        Publish();
    }
    /// <summary>Sets a tomogram's own minimum score in the draft; null takes the session's again.</summary>
    public void SetTomogramMinimumScore(string series, double? minimum)
    {
        if (minimum is { } m && !double.IsFinite(m)) throw new ArgumentException("A minimum score must be a number.");
        lock (_sync)
        {
            SeriesNamed(series);
            var own = new Dictionary<string, double>(_picking.Draft.TomogramMinimumScores);
            if (minimum is { } value) own[series] = value; else own.Remove(series);
            var draft = _picking.Draft with { TomogramMinimumScores = own };
            if (BoundsProblem(draft) is { } problem) throw new ArgumentException(problem);
            _picking.Draft = draft; _seriesChanged = true; PublishPicking(); Commanded();
        }
        Publish();
    }
    /// <summary>
    /// Applies the draft score bounds under the session's current matching key. The picks within them are counted per
    /// tomogram from the picks read; tables not read yet are read by processing, or in the background while it is stopped.
    /// </summary>
    public void ApplyScoreBounds()
    {
        bool running;
        lock (_sync)
        {
            if (_picking.Members.Count == 0 || _sessionMatchKey == null) throw new InvalidOperationException("Score bounds apply once a tomogram is matched.");
            _picking.Applied = _picking.Draft; _picking.AppliedMatchKey = _sessionMatchKey; _picking.Kept = null; _seriesChanged = true;
            ReconcilePicks(); PublishPicking(); Commanded(); running = Running;
        }
        if (!running)
            _ = Task.Run(() =>
            {
                try { UpdatePicking(_lifetime.Token); Publish(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _logger.Warning(ex, "Warp Tomo session {Session}: the picks within the score bounds could not be counted", Identity.Key); }
            });
        Publish();
    }
    private static string BoundsProblem(WarpTomoScoreBounds b)
    {
        static bool Finite(double? v) => v is not { } x || double.IsFinite(x);
        if (!new[] { b.MinScore, b.MaxScore, b.MinDepthVoxels, b.MaxDepthVoxels, b.MinAmplitude, b.MaxAmplitude }.All(Finite)) return "Score bounds must be numbers.";
        if (b.MinScore > b.MaxScore || b.MinDepthVoxels > b.MaxDepthVoxels || b.MinAmplitude > b.MaxAmplitude) return "A lower bound cannot exceed its upper bound.";
        if (b.TomogramMinimumScores.FirstOrDefault(t => !double.IsFinite(t.Value) || t.Value > b.MaxScore) is { Key: not null } own)
            return $"{own.Key}'s minimum score cannot exceed the maximum score.";
        return null;
    }
}
