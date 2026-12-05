using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Headers;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Services.WarpTomo;

/// <summary>
/// Template matching: one template per session, from an EMDB entry (downloaded once by Relay's server and kept by its ID),
/// a map file, or a map on another job's output in the space, read where it is. The template is prepared in the
/// background while processing runs; its contents, pixel size and flip make its fingerprint, which the matching's stage
/// key takes, so a template made anew from the same contents redoes nothing. Each series is matched on the Heavy lane
/// once its CTF is current, from its CTF's metadata snapshot, beside its reconstruction and denoising, in a folder of its
/// own that holds only its current matching's files; its picks feed the session's histograms and score bounds
/// (<see cref="UpdatePicking"/>).
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>A series' template matching, issued for its import and CTF under <see cref="Key"/>, with the template at <see cref="TemplatePath"/>.</summary>
    internal sealed record MatchTask(WarpTomoSeries Series, ulong ImportKey, ulong CtfKey, ulong Key, MatchOutputs Outputs, float DepthAngstrom, string TemplatePath) : LaneTask;
    /// <summary>The picks table and the score and orientation volumes a matching writes.</summary>
    internal sealed record MatchOutputs(string Table, string Scores, string Angles)
    {
        public string[] All => [Table, Scores, Angles];
    }
    /// <summary>
    /// Each pick's score (σ), depth along Z in the tomogram (Å), amplitude, position (fractions of the volume
    /// along X, Y and Z), angles (rot, tilt, psi, °) and row in the picks table; <see cref="Rejected"/> counts the table's
    /// rows that are no picks: without a finite score or amplitude, or outside the volume.
    /// </summary>
    internal sealed record PickValues(float[] Score, float[] Depth, float[] Amplitude, float[] X, float[] Y, float[] Z, float[] Rot, float[] Tilt, float[] Psi,
        int[] Rows, int Rejected = 0);

    /// <summary>Where a template comes from: the file it is read from, its description, the EMDB entry it is downloaded from, and the name its matching files take.</summary>
    private sealed record TemplateSource(string Path, string Description, int? Emdb, string Name);
    /// <summary>
    /// A preparation's template, or why there is none and the source's size and time it was tried with. A lasting
    /// problem (no such EMDB entry, a map that is not a cube or has no pixel size) is tried again only once the source or
    /// the settings change.
    /// </summary>
    private sealed record TemplatePreparation(ulong Spec, WarpTomoTemplate Template, string Problem, FileStats? Stats = null, bool Lasting = false);

    /// <summary>The time out is for the response's headers: a map's body is read while it keeps coming (<see cref="EmdbStallTimeout"/>).</summary>
    private static readonly HttpClient EmdbHttp = new() { Timeout = TimeSpan.FromMinutes(2) };
    /// <summary>Where EMDB entries are fetched from; tests give their own.</summary>
    internal IEmdbClient EmdbClient { get; set; } = new EmdbClient(EmdbHttp);
    /// <summary>How long a map's download may send nothing before it fails.</summary>
    internal TimeSpan EmdbStallTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// The file of a map on a job's output in the session's space, by job, output port and map index, or why there is none
    /// (Path null); a relative path is taken from the space's folder. The job running the session sets it.
    /// </summary>
    public Func<int, string, int, (string Path, string Problem)> TemplateOutputs { get; set; }
    /// <summary>The mirrored templates, by fingerprint; the EMDB maps and entries downloaded, by ID.</summary>
    internal string TemplateDirectory => Path.Combine(Identity.SessionDirectory, "templates");
    internal string EmdbDirectory => Path.Combine(TemplateDirectory, "emdb");
    /// <summary>A folder per series: the CTF metadata its matching read, and the matching's files in its <c>matching</c> folder.</summary>
    internal string MatchDirectory => Path.Combine(Identity.SessionDirectory, "templatematch");
    internal string MatchFolder(string series) => Path.Combine(MatchDirectory, series);

    // Saved with the state.
    private WarpTomoTemplate _template;
    // Under the lock.
    private bool _templateReady; private string _templateProblem = "";
    private WarpTomoTemplateStatus _templateStatus = WarpTomoTemplateStatus.None;
    /// <summary>Series whose matching folders go once no matching of theirs is in flight.</summary>
    private readonly HashSet<string> _forgottenMatching = new(StringComparer.Ordinal);
    // On the processing loop only.
    private Task<TemplatePreparation> _templatePreparing;
    private (ulong Spec, FileStats? Stats, DateTime At, bool Lasting)? _templateFailed;
    private bool _pruneTemplates;
    /// <summary>How long after a template could not be prepared from an unchanged source it is tried again.</summary>
    internal TimeSpan TemplateRetryInterval { get; set; } = TimeSpan.FromSeconds(60);
    public WarpTomoTemplateStatus Template => _templateStatus;

    /// <summary>What the template settings name: its source, and the pixel size and flip it is prepared with; null without a source.</summary>
    internal static ulong? TemplateSpec(WarpTomoTemplateMatching tm) => tm.TemplateSource switch
    {
        null => null,
        var source => StageKey.Fingerprint(new
        {
            Source = source, Reference = source switch
            {
                WarpTomoTemplateSource.Emdb => (object)tm.EmdbEntry,
                WarpTomoTemplateSource.File => tm.TemplatePath,
                _ => new { tm.TemplateJobId, tm.TemplatePort, tm.TemplateMapIndex }
            },
            tm.TemplatePixelSizeAngstrom, tm.FlipTemplate
        })
    };
    /// <summary>Under the lock: the fingerprint matching's keys take; null until the template the settings name is prepared.</summary>
    private ulong? TemplateFingerprint(WarpTomoSettings s) =>
        s.TemplateMatching.Enabled && _template is { } t && TemplateSpec(s.TemplateMatching) == t.Spec ? t.Fingerprint : null;
    /// <summary>How a map on a job's output is named, e.g. "J5 · Maps 2".</summary>
    internal static string TemplateJobOutputName(int job, string port, int index) => $"J{job} · {port} {index + 1}";

    /// <summary>
    /// On the processing loop: takes a finished preparation, checks the template's source for a change, and prepares it
    /// in the background when it changed or the settings name another; a preparation for a template the settings no longer
    /// name is left out once it finishes, and the one they name is prepared after it. Matching waits while the template is prepared and while its source
    /// cannot be read; a source it could not be prepared from is tried again once it changes, or a while later unless the
    /// problem lasts.
    /// </summary>
    private void RefreshTemplate(CancellationToken token)
    {
        WarpTomoSettings settings; WarpTomoTemplate current;
        lock (_sync) { settings = Settings; current = _template; }
        var tm = settings.TemplateMatching; ulong? spec = tm.Enabled ? TemplateSpec(tm) : null;
        if (_templatePreparing is { IsCompleted: true } done)
        {
            _templatePreparing = null;
            if (done.IsCompletedSuccessfully && done.Result.Spec == spec)
            {
                if (done.Result.Template is { } prepared) { lock (_sync) AdoptTemplate(prepared); current = prepared; _templateFailed = null; }
                else
                {
                    _templateFailed = (done.Result.Spec, done.Result.Stats, Clock(), done.Result.Lasting);
                    lock (_sync) SetTemplate(false, done.Result.Problem);
                    return;
                }
            }
            else if (done.IsFaulted) _logger.Warning(done.Exception, "Warp Tomo session {Session}: the template's preparation failed", Identity.Key);
        }
        if (_templatePreparing != null) return;
        if (_pruneTemplates) PruneTemplates();
        if (spec is not { } s) { lock (_sync) SetTemplate(false, ""); return; }
        var (source, problem) = TemplateSourceOf(tm);
        if (problem != null) { lock (_sync) SetTemplate(false, problem); return; }
        var stats = FileStats.Of(new FileInfo(source.Path));
        if (stats == null && source.Emdb == null) { lock (_sync) SetTemplate(false, $"The template {source.Description} cannot be read."); return; }
        if (TemplatePrepared(current, s, source, stats))
        {
            lock (_sync) SetTemplate(true, "");
            return;
        }
        if (_templateFailed is { } failed && failed.Spec == s && failed.Stats == stats && (failed.Lasting || Clock() - failed.At < TemplateRetryInterval)) return;
        _templatePreparing = Task.Run(() => PrepareTemplateAsync(s, tm, source, current, token), token);
        lock (_sync) SetTemplate(false, "");
    }
    /// <summary>Whether <paramref name="current"/> is the template <paramref name="spec"/> names, prepared from its source as it is now.</summary>
    private static bool TemplatePrepared(WarpTomoTemplate current, ulong spec, TemplateSource source, FileStats? stats) =>
        current is { } c && c.Spec == spec && c.SourcePath == source.Path && stats is { } now && now.Length == c.SourceLength
        && now.WriteTicks == c.SourceWriteTicks && File.Exists(c.Path);
    /// <summary>
    /// On restore: the saved template, ready while the settings name it and its source is unchanged, so that a session
    /// not processing shows it. Processing checks it again and prepares another when it must.
    /// </summary>
    private void RestoreTemplateStatus()
    {
        var tm = Settings.TemplateMatching;
        bool ready = tm.Enabled && TemplateSpec(tm) is { } spec && TemplateSourceOf(tm) is ({ } source, null)
            && TemplatePrepared(_template, spec, source, FileStats.Of(new FileInfo(source.Path)));
        SetTemplate(ready, "");
    }
    /// <summary>Under the lock.</summary>
    private void SetTemplate(bool ready, string problem)
    {
        if (problem.Length > 0 && problem != _templateProblem) _logger.Warning("Warp Tomo session {Session}: {Problem}", Identity.Key, problem);
        _templateReady = ready; _templateProblem = problem;
        _templateStatus = new(_template, ready, _templatePreparing is { IsCompleted: false }, problem);
    }

    /// <summary>Where the settings' template is read from, or why it cannot be.</summary>
    private (TemplateSource Source, string Problem) TemplateSourceOf(WarpTomoTemplateMatching tm)
    {
        static string Safe(string name) => Regex.Replace(name, "[^A-Za-z0-9._-]", "_");
        switch (tm.TemplateSource)
        {
            case WarpTomoTemplateSource.Emdb:
                int id = tm.EmdbEntry!.Value;
                return (new(Path.Combine(EmdbDirectory, $"emd_{Emdb.Padded(id)}.mrc"), Emdb.Name(id), id, $"emd_{Emdb.Padded(id)}"), null);
            case WarpTomoTemplateSource.File:
                string file = Path.GetFullPath(Path.Combine(Identity.SpaceDirectory, tm.TemplatePath));
                return (new(file, file, null, Safe(Path.GetFileNameWithoutExtension(file))), null);
            default:
                int job = tm.TemplateJobId!.Value;
                string description = TemplateJobOutputName(job, tm.TemplatePort, tm.TemplateMapIndex);
                if (TemplateOutputs == null) return (null, "The template's job outputs are not available.");
                string path, problem;
                try { (path, problem) = TemplateOutputs(job, tm.TemplatePort, tm.TemplateMapIndex); }
                catch (Exception ex) { return (null, $"The template {description} could not be looked up: {ex.Message}"); }
                if (path == null) return (null, problem);
                return (new(Path.GetFullPath(Path.Combine(Identity.SpaceDirectory, path)), description, null, Safe($"J{job}_{tm.TemplatePort}_{tm.TemplateMapIndex + 1}")), null);
        }
    }

    /// <summary>
    /// In the background: downloads an EMDB entry's map unless a whole one is kept, and its description; then hashes the
    /// source and, unless it holds the current template's contents, prepares it: its pixel size, and with Flip template its
    /// mirrored copy, named by its fingerprint. A kept EMDB map it cannot be prepared from is downloaded again next time.
    /// </summary>
    private async Task<TemplatePreparation> PrepareTemplateAsync(ulong spec, WarpTomoTemplateMatching tm, TemplateSource source, WarpTomoTemplate current, CancellationToken token)
    {
        try
        {
            EmdbEntry entry = null;
            if (source.Emdb is { } id)
            {
                Directory.CreateDirectory(EmdbDirectory);
                if (File.Exists(source.Path) && Emdb.MrcProblem(source.Path) is { } damaged)
                {
                    _logger.Warning("Warp Tomo session {Session}: the kept map of {Entry} is not whole ({Problem}); it is downloaded again", Identity.Key, source.Description, damaged);
                    File.Delete(source.Path);
                }
                if (!File.Exists(source.Path))
                {
                    _logger.Information("Warp Tomo session {Session}: downloading {Entry}'s map from EMDB", Identity.Key, source.Description);
                    try
                    {
                        await using var map = await EmdbClient.OpenMapAsync(id, token).ConfigureAwait(false);
                        await Emdb.SaveMapAsync(map, source.Path, EmdbStallTimeout, token).ConfigureAwait(false);
                    }
                    catch (EmdbEntryMissingException missing) { return new(spec, null, $"The template {source.Description} cannot be prepared: {missing.Message}", null, Lasting: true); }
                }
                // The entry's description is only shown: one that cannot be fetched now is fetched with the next preparation.
                string described = Path.ChangeExtension(source.Path, ".json");
                try
                {
                    entry = File.Exists(described) ? JsonSerializer.Deserialize<EmdbEntry>(File.ReadAllText(described)) : null;
                    if (entry == null)
                    {
                        entry = await EmdbClient.EntryAsync(id, token).ConfigureAwait(false);
                        File.WriteAllText(described + ".writing", JsonSerializer.Serialize(entry)); File.Move(described + ".writing", described, true);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    _logger.Warning(ex, "Warp Tomo session {Session}: {Entry}'s description could not be fetched", Identity.Key, source.Description);
                }
            }
            var stats = FileStats.Of(new FileInfo(source.Path)) ?? throw new FileNotFoundException("The file is not there.", source.Path);
            string hash = ReferenceRevision.ContentHash(source.Path, stats) ?? throw new IOException("The file cannot be read.");
            if (current is { } c && c.Spec == spec && c.Hash == hash && File.Exists(c.Path))
                return new(spec, c with { SourcePath = source.Path, SourceLength = stats.Length, SourceWriteTicks = stats.WriteTicks, Emdb = entry ?? c.Emdb }, "");
            var header = MapHeader.ReadFromFile(source.Path); var d = header.Dimensions;
            if (d.X != d.Y || d.Y != d.Z) return new(spec, null, $"The template {source.Description} is {d.X}×{d.Y}×{d.Z} voxels; matching needs a cube.", stats, Lasting: true);
            if (tm.TemplatePixelSizeAngstrom == null && header.PixelSize.X <= 0) return new(spec, null, $"The template {source.Description} gives no pixel size; set it.", stats, Lasting: true);
            var (file, path) = PrepareTemplate(source.Path, (double?)tm.TemplatePixelSizeAngstrom, tm.FlipTemplate, hash);
            return new(spec, new WarpTomoTemplate
            {
                Spec = spec, Source = source.Description, SourcePath = source.Path, SourceLength = stats.Length, SourceWriteTicks = stats.WriteTicks, Hash = hash,
                Path = path, Name = source.Name + (tm.FlipTemplate ? "_flipx" : ""), DimensionsPx = [file.Dims.X, file.Dims.Y, file.Dims.Z],
                PixelSizeAngstrom = file.MatchPixelSize, PixelSizeFromHeader = file.PixelSizeFromHeader, Flipped = tm.FlipTemplate, Emdb = entry
            }, "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (source.Emdb != null)
                try { File.Delete(source.Path); }
                catch (Exception deleting) when (deleting is IOException or UnauthorizedAccessException) { _logger.Warning(deleting, "Warp Tomo could not delete the map of {Entry}", source.Description); }
            return new(spec, null, $"The template {source.Description} cannot be prepared: {ex.Message}", FileStats.Of(new FileInfo(source.Path)));
        }
    }
    /// <summary>
    /// The template file to match with: the source itself, or its copy mirrored along X, written once per contents and
    /// pixel size under its fingerprint and moved into place whole, so a copy queued tasks read is never rewritten.
    /// </summary>
    private (TemplateFile File, string Path) PrepareTemplate(string source, double? pixelAngstrom, bool flip, string hash)
    {
        if (!flip) { var file = TemplateMatchSetup.PrepareTemplateFile(source, pixelAngstrom, false, TemplateDirectory); return (file, file.Path); }
        string staging = Path.Combine(TemplateDirectory, $".preparing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var flipped = TemplateMatchSetup.PrepareTemplateFile(source, pixelAngstrom, true, staging);
            string path = Path.Combine(TemplateDirectory, $"{WarpTomoTemplate.FingerprintOf(hash, flipped.MatchPixelSize, true):x16}.mrc");
            if (!File.Exists(path)) File.Move(flipped.Path, path);
            return (flipped, path);
        }
        finally
        {
            try { Directory.Delete(staging, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not delete {Folder}", staging); }
        }
    }

    /// <summary>
    /// On the processing loop, while no template is prepared: deletes what the template folder holds besides the current
    /// template, its source and description, the EMDB entry the settings name, and the templates of matchings in flight,
    /// which are looked at again later.
    /// </summary>
    private void PruneTemplates()
    {
        var keep = new HashSet<string>(StringComparer.Ordinal); bool inFlight;
        lock (_sync)
        {
            if (_template is { } t) keep.UnionWith([t.Path, t.SourcePath, Path.ChangeExtension(t.SourcePath, ".json")]);
            // An EMDB entry the settings name is kept for its preparation.
            if (Settings.TemplateMatching is { Enabled: true, TemplateSource: WarpTomoTemplateSource.Emdb, EmdbEntry: not null } && TemplateSourceOf(Settings.TemplateMatching).Source is { } named)
                keep.UnionWith([named.Path, Path.ChangeExtension(named.Path, ".json")]);
            var tasks = _dispatchers[RunsOn("match")].InFlight.Values.OfType<MatchTask>().Select(m => m.TemplatePath).Where(p => !keep.Contains(p)).ToArray();
            inFlight = tasks.Length > 0; keep.UnionWith(tasks);
        }
        _pruneTemplates = inFlight;
        if (!Directory.Exists(TemplateDirectory)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(TemplateDirectory, "*", SearchOption.AllDirectories).Where(f => !keep.Contains(f)).ToArray()) File.Delete(file);
            foreach (string folder in Directory.EnumerateDirectories(TemplateDirectory, "*", SearchOption.AllDirectories).OrderByDescending(f => f.Length).ToArray())
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _pruneTemplates = true;
            _logger.Warning(ex, "Warp Tomo could not remove unused templates of {Session}", Identity.Key);
        }
    }

    /// <summary>
    /// Under the lock: makes <paramref name="prepared"/> the session's template. One with other contents, pixel size or
    /// flip makes matching anew on every series; the templates no longer used go once no matching uses them.
    /// </summary>
    private void AdoptTemplate(WarpTomoTemplate prepared)
    {
        bool other = _template?.Fingerprint != prepared.Fingerprint;
        if (_template?.Path != prepared.Path || _template?.SourcePath != prepared.SourcePath) _pruneTemplates = true;
        _template = prepared; _seriesChanged = _seriesViewDirty = true;
        SetTemplate(true, "");
        DecideSeries(Clock());
        if (other) _logger.Information("Warp Tomo session {Session}: matching with template {Template}", Identity.Key, prepared.Source);
    }

    /// <summary>The matching options for the settings and template.</summary>
    private static ProcessingOptionsTomoFullMatch MatchOptions(WarpTomoSettings s, WarpTomoTemplate template)
    {
        var tm = s.TemplateMatching;
        var match = TemplateMatchSetup.BuildOptions(SeriesOptions(s), new TemplateMatchSettings
        {
            TomoPixelSize = (double)s.Reconstruction.PixelSizeAngstrom, TemplatePixelSize = template.PixelSizeAngstrom,
            TemplateDiameter = (int)Math.Round(tm.DiameterAngstrom), PeakDistance = tm.PeakDistanceAngstrom is { } distance ? (int)Math.Round(distance) : null,
            Symmetry = tm.Symmetry, HealpixOrder = tm.SamplingHealpixOrder, BatchAngles = tm.BatchOrientations, NResults = tm.MaxCandidatesPerTomogram,
            Tophat = tm.TophatFilter, MatchTopK = tm.OrientationsPerVoxel, RefineStarts = tm.RefinementStartsPerPeak, RefineFitBfactor = tm.FitAmplitudeAndBfactor,
            RefineFitHighpass = (double)tm.EnvelopeHighpassAngstrom, RefineExportTiltSpectra = tm.ExportTiltSpectra,
            OptimizePosesAngPix = (double?)tm.PoseRefinementPixelSizeAngstrom, TiltRange = (double?)tm.TiltRangeDegrees, MaxMissingTilts = tm.MaxMissingTilts ?? -1,
            Lowpass = (double)tm.LowpassNyquist, LowpassSigma = (double)tm.LowpassSigmaNyquist
        });
        match.TemplateName = template.Name;
        return match;
    }
    /// <summary>
    /// The tomogram's depth along Z, Å, which a pick's Z fraction is a fraction of, as Warp converts a pick's position
    /// (<see cref="OptionsWarp.NormalizedTomoPositionAngstrom"/>).
    /// </summary>
    internal static float PickDepthAngstrom(WarpTomoSettings s) => SeriesOptions(s).NormalizedTomoPositionAngstrom(new float3(0, 0, 1)).Z;
    /// <summary>The matching volume's pixel size, Å, as Warp bins the tilts for it from the reconstruction's.</summary>
    private static decimal MatchPixel(WarpTomoSettings s)
    {
        var o = Processing(s, 1, 1).Options(); o.Tasks.TomoFullReconstructPixel = s.Reconstruction.PixelSizeAngstrom;
        return o.GetProcessingTomoFullMatch().BinnedPixelSizeMean;
    }
    private sealed record MatchPlan(WarpTomoSeries Series, ulong ImportKey, ulong CtfKey, ulong Key);

    /// <summary>
    /// Issues the matching of each series that is due, oldest import first, while the Heavy lane has room after the
    /// series stages (<see cref="LowPriorityRoom"/>), and while the template is ready. The folders of series whose matching was
    /// forgotten go. Each starts in the series' folder, emptied, from a copy of its CTF snapshot, so the series' later stages
    /// never change what it reads.
    /// </summary>
    private void IssueMatching(CancellationToken token)
    {
        var plans = new List<MatchPlan>(); WarpTomoSettings settings; WarpTomoTemplate template; string[] forgotten;
        lock (_sync)
        {
            settings = Settings; template = _template;
            var matching = _dispatchers[RunsOn("match")].InFlight.Values.OfType<MatchTask>().Select(m => m.Series.Name).ToHashSet(StringComparer.Ordinal);
            forgotten = _forgottenMatching.Where(name => !matching.Contains(name)).ToArray();
            _forgottenMatching.ExceptWith(forgotten);
            if (_templateReady && template != null)
            {
                int room = LowPriorityRoom(RunsOn("match"));
                foreach (var s in _series.Where(s => s.MatchDue).OrderBy(s => s.ImportedAt))
                {
                    if (room-- <= 0) break;
                    plans.Add(new(s, s.Completed["import"], s.Completed["ctf"], s.StageKeys["match"]));
                    s.Completed = s.Completed.Where(c => c.Key != "match").ToDictionary(c => c.Key, c => c.Value);
                    s.MatchTablePath = s.MatchScorePath = s.MatchAnglesPath = "";
                    s.MatchDue = false; _seriesChanged = _seriesViewDirty = true;
                }
            }
        }
        foreach (string name in forgotten.Except(plans.Select(p => p.Series.Name)))
            try { if (Directory.Exists(MatchFolder(name))) Directory.Delete(MatchFolder(name), true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not delete the matching files of {Series}", name); }
        if (plans.Count == 0) return;
        var missing = new List<MatchPlan>(); var failed = new List<(MatchPlan Plan, string Error, bool Transient)>(); var ready = new List<(MatchPlan Plan, TaskItem Item, MatchTask Task)>();
        var options = MatchOptions(settings, template); float depth = PickDepthAngstrom(settings);
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            string name = plan.Series.Name, folder = MatchFolder(name), path = Path.Combine(folder, name + ".tomostar");
            try
            {
                if (!File.Exists(SnapshotPath(name, "ctf"))) { missing.Add(plan); continue; }
                // The previous matching's files and diagnostics go with it.
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                Directory.CreateDirectory(folder);
                File.Copy(SnapshotPath(name, "ctf"), Path.Combine(folder, name + ".xml"), true);
                TiltSeries series;
                try { series = new TiltSeries(path); series.ThrowIfMetaUnreadable(); }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException) { missing.Add(plan); continue; }
                var outputs = new MatchOutputs(series.MatchTablePath(options), series.MatchCorrelationPath(options), series.MatchAngleIDPath(options));
                var item = new TaskItem
                {
                    TaskId = $"{_runId}-{name}-match-{Guid.NewGuid():N}", Stage = "match", RequiresGpu = true, MaxRuntimeSeconds = SeriesTaskSeconds,
                    Main = [WorkerCommands.TomoMatch(path, options, template.Path)]
                };
                item.ComputeInitFingerprint();
                ready.Add((plan, item, new(plan.Series, plan.ImportKey, plan.CtfKey, plan.Key, outputs, depth, template.Path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add((plan, "The matching's files could not be prepared: " + ex.Message, true)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed.Add((plan, ex.Message, false)); }
        }
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            DateTime now = Clock();
            foreach (var plan in missing.Where(p => MatchStillDue(p.Series, p.ImportKey, p.CtfKey, p.Key))) RedoFrom(plan.Series, "ctf");
            foreach (var (plan, error, transient) in failed.Where(f => MatchStillDue(f.Plan.Series, f.Plan.ImportKey, f.Plan.CtfKey, f.Plan.Key)))
            {
                plan.Series.MatchFailure = new("match", plan.Key, error, transient ? now + StageRetryInterval : null);
                _logger.Warning("Warp Tomo series {Series}: template matching could not be issued: {Error}", plan.Series.Name, error);
            }
            foreach (var (plan, item, task) in ready)
                if (MatchStillDue(plan.Series, plan.ImportKey, plan.CtfKey, plan.Key) && _template?.Fingerprint == template.Fingerprint) _dispatchers[RunsOn("match")].Enqueue(item, task);
                else _forgottenMatching.Add(plan.Series.Name);
            _seriesChanged = true; DecideSeries(now);
        }
    }
    /// <summary>Under the lock: the series' import and CTF are still those a matching was issued for, under the key it was issued with.</summary>
    private bool MatchStillDue(WarpTomoSeries s, ulong importKey, ulong ctfKey, ulong key) =>
        _series.Contains(s) && s.State == WarpTomoSeriesState.Imported && s.Completed.TryGetValue("import", out ulong import) && import == importKey
        && s.Completed.TryGetValue("ctf", out ulong ctf) && ctf == ctfKey && KeyCurrent(s, "ctf")
        && s.StageKeys.TryGetValue("match", out ulong current) && current == key;

    /// <summary>What the session read of a finished matching: its picks, or why it failed; <see cref="Missing"/> marks outputs not there (yet).</summary>
    private sealed record MatchOutcome(PickValues Picks, string Error, bool Transient, bool Missing = false);

    /// <summary>Outside the lock: reads the picks table a matching left; a file-system error, or an output not there yet, is transient.</summary>
    private static MatchOutcome ReadMatch(MatchTask task, string error)
    {
        if (error != null) return new(null, error, false);
        try
        {
            if (task.Outputs.All.FirstOrDefault(file => !File.Exists(file)) is { } absent)
                return new(null, "The worker did not write " + Path.GetFileName(absent) + ".", true, Missing: true);
            return new(ReadPicks(task.Outputs.Table, task.DepthAngstrom), null, false);
        }
        catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException) { return new(null, ex.Message, true); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(null, ex.Message, false); }
    }
    /// <summary>
    /// A picks table's picks: scores, depths (Å) in a tomogram <paramref name="depthAngstrom"/> deep (<see cref="PickDepthAngstrom"/>),
    /// amplitudes, positions and angles; rows without a finite score or amplitude, or outside the volume, are counted, not taken.
    /// </summary>
    internal static PickValues ReadPicks(string table, float depthAngstrom) => ReadPicks(new Star(table), depthAngstrom);
    internal static PickValues ReadPicks(Star star, float depthAngstrom)
    {
        float[] Column(string name) => star.HasColumn(name)
            ? star.GetColumn(name).Select(v => float.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray()
            : throw new InvalidDataException($"The picks table has no {name} column.");
        float[] score = Column("rlnAutopickFigureOfMerit"), z = Column("rlnCoordinateZ"), amplitude = Column("wrpTemplateMatchAmplitude");
        float[] x = Column("rlnCoordinateX"), y = Column("rlnCoordinateY"), rot = Column("rlnAngleRot"), tilt = Column("rlnAngleTilt"), psi = Column("rlnAnglePsi");
        int[] picks = Enumerable.Range(0, score.Length).Where(i => float.IsFinite(score[i]) && float.IsFinite(amplitude[i]) && z[i] >= 0 && z[i] < 1).ToArray();
        float[] Take(float[] column) => [.. picks.Select(i => column[i])];
        return new(Take(score), [.. picks.Select(i => z[i] * depthAngstrom)], Take(amplitude), Take(x), Take(y), Take(z), Take(rot), Take(tilt), Take(psi),
            picks, score.Length - picks.Length);
    }

    /// <summary>
    /// Under the lock: records a finished matching under its key, unless the series' import, CTF or matching key changed
    /// since it was issued; that one's folder goes. A failure is kept with its key, and holds only the matching. Outputs
    /// not there are looked for again with a matching made anew a while later; missing again, the matching failed.
    /// </summary>
    private void ApplyMatch(MatchTask task, MatchOutcome outcome)
    {
        var s = task.Series; _seriesViewDirty = true;
        if (outcome == null || !MatchStillDue(s, task.ImportKey, task.CtfKey, task.Key))
        {
            // No matching of the series is issued while this one is in flight, so its folder holds nothing else, unless a
            // series of the same name has a matching recorded.
            if (!_series.Any(x => x.Name == s.Name && x.Completed.ContainsKey("match"))) _forgottenMatching.Add(s.Name);
            return;
        }
        if (outcome.Error != null)
        {
            s.MatchFailure = new("match", task.Key, outcome.Error, FailureRetryAt(s.MatchFailure, task.Key, outcome.Transient, outcome.Missing));
            _logger.Warning("Warp Tomo series {Series}: template matching failed: {Error}", s.Name, outcome.Error);
            return;
        }
        s.Completed = new Dictionary<string, ulong>(s.Completed) { ["match"] = task.Key };
        s.MatchTablePath = task.Outputs.Table; s.MatchScorePath = task.Outputs.Scores; s.MatchAnglesPath = task.Outputs.Angles; s.MatchFailure = null;
        _pickValues[s.Name] = (task.Key, outcome.Picks);
        LastResultAt = Clock();
    }

    /// <summary>Under the lock: forgets the series' matching and the export made from it; its folder goes once no matching of it is in flight.</summary>
    private void ForgetMatching(WarpTomoSeries s)
    {
        if (s.Completed.ContainsKey("match")) s.Completed = s.Completed.Where(c => c.Key != "match").ToDictionary(c => c.Key, c => c.Value);
        s.MatchTablePath = s.MatchScorePath = s.MatchAnglesPath = ""; s.MatchFailure = null;
        _forgottenMatching.Add(s.Name); _seriesChanged = _seriesViewDirty = true;
        ForgetExport(s);
    }
    /// <summary>Under the lock, as a run starts: deletes the matching folders of series without a matching recorded.</summary>
    private void PruneMatching()
    {
        try
        {
            if (!Directory.Exists(MatchDirectory)) return;
            var recorded = _series.Where(s => s.Completed.ContainsKey("match")).Select(s => MatchFolder(s.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (string folder in Directory.EnumerateDirectories(MatchDirectory).Where(f => !recorded.Contains(f)).ToArray()) Directory.Delete(folder, true);
            foreach (string file in Directory.EnumerateFiles(MatchDirectory).ToArray()) File.Delete(file);
            _forgottenMatching.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not remove unused matching files of {Session}", Identity.Key); }
    }

    /// <summary>Makes the series' failed template matching again with its current inputs.</summary>
    public void RetryMatching(string series)
    {
        lock (_sync)
        {
            var s = SeriesNamed(series);
            if (s.MatchFailure == null) throw new InvalidOperationException($"Template matching of {series} did not fail.");
            s.MatchFailure = null; _seriesChanged = _seriesViewDirty = true; Commanded();
        }
        Publish();
    }
}
