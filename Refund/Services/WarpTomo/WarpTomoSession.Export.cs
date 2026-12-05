using Refund.Jobs.Ts.Extraction;
using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;
using WarpHelper = Warp.Tools.Helper;

namespace Refund.Services.WarpTomo;

/// <summary>
/// Particle export: each series' picks within the applied score bounds, cut from its CTF-corrected tilts as particle tilt
/// series or subtomograms, on the Live lane with the room its series stages leave. It runs only while score bounds are
/// applied; its key takes the picks within them (<see cref="WithinPicks"/>) and the export settings, so changing the
/// bounds redoes only the series whose picks within them changed. While the bounds are kept but not applied, a finished
/// export within them stays current with the export settings and CTF it was made with. Each export is made in a folder
/// of its own key, from a copy of the series' CTF snapshot; a folder no export records goes once no export job is
/// reading the session. An excluded series is not exported.
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>
    /// What a particle export makes: tilt series (2D, raw with Beam's format) or subtomograms, at a pixel size, diameter and
    /// box, from the <see cref="MaxTilts"/> least exposed tilts; a 2D particle missing from more than
    /// <see cref="MaxMissingTilts"/> tilts is left out.
    /// </summary>
    internal sealed record ExportSpec(bool TiltSeries, bool Raw, decimal PixelAngstrom, int DiameterAngstrom, int BoxPx, int? MaxTilts, int? MaxMissingTilts);
    /// <summary>The settings' export: the diameter defaults to the template's, the box to the one for the diameter (<see cref="ParticleExportRules.DefaultBox"/>).</summary>
    internal static ExportSpec ParticleExportSpec(WarpTomoSettings s)
    {
        var e = s.ParticleExport; bool tiltSeries = e.ParticleType == WarpTomoParticleType.TiltSeries;
        decimal diameter = e.DiameterAngstrom ?? s.TemplateMatching.DiameterAngstrom;
        return new(tiltSeries, ParticleExportRules.RawTiltStacks(tiltSeries, e.StackFormat == WarpTomoStackFormat.Beam), e.OutputPixelSizeAngstrom,
            (int)Math.Round(diameter), e.BoxPx ?? ParticleExportRules.DefaultBox(diameter, e.OutputPixelSizeAngstrom), e.MaxTilts, tiltSeries ? e.MaxMissingTilts : null);
    }
    /// <summary>The export settings and the CTF an export is made with, without its picks (<see cref="WarpTomoSeries.ExportedWith"/>).</summary>
    private static ulong ExportBase(WarpTomoSettings s, ulong ctfKey) => StageKey.Fingerprint(new { Spec = ParticleExportSpec(s), Ctf = ctfKey });
    /// <summary>The worker's options for <paramref name="spec"/>.</summary>
    internal static ProcessingOptionsTomoSubReconstruction ExportOptions(WarpTomoSettings settings, ExportSpec spec)
    {
        var options = SeriesOptions(settings);
        // Particles are cut with the contrast inverted, as Extract particles cuts them, whatever the tomograms' contrast.
        options.Tasks.InputInvert = true;
        return options.GetProcessingTomoParticleExport(spec.PixelAngstrom, spec.DiameterAngstrom, spec.BoxPx, !spec.TiltSeries, spec.Raw, false, spec.MaxTilts, spec.Raw);
    }
    /// <summary>What keeps particle export from running with these settings; null when nothing does, or it is off.</summary>
    internal static string ParticleExportProblem(WarpTomoSettings s) => ParticleExportIssues(s).FirstOrDefault()?.Message;
    private static IEnumerable<WarpTomoSettingIssue> ParticleExportIssues(WarpTomoSettings s)
    {
        var e = s.ParticleExport;
        if (StageOff(s, "export")) yield break;
        decimal target = s.Microscope.TargetPixelSizeAngstrom!.Value;
        if (e.OutputPixelSizeAngstrom < target)
            yield return new("ParticleExport.OutputPixelSizeAngstrom", WarpTomoIssueKind.Error, $"The particle export pixel size must be at least the binned pixel size, {target:0.###} Å.");
        if (e.DiameterAngstrom is <= 0) yield return new("ParticleExport.DiameterAngstrom", WarpTomoIssueKind.Error, "The particle diameter must be positive.");
        else if (e.OutputPixelSizeAngstrom >= target && ParticleExportRules.BoxProblem(ParticleExportSpec(s).BoxPx) is { } box) yield return new("ParticleExport.BoxPx", WarpTomoIssueKind.Error, box);
        if (e.MaxTilts is < 1) yield return new("ParticleExport.MaxTilts", WarpTomoIssueKind.Error, "Particle export uses at least one tilt.");
        if (e.MaxMissingTilts < 0) yield return new("ParticleExport.MaxMissingTilts", WarpTomoIssueKind.Error, "The maximum missing tilts cannot be negative.");
    }
    /// <summary>A note on the export box that Fourier transforms are slow for; null otherwise.</summary>
    internal static string ParticleExportHint(WarpTomoSettings s) => StageOff(s, "export") || ParticleExportProblem(s) != null ? null : ParticleExportRules.BoxHint(ParticleExportSpec(s).BoxPx);

    /// <summary>
    /// A series' particle export, issued for its import and CTF under <see cref="Key"/> (<see cref="Base"/> without its
    /// picks) into <see cref="Folder"/>, of <see cref="Origin"/>'s picks. <see cref="Table"/> is the table it leaves: the
    /// worker's for tilt series, the session's for subtomograms, written from <see cref="PositionsAngstrom"/> and <see cref="Angles"/>.
    /// </summary>
    internal sealed record ExportTask(WarpTomoSeries Series, ulong ImportKey, ulong CtfKey, ulong Key, ulong Base, ExportSpec Spec, string Folder, WarpTomoExportOrigin Origin,
        ProcessingOptionsTomoSubReconstruction Options, string Table, float3[] PositionsAngstrom, float3[] Angles) : LaneTask;
    private sealed record ExportPlan(WarpTomoSeries Series, ulong ImportKey, ulong CtfKey, ulong Key, ulong Base, ulong Within, WarpTomoScoreBounds Bounds, string Picks,
        string Folder, WarpTomoExportOrigin Origin);
    /// <summary>What the session read of a finished export: its particles, or why it failed; <see cref="Missing"/> marks outputs not there (yet).</summary>
    private sealed record ExportOutcome(int Particles, string Error, bool Transient, bool Missing = false);

    internal string ExportDirectory => Path.Combine(Identity.SessionDirectory, "particleexport");
    /// <summary>
    /// The export of a series made under <paramref name="key"/>: the CTF metadata it read, and the particles it made. A
    /// version of its own, so an export job that took another keeps its files while this one is made.
    /// </summary>
    internal string ExportFolder(string series, ulong key) => Path.Combine(ExportDirectory, series, key.ToString("x16"));
    /// <summary>The folder of the series' recorded export; null without one.</summary>
    private string ExportFolder(WarpTomoSeries s) => s.Completed.TryGetValue("export", out ulong key) ? ExportFolder(s.Name, key) : null;
    /// <summary>The folder particle image paths are written relative to: the space, which jobs run in; null keeps them absolute.</summary>
    internal string ParticlePathsRelativeTo => Identity.SpaceDirectory is { } space ? Path.GetFullPath(space).TrimEnd('/') + "/" : null;
    /// <summary>Export folders no export records, which go once no export writes them and no export job reads the session.</summary>
    private readonly HashSet<string> _forgottenExports = new(StringComparer.Ordinal);
    private WarpTomoParticleExportStatus _particleExportStatus = WarpTomoParticleExportStatus.Empty;
    public WarpTomoParticleExportStatus ParticleExport => _particleExportStatus;

    /// <summary>Under the lock: the series' particle export is current (see the class summary).</summary>
    private bool ExportCurrent(WarpTomoSeries s, WarpTomoSettings settings) => ExportCurrent(s, settings, s.StageKeys, _picking.Applied, _picking.Kept);
    /// <summary>The series' particle export is current under these keys, settings and score bounds.</summary>
    private static bool ExportCurrent(WarpTomoSeries s, WarpTomoSettings settings, IReadOnlyDictionary<string, ulong> keys, WarpTomoScoreBounds applied, WarpTomoScoreBounds kept) =>
        !StageOff(settings, "export") && !s.Excluded && s.Completed.ContainsKey("export")
        && s.ExportOrigin is { } origin && (KeyCurrent(keys, s.Completed, "export") || applied == null && kept != null && origin.BoundsKey == kept.For(s.Name)
            && keys.TryGetValue("ctf", out ulong ctf) && s.ExportedWith == ExportBase(settings, ctf));
    /// <summary>
    /// Under the lock: what the series' export is cut from under <paramref name="applied"/>: its picks counted within
    /// them, <paramref name="picks"/> of them, from its current matching with the session's template.
    /// </summary>
    private WarpTomoExportOrigin ExportOriginOf(WarpTomoSeries s, WarpTomoScoreBounds applied, int picks) =>
        new(applied with { TomogramMinimumScores = new Dictionary<string, double>() }, applied.TomogramMinimumScores.TryGetValue(s.Name, out double own) ? own : null,
            applied.For(s.Name), WarpTomoTemplateIdentity.Of(_template), s.Completed["match"], picks, _keyInputs[s].Picks!.WithinKey);
    /// <summary>
    /// Under the lock, as the stages are decided: an export current under the applied bounds is of the picks within them,
    /// and from the current matching, however long ago it was made.
    /// </summary>
    private void FollowExportOrigin(WarpTomoSeries s)
    {
        if (_picking.Applied is not { } applied || s.ExportOrigin is not { } origin || !KeyCurrent(s, "export")) return;
        if (origin.BoundsKey == applied.For(s.Name) && origin.MatchKey == s.Completed["match"] && origin.Template == WarpTomoTemplateIdentity.Of(_template)) return;
        s.ExportOrigin = ExportOriginOf(s, applied, origin.Picks); _seriesViewDirty = true;
    }

    /// <summary>
    /// Issues the particle export of each series that is due, oldest import first, while the Live lane has room after the
    /// series stages (<see cref="LowPriorityRoom"/>); a series without picks within the bounds is exported at once, with
    /// none, room or not. Waiting exports whose inputs changed are taken back first, and the export folders no export
    /// records go, unless an export job is reading the session; a folder left of the version due waits with it. The picks
    /// are read again from the matching's table, and taken only while they are the ones counted.
    /// </summary>
    private void IssueExports(CancellationToken token)
    {
        var plans = new List<ExportPlan>(); WarpTomoSettings settings; string[] forgotten; bool settled = false;
        lock (_sync)
        {
            // Picks counted since the stages were last decided change the export keys.
            if (_seriesChanged) DecideSeries(Clock());
            settings = Settings;
            _dispatchers[RunsOn("export")].Withdraw(t => t is ExportTask e && !ExportStillDue(e.Series, e.ImportKey, e.CtfKey, e.Key));
            var exporting = _dispatchers[RunsOn("export")].InFlight.Values.OfType<ExportTask>().ToArray();
            var writing = exporting.Select(e => e.Folder).ToHashSet(StringComparer.Ordinal);
            bool read = _exports.Active;
            forgotten = read ? [] : _forgottenExports.Where(folder => !writing.Contains(folder)).ToArray();
            _forgottenExports.ExceptWith(forgotten);
            int room = LowPriorityRoom(RunsOn("export"));
            foreach (var s in _series.Where(s => s.ExportDue && exporting.All(e => e.Series != s)).OrderBy(s => s.ImportedAt))
            {
                ulong key = s.StageKeys["export"], ctf = s.Completed["ctf"], base_ = ExportBase(settings, ctf);
                var origin = ExportOriginOf(s, _picking.Applied, s.PicksWithinBounds!.Value);
                if (origin.Picks == 0)
                {
                    ForgetExport(s);
                    s.Completed = new Dictionary<string, ulong>(s.Completed) { ["export"] = key };
                    s.ExportedWith = base_; s.ExportedParticles = 0; s.ExportOrigin = origin; LastResultAt = Clock(); settled = true;
                    continue;
                }
                string folder = ExportFolder(s.Name, key);
                if (room <= 0 || read && Directory.Exists(folder)) continue;
                room--;
                plans.Add(new(s, s.Completed["import"], ctf, key, base_, origin.WithinKey!.Value, _picking.Applied, s.MatchTablePath, folder, origin));
                SupersedeExport(s); _forgottenExports.Remove(folder);
                s.ExportDue = false;
            }
            if (settled) DecideSeries(Clock());
        }
        foreach (string folder in forgotten.Except(plans.Select(p => p.Folder))) DeleteExportFolder(folder);
        if (plans.Count == 0) return;
        var spec = ParticleExportSpec(settings);
        var options = SeriesOptions(settings); var export = ExportOptions(settings, spec);
        float depth = PickDepthAngstrom(settings);
        var missing = new List<ExportPlan>(); var failed = new List<(ExportPlan Plan, string Error, bool Transient)>(); var ready = new List<(ExportPlan Plan, TaskItem Item, ExportTask Task)>();
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            string name = plan.Series.Name, folder = plan.Folder, path = Path.Combine(folder, name + ".tomostar");
            try
            {
                if (!File.Exists(SnapshotPath(name, "ctf"))) { missing.Add(plan); continue; }
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                Directory.CreateDirectory(folder);
                File.Copy(SnapshotPath(name, "ctf"), Path.Combine(folder, name + ".xml"), true);
                TiltSeries series;
                try { series = new TiltSeries(path); series.ThrowIfMetaUnreadable(); }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException) { missing.Add(plan); continue; }
                var p = ReadPicks(plan.Picks, depth);
                var (within, key) = WithinPicks(plan.Bounds, name, p);
                if (key != plan.Within) { failed.Add((plan, "The matching's picks changed since they were counted.", true)); continue; }
                float3[] positions = [.. within.Select(i => options.NormalizedTomoPositionAngstrom(new float3(p.X[i], p.Y[i], p.Z[i])))], angles = [.. within.Select(i => new float3(p.Rot[i], p.Tilt[i], p.Psi[i]))];
                string output = spec.TiltSeries ? Path.Combine(series.ParticleSeriesDir, series.RootName + "_temp.star") : Path.Combine(folder, name + "_subtomograms.star");
                var item = new TaskItem
                {
                    TaskId = $"{_runId}-{name}-export-{Guid.NewGuid():N}", Stage = "export", RequiresGpu = true, MaxRuntimeSeconds = SeriesTaskSeconds,
                    Main = [ExportCommand(series, spec, export, positions, angles, ParticlePathsRelativeTo, output), WorkerCommands.GcCollect()]
                };
                item.ComputeInitFingerprint();
                ready.Add((plan, item, new(plan.Series, plan.ImportKey, plan.CtfKey, plan.Key, plan.Base, spec, folder, plan.Origin, export, output, positions, angles)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add((plan, "The particle export's files could not be prepared: " + ex.Message, true)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed.Add((plan, ex.Message, false)); }
        }
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            DateTime now = Clock();
            foreach (var plan in missing.Where(p => ExportStillDue(p.Series, p.ImportKey, p.CtfKey, p.Key))) RedoFrom(plan.Series, "ctf");
            foreach (var (plan, error, transient) in failed.Where(f => ExportStillDue(f.Plan.Series, f.Plan.ImportKey, f.Plan.CtfKey, f.Plan.Key)))
            {
                plan.Series.ExportFailure = new("export", plan.Key, error, transient ? now + StageRetryInterval : null);
                _logger.Warning("Warp Tomo series {Series}: particle export could not be issued: {Error}", plan.Series.Name, error);
            }
            foreach (var (plan, item, task) in ready)
                if (ExportStillDue(plan.Series, plan.ImportKey, plan.CtfKey, plan.Key)) _dispatchers[RunsOn("export")].Enqueue(item, task);
                else _forgottenExports.Add(plan.Folder);
            foreach (var plan in plans.Where(p => ready.All(r => r.Plan != p))) _forgottenExports.Add(plan.Folder);
            _seriesChanged = true; DecideSeries(now);
        }
    }
    /// <summary>
    /// The worker command exporting a series' particles at <paramref name="positionsAngstrom"/> with <paramref name="angles"/>:
    /// tilt series into <paramref name="output"/> with image paths relative to <paramref name="relativeTo"/>, or subtomograms.
    /// The worker takes a position and angle per tilt of each particle.
    /// </summary>
    internal static NamedSerializableObject ExportCommand(TiltSeries series, ExportSpec spec, ProcessingOptionsTomoSubReconstruction options, float3[] positionsAngstrom,
        float3[] angles, string relativeTo, string output)
    {
        float3[] perTilt = WarpHelper.Combine(positionsAngstrom.Select(p => WarpHelper.ArrayOfConstant(p, series.NTilts)).ToArray());
        float3[] anglesPerTilt = WarpHelper.Combine(angles.Select(a => WarpHelper.ArrayOfConstant(a, series.NTilts)).ToArray());
        return spec.TiltSeries
            ? WorkerCommands.TomoExportParticleSeries(series.Path, options, perTilt, anglesPerTilt, relativeTo, output)
            : WorkerCommands.TomoExportParticleSubtomos(series.Path, options, perTilt, anglesPerTilt);
    }
    /// <summary>
    /// Under the lock: the series' import and CTF are still those an export was issued for, its matching is current, it is
    /// not excluded, and the score bounds are applied with the key it was issued with.
    /// </summary>
    private bool ExportStillDue(WarpTomoSeries s, ulong importKey, ulong ctfKey, ulong key) =>
        _series.Contains(s) && s.State == WarpTomoSeriesState.Imported && !s.Excluded && _picking.Applied != null
        && s.Completed.TryGetValue("import", out ulong import) && import == importKey
        && s.Completed.TryGetValue("ctf", out ulong ctf) && ctf == ctfKey && KeyCurrent(s, "ctf") && KeyCurrent(s, "match")
        && s.StageKeys.TryGetValue("export", out ulong current) && current == key;

    /// <summary>
    /// Outside the lock: checks what a finished export left. Tilt series count the particles the export keeps, those
    /// visible in enough tilts; subtomograms get the series' table, written relative to the space. A file-system error,
    /// or an output not there (yet), is transient.
    /// </summary>
    private ExportOutcome ReadExport(ExportTask task, string error)
    {
        if (error != null) return new(0, error, false);
        static ExportOutcome NotWritten(string what) => new(0, "The worker did not write " + what + ".", true, Missing: true);
        try
        {
            if (task.Spec.TiltSeries)
            {
                if (!File.Exists(task.Table)) return NotWritten("the particle table");
                if (task.Spec.Raw && !File.Exists(ParticleSeriesExportManifest.SidecarPath(task.Table))) return NotWritten("the tilt-stack geometry");
                var table = new Star(task.Table);
                int kept = table.RowCount == 0 ? 0 : table.GetColumn("rlnTomoVisibleFrames").Count(v => ParticleSeriesStar.Visible(v, task.Spec.MaxMissingTilts!.Value));
                return new(kept, null, false);
            }
            string name = task.Series.Name;
            var series = new TiltSeries(Path.Combine(task.Folder, name + ".tomostar"));
            if (Enumerable.Range(0, task.PositionsAngstrom.Length).FirstOrDefault(p => !File.Exists(series.SubtomoPath(task.Options, p)), -1) is >= 0 and var absent)
                return NotWritten($"subtomogram {absent + 1}");
            var star = ParticleSeriesStar.SubvolumeTable(series, task.PositionsAngstrom, task.Angles, true, (float)task.Spec.PixelAngstrom, ParticlePathsRelativeTo, null);
            star.Save(task.Table + ".writing"); File.Move(task.Table + ".writing", task.Table, true);
            return new(task.PositionsAngstrom.Length, null, false);
        }
        catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException) { return new(0, ex.Message, true); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(0, ex.Message, false); }
    }

    /// <summary>
    /// Under the lock: records a finished export under its key, unless the series' inputs or the bounds changed since it
    /// was issued; the folder of one not recorded goes. A failure is kept with its key and holds only the export; outputs
    /// not there are looked for again with an export made anew a while later, and missing again, the export failed.
    /// </summary>
    private void ApplyExport(ExportTask task, ExportOutcome outcome)
    {
        var s = task.Series; _seriesViewDirty = true;
        if (outcome == null || !ExportStillDue(s, task.ImportKey, task.CtfKey, task.Key))
        {
            if (!_series.Any(x => ExportFolder(x) == task.Folder)) _forgottenExports.Add(task.Folder);
            return;
        }
        if (outcome.Error != null)
        {
            s.ExportFailure = new("export", task.Key, outcome.Error, FailureRetryAt(s.ExportFailure, task.Key, outcome.Transient, outcome.Missing));
            _forgottenExports.Add(task.Folder);
            _logger.Warning("Warp Tomo series {Series}: particle export failed: {Error}", s.Name, outcome.Error);
            return;
        }
        s.Completed = new Dictionary<string, ulong>(s.Completed) { ["export"] = task.Key };
        s.ExportTablePath = task.Table; s.ExportedParticles = outcome.Particles; s.ExportedWith = task.Base; s.ExportOrigin = task.Origin; s.ExportFailure = null;
        LastResultAt = Clock();
    }

    /// <summary>Under the lock: the series' particle export is no longer recorded; its folder goes once nothing writes or reads it.</summary>
    private void SupersedeExport(WarpTomoSeries s)
    {
        if (ExportFolder(s) is { } folder) _forgottenExports.Add(folder);
        if (s.Completed.ContainsKey("export")) s.Completed = s.Completed.Where(c => c.Key != "export").ToDictionary(c => c.Key, c => c.Value);
        s.ExportTablePath = ""; s.ExportedParticles = null; s.ExportedWith = null; s.ExportOrigin = null;
        _seriesChanged = _seriesViewDirty = true;
    }
    /// <summary>Under the lock: forgets the series' particle export, and its failure.</summary>
    private void ForgetExport(WarpTomoSeries s)
    {
        SupersedeExport(s); s.ExportFailure = null;
    }
    /// <summary>
    /// Under the lock, as a run starts: the export folders no series records go, or once no export job reads the session.
    /// Nothing is in flight yet.
    /// </summary>
    private void PruneExports()
    {
        try
        {
            if (!Directory.Exists(ExportDirectory)) return;
            var recorded = _series.Select(ExportFolder).Where(f => f != null).ToHashSet(StringComparer.Ordinal);
            var unrecorded = Directory.EnumerateDirectories(ExportDirectory).SelectMany(series => Directory.EnumerateDirectories(series).DefaultIfEmpty(series))
                .Where(f => !recorded.Contains(f)).ToArray();
            if (_exports.Active) _forgottenExports.UnionWith(unrecorded);
            else foreach (string folder in unrecorded) DeleteExportFolder(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not remove unused particle exports of {Session}", Identity.Key); }
    }
    /// <summary>Deletes an export folder, and its series' folder once no other version is in it.</summary>
    private void DeleteExportFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            string series = Path.GetDirectoryName(folder)!;
            if (series != ExportDirectory && Directory.Exists(series) && !Directory.EnumerateFileSystemEntries(series).Any()) Directory.Delete(series);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not delete the particle export {Folder}", folder); }
    }

    /// <summary>Makes the series' failed particle export again with its current inputs.</summary>
    public void RetryExport(string series, string by = "")
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.ExportFailure == null) throw new InvalidOperationException($"Particle export of {series} did not fail.");
            s.ExportFailure = null; RecordSeriesAction(by, $"Retried the particle export of {series}", WarpTomoImpact.None);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
    }

    /// <summary>Excludes the series from particle export, from the picking's totals and from every export job, or takes it back.</summary>
    public void SetSeriesExcluded(string series, bool excluded, string by = "")
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.Excluded == excluded) return;
            s.Excluded = excluded; TotalExcluded(s);
            RecordSeriesAction(by, excluded ? $"Excluded {series}" : $"Included {series} again", WarpTomoImpact.None);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
    }
    /// <summary>Rates the series from 1 to 5; null takes its rating away.</summary>
    public void SetSeriesRating(string series, int? rating, string by = "")
    {
        if (rating is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(rating), "A rating is from 1 to 5.");
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.Rating == rating) return;
            s.Rating = rating; RecordSeriesAction(by, rating is { } r ? $"Rated {series} {r} of 5" : $"Took the rating of {series} away", WarpTomoImpact.None);
            _seriesChanged = _seriesViewDirty = true; Commanded(); PublishSetup();
        }
        Publish();
    }

    /// <summary>Under the lock, once the stages are decided: the session's particle export totals, and what each export job would take now.</summary>
    private void PublishParticleExport(WarpTomoSettings settings)
    {
        _exportCounts = CountExports(settings);
        if (StageOff(settings, "export")) { _particleExportStatus = WarpTomoParticleExportStatus.Empty; return; }
        var counted = _series.Where(s => s.State == WarpTomoSeriesState.Imported && !s.Excluded && s.Stages.TryGetValue("export", out _)).ToArray();
        var done = counted.Where(s => s.Stages["export"] == WarpTomoStageStatus.Done).ToArray();
        int failed = counted.Count(s => s.Stages["export"] is WarpTomoStageStatus.Failed or WarpTomoStageStatus.Blocked);
        _particleExportStatus = new(true, done.Length, done.Sum(s => (long)(s.ExportedParticles ?? 0)), done.Sum(s => (long)(s.ExportDroppedByMissingTilts ?? 0)),
            counted.Length - done.Length - failed, failed, _picking.Applied == null, ParticleExportHint(settings));
    }
}

/// <summary>
/// What each export would take now, by the lowest rating it takes (index 0: any rating, rated or not; 1 to 5): the series
/// with current CTF results, with tomograms, with denoised tomograms, with exported particles, and those particles.
/// </summary>
public sealed record WarpTomoExportCounts(int[] TiltSeries, int[] Tomograms, int[] Denoised, int[] ParticleSeries, long[] Particles)
{
    public static readonly WarpTomoExportCounts Empty = new(new int[6], new int[6], new int[6], new int[6], new long[6]);
    public int Series(WarpTomoExportSelection selection) => (selection.Kind switch
    {
        WarpTomoExportKind.TiltSeries => TiltSeries,
        WarpTomoExportKind.Tomograms => selection.Denoised ? Denoised : Tomograms,
        _ => ParticleSeries
    })[selection.MinRating ?? 0];
    public long ParticlesOf(int? minRating) => Particles[minRating ?? 0];
}

/// <summary>
/// The session's particle export: series exported, their particles and the picks within the bounds left out as missing
/// from more than the maximum missing tilts, series still waiting and failed (excluded series not counted), whether
/// export waits for score bounds to be applied, and a note on the box (null without one).
/// </summary>
public sealed record WarpTomoParticleExportStatus(bool Enabled, int Series, long Particles, long DroppedByMissingTilts, int Waiting, int Failed, bool WaitingForBounds,
    string BoxHint)
{
    public static readonly WarpTomoParticleExportStatus Empty = new(false, 0, 0, 0, 0, 0, false, null);
}
