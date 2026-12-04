using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The tilt axis &amp; defocus handedness checkpoint. Values the settings know are taken as they are; the others are
/// estimated from the first imported series (its members): the axis as the consensus of the members' searched
/// alignments, the handedness from the members' alignments made with that axis fixed. While an estimate is pending, only
/// members align and nothing after alignment runs; every series then aligns with the axis fixed and goes on with the
/// handedness. A member's data changing (its import without tilt edits), or a member lost and replaced, makes only the
/// handedness stale; Re-estimate and another starting or known axis restart the checkpoint.
/// </summary>
public sealed partial class WarpTomoSession
{
    // Under the lock.
    private WarpTomoCheckpointState _checkpoint = new();
    private (ulong Inputs, string[] Members)? _handDue;
    private readonly Dictionary<WarpTomoSeries, SeriesKeyInputs> _keyInputs = new(ReferenceEqualityComparer.Instance);
    private volatile WarpTomoCheckpointStatus _checkpointStatus = WarpTomoCheckpointStatus.Unknown;
    public WarpTomoCheckpointStatus Checkpoint => _checkpointStatus;

    /// <summary>
    /// Drops the checkpoint's estimates and makes them anew, from other imported series before the earlier members, which
    /// alone would likely give the same estimates again; once the acquisition has ended they are all there is.
    /// </summary>
    public void ReEstimateCheckpoint()
    {
        lock (_sync)
        {
            RestartCheckpoint(_checkpoint.Members); _seriesChanged = true; DecideSeries(Clock()); Save();
        }
        Publish();
    }

    /// <summary>Estimates the defocus handedness again after its estimate failed, from the same members and alignments.</summary>
    public void RetryDefocusHandedness()
    {
        lock (_sync) { _checkpoint.HandednessError = ""; _checkpoint.HandednessErrorInputs = null; _seriesChanged = true; Commanded(); }
        Publish();
    }

    private void RestartCheckpoint(IReadOnlyList<string> previous)
    {
        var c = _checkpoint;
        c.Generation++; c.Members = []; c.Previous = [.. previous]; c.AxisDegrees = null; c.AxisMembers = []; c.AxisProblem = "";
        c.Handedness = null; c.HandednessError = ""; c.HandednessErrorInputs = null;
    }

    /// <summary>Under the lock: the checkpoint, and each imported series' stage keys, statuses and the stages it makes next.</summary>
    private void DecideStages(DateTime now)
    {
        var settings = Settings; var cp = settings.Checkpoint; var c = _checkpoint;
        bool knownAxis = cp.TiltAxis == WarpTomoAxisSource.Known, knownHand = cp.DefocusHandedness != WarpTomoHandedness.Estimate;
        ulong basis = StageKey.Fingerprint(new { cp.TiltAxis, Known = knownAxis ? cp.KnownAxisDegrees : null, Starting = knownAxis ? null : cp.StartingAxisDegrees });
        if (c.Basis != basis)
        {
            if (c.Members.Count > 0 || c.AxisDegrees != null || c.AxisProblem.Length > 0 || c.Handedness != null || c.HandednessErrorInputs != null) RestartCheckpoint([]);
            c.Basis = basis;
        }
        int needed = knownAxis && knownHand ? 0 : cp.SeriesForEstimate;
        var imported = _series.Where(s => s.State == WarpTomoSeriesState.Imported).ToArray();

        double? Axis() => knownAxis ? (double)cp.KnownAxisDegrees!.Value : c.AxisDegrees;
        bool? flipped = null; ulong handInputs = 0;
        void Key()
        {
            handInputs = StageKey.Fingerprint(new { c.Generation, Members = c.Members.Select(name => new { Name = name, Data = _series.FirstOrDefault(s => s.Name == name)?.DataKey }).ToArray() });
            flipped = knownHand ? cp.DefocusHandedness == WarpTomoHandedness.Flipped : c.Handedness is { } h && h.Inputs == handInputs ? h.Flipped : null;
            _keyInputs.Clear(); ulong? template = TemplateFingerprint(settings);
            foreach (var s in imported)
            {
                var x = new SeriesKeyInputs(s.Completed["import"], Axis(), (double?)cp.StartingAxisDegrees ?? MdocAxis(s), flipped, MissApplied(s), template);
                _keyInputs[s] = x; s.StageKeys = SeriesStageKeys(settings, x);
            }
            _sessionMatchKey = Axis() is { } axis && flipped is { } f && template is { } t
                && SeriesStageKeys(settings, new SeriesKeyInputs(0, axis, 0, f, settings.MissAlignment.Enabled, t)).TryGetValue("match", out ulong match) ? match : null;
        }
        bool CurrentStage(WarpTomoSeries s, string stage) => StageCurrent(s, stage, settings);
        // A denoising that failed is tried again with the next version; template matching fails on its own.
        WarpTomoStageFailure Failure(WarpTomoSeries s, string stage) =>
            (stage == "match" ? s.MatchFailure : s.StageFailure) is { } f && f.Stage == stage && s.StageKeys.TryGetValue(stage, out ulong key) && f.Key == key && !(f.RetryAt <= now)
            && (stage != "denoise" || f.Model == _models.Version) ? f : null;
        bool FailedStage(WarpTomoSeries s, string stage) => Failure(s, stage) != null;
        bool Lost(WarpTomoSeries s) => Failure(s, "stack") is { RetryAt: null } || Failure(s, "align") is { RetryAt: null };
        Key();

        if (needed == 0) c.Members = [];
        else
        {
            // A member that is gone, or whose stack or alignment fails with its current inputs, makes room for the next
            // series; one lost after the estimates were made is replaced too, and the handedness is estimated with its successor.
            var members = c.Members.Where(name => _series.FirstOrDefault(s => s.Name == name) is { } s && s.State != WarpTomoSeriesState.Failed
                && (s.State != WarpTomoSeriesState.Imported || !Lost(s))).ToList();
            if (c.AxisProblem.Length == 0)
                foreach (var s in imported.Where(s => !members.Contains(s.Name) && !Lost(s))
                             .OrderBy(s => c.Previous.Contains(s.Name)).ThenBy(s => s.ImportedAt).ThenBy(s => s.Name, StringComparer.Ordinal))
                {
                    if (members.Count >= needed) break;
                    members.Add(s.Name);
                }
            if (!members.SequenceEqual(c.Members)) { c.Members = members; _seriesChanged = true; Key(); }
        }
        var memberSeries = c.Members.Select(name => _series.First(s => s.Name == name)).ToArray();
        bool MembersAligned() => memberSeries.Length >= needed && memberSeries.All(s => s.State == WarpTomoSeriesState.Imported && CurrentStage(s, "align"));

        if (!knownAxis && needed > 0 && c.AxisDegrees == null && c.AxisProblem.Length == 0 && MembersAligned())
        {
            var consensus = TiltAxisConsensus.Estimate(memberSeries.Select(s => (s.AlignedAxisDegrees, s.AlignedAxisDegrees == null ? s.AlignedAxisProblem : null)).ToArray());
            c.AxisMembers = memberSeries.Zip(consensus.Members, (s, m) => new WarpTomoAxisMember(s.Name, m.AxisDegrees, m.DeviationDegrees, m.MissingReason ?? "")).ToArray();
            if (consensus.AxisDegrees is { } axis) c.AxisDegrees = axis; else c.AxisProblem = consensus.MissingReason ?? "";
            _seriesChanged = true; Key();
        }

        bool handStale = !knownHand && flipped == null && c.Handedness is { Flipped: not null } previous && previous.Inputs != handInputs;
        bool handFailed = !knownHand && c.HandednessErrorInputs == handInputs && c.Handedness?.Inputs != handInputs;
        _handDue = !knownHand && needed > 0 && Axis() != null && c.Handedness?.Inputs != handInputs && !handFailed
            && MembersAligned() && memberSeries.All(s => s.DataKey != null) ? (handInputs, c.Members.ToArray()) : null;

        // A member is collected once its alignment is in: the searched one the axis was estimated from, then the one with it fixed.
        int collected = memberSeries.Count(s => s.State == WarpTomoSeriesState.Imported
            && (CurrentStage(s, "align") || !knownAxis && c.AxisDegrees != null && c.AxisMembers.Any(m => m.Series == s.Name)));
        bool holds = Axis() == null || flipped == null;
        var (phase, problem) = needed == 0 ? (WarpTomoCheckpointPhase.Manual, "")
            : c.AxisProblem.Length > 0 ? (WarpTomoCheckpointPhase.NeedsInput, c.AxisProblem)
            : handFailed ? (WarpTomoCheckpointPhase.Failed, c.HandednessError)
            : Axis() != null && (flipped != null || handStale) ? (WarpTomoCheckpointPhase.Settled, "")
            : c.Handedness is { Flipped: null } undecided && undecided.Inputs == handInputs ? (WarpTomoCheckpointPhase.NeedsInput, "The defocus handedness is undecided.")
            : collected < needed ? (WarpTomoCheckpointPhase.Collecting, "")
            : (WarpTomoCheckpointPhase.Estimating, "");

        var chain = SeriesChain(settings); bool miss = settings.MissAlignment.Enabled;
        var queued = new Dictionary<WarpTomoSeries, HashSet<string>>(ReferenceEqualityComparer.Instance);
        foreach (var task in _dispatchers.Values.SelectMany(d => d.InFlight.Values).OfType<SeriesTask>())
            if (!queued.TryGetValue(task.Series, out var stages)) queued[task.Series] = [.. task.Stages.Select(t => t.Stage)];
            else stages.UnionWith(task.Stages.Select(t => t.Stage));
        foreach (var task in _dispatchers[Heavy].InFlight.Values.OfType<MatchTask>())
            if (!queued.TryGetValue(task.Series, out var stages)) queued[task.Series] = ["match"];
            else stages.Add("match");
        int alignIndex = Array.IndexOf(SeriesStageNames, "align");
        foreach (var s in _series)
        {
            if (s.State != WarpTomoSeriesState.Imported)
            {
                _keyInputs.Remove(s); s.StageKeys = new Dictionary<string, ulong>(); s.PendingStages = []; s.MatchDue = false;
                s.Stages = SeriesStageNames.ToDictionary(stage => stage, stage => StageOff(settings, stage) ? WarpTomoStageStatus.Off
                    : s.Completed.ContainsKey(stage) ? WarpTomoStageStatus.Outdated : WarpTomoStageStatus.Waiting);
                continue;
            }
            bool member = c.Members.Contains(s.Name);
            bool Held(string stage) => !s.StageKeys.ContainsKey(stage)
                || Array.IndexOf(SeriesStageNames, stage) > alignIndex && holds
                || stage == "align" && Axis() == null && !member;
            // Denoising waits for the denoiser's first version; template matching is issued on its own (IssueMatching).
            s.PendingStages = chain.Pending(stage => CurrentStage(s, stage), stage => Held(stage) || FailedStage(s, stage) || stage == "denoise" && !_models.HasModel || stage == "match");
            var blocked = new HashSet<string>();
            foreach (string stage in SeriesStageNames.Where(stage => !StageOff(settings, stage)))
                if (SeriesStageInputs(stage, miss).Any(input => FailedStage(s, input) || blocked.Contains(input))) blocked.Add(stage);
            queued.TryGetValue(s, out var active);
            s.MatchDue = settings.TemplateMatching.Enabled && !Held("match") && !FailedStage(s, "match") && !CurrentStage(s, "match") && CurrentStage(s, "ctf")
                && active?.Contains("match") != true;
            s.Stages = SeriesStageNames.ToDictionary(stage => stage, stage =>
                StageOff(settings, stage) ? WarpTomoStageStatus.Off
                : active?.Contains(stage) == true ? WarpTomoStageStatus.Queued
                : CurrentStage(s, stage) ? (stage == "miss" && s.Miss is { } m && (m.Error.Length > 0 || m.StepsFailed > 0) ? WarpTomoStageStatus.DoneWithWarning : WarpTomoStageStatus.Done)
                : FailedStage(s, stage) ? WarpTomoStageStatus.Failed
                : blocked.Contains(stage) ? WarpTomoStageStatus.Blocked
                : Held(stage) ? WarpTomoStageStatus.Held
                : s.Completed.ContainsKey(stage) ? WarpTomoStageStatus.Outdated
                : WarpTomoStageStatus.Waiting);
        }

        KeepBoundsIfMatchingChanged();
        _checkpointStatus = new(phase, Math.Min(collected, needed), needed, Axis(), flipped ?? (handStale ? c.Handedness.Flipped : null), handStale, holds, problem, c with { });
        DecideDenoiser(settings, now);
        _seriesViewDirty = true;
    }

    /// <summary>The mdoc's tilt axis of a series, ° within (−180, 180]: the circular mean over the tilts its import uses.</summary>
    private static double MdocAxis(WarpTomoSeries s)
    {
        var used = s.ImportedTilts.Where(t => t.Excluded == null).Select(t => t.Identity).ToHashSet();
        return TiltAxisConsensus.CircularMeanDegrees(s.Tilts.Where(t => used.Contains(t.Identity)).Select(t => (double)t.AxisAngleDegrees).ToArray()) ?? 0;
    }

    /// <summary>Under the lock: records a defocus handedness estimate, or why it failed, made for this restart of the checkpoint.</summary>
    private void ApplyHandedness(HandTask task, DefocusHandEstimate estimate, string error)
    {
        var c = _checkpoint;
        if (task.Generation != c.Generation) return;
        if (estimate == null)
        {
            c.HandednessError = error ?? "The defocus handedness estimate failed."; c.HandednessErrorInputs = task.Inputs;
            _logger.Warning("Warp Tomo session {Session}: the defocus handedness estimate failed: {Error}", Identity.Key, c.HandednessError);
            return;
        }
        bool? flipped = estimate.Verdict switch { DefocusHandVerdict.Flipped => true, DefocusHandVerdict.NotFlipped => false, _ => null };
        c.Handedness = new(flipped, estimate.Slope, estimate.SlopeStandardError, estimate.AgreeingMembers, estimate.UsableMembers, task.Inputs);
        c.HandednessError = ""; c.HandednessErrorInputs = null;
    }
}
