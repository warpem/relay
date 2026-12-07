using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The tilt axis &amp; defocus handedness checkpoint. Values the settings know are taken as they are; the others are
/// estimated from the first imported series (its members, as many as the larger of the two counts): the axis as the
/// consensus of the first members' searched alignments, the handedness from the first members' alignments made with that
/// axis fixed. While the axis is pending, only its members align; nothing after alignment runs until both values are in.
/// Every series then aligns with the axis fixed and goes on with the handedness. A hand member's hand fingerprint changing
/// (see <see cref="ImportKey"/>), or a hand member lost and replaced, makes only the handedness stale; series keep their stages under the handedness they had, held, until the new estimate
/// agrees or flips. Re-estimate and another starting or known axis restart the checkpoint.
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
            RestartCheckpoint(_checkpoint.Members); _checkpoint.StaleBy = null; _seriesChanged = true; DecideSeries(Clock()); Save();
        }
        Publish();
    }

    /// <summary>Estimates the defocus handedness again after its estimate failed, from the same members and alignments.</summary>
    public void RetryDefocusHandedness(string by = "")
    {
        lock (_sync)
        {
            _checkpoint.HandednessError = ""; _checkpoint.HandednessErrorInputs = null; _seriesChanged = true;
            RecordSeriesAction(by, "Retried the defocus handedness estimate", WarpTomoImpact.None); Commanded();
        }
        Publish();
    }

    private void RestartCheckpoint(IReadOnlyList<string> previous)
    {
        var c = _checkpoint; var was = _checkpointStatus;
        // The values of this generation only: one restarted again before its estimates were in had none.
        c.Restart = was.State.Generation == c.Generation ? new(Clock(), was.AxisDegrees, was.Flipped) : new(Clock(), null, null);
        c.Generation++; c.Members = []; c.Previous = [.. previous]; c.AxisPasses = []; c.AxisDegrees = null; c.AxisMembers = []; c.AxisProblem = "";
        c.Handedness = null; c.HandednessError = ""; c.HandednessErrorInputs = null; c.EstimatedUnder = null; c.ChangedMembers = [];
    }

    /// <summary>
    /// Under the lock: the series has an alignment from its current import and alignment settings, the searched one or one
    /// with the checkpoint's axis fixed.
    /// </summary>
    private bool AlignedFromImport(WarpTomoSeries s, WarpTomoSettings settings) =>
        s.State == WarpTomoSeriesState.Imported && s.Completed.TryGetValue("align", out ulong made) && _keyInputs.TryGetValue(s, out var x)
        && (s.StageKeys.TryGetValue("align", out ulong now) && made == now
            || made == StageKeyOf(settings, "align", x with { FixedAxisDegrees = null }, s.StageKeys));

    private static bool KnownAxis(WarpTomoCheckpoint cp) => cp.TiltAxis == WarpTomoAxisSource.Known;
    private static bool KnownHandedness(WarpTomoCheckpoint cp) => cp.DefocusHandedness != WarpTomoHandedness.Estimate;
    /// <summary>The members the tilt axis is estimated from; none when the settings know it.</summary>
    private static int AxisSeries(WarpTomoCheckpoint cp) => KnownAxis(cp) ? 0 : cp.SeriesForTiltAxis;
    /// <summary>The tilt axis search passes: AreTomo's from the settings, Etomo's one; none when the settings know the axis.</summary>
    private static int AxisSearchPasses(WarpTomoSettings s) => KnownAxis(s.Checkpoint) ? 0
        : s.Alignment.Aligner is WarpTomoAligner.AreTomo2 or WarpTomoAligner.AreTomo3 ? s.Checkpoint.AxisSearchPasses : 1;
    /// <summary>Where the members' next tilt axis search starts: the latest pass' consensus; null for the first pass.</summary>
    private static double? SearchFrom(WarpTomoCheckpointState c) => c.AxisPasses.Count > 0 ? c.AxisPasses[^1] : null;
    /// <summary>The members the defocus handedness is estimated from; none when the settings know it.</summary>
    private static int HandSeries(WarpTomoCheckpoint cp) => KnownHandedness(cp) ? 0 : cp.SeriesForHandedness;
    /// <summary>The series the checkpoint estimates from; none when the settings know both values.</summary>
    private static int SeriesForEstimate(WarpTomoCheckpoint cp) => Math.Max(AxisSeries(cp), HandSeries(cp));
    /// <summary>The members the defocus handedness is estimated from, the first of them.</summary>
    private static IEnumerable<string> HandMembers(WarpTomoCheckpoint cp, WarpTomoCheckpointState c) => c.Members.Take(HandSeries(cp));
    /// <summary>The fingerprint of the axis settings the estimates are made under (source, known axis, starting axis).</summary>
    private static ulong CheckpointBasis(WarpTomoCheckpoint cp) =>
        StageKey.Fingerprint(new { cp.TiltAxis, Known = KnownAxis(cp) ? cp.KnownAxisDegrees : null, Starting = KnownAxis(cp) ? null : cp.StartingAxisDegrees });
    private static bool HasEstimates(WarpTomoCheckpointState c) =>
        c.Members.Count > 0 || c.AxisDegrees != null || c.AxisProblem.Length > 0 || c.Handedness != null || c.HandednessErrorInputs != null;
    /// <summary>An estimate is in: the members' tilt axis, or their defocus handedness.</summary>
    private static bool EstimatesIn(WarpTomoCheckpointState c) => c.AxisDegrees != null || c.AxisProblem.Length > 0 || c.Handedness != null;
    private static double? CheckpointAxis(WarpTomoCheckpoint cp, WarpTomoCheckpointState c) => KnownAxis(cp) ? (double)cp.KnownAxisDegrees!.Value : c.AxisDegrees;
    /// <summary>Under the lock: the fingerprint of the members, by their hand fingerprints (<paramref name="handKey"/>), a handedness estimate is made from.</summary>
    private ulong HandInputs(WarpTomoCheckpoint cp, WarpTomoCheckpointState c, Func<WarpTomoSeries, ulong?> handKey) => StageKey.Fingerprint(new
    {
        c.Generation, Members = HandMembers(cp, c).Select(name => new { Name = name, Hand = _series.FirstOrDefault(s => s.Name == name) is { } s ? handKey(s) : null }).ToArray()
    });
    private static bool? CheckpointFlipped(WarpTomoCheckpoint cp, WarpTomoCheckpointState c, ulong handInputs) =>
        KnownHandedness(cp) ? cp.DefocusHandedness == WarpTomoHandedness.Flipped : c.Handedness is { } h && h.Inputs == handInputs ? h.Flipped : null;
    /// <summary>The key a series' matching takes from the session alone (the template, settings and checkpoint values); null while it has none.</summary>
    private static ulong? SessionMatchKey(WarpTomoSettings s, double? axis, bool? flipped, ulong? template) =>
        axis is { } a && flipped is { } f && template is { } t
        && SeriesStageKeys(s, new SeriesKeyInputs(0, a, 0, f, s.MissAlignment.Enabled, t)).TryGetValue("match", out ulong match) ? match : null;
    /// <summary>A series' key inputs; its axis search starts at <paramref name="searchFrom"/>, else the starting axis or the mdoc's.</summary>
    private static SeriesKeyInputs KeyInputs(WarpTomoSettings s, WarpTomoSeries x, ulong import, double? axis, double? searchFrom, bool? flipped, ulong? template, SeriesPicks picks) =>
        new(import, axis, searchFrom ?? (double?)s.Checkpoint.StartingAxisDegrees ?? MdocAxis(x), flipped, MissApplied(s, x), template, picks);

    /// <summary>Under the lock: the checkpoint, and each imported series' stage keys, statuses and the stages it makes next.</summary>
    private void DecideStages(DateTime now)
    {
        var settings = Settings; var cp = settings.Checkpoint; var c = _checkpoint;
        bool knownAxis = KnownAxis(cp), knownHand = KnownHandedness(cp);
        ulong basis = CheckpointBasis(cp);
        if (c.Basis != basis)
        {
            if (HasEstimates(c)) RestartCheckpoint([]);
            c.Basis = basis;
        }
        int needed = SeriesForEstimate(cp);
        var imported = _series.Where(s => s.State == WarpTomoSeriesState.Imported).ToArray();

        double? Axis() => CheckpointAxis(cp, c);
        bool? flipped = null; ulong handInputs = 0; bool boundsKept = false;
        void Key()
        {
            handInputs = HandInputs(cp, c, s => s.HandKey);
            flipped = CheckpointFlipped(cp, c, handInputs);
            if (flipped != null && c.KeptFlipped != flipped) { c.KeptFlipped = flipped; _seriesChanged = true; }
            // While the defocus handedness is estimated, series keep their stages under the one they had, held.
            bool? keyFlipped = flipped ?? c.KeptFlipped;
            _keyInputs.Clear(); ulong? template = TemplateFingerprint(settings);
            _sessionMatchKey = SessionMatchKey(settings, Axis(), keyFlipped, template);
            // Bounds kept now give no series picks within them.
            boundsKept |= KeepBoundsIfMatchingChanged();
            var members = _picking.Members.ToDictionary(m => m.Series, StringComparer.Ordinal);
            foreach (var s in imported)
            {
                var x = KeyInputs(settings, s, s.Completed["import"], Axis(), SearchFrom(c), keyFlipped, template, PicksWithin(members, s.Name, _picking.Applied));
                _keyInputs[s] = x; s.StageKeys = SeriesStageKeys(settings, x);
            }
        }
        bool CurrentStage(WarpTomoSeries s, string stage) => StageCurrent(s, stage, settings);
        // A denoising that failed is tried again with the next version; template matching and particle export fail on their own.
        WarpTomoStageFailure Failure(WarpTomoSeries s, string stage) =>
            (stage switch { "match" => s.MatchFailure, "export" => s.ExportFailure, _ => s.StageFailure }) is { } f && f.Stage == stage && s.StageKeys.TryGetValue(stage, out ulong key) && f.Key == key && !(f.RetryAt <= now)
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
        int axisNeeded = AxisSeries(cp), handNeeded = HandSeries(cp);
        var axisSeries = memberSeries.Take(axisNeeded).ToArray(); var handSeries = memberSeries.Take(handNeeded).ToArray();
        bool Aligned(WarpTomoSeries[] series, int count) => series.Length >= count && series.All(s => s.State == WarpTomoSeriesState.Imported && CurrentStage(s, "align"));

        if (axisNeeded > 0 && c.AxisDegrees == null && c.AxisProblem.Length == 0 && Aligned(axisSeries, axisNeeded))
        {
            var consensus = TiltAxisConsensus.Estimate(axisSeries.Select(s => (s.AlignedAxisDegrees, s.AlignedAxisDegrees == null ? s.AlignedAxisProblem : null)).ToArray());
            c.AxisMembers = axisSeries.Zip(consensus.Members, (s, m) => new WarpTomoAxisMember(s.Name, m.AxisDegrees, m.DeviationDegrees, m.MissingReason ?? "")).ToArray();
            // Before the last pass, the members search again from this pass' consensus.
            if (consensus.AxisDegrees is { } axis && c.AxisPasses.Count + 1 < AxisSearchPasses(settings)) c.AxisPasses = [.. c.AxisPasses, axis];
            else
            {
                if (consensus.AxisDegrees is { } final) c.AxisDegrees = final; else c.AxisProblem = consensus.MissingReason ?? "";
                EstimateCompleted();
            }
            _seriesChanged = true; Key();
        }

        bool handStale = !knownHand && flipped == null && c.Handedness is { Flipped: not null } previous && previous.Inputs != handInputs;
        bool handFailed = !knownHand && c.HandednessErrorInputs == handInputs && c.Handedness?.Inputs != handInputs;
        // The defocus handedness takes each member's alignment from its current import, the searched one the axis is
        // estimated from or one with the axis fixed, so it is estimated as soon as its members are aligned.
        bool HandAligned(WarpTomoSeries s) => AlignedFromImport(s, settings);
        _handDue = handNeeded > 0 && c.Handedness?.Inputs != handInputs && !handFailed && handSeries.Length >= handNeeded
            && handSeries.All(s => HandAligned(s) && s.HandKey != null) ? (handInputs, handSeries.Select(s => s.Name).ToArray()) : null;

        // The axis' members are collected while it is searched, then the defocus handedness' members.
        int target = Axis() == null ? axisNeeded : handNeeded;
        int collected = Axis() == null ? axisSeries.Count(s => s.State == WarpTomoSeriesState.Imported && CurrentStage(s, "align")) : handSeries.Count(HandAligned);
        bool holds = Axis() == null || flipped == null;
        var (phase, problem) = needed == 0 ? (WarpTomoCheckpointPhase.Manual, "")
            : c.AxisProblem.Length > 0 ? (WarpTomoCheckpointPhase.NeedsInput, c.AxisProblem)
            : handFailed ? (WarpTomoCheckpointPhase.Failed, c.HandednessError)
            : Axis() != null && (flipped != null || handStale) ? (WarpTomoCheckpointPhase.Settled, "")
            : c.Handedness is { Flipped: null } undecided && undecided.Inputs == handInputs ? (WarpTomoCheckpointPhase.NeedsInput, "The defocus handedness is undecided.")
            : collected < target ? (WarpTomoCheckpointPhase.Collecting, "")
            : (WarpTomoCheckpointPhase.Estimating, "");

        var chain = SeriesChain(settings); bool miss = settings.MissAlignment.Enabled;
        var queued = new Dictionary<WarpTomoSeries, HashSet<string>>(ReferenceEqualityComparer.Instance);
        foreach (var task in _dispatchers.Values.SelectMany(d => d.InFlight.Values).OfType<SeriesTask>())
            if (!queued.TryGetValue(task.Series, out var stages)) queued[task.Series] = [.. task.Stages.Select(t => t.Stage)];
            else stages.UnionWith(task.Stages.Select(t => t.Stage));
        var beside = _dispatchers[RunsOn("match")].InFlight.Values.OfType<MatchTask>().Select(t => (t.Series, Stage: "match"))
            .Concat(_dispatchers[RunsOn("export")].InFlight.Values.OfType<ExportTask>().Select(t => (t.Series, Stage: "export")));
        foreach (var (series, stage) in beside)
            if (!queued.TryGetValue(series, out var stages)) queued[series] = [stage];
            else stages.Add(stage);
        // The stage a worker is in is running, and those it has finished are done; the others in flight are queued.
        var running = new HashSet<(string Series, string Stage)>();
        var made = new HashSet<(string Series, string Stage)>();
        foreach (var (lane, id, task) in ClaimedTasks())
            switch (task)
            {
                case SeriesTask st:
                    var (finished, current) = TaskProgress(lane, id, st);
                    running.Add((st.Series.Name, current.Stage)); made.UnionWith(finished.Select(stage => (st.Series.Name, stage.Stage)));
                    break;
                case MatchTask mt: running.Add((mt.Series.Name, "match")); break;
                case ExportTask et: running.Add((et.Series.Name, "export")); break;
            }
        int alignIndex = Array.IndexOf(SeriesStageNames, "align");
        bool AfterAlign(string stage) => Array.IndexOf(SeriesStageNames, stage) > alignIndex;
        foreach (var s in _series)
        {
            if (s.State != WarpTomoSeriesState.Imported)
            {
                _keyInputs.Remove(s); s.StageKeys = new Dictionary<string, ulong>(); s.PendingStages = []; s.MatchDue = s.ExportDue = false; s.ExportReason = "";
                s.Stages = SeriesStageNames.ToDictionary(stage => stage, stage => StageOff(settings, stage) ? WarpTomoStageStatus.Off
                    : s.Completed.ContainsKey(stage) ? WarpTomoStageStatus.Outdated : WarpTomoStageStatus.Waiting);
                continue;
            }
            bool axisMember = axisSeries.Contains(s);
            bool Held(string stage) => !s.StageKeys.ContainsKey(stage) || AfterAlign(stage) && holds || stage == "align" && Axis() == null && !axisMember;
            // The reconstruction's half-tomograms are made from the used tilts' halves.
            bool halvesWait = ExportsHalves(settings) && !UsedTiltHalvesCurrent(s);
            // Denoising waits for the denoiser's first version; template matching and particle export are issued on their own
            // (IssueMatching, IssueExports).
            s.PendingStages = chain.Pending(stage => CurrentStage(s, stage),
                stage => Held(stage) || FailedStage(s, stage) || stage == "reconstruct" && halvesWait || stage == "denoise" && !_models.HasModel || stage is "match" or "export");
            var blocked = new HashSet<string>();
            // Particle export also cuts the picks of the matching.
            foreach (string stage in SeriesStageNames.Where(stage => !StageOff(settings, stage)))
                if (SeriesStageInputs(stage, miss).Concat(stage == "export" ? ["match"] : []).Any(input => FailedStage(s, input) || blocked.Contains(input))) blocked.Add(stage);
            queued.TryGetValue(s, out var active);
            s.MatchDue = settings.TemplateMatching.Enabled && !Held("match") && !FailedStage(s, "match") && !CurrentStage(s, "match") && CurrentStage(s, "ctf")
                && active?.Contains("match") != true;
            FollowExportOrigin(s);
            bool exportCurrent = ExportCurrent(s, settings);
            s.ExportDue = !StageOff(settings, "export") && !s.Excluded && !Held("export") && !FailedStage(s, "export") && !exportCurrent
                && KeyCurrent(s, "match") && CurrentStage(s, "ctf") && active?.Contains("export") != true;
            s.ExportReason = StageOff(settings, "export") ? "" : s.Excluded ? "excluded" : !exportCurrent && _picking.Applied == null ? "waiting for score bounds" : "";
            s.Stages = SeriesStageNames.ToDictionary(stage => stage, stage =>
                StageOff(settings, stage) || stage == "export" && s.Excluded ? WarpTomoStageStatus.Off
                : active?.Contains(stage) == true ? (running.Contains((s.Name, stage)) ? WarpTomoStageStatus.Running
                    : made.Contains((s.Name, stage)) ? WarpTomoStageStatus.Done : WarpTomoStageStatus.Queued)
                // Results after the alignment are decided once the checkpoint's values are in.
                : AfterAlign(stage) && holds ? WarpTomoStageStatus.Held
                : stage == "export" && exportCurrent ? WarpTomoStageStatus.Done
                : stage == "export" && !FailedStage(s, stage) && !blocked.Contains(stage) && !Held("match") && _picking.Applied == null ? WarpTomoStageStatus.Waiting
                : CurrentStage(s, stage) ? (stage == "miss" && s.Miss is { } m && (m.Error.Length > 0 || m.StepsFailed > 0) ? WarpTomoStageStatus.DoneWithWarning : WarpTomoStageStatus.Done)
                : FailedStage(s, stage) ? WarpTomoStageStatus.Failed
                : blocked.Contains(stage) ? WarpTomoStageStatus.Blocked
                // Particle export waits for its matching and its picks within the bounds; it is held only with its matching.
                : (stage == "export" ? Held("match") : Held(stage)) ? WarpTomoStageStatus.Held
                : s.Completed.ContainsKey(stage) ? WarpTomoStageStatus.Outdated
                : WarpTomoStageStatus.Waiting);
        }

        foreach (var s in _series)
        {
            s.Steps = StepStatuses(s);
            if (s.HeldAtCheckpoint == (s.HeldSince != null)) continue;
            s.HeldSince = s.HeldAtCheckpoint ? now : null; _seriesChanged = true;
        }
        if (boundsKept) ReconcilePicks();
        PublishPicking();
        PublishParticleExport(settings);
        // A restart is over once its estimates are in; the change behind stale estimates, once they are not stale.
        bool gathering = phase is WarpTomoCheckpointPhase.Collecting or WarpTomoCheckpointPhase.Estimating;
        if (!gathering && c.Restart != null) { c.Restart = null; _seriesChanged = true; }
        if (!gathering && !handStale && c.StaleBy != null) { c.StaleBy = null; _seriesChanged = true; }
        _checkpointStatus = new(phase, Math.Min(collected, target), target, Axis(), flipped ?? (handStale ? c.Handedness.Flipped : null), handStale, holds, problem, c with { })
            {
                SinceEstimate = phase == WarpTomoCheckpointPhase.Settled ? SinceEstimate() : [],
                AxisPass = Axis() == null && axisNeeded > 0 ? c.AxisPasses.Count + 1 : 0, AxisPassCount = Axis() == null ? AxisSearchPasses(settings) : 0
            };
        NoteCheckpoint();
        DecideDenoiser(settings, now);
        _seriesViewDirty = true;
    }

    /// <summary>The mdoc's tilt axis of a series, ° within (−180, 180]: the circular mean over the tilts its import uses.</summary>
    private static double MdocAxis(WarpTomoSeries s)
    {
        var used = s.ImportedTilts.Where(t => t.Excluded == null).Select(t => t.Identity).ToHashSet();
        return TiltAxisConsensus.CircularMeanDegrees(s.Tilts.Where(t => used.Contains(t.Identity)).Select(t => (double)t.AxisAngleDegrees).ToArray()) ?? 0;
    }

    /// <summary>Under the lock: every tilt the series' import uses has its halves current.</summary>
    private bool UsedTiltHalvesCurrent(WarpTomoSeries s)
    {
        var used = s.ImportedTilts.Where(t => t.Excluded == null).Select(t => t.Identity).ToHashSet();
        return s.Tilts.Where(t => used.Contains(t.Identity)).All(t => TiltOf(s, t) is { } row && Current(row, "halves"));
    }

    /// <summary>
    /// Measures each member's defocus gradient against the one its alignment predicts (<see cref="DefocusHandMeasurement.Measure"/>);
    /// tests on synthetic data put a measurement of their own here.
    /// </summary>
    internal Func<TiltSeries, Movie[], float3, DefocusHandMeasurement> MeasureDefocusHand { get; set; } = DefocusHandMeasurement.Measure;

    /// <summary>Under the lock: records a defocus handedness estimate from <paramref name="memberNames"/>, or why it failed, made for this restart of the checkpoint.</summary>
    private void ApplyHandedness(ulong inputs, IReadOnlyList<string> memberNames, DefocusHandEstimate estimate, string error)
    {
        var c = _checkpoint; _seriesChanged = true;
        if (estimate == null)
        {
            c.HandednessError = error ?? "The defocus handedness estimate failed."; c.HandednessErrorInputs = inputs;
            _logger.Warning("Warp Tomo session {Session}: the defocus handedness estimate failed: {Error}", Identity.Key, c.HandednessError);
            return;
        }
        bool? flipped = estimate.Verdict switch { DefocusHandVerdict.Flipped => true, DefocusHandVerdict.NotFlipped => false, _ => null };
        // The estimate's members are in the order they were given.
        var members = memberNames.Zip(estimate.Members, (name, m) => new WarpTomoHandMember(name, m.Slope, m.MissingReason ?? "")).ToArray();
        c.Handedness = new(flipped, estimate.Slope, estimate.SlopeStandardError, estimate.AgreeingMembers, estimate.UsableMembers, inputs, members);
        c.HandednessError = ""; c.HandednessErrorInputs = null; EstimateCompleted();
    }
}
