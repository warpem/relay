using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Tools;

namespace Refund.Services.WarpTomo;

/// <summary>
/// A live tomography session: finds tilt movies and mdocs as they are written, runs each tilt's Motion &amp; CTF stage on
/// the Live lane's workers, and imports each tilt series once it is complete. Its catalog and results are saved in
/// <c>warp-tomo.json</c> in the session's folder.
/// </summary>
public sealed partial class WarpTomoSession : ILiveSession<WarpTomoSession, WarpTomoSettings, WarpTomoSessionSummary>
{
    public const string Live = "Live", Heavy = "Heavy", Denoiser = "Denoiser";
    /// <summary>The session's worker lanes, in order, with each one's folder under the job's <c>tasks</c> and <c>logs</c>.</summary>
    internal static readonly IReadOnlyList<(string Name, string Folder)> Lanes = [(Live, "live"), (Heavy, "heavy"), (Denoiser, "denoiser")];
    /// <summary>Whether <paramref name="lane"/> runs any stage with <paramref name="settings"/>: Live always; Heavy MissAlignment and template matching; Denoiser training and denoising.</summary>
    internal static bool LaneHasWork(WarpTomoSettings settings, string lane) => lane switch
    {
        Heavy => settings.MissAlignment.Enabled || settings.TemplateMatching.Enabled,
        Denoiser => settings.Denoising.Enabled,
        _ => true
    };

    private readonly object _sync = new();
    private readonly Serilog.ILogger _logger;
    public LiveSessionIdentity Identity { get; }
    private readonly List<WarpTomoTilt> _tilts = [];
    private ImmutableList<WarpTomoTilt> _view = ImmutableList<WarpTomoTilt>.Empty;
    private readonly HashSet<int> _changedRows = [];
    private readonly Dictionary<string, WarpTomoTilt> _byInput = new(StringComparer.Ordinal);
    private readonly List<WarpTomoMdoc> _mdocs = [];
    private ImmutableList<WarpTomoMdoc> _mdocView = ImmutableList<WarpTomoMdoc>.Empty;
    private bool _mdocsChanged;
    private readonly Dictionary<string, WarpTomoMdoc> _mdocByPath = new(StringComparer.Ordinal);
    private readonly SessionStateFile _stateFile;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _checkpointLoop;
    private CancellationTokenSource _runCancellation;
    private bool _disposed;
    private static readonly JsonSerializerOptions JsonOptions = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    public event Action Changed;

    public static string SummaryFile => "warp-tomo-summary.json";
    public static string Name => "Warp Tomo session";
    public static string ItemsName => "tilts";
    public static WarpTomoSession Create(LiveSessionIdentity identity, Serilog.ILogger logger, WarpTomoSettings initialSettings) => new(identity, logger, initialSettings);
    /// <summary>Only a loaded session processes; a saved one that says otherwise is from a run that ended without its last save.</summary>
    public static WarpTomoSessionSummary Stopped(WarpTomoSessionSummary saved) => saved with { Running = false, TiltRate = null };

    /// <summary>The settings processing runs with; discovery looks where they say, and starts over only where that changes.</summary>
    public WarpTomoSettings Settings
    {
        get;
        private set
        {
            field = value;
            if (MovieFolder(value) is var movies && movies != _movieListing.Folder) _movieListing.Folder = movies;
            if (MdocFolder(value) is var mdocs && mdocs != _mdocListing.Folder) _mdocListing.Folder = mdocs;
        }
    } = new();
    public IReadOnlyList<WarpTomoTilt> Tilts => _view;
    public IReadOnlyList<WarpTomoMdoc> Mdocs => _mdocView;
    public int ItemCount => _view.Count;
    public bool Running { get; private set; }
    private readonly LiveSessionExports _exports;
    public bool Exporting => _exports.Active;
    public bool SavesFailing => _stateFile.Failure != null;
    public DateTime SavedAt => _stateFile.SavedAt;
    public DateTime? StartedAt { get; private set; }
    public DateTime? LastInputAt { get; private set; }
    public DateTime? LastResultAt { get; private set; }
    private volatile WarpTomoCounts _counts = WarpTomoCounts.Empty;
    /// <summary>The counts of the latest refresh, all from the same one.</summary>
    public WarpTomoCounts Counts => _counts;
    public (int Total, int Failed, int Processed) Progress { get { var c = _counts; return (_view.Count, c.Failed, c.Processed + c.Failed); } }
    private ImmutableDictionary<string, (int Waiting, int Running)> _laneTasks = ImmutableDictionary<string, (int, int)>.Empty;
    /// <summary>
    /// The tasks issued to each lane and not yet collected, by lane name, as of the latest refresh: those no worker had
    /// claimed at the processing loop's latest look, and those a worker had.
    /// </summary>
    public IReadOnlyDictionary<string, (int Waiting, int Running)> LaneTasks => _laneTasks;
    // Under the lock: when the tilt movies of this run were found.
    private readonly EventRate _arrivals = new();
    /// <summary>The latest problem that needs attention, or "".</summary>
    public string Problem => _stateFile.Failure is { } failure ? "State could not be saved: " + failure
        : _runProblem.Length > 0 ? _runProblem : _models.TrainingProblem.Length > 0 ? _models.TrainingProblem : _discoveryProblem.Length > 0 ? _discoveryProblem : _mdocProblem;
    private string _runProblem = "", _discoveryProblem = "", _mdocProblem = "";

    public WarpTomoSessionSummary Summary
    {
        get
        {
            lock (_sync)
            {
                // The published series, which the Series tab shows: its counts are the tab's filters'.
                var c = _counts; PublishSeries(); var series = _seriesView;
                var tomograms = series.Where(s => s.TomogramPath.Length > 0).ToArray();
                var failed = series.Where(s => s.FailedStep != null).Select(s => new WarpTomoSeriesFailure(s.Number, s.Name, s.FailedStep)).ToArray();
                return new(_view.Count, c.Processed, c.Pending, c.Outdated, c.Failed, series.Count, series.Count(s => s.State == WarpTomoSeriesState.Imported), LastInputAt, Running,
                    tomograms.Length, tomograms.Max(s => s.ReconstructedAt), series.Count(s => s.HeldAtCheckpoint), series.Count(s => s.Growing), series.Count(s => s.AwaitsMovies),
                    failed, Settings.TemplateMatching.Enabled ? _pickingStatus.PicksWithinBounds : null, _arrivals.PerHour(DateTime.UtcNow, Running ? StartedAt : null));
            }
        }
    }

    /// <summary>Where tilt movies are linked and processed: Warp's frame-series folder of the session.</summary>
    internal string FrameSeriesDirectory => Path.Combine(Identity.SessionDirectory, "frameseries");
    private string InputLinkDirectory => Path.Combine(FrameSeriesDirectory, "input");

    internal WarpTomoSession(LiveSessionIdentity identity, Serilog.ILogger logger, WarpTomoSettings initialSettings = null)
    {
        Identity = identity; _logger = logger;
        _exports = new(_sync, () => _disposed, Publish, nameof(WarpTomoSession));
        Directory.CreateDirectory(identity.SessionDirectory);
        _stateFile = new(Path.Combine(identity.SessionDirectory, "warp-tomo.json"), _sync, JsonOptions, logger);
        foreach (var (name, folder) in Lanes) _dispatchers[name] = new(identity.LaneQueue(folder), identity.LaneLogs(folder), identity.Key, logger);
        _models = new(Path.Combine(identity.SessionDirectory, "models"), _stateFile, () => _dispatchers.Values.SelectMany(d => d.InFlight.Keys), logger, identity.Key);
        _stages = new(TiltStages.Select(s => s.Stage).ToArray(), stage => TiltStages.Single(s => s.Stage == stage).Inputs);
        _movieListing = new(_sync, _tilts, _byInput, Listed, (_, source) => source.WriteTicks, SourceChanged, InputSettled,
            () => _ids = _tilts.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
        _mdocListing = new(_sync, _mdocs, _mdocByPath, Listed, (_, source) => source.WriteTicks, MdocChanged, m => { m.Settled = true; _mdocsChanged = true; }, () => { });
        // Only a state file that is not there makes a new session: File.Exists says false on any error, and the empty
        // session's first save would replace the real state.
        bool restore = true;
        try { File.GetAttributes(_stateFile.Path); } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { restore = false; }
        if (restore)
        {
            try
            {
                var saved = JsonSerializer.Deserialize<WarpTomoState>(File.ReadAllText(_stateFile.Path), JsonOptions);
                if (saved?.Schema != 1) throw new InvalidDataException("Unsupported Warp Tomo session state schema.");
                string root = identity.SessionDirectory;
                string Restore(string path) => WarpPaths.Resolve(root, path);
                Settings = saved.Settings;
                _tilts.AddRange(saved.Tilts.Select(t => MapPaths(t, Restore)));
                foreach (var t in _tilts) { t.ActiveStage = ""; _byInput[t.InputPath] = t; _changedRows.Add(t.Index); }
                _mdocs.AddRange(saved.Mdocs);
                foreach (var m in _mdocs) _mdocByPath[m.Path] = m;
                _mdocsChanged = true;
                _series.AddRange((saved.Series ?? []).Select(x => MapPaths(x, Restore)));
                foreach (var x in _series) _seriesByMdoc[x.MdocPath] = x;
                _checkpoint = saved.Checkpoint ?? throw new InvalidDataException("The Warp Tomo session state has no checkpoint.");
                _gainRevision = saved.GainRevision; _defectsRevision = saved.DefectsRevision;
                LastInputAt = saved.LastInputAt; LastResultAt = saved.LastResultAt;
                _models.Version = saved.Model; _models.CurrentFile = Restore(saved.ModelPath ?? ""); _models.RedoFloor = saved.ModelRedoFloor;
                _models.Pending = saved.PendingTraining is { } pending ? pending with { OutputModel = Restore(pending.OutputModel) } : null;
                _models.Key = saved.ModelKey; _models.LastTrainingCount = saved.LastTrainingCount; _models.DroppedBelow = saved.ModelDroppedBelow;
                // A model that is gone cannot denoise, though what it made stays valid; one trained on other tomograms than
                // the settings make now is dropped.
                if (_models.CurrentFile.Length > 0 && !File.Exists(_models.CurrentFile)) _models.CurrentFile = "";
                if (_models.Version > 0 && _models.Key != ModelKey(Settings)) _models.Forget();
                _template = saved.Template is { } template ? MapPaths(template, Restore) : null;
                RestorePicking(saved.Picking);
                _history.AddRange(saved.History ?? []); _draft = saved.Draft;
                BackfillCtfReadings();
                RecomputeStageKeys();
                RefreshStates();
                if (_checkpoint.Version < CheckpointVersion) { DecideCompletion(Clock()); MigrateCheckpoint(); _stateFile.MarkChanged(); }
                DecideSeries(Clock());
                ReconcilePicks(); PublishPicking();
                PublishRows();
                _stateFile.SavedAt = File.GetLastWriteTimeUtc(_stateFile.Path);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                _logger.Error(ex, "Cannot restore Warp Tomo session {Session}", identity.Key);
                throw new InvalidDataException("Warp Tomo session state could not be restored; original file has been retained.", ex);
            }
        }
        else { Settings = initialSettings ?? Settings; RecomputeStageKeys(); }
        lock (_sync) PublishSetup();
        _checkpointLoop = Task.Run(async () =>
        {
            try { while (!_lifetime.IsCancellationRequested) { await Task.Delay(5000, _lifetime.Token); if (_stateFile.Due) await SaveAsync(); } }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.Error(ex, "Warp Tomo session state loop failed"); }
        });
    }

    /// <summary>
    /// Applies the settings, also while processing runs (see <see cref="RunningRefusal"/> for what it refuses): the stages
    /// whose keys they change are made anew, waiting tasks of them are taken back, and what tasks a worker holds make of
    /// them is left out (see <see cref="Project"/>). With <paramref name="reestimate"/>, the checkpoint's estimates are
    /// made anew too. A change is kept in the history, with who applied it and what it redid, once the session has tilts.
    /// It reads no files: the references are those last measured (<see cref="ReviseReferences"/>).
    /// </summary>
    /// <param name="save">Write the state before returning; DataManager passes false and calls <see cref="FlushAsync"/>
    /// once it has left its lock.</param>
    public WarpTomoImpact Apply(WarpTomoSettings settings, bool save = true, string appliedBy = "", bool reestimate = false)
    {
        var impact = WarpTomoImpact.None;
        lock (_sync)
        {
            if (Validate(settings) is { } error) throw new ArgumentException(error);
            if (RunningRefusal(settings) is { } refusal) throw new InvalidOperationException(refusal);
            reestimate &= HasEstimates(_checkpoint);
            if (SettingChanges(Settings, settings).Count > 0 || reestimate)
            {
                impact = Project(settings, reestimate);
                var before = _tilts.Select(t => (t.WidthPx, t.HeightPx)).Distinct().ToDictionary(d => d, d => KeysOf(d.WidthPx, d.HeightPx));
                var (gainBefore, defectsBefore) = (_gainRevision, _defectsRevision);
                bool retrains = RetrainsModel(Settings, settings), matchingOff = Settings.TemplateMatching.Enabled && !settings.TemplateMatching.Enabled;
                bool exportOff = !StageOff(Settings, "export") && StageOff(settings, "export");
                Settings = settings; RecomputeStageKeys();
                // Matching or particle export turned off leaves no results of theirs behind.
                if (matchingOff) foreach (var s in _series) ForgetMatching(s);
                else if (exportOff) foreach (var s in _series) ForgetExport(s);
                if (retrains) _models.Forget();
                // Settings that change processing also clear failures: the tilts are tried again under them.
                if (before.Any(b => !KeysEqual(b.Value, KeysOf(b.Key.WidthPx, b.Key.HeightPx))) || _gainRevision != gainBefore || _defectsRevision != defectsBefore)
                    foreach (var t in _tilts.Where(t => t.Failed)) { t.Failed = false; t.Error = ""; _changedRows.Add(t.Index); }
                if (reestimate) RestartCheckpoint(_checkpoint.Members);
                else CountTowardsReestimate(impact);
                // The skip list decides which mdocs are read.
                _mdocsChanged = _relookMdocs = true;
                RefreshStates(); DecideSeries(Clock());
                if (Running) { WithdrawOutdated(); DecideSeries(Clock()); }
                ReconcilePicks();
                if (_tilts.Count > 0 || _series.Count > 0) _history.Add(new(DateTime.UtcNow, appliedBy, impact, reestimate));
                if (_draft != null && SettingChanges(Settings, _draft).Count == 0) _draft = null;
                PublishSetup(); Save();
            }
        }
        if (save) SaveAsync().GetAwaiter().GetResult();
        Publish();
        return impact;
    }
    private static bool KeysEqual(IReadOnlyDictionary<string, ulong> a, IReadOnlyDictionary<string, ulong> b) =>
        a == null ? b == null : b != null && a.Count == b.Count && a.All(k => b.TryGetValue(k.Key, out ulong v) && v == k.Value);
    /// <summary>Writes the state now if anything is unsaved.</summary>
    public Task FlushAsync() => SaveAsync();

    private void Publish()
    {
        lock (_sync)
        {
            CountChangedRows(); PublishRows(); if (DateTime.UtcNow - _setupAt > SetupRefreshInterval) PublishSetup();
            var claimed = ClaimedTasks().GroupBy(x => x.Lane).ToDictionary(g => g.Key, g => g.Count());
            _laneTasks = _dispatchers.ToImmutableDictionary(d => d.Key, d => (d.Value.InFlight.Count - claimed.GetValueOrDefault(d.Key), claimed.GetValueOrDefault(d.Key)));
        }
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { _logger.Warning(ex, "Warp Tomo session view notification failed"); }
        }
    }
    private void CountChangedRows() { if (_changedRows.Count > 0) RefreshStates(); }
    private void RefreshStates()
    {
        int processed = 0, pending = 0, outdated = 0, failed = 0;
        foreach (var t in _tilts)
        {
            if (t.Failed) failed++;
            else if (_stages.Order.All(stage => Current(t, stage))) processed++;
            else if (t.Completed.Keys.Any(stage => !Current(t, stage))) outdated++;
            else pending++;
        }
        _counts = new(processed, pending, outdated, failed);
    }
    private void PublishRows()
    {
        foreach (int index in _changedRows.OrderBy(i => i))
        {
            var row = _tilts[index] with { Completed = new Dictionary<string, ulong>(_tilts[index].Completed) };
            _view = index < _view.Count ? _view.SetItem(index, row) : _view.Add(row);
        }
        _changedRows.Clear();
        if (_mdocsChanged) { _mdocView = _mdocs.Select(m => m with { Skipped = Skips(m.Name) }).ToImmutableList(); _mdocsChanged = false; }
        PublishSeries();
    }
    private void Save() { PublishRows(); _stateFile.MarkChanged(); }
    /// <summary>The row with the session's files for it mapped; its raw movie stays as it is.</summary>
    private static WarpTomoTilt MapPaths(WarpTomoTilt t, Func<string, string> map) => t with
    {
        ProcessingPath = map(t.ProcessingPath), MetadataPath = map(t.MetadataPath), AveragePath = map(t.AveragePath), ThumbnailPath = map(t.ThumbnailPath)
    };
    /// <summary>The series with the session's files for it mapped; its mdoc stays as it is.</summary>
    private static WarpTomoSeries MapPaths(WarpTomoSeries s, Func<string, string> map) => s with
    {
        TomostarPath = map(s.TomostarPath), MetadataPath = map(s.MetadataPath), TomogramPath = map(s.TomogramPath), ThumbnailPath = map(s.ThumbnailPath),
        DenoisedTomogramPath = map(s.DenoisedTomogramPath), DenoisedThumbnailPath = map(s.DenoisedThumbnailPath),
        MatchTablePath = map(s.MatchTablePath), MatchScorePath = map(s.MatchScorePath), MatchAnglesPath = map(s.MatchAnglesPath),
        ExportTablePath = map(s.ExportTablePath)
    };
    /// <summary>The template with its files mapped; a source outside the session stays as it is.</summary>
    private static WarpTomoTemplate MapPaths(WarpTomoTemplate t, Func<string, string> map) => t with { SourcePath = map(t.SourcePath), Path = map(t.Path) };
    private void WriteSummary()
    {
        string path = Path.Combine(Identity.SessionDirectory, SummaryFile), temporary = path + ".writing";
        File.WriteAllText(temporary, JsonSerializer.Serialize(Summary, JsonOptions));
        File.Move(temporary, path, true);
    }
    private async Task SaveAsync()
    {
        var (outcome, error) = await _stateFile.SaveAsync(() =>
        {
            CountChangedRows(); PublishRows();
            return new WarpTomoState(1, Settings, _view, _mdocView, _gainRevision, _defectsRevision, LastInputAt, LastResultAt,
                _models.CurrentFile, _models.Version, _models.RedoFloor, _models.Pending, _models.Key, _models.LastTrainingCount, _models.DroppedBelow, _seriesView, _checkpoint with { },
                _template, _picking with { Members = _picking.Members.Select(m => m with { }).ToList() }, _history.ToArray(), _draft);
        }, saved =>
        {
            // The session's own files are saved relative to its folder, so the state holds when the space moves.
            string root = Identity.SessionDirectory;
            string Relative(string path) => WarpPaths.Relative(root, path);
            return saved with
            {
                Tilts = saved.Tilts.Select(t => MapPaths(t, Relative)).ToArray(),
                Series = saved.Series.Select(x => MapPaths(x, Relative)).ToArray(),
                ModelPath = Relative(saved.ModelPath),
                Template = saved.Template is { } template ? MapPaths(template, Relative) : null,
                PendingTraining = saved.PendingTraining is { } pending ? pending with { OutputModel = Relative(pending.OutputModel) } : null
            };
        }, WriteSummary).ConfigureAwait(false);
        if (outcome == SaveOutcome.Recovered) _logger.Information("Warp Tomo session {Session} state saved again", Identity.Key);
        else if (outcome == SaveOutcome.Failed) _logger.Error(error, "Warp Tomo session {Session} state could not be saved", Identity.Key);
        else if (outcome == SaveOutcome.StillFailing) _logger.Debug(error, "Warp Tomo session {Session} state still cannot be saved", Identity.Key);
    }

    /// <summary>What keeps processing from starting with these settings; null when nothing does.</summary>
    internal static string Validate(WarpTomoSettings s)
    {
        var input = s.Input; var m = s.Microscope; var mc = s.MotionAndCtf;
        if (string.IsNullOrWhiteSpace(input.MovieFolder)) return "Select the folder the tilt movies are written to.";
        if (string.IsNullOrWhiteSpace(input.MoviePattern)) return "Set the tilt movies' file pattern.";
        if (string.IsNullOrWhiteSpace(input.MdocPattern)) return "Set the mdocs' file pattern.";
        if (m.PixelSizeAngstrom is not { } pixel || pixel <= 0) return "Set the movies' pixel size.";
        if (m.BinnedPixelSizeAngstrom is { } binned && binned < pixel) return "The binned pixel size must be at least the movies' pixel size.";
        decimal target = m.TargetPixelSizeAngstrom!.Value;
        if (m.DosePerTiltElectronsPerA2 <= 0) return "The dose per tilt must be positive.";
        if (m.VoltageKv <= 0 || m.CsMillimeter < 0 || m.AmplitudeContrast is < 0 or >= 1) return "Set the microscope's voltage, spherical aberration and amplitude contrast.";
        if (!MovieCommands.IsNotEerPattern(input.MoviePattern) && m.EerFrameGroups < 1) return "Use at least one EER frame group.";
        if (mc.SkipFirstGroups < 0 || mc.SkipLastGroups < 0) return "Frame skips cannot be negative.";
        if (MovieCommands.IsEerPattern(input.MoviePattern) && mc.SkipFirstGroups + mc.SkipLastGroups >= m.EerFrameGroups)
            return $"Frame skips count EER frame groups: skipping {mc.SkipFirstGroups + mc.SkipLastGroups} of {m.EerFrameGroups} leaves none.";
        if (mc.ManualMotionGrid && (mc.MotionGridX < 1 || mc.MotionGridY < 1 || mc.MotionGridTime < 1)) return "Motion grid node counts must be at least 1.";
        if (mc.MotionHighResolutionAngstrom <= 0 || mc.MotionLowResolutionAngstrom <= mc.MotionHighResolutionAngstrom) return "The motion low-resolution limit must be coarser than the high-resolution limit.";
        if (BeyondNyquist("CTF", mc.CtfHighResolutionAngstrom, target) is { } ctf) return ctf;
        if (mc.CtfLowResolutionAngstrom <= mc.CtfHighResolutionAngstrom) return "The CTF low-resolution limit must be coarser than the high-resolution limit.";
        if (mc.DefocusMinMicrometer < 0 || mc.DefocusMaxMicrometer <= mc.DefocusMinMicrometer) return "The defocus search range must be positive and increasing.";
        if (mc.CtfWindowPx < 64) return "The CTF window must be at least 64 px.";
        var c = s.Completion;
        if (c.MinimumTilts < 1 || c.ExpectedTilts is < 1) return "A series needs at least one tilt.";
        if (c.QuietFloorMinutes < 0 || c.QuietFactorMedianGaps < 0 || c.QuietCapMinutes < c.QuietFloorMinutes) return "The quiet time's floor and factor cannot be negative, and its cap must be at least the floor.";
        if (c.MissingMovieTimeoutMinutes < 0) return "The missing-movie timeout cannot be negative.";
        var i = s.Import;
        if (i.MaxTiltDegrees <= 0) return "The maximum tilt angle must be positive.";
        if (i.MinIntensityPercent is < 0 or > 100) return "The minimum intensity is a percentage from 0 to 100.";
        if (i.MaxTiltMotionAngstrom is <= 0 || i.WorstTiltCtfAngstrom is <= 0) return "The tilt motion and CTF fit limits must be positive.";
        // A series of one tilt imports, but Warp reads its metadata from the .tomostar again, through the folder relative to
        // the space: only workers, which run in the space, find it.
        if (i.MinUsableTilts < 1) return "A series needs at least one usable tilt.";
        if (i.TomogramXAngstrom is <= 0 || i.TomogramYAngstrom is <= 0 || i.TomogramZAngstrom is <= 0) return "The tomogram dimensions must be positive.";
        var a = s.Alignment;
        if (a.AlignmentPixelSizeAngstrom < target) return $"The alignment pixel size must be at least the binned pixel size, {target:0.###} Å.";
        if (a.MinFieldOfViewPercent is < 0 or > 100) return "The minimum field of view is a percentage from 0 to 100.";
        if (a.ExpectedThicknessAngstrom is <= 0) return "The expected sample thickness must be positive.";
        if (a.LocalPatchesX is < 1 || a.LocalPatchesY is < 1 || a.LocalPatchesX.HasValue != a.LocalPatchesY.HasValue) return "Local alignment patches need at least 1 along X and Y, or none along both.";
        if (a.Aligner == WarpTomoAligner.EtomoPatchTracking && a.PatchSizeAngstrom <= 0) return "The patch size must be positive.";
        if (a.Aligner == WarpTomoAligner.EtomoFiducials && (a.FiducialDiameterNanometer <= 0 || a.Fiducials < 1)) return "Set the fiducials' diameter and how many to track.";
        var cp = s.Checkpoint;
        if (cp.SeriesForEstimate < 1) return "The checkpoint estimates from at least one series.";
        if (cp.TiltAxis == WarpTomoAxisSource.Known && cp.KnownAxisDegrees is null) return "Set the known tilt axis.";
        var ma = s.MissAlignment;
        if (ma.WarpGridX < 1 || ma.WarpGridY < 1) return "MissAlignment's warp grid needs at least 1 node along X and Y.";
        if (ma.PatchBatch < 1) return "MissAlignment's patch batch must be at least 1.";
        var sc = s.SeriesCtf;
        if (BeyondNyquist("tilt-series CTF", sc.HighResolutionAngstrom, target) is { } seriesCtf) return seriesCtf;
        if (sc.LowResolutionAngstrom <= sc.HighResolutionAngstrom) return "The tilt-series CTF low-resolution limit must be coarser than the high-resolution limit.";
        if (sc.DefocusMinMicrometer < 0 || sc.DefocusMaxMicrometer <= sc.DefocusMinMicrometer) return "The tilt-series defocus search range must be positive and increasing.";
        if (sc.WindowPx < 128) return "The tilt-series CTF window must be at least 128 px.";
        if (s.Reconstruction.PixelSizeAngstrom < target) return $"The reconstruction pixel size must be at least the binned pixel size, {target:0.###} Å.";
        var d = s.Denoising;
        if (d.Enabled)
        {
            if (d.Base == WarpTomoDenoiserBase.ModelFile && string.IsNullOrWhiteSpace(d.ModelFile)) return "Select the denoiser model to start from.";
            if (d.FirstTrainingAfterTomograms < 1 || d.RetrainEveryTomograms < 1) return "The denoiser trains after at least one tomogram.";
            if (d.TrainingIterations < 1) return "The denoiser trains for at least one iteration.";
            if (d.TrainOnAtMostTomograms is < 1) return "The denoiser trains on at least one tomogram.";
            if (ReconstructionVoxels(s) is { } voxels && Math.Min(voxels.X, Math.Min(voxels.Y, voxels.Z)) < TomoDenoising.WindowSize)
                return $"The denoiser trains on {TomoDenoising.WindowSize}³-voxel windows: at {s.Reconstruction.PixelSizeAngstrom:0.###} Å/px the tomogram is {voxels.X}×{voxels.Y}×{voxels.Z} voxels.";
        }
        var tm = s.TemplateMatching;
        if (tm.Enabled)
        {
            switch (tm.TemplateSource)
            {
                case null: return "Choose the template to match.";
                case WarpTomoTemplateSource.Emdb when tm.EmdbEntry is not > 0: return "Set the template's EMDB entry.";
                case WarpTomoTemplateSource.File when string.IsNullOrWhiteSpace(tm.TemplatePath): return "Select the template's map file.";
                case WarpTomoTemplateSource.JobOutput when tm.TemplateJobId is null || string.IsNullOrWhiteSpace(tm.TemplatePort) || tm.TemplateMapIndex < 0:
                    return "Select the job output the template comes from.";
            }
            if (tm.TemplatePixelSizeAngstrom is <= 0) return "The template's pixel size must be positive.";
            if (tm.DiameterAngstrom <= 0) return "The template diameter must be positive.";
            try { _ = new Symmetry(tm.Symmetry); }
            catch (Exception) { return $"The template symmetry {tm.Symmetry} is not a point group."; }
            if (tm.SamplingHealpixOrder is < 0 or > 8) return "The angular sampling's HEALPix order is from 0 to 8.";
            if (tm.LowpassNyquist is <= 0 or > 1 || tm.LowpassSigmaNyquist < 0) return "The matching low-pass is a fraction of Nyquist above 0 and at most 1, with a falloff of at least 0.";
            if (tm.TiltRangeDegrees is < 0 or > 90) return "The template's tilt range is from 0° to 90°.";
            if (tm.MaxMissingTilts is < 0) return "The maximum missing tilts cannot be negative.";
            if (tm.OrientationsPerVoxel < 1 || tm.BatchOrientations < 1 || tm.RefinementStartsPerPeak < 1) return "Matching needs at least one orientation per voxel, per batch and refinement start per peak.";
            if (tm.MaxCandidatesPerTomogram < 1) return "Matching keeps at least one candidate per tomogram.";
            if (tm.PeakDistanceAngstrom is <= 0) return "The distance between peaks must be positive.";
            if (tm.TophatFilter is < 1) return "The tophat filter's connectivity must be at least 1.";
            if (tm.PoseRefinementPixelSizeAngstrom is { } pose && (pose < target || pose > MatchPixel(s)))
                return $"The pose refinement pixel size must be from the binned pixel size, {target:0.###} Å, to the matching's, {MatchPixel(s):0.###} Å.";
            if (tm.EnvelopeHighpassAngstrom < 0) return "The envelope high-pass cannot be negative.";
            if (ParticleExportProblem(s) is { } export) return export;
        }
        return null;
    }
    private static string BeyondNyquist(string fit, decimal highResolutionAngstrom, decimal binnedPixelAngstrom) =>
        highResolutionAngstrom < 2 * binnedPixelAngstrom ? $"The {fit} high-resolution limit must be at least Nyquist: {2 * binnedPixelAngstrom:0.###} Å at the binned pixel size." : null;

    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; _runCancellation?.Cancel(); Save(); }
        _lifetime.Cancel(); _checkpointLoop.GetAwaiter().GetResult(); SaveAsync().GetAwaiter().GetResult();
    }
}
