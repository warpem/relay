using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Services.WarpTomo;

public sealed partial class WarpTomoSession
{
    /// <summary>
    /// The tilt stages in order, each with the stages its results are made from; their keys follow these inputs. The
    /// average's odd and even halves are a stage of their own, made only for the denoiser (<see cref="ExportsHalves"/>).
    /// </summary>
    private static readonly (string Stage, string[] Inputs)[] TiltStages = [("motion", []), ("average", ["motion"]), ("halves", ["motion"]), ("ctf", ["motion"])];
    /// <summary>The tilt stages a series' import reads, in the order its key takes their keys; halves are read only by the reconstruction.</summary>
    private static readonly string[] ImportedTiltStages = ["motion", "average", "ctf"];
    private readonly StageChain _stages;
    private readonly Dictionary<string, TaskDispatcher<LaneTask>> _dispatchers = [];
    // Under the lock: each lane's tasks a worker had claimed at the processing loop's latest look, read outside the lock.
    private Dictionary<string, HashSet<string>> _claimed = [];
    /// <summary>Under the lock: the tasks in flight a worker had claimed at the latest look, with their lane and id.</summary>
    private IEnumerable<(string Lane, string Id, LaneTask Task)> ClaimedTasks() => _dispatchers.SelectMany(d => _claimed.TryGetValue(d.Key, out var ids)
        ? d.Value.InFlight.Where(t => ids.Contains(t.Key)).Select(t => (d.Key, t.Key, t.Value)) : []);
    // Under the lock: the claimed series tasks of more than one stage, by lane and id, with the commands their workers had
    // finished at the latest look, read outside the lock.
    private Dictionary<(string Lane, string Id), int> _finishedCommands = [];
    /// <summary>
    /// Under the lock: takes up the finished commands read of the claimed series tasks of more than one stage, never fewer
    /// than read before (a read can catch the worker writing its log), and returns those tasks, whose logs the next look reads.
    /// </summary>
    private (string Lane, string Id)[] KeepFinishedCommands(Dictionary<(string Lane, string Id), int> read)
    {
        var kept = new Dictionary<(string Lane, string Id), int>();
        foreach (var (lane, id, task) in ClaimedTasks())
            if (task is SeriesTask { Stages.Length: > 1 })
                kept[(lane, id)] = Math.Max(_finishedCommands.GetValueOrDefault((lane, id)), read.GetValueOrDefault((lane, id)));
        _finishedCommands = kept;
        return [.. kept.Keys];
    }
    /// <summary>
    /// Under the lock: the stages of a series task its worker has finished, as its log shows them, and the one it is in;
    /// none and the first until a worker claims it. The task's results are taken once all of it is done.
    /// </summary>
    private (TaskStage[] Finished, TaskStage Current) TaskProgress(string lane, string id, SeriesTask task)
    {
        int finished = _finishedCommands.GetValueOrDefault((lane, id));
        var done = task.Stages.TakeWhile(s => s.End <= finished).ToArray();
        return (done, task.Stages[Math.Min(done.Length, task.Stages.Length - 1)]);
    }
    private readonly ModelVersions _models;
    private readonly FileListing<WarpTomoTilt> _movieListing;
    private readonly FileListing<WarpTomoMdoc> _mdocListing;
    private ReferenceRevision _gainRevision, _defectsRevision;
    /// <summary>The stage keys by tilt frame size, for the current settings and references.</summary>
    private readonly Dictionary<(int Width, int Height), Dictionary<string, ulong>> _keys = [];
    private string _runId = "";
    private bool _processingChanged;
    /// <summary>Worker processes each lane's pool runs, by lane name; the task window grows with it so none of them waits for work.</summary>
    public Func<string, int> WorkerProcesses { get; set; }

    /// <summary>What a lane's in-flight task was issued for.</summary>
    internal abstract record LaneTask;
    /// <summary>A stage a task finishes, with the key it is recorded under; End is the number of task commands that finish it.</summary>
    internal sealed record TaskStage(string Stage, ulong Key, int End);
    /// <summary>A tilt's task, with the raw movie's size and time it was issued for.</summary>
    internal sealed record TiltTask(int Tilt, TaskStage[] Stages, long SourceLength, long SourceWriteTicks) : LaneTask;

    /// <summary>The fixed per-tilt CTF grid, nodes along X and Y.</summary>
    internal const int CtfGrid = 2;
    /// <summary>The field of view one motion grid node covers along each axis, Å (500 nm).</summary>
    internal const decimal MotionNodeAngstrom = 5000;
    /// <summary>
    /// The motion grid of a tilt of <paramref name="widthPx"/> × <paramref name="heightPx"/> raw pixels: a node per 500 nm of
    /// the field of view along each axis and per e⁻/Å² of the tilt's dose, rounded up, each at least 1; or the fixed grid.
    /// </summary>
    internal static (int X, int Y, int Z) MotionGrid(WarpTomoSettings s, int widthPx, int heightPx)
    {
        var mc = s.MotionAndCtf;
        if (mc.ManualMotionGrid) return (mc.MotionGridX, mc.MotionGridY, mc.MotionGridTime);
        decimal pixel = s.Microscope.PixelSizeAngstrom!.Value;
        return (Math.Max(1, (int)Math.Floor(widthPx * pixel / MotionNodeAngstrom)), Math.Max(1, (int)Math.Floor(heightPx * pixel / MotionNodeAngstrom)),
            Math.Max(1, (int)Math.Ceiling(s.Microscope.DosePerTiltElectronsPerA2)));
    }
    /// <summary>Halves are exported for the denoiser, which trains on half-tomograms made from frames.</summary>
    private static bool ExportsHalves(WarpTomoSettings s) => s.Denoising.Enabled && s.Reconstruction.HalvesFrom == WarpTomoHalves.Frames;
    /// <summary>EER movies are rendered without the defect map, so workers need not load it.</summary>
    internal static bool CorrectsDefects(WarpTomoSettings s) => s.Microscope.CorrectDefects && !MovieCommands.IsEerPattern(s.Input.MoviePattern);
    /// <summary>
    /// The camera references tilts are rendered with, by path, "" for one that is not: the gain reference while gain
    /// correction is on, the defect map while defect correction is (<see cref="CorrectsDefects"/>). The flips apply to both.
    /// </summary>
    internal static (string Gain, string Defects) CameraReferences(WarpTomoSettings s) =>
        (s.Microscope.CorrectGain ? s.Microscope.GainPath ?? "" : "", CorrectsDefects(s) ? s.Microscope.DefectsPath ?? "" : "");
    /// <summary>A camera reference the settings apply that Relay cannot read; null when there is none.</summary>
    internal static string UnreadableReference(WarpTomoSettings s)
    {
        var (gain, defects) = CameraReferences(s);
        return MovieCommands.UnreadableReference(gain.Length > 0, gain, defects.Length > 0, defects);
    }

    /// <summary>The chromatic aberration commands that need one take: Warp's own.</summary>
    private static readonly decimal WarpCc = new OptionsCTF().Cc;
    /// <summary>
    /// What a tilt's commands take of <paramref name="s"/>: the movie's commands, with the tilt's motion grid and the fixed
    /// CTF grid.
    /// </summary>
    internal static MovieProcessing Processing(WarpTomoSettings s, int widthPx, int heightPx)
    {
        var m = s.Microscope; var mc = s.MotionAndCtf; decimal pixel = m.PixelSizeAngstrom!.Value, target = m.TargetPixelSizeAngstrom!.Value;
        var grid = MotionGrid(s, widthPx, heightPx); var (gain, defects) = CameraReferences(s);
        return new()
        {
            PixelSizeAngstrom = pixel, TargetPixelSizeAngstrom = target, BinTimes = (decimal)Math.Log2((double)(target / pixel)),
            EerGroups = m.EerFrameGroups, DosePerMovie = m.DosePerTiltElectronsPerA2,
            CorrectGain = gain.Length > 0, GainPath = gain, CorrectDefects = defects.Length > 0, DefectsPath = defects,
            GainFlipX = m.GainFlipX, GainFlipY = m.GainFlipY, GainTranspose = m.GainTranspose,
            MotionMinAngstrom = mc.MotionLowResolutionAngstrom, MotionMaxAngstrom = mc.MotionHighResolutionAngstrom, MotionBfactor = mc.MotionBfactorA2,
            MotionGridX = grid.X, MotionGridY = grid.Y, MotionGridZ = grid.Z,
            SkipFirst = mc.SkipFirstGroups, SkipLast = mc.SkipLastGroups,
            CtfWindowPx = mc.CtfWindowPx, CtfMinAngstrom = mc.CtfLowResolutionAngstrom, CtfMaxAngstrom = mc.CtfHighResolutionAngstrom,
            DefocusMinMicrometer = mc.DefocusMinMicrometer, DefocusMaxMicrometer = mc.DefocusMaxMicrometer,
            VoltageKv = m.VoltageKv, CsMillimeter = m.CsMillimeter, CcMillimeter = WarpCc, Amplitude = m.AmplitudeContrast,
            FitPhase = m.PhasePlate, FitThickness = false, CtfGridX = CtfGrid, CtfGridY = CtfGrid
        };
    }

    /// <summary>
    /// The tilt stages' keys for a tilt of this frame size: each stage's own settings and the keys of its inputs
    /// (<see cref="TiltStages"/>). A frame size of 0 has none: its motion grid is unknown.
    /// </summary>
    internal static Dictionary<string, ulong> StageKeys(WarpTomoSettings s, string gain, string defects, int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0) return null;
        var p = Processing(s, widthPx, heightPx);
        // EER frame groups apply only to EER movies; patterns that may match either kind keep them.
        bool eerGroups = !MovieCommands.IsNotEerPattern(s.Input.MoviePattern);
        // The flips orient the camera references, so without one they change nothing.
        bool references = p.CorrectGain || p.CorrectDefects;
        var raw = new { p.PixelSizeAngstrom, p.TargetPixelSizeAngstrom, EerGroups = eerGroups ? p.EerGroups : 0, Gain = p.CorrectGain ? gain ?? "" : "",
            Defects = p.CorrectDefects ? defects ?? "" : "", GainFlipX = references && p.GainFlipX, GainFlipY = references && p.GainFlipY, GainTranspose = references && p.GainTranspose };
        object Own(string stage) => stage switch
        {
            "motion" => new { raw, p.MotionMinAngstrom, p.MotionMaxAngstrom, p.MotionBfactor, p.MotionGridX, p.MotionGridY, p.MotionGridZ },
            "average" => new { p.DosePerMovie, p.SkipFirst, p.SkipLast },
            "halves" => new { Halves = new { p.DosePerMovie, p.SkipFirst, p.SkipLast } },
            // Spectra come from aligned exposure groups sized by the dose. The stage also scores the CTF signal.
            "ctf" => new { raw, p.DosePerMovie, global::Warp.Tools.CtfExposureGroups.DefaultExposure, p.CtfMinAngstrom, p.CtfMaxAngstrom, p.CtfWindowPx,
                p.VoltageKv, p.CsMillimeter, p.Amplitude, p.DefocusMinMicrometer, p.DefocusMaxMicrometer, p.FitPhase, p.CtfGridX, p.CtfGridY,
                global::Warp.Tools.CtfSignal.Revision },
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        var keys = new Dictionary<string, ulong>();
        foreach (var (stage, inputs) in TiltStages) keys[stage] = StageKey.Fingerprint(new { Own = Own(stage), Inputs = inputs.Select(input => keys[input]).ToArray() });
        return keys;
    }
    /// <summary>
    /// The settings the CTF stage fits a tilt with, which the checkpoint's defocus handedness takes of each member's used
    /// tilts: the stage's own without the raw movie's rendering (<see cref="StageKeys"/>), and the movies' pixel size.
    /// </summary>
    internal static ulong TiltCtfFingerprint(WarpTomoSettings s)
    {
        var p = Processing(s, 1, 1);
        return StageKey.Fingerprint(new { p.PixelSizeAngstrom, p.DosePerMovie, global::Warp.Tools.CtfExposureGroups.DefaultExposure, p.CtfMinAngstrom, p.CtfMaxAngstrom, p.CtfWindowPx,
            p.VoltageKv, p.CsMillimeter, p.Amplitude, p.DefocusMinMicrometer, p.DefocusMaxMicrometer, p.FitPhase, p.CtfGridX, p.CtfGridY, global::Warp.Tools.CtfSignal.Revision });
    }
    private void RecomputeStageKeys() { (_gainRevision, _defectsRevision) = References(Settings); _keys.Clear(); }
    /// <summary>The references as last measured (<see cref="ReviseReferences"/>), by path; under the lock.</summary>
    private readonly Dictionary<string, ReferenceRevision> _revised = new(StringComparer.Ordinal);
    /// <summary>
    /// Outside the lock: measures the gain and defect references <paramref name="s"/> names, which applying them, their
    /// projection and a start then take without touching the files. A reference with the contents of the one in use keeps its revision.
    /// </summary>
    public void ReviseReferences(WarpTomoSettings s)
    {
        var (gainPath, defectsPath) = CameraReferences(s); ReferenceRevision gain, defects;
        lock (_sync) (gain, defects) = (_gainRevision, _defectsRevision);
        var revised = new[] { gainPath.Length > 0 ? ReferenceRevision.Revise(gain, gainPath) : null, defectsPath.Length > 0 ? ReferenceRevision.Revise(defects, defectsPath) : null };
        lock (_sync) foreach (var r in revised) if (r?.Path is { Length: > 0 } path) _revised[path] = r;
    }
    /// <summary>
    /// Under the lock: the gain and defect references <paramref name="s"/> uses, as last measured, unless running with the
    /// same path: workers load a reference once a run, and one at another path is loaded as its tasks name its revision. A
    /// path never measured keeps the revision in use for it, or has one of its own until it is.
    /// </summary>
    private (ReferenceRevision Gain, ReferenceRevision Defects) References(WarpTomoSettings s)
    {
        ReferenceRevision Take(ReferenceRevision previous, string path) =>
            string.IsNullOrEmpty(path) || Running && previous?.Path == path ? previous
            : _revised.TryGetValue(path, out var revised) ? revised
            : previous?.Path == path ? previous : new(path, path + "|unmeasured", 0, 0, null);
        var (gain, defects) = CameraReferences(s);
        return (Take(_gainRevision, gain), Take(_defectsRevision, defects));
    }
    private Dictionary<string, ulong> KeysOf(int widthPx, int heightPx)
    {
        if (Settings.Microscope.PixelSizeAngstrom is null) return null;
        if (!_keys.TryGetValue((widthPx, heightPx), out var keys)) _keys[(widthPx, heightPx)] = keys = StageKeys(Settings, _gainRevision?.Token, _defectsRevision?.Token, widthPx, heightPx);
        return keys;
    }
    /// <summary>The tilt's result of the stage is current: made under the key the settings give now; halves are current while they are not exported.</summary>
    private bool Current(WarpTomoTilt t, string stage) => TiltCurrent(t, stage, Settings, KeysOf(t.WidthPx, t.HeightPx));
    private static bool TiltCurrent(WarpTomoTilt t, string stage, WarpTomoSettings settings, IReadOnlyDictionary<string, ulong> keys) =>
        stage == "halves" && !ExportsHalves(settings) || keys != null && StageChain.Current(t.Completed, stage, keys[stage]);
    /// <summary>A task's stage result is taken under these keys: made under the stage's key.</summary>
    private static bool TiltStageTaken(TaskStage stage, IReadOnlyDictionary<string, ulong> keys) => keys != null && keys[stage.Stage] == stage.Key;

    private int _processingPasses;
    /// <summary>The processing passes finished in this session's lifetime: a test waits on these rather than on time.</summary>
    internal int ProcessingPasses => Volatile.Read(ref _processingPasses);

    public async Task RunAsync(WarpTomoSettings settings, CancellationToken cancellationToken)
    {
        string unreadable = UnreadableReference(settings);
        if (unreadable == null) ReviseReferences(settings);
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WarpTomoSession));
            if (Running) throw new InvalidOperationException("This Warp Tomo session is already running.");
            string error = Validate(settings) ?? unreadable;
            if (error != null) throw new ArgumentException(error);
            Directory.CreateDirectory(InputLinkDirectory);
            Settings = settings; RecomputeStageKeys(); StartedAt = DateTime.UtcNow; _arrivals.Clear();
            _runId = Guid.NewGuid().ToString("N");
            foreach (var dispatcher in _dispatchers.Values) dispatcher.Clear();
            _redone.Clear();
            _models.ClearTrainingFailure(); _trainingPercent = 0;
            ResumeTraining(); _models.Prune(); PruneDenoised(); PruneMatching(); PruneExports(); _pruneTemplates = true; RefreshStates(); _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _movieListing.NextPass = _mdocListing.NextPass = DateTime.MinValue;
            _mdocLooks.Clear(); _observedThisRun.Clear();
            _runProblem = _discoveryProblem = _mdocProblem = "";
            _events.Add(new(Clock(), WarpTomoEventKind.Started));
            // Running last: whatever fails after it goes through the cleanup below.
            Running = true; PublishSetup(); Save();
        }
        Publish();
        var token = _runCancellation.Token;
        try
        {
            // A queue that cannot be made (permissions, a file in its place) must not leave the session running.
            foreach (var dispatcher in _dispatchers.Values) dispatcher.Start(_runCancellation);
            var queueFailures = new QueueFailures(Identity.Key, _logger);
            (string Lane, string Id)[] progressed = [];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    DiscoverMovies(token);
                    DiscoverMdocs(token);
                    ReadMdocs(token);
                    MeasureTilts(token);
                    CollectCompletions(token);
                    CollectSeriesTasks(token);
                    RefreshTemplate(token);
                    UpdateTrainingProgress();
                    var claimed = _dispatchers.ToDictionary(d => d.Key, d => d.Value.Claimed());
                    var finished = progressed.ToDictionary(t => t, t => _dispatchers[t.Lane].FinishedCommands(t.Id));
                    lock (_sync) { token.ThrowIfCancellationRequested(); _claimed = claimed; progressed = KeepFinishedCommands(finished); TrackRuns(); IssueTasks(token); IssueTraining(); DecideSeries(Clock()); if (WithdrawOutdated()) DecideSeries(Clock()); }
                    ImportSeries(token);
                    IssueSeriesTasks(token);
                    IssueMatching(token);
                    UpdatePicking(token, false);
                    IssueExports(token);
                    lock (_sync)
                    {
                        token.ThrowIfCancellationRequested();
                        TrackRuns();
                        if (_changedRows.Count > 0 || _mdocsChanged || _processingChanged || _seriesChanged) { RefreshStates(); Save(); _processingChanged = _seriesChanged = false; }
                    }
                    queueFailures.Reached(true);
                }
                // The queues live on a shared filesystem that workers change all the time; every step above can be repeated,
                // so the next tick tries again, and only a queue that stays unreadable stops processing.
                catch (IOException ex) when (!token.IsCancellationRequested) { if (queueFailures.TooLong(ex)) throw; }
                Publish();
                Interlocked.Increment(ref _processingPasses);
                await Task.Delay(1000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && HeartbeatFailure == null) { }
        catch (Exception caught)
        {
            // A queue a heartbeat could not reach for too long cancels the run; it is the reason processing stopped.
            var ex = HeartbeatFailure ?? caught;
            lock (_sync) _runProblem = "Processing stopped: " + ex.Message;
            _logger.Error(ex, "Warp Tomo session coordinator failed for {Session}", Identity.Key);
            ExceptionDispatchInfo.Throw(ex);
        }
        finally
        {
            foreach (var dispatcher in _dispatchers.Values) dispatcher.Stop();
            var unclaimed = new List<(TaskDispatcher<LaneTask> Dispatcher, string[] Ids)>();
            lock (_sync)
            {
                Running = false; _claimed = []; _finishedCommands = []; EndRuns(); _movieListing.EndPass(); _mdocListing.EndPass(); _toAdd.Clear();
                foreach (var dispatcher in _dispatchers.Values)
                {
                    foreach (var task in dispatcher.InFlight.Values)
                        switch (task)
                        {
                            case TiltTask tilt: _tilts[tilt.Tilt].ActiveStage = ""; _changedRows.Add(tilt.Tilt); break;
                            case SeriesTask series: series.Series.ActiveStage = ""; _seriesViewDirty = true; break;
                        }
                    unclaimed.Add((dispatcher, dispatcher.Clear()));
                }
                _redone.Clear(); _runCancellation.Dispose(); _runCancellation = null; RefreshStates(); DecideSeries(Clock()); PublishSetup(); Save();
            }
            foreach (var (dispatcher, ids) in unclaimed) dispatcher.WithdrawUnclaimed(ids);
            await SaveAsync(); Publish();
        }
    }
    private Exception HeartbeatFailure => _dispatchers.Values.Select(d => d.HeartbeatFailure).FirstOrDefault(f => f != null);

    /// <summary>Where discovery looks for tilt movies, as the settings say; the session's own folder is never listed.</summary>
    /// <summary>
    /// On the processing loop: the listing looks where the settings say, dropping the pass under way and starting over
    /// only when that changed, also while processing runs. Rows found already stay.
    /// </summary>
    private void Follow<TRow>(FileListing<TRow> listing, Func<WarpTomoSettings, ListedFolder> folderOf) where TRow : class
    {
        ListedFolder folder;
        lock (_sync) folder = folderOf(Settings);
        if (folder == listing.Folder) return;
        listing.EndPass(); listing.Folder = folder; listing.NextPass = DateTime.MinValue;
    }
    private ListedFolder MovieFolder(WarpTomoSettings s) => new(s.Input.MovieFolder, s.Input.MoviePattern, s.Input.MovieSubfolders, (long)(s.Input.MinimumFileSizeMb * 1000000), Identity.SessionDirectory);
    private ListedFolder MdocFolder(WarpTomoSettings s) => new(s.Input.MdocDirectory, s.Input.MdocPattern, s.Input.MdocSubfolders, 0, Identity.SessionDirectory);
    private static KnownFile Listed(WarpTomoTilt t) => new(t.InputPath, t.Name, new(t.SourceLength, t.SourceWriteTicks), t.InputReady);
    private static KnownFile Listed(WarpTomoMdoc m) => new(m.Path, m.Name, new(m.SourceLength, m.SourceWriteTicks), m.Settled);
    /// <summary>Under the lock: a tilt movie found with another size or time starts over.</summary>
    private void SourceChanged(WarpTomoTilt t, FileStats source)
    {
        t.SourceLength = source.Length; t.SourceWriteTicks = source.WriteTicks; t.InputReady = false;
        ClearResults(t); _changedRows.Add(t.Index);
    }
    /// <summary>Forgets every result of the tilt, also its frame size: they described another file.</summary>
    private static void ClearResults(WarpTomoTilt t)
    {
        t.Completed.Clear(); t.Failed = false; t.Error = ""; t.WidthPx = t.HeightPx = 0;
        t.MotionAngstrom = t.CtfAngstrom = t.CtfSignal = t.DefocusMicrometer = t.AstigmatismMicrometer = t.AstigmatismAngleDegrees = double.NaN;
        t.DefocusGrid = null; t.HalvesReady = false;
    }
    private void InputSettled(WarpTomoTilt t) { t.InputReady = true; _changedRows.Add(t.Index); }
    /// <summary>Under the lock: an mdoc found changed is looked at on the next tick.</summary>
    private void MdocChanged(WarpTomoMdoc m, FileStats source)
    {
        m.SourceLength = source.Length; m.SourceWriteTicks = source.WriteTicks; m.Settled = false; _mdocsChanged = true;
        if (_mdocLooks.TryGetValue(m.Path, out var look)) look.NextLook = DateTime.MinValue;
    }

    private readonly Queue<(string Path, string Name, FileStats Source, WarpTomoTilt Moved)> _toAdd = new();
    private readonly HashSet<string> _unregistered = new(StringComparer.Ordinal);
    /// <summary>The ids of the rows and of the tilts being added, taken anew as each pass starts: a new tilt gets one of its own.</summary>
    private HashSet<string> _ids = [];
    /// <summary>Tilt movies whose link and metadata are written at once: the filesystem's latency, not its bandwidth, limits it.</summary>
    private const int AddConcurrency = 16;

    private void DiscoverMovies(CancellationToken token)
    {
        Follow(_movieListing, MovieFolder);
        if (_movieListing.FolderChanged) { _toAdd.Clear(); _movieListing.ClearRecheck(); }
        // A pass starts once the last one's tilts are all added.
        if (_toAdd.Count == 0 && _movieListing.PassDue)
        {
            if (_movieListing.List(token) is not { } pass) return;
            Queue(_movieListing.TakeFound());
            if (pass.Failure is { } ex) { _discoveryProblem = "Can't read the movie folder: " + ex.Message; _logger.Warning(ex, "Warp Tomo movie discovery failed"); }
            else _discoveryProblem = pass.OnlySessionFiles ? "Only another session's files match in the movie folder; choose the folder the tilt movies themselves are in." : "";
        }
        else if (_movieListing.RecheckDue) { _movieListing.Recheck(token); Queue(_movieListing.TakeFound()); }
        AddFound(token);
        void Queue(List<(string, string, FileStats, WarpTomoTilt)> found) { foreach (var f in found) _toAdd.Enqueue(f); }
    }
    /// <summary>
    /// Adds the queued tilt movies in order, each once its link and metadata are written, in batches outside the lock.
    /// Rows already in the catalog keep their place: indices key their tasks.
    /// </summary>
    private void AddFound(CancellationToken token)
    {
        var time = Stopwatch.StartNew();
        while (_toAdd.Count > 0 && time.ElapsedMilliseconds < 750)
        {
            token.ThrowIfCancellationRequested();
            var batch = new List<(string Path, string Name, FileStats Source, WarpTomoTilt Moved, string Id)>();
            while (_toAdd.Count > 0 && batch.Count < 4 * AddConcurrency)
            {
                var (path, name, source, moved) = _toAdd.Dequeue();
                // A row moved away from a path keeps its id, and so its files: a movie found there anew gets its own.
                string id = null;
                if (moved == null)
                {
                    id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).ToLowerInvariant();
                    for (int n = 1; _ids.Contains(id); n++) id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\n{n}"))).ToLowerInvariant();
                    _ids.Add(id);
                }
                batch.Add((path, name, source, moved, id));
            }
            var written = new (Movie Metadata, Exception Error, bool Duplicate, bool Relinked)[batch.Count];
            try { Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = AddConcurrency, CancellationToken = token }, i => written[i] = WriteFound(batch[i].Path, batch[i].Name, batch[i].Source, batch[i].Moved, batch[i].Id)); }
            catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]); }
            for (int i = 0; i < batch.Count; i++)
            {
                var (path, name, source, moved, id) = batch[i]; var (metadata, error, duplicate, relinked) = written[i];
                if (duplicate) { _ids.Remove(id ?? ""); _movieListing.Ignore(path); continue; }
                if (error != null)
                {
                    _ids.Remove(id ?? ""); _discoveryProblem = $"Couldn't add {name} to the session: {error.Message}";
                    if (_unregistered.Add(path)) _logger.Warning(error, "Warp Tomo could not add tilt movie {Path}", path);
                    continue;
                }
                if (moved != null)
                {
                    if (relinked) lock (_sync) { _byInput.Remove(moved.InputPath); moved.InputPath = path; moved.SourceWriteTicks = source.WriteTicks; _byInput[path] = moved; _movieListing.Forget(path); _changedRows.Add(moved.Index); }
                    continue;
                }
                // A movie that changed while its batch was written waits to settle again.
                if (metadata == null || FileStats.Of(new FileInfo(path)) != source) { _ids.Remove(id); continue; }
                var t = new WarpTomoTilt
                {
                    Id = id, Name = name, InputPath = path, ProcessingPath = metadata.Path, MetadataPath = metadata.XMLPath, AveragePath = metadata.AveragePath,
                    ThumbnailPath = metadata.ThumbnailsPath, SourceLength = source.Length, SourceWriteTicks = source.WriteTicks, DiscoveredAt = Clock()
                };
                lock (_sync) if (_byInput.TryAdd(path, t)) { t.Index = _tilts.Count; _tilts.Add(t); _changedRows.Add(t.Index); _movieListing.Forget(path); LastInputAt = DateTime.UtcNow; if (Running) _arrivals.Add(LastInputAt.Value); }
            }
        }
    }
    /// <summary>
    /// The name of a tilt's link and files: its id, then the raw movie's name with each whitespace character made an
    /// underscore. Series metadata and .tomostar files list tilt movies by these names, and neither keeps whitespace.
    /// The id keeps the names unique.
    /// </summary>
    internal static string SessionFileName(string id, string name) => id + "_" + string.Concat(name.Select(c => char.IsWhiteSpace(c) ? '_' : c));
    /// <summary>Writes a found tilt movie's link and metadata, or a moved row's link anew; touches no session state.</summary>
    private (Movie Metadata, Exception Error, bool Duplicate, bool Relinked) WriteFound(string path, string name, FileStats source, WarpTomoTilt moved, string id)
    {
        try
        {
            if (_movieListing.FoundWithoutLinks(path, source)) return (null, null, true, false);
            if (moved != null)
            {
                if (FileStats.Of(new FileInfo(path)) != source) return (null, null, false, false);
                string relink = Path.Combine(InputLinkDirectory, Path.GetFileName(moved.ProcessingPath));
                File.Delete(relink); File.CreateSymbolicLink(relink, path); return (null, null, false, true);
            }
            string link = Path.Combine(InputLinkDirectory, SessionFileName(id, name));
            if (!File.Exists(link)) File.CreateSymbolicLink(link, path);
            // The metadata names its raw movie by the link's folder, relative to the space as workers read it, so it still
            // leads there after the space moves.
            var metadata = new Movie(Path.Combine(FrameSeriesDirectory, SessionFileName(id, name)), WarpPaths.Relative(Identity.SpaceDirectory, InputLinkDirectory), []);
            metadata.SaveMeta();
            return (metadata, null, false, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, ex, false, false); }
    }

    /// <summary>
    /// Lists the mdocs, all but editors' backups and hidden files (<c>~</c> or <c>.</c> first); reading them is
    /// <see cref="ReadMdocs"/>'. Those the skip list matches are listed too: their coming and going marks series' ends.
    /// </summary>
    private void DiscoverMdocs(CancellationToken token)
    {
        List<(string Path, string Name, FileStats Source, WarpTomoMdoc Moved)> found;
        Follow(_mdocListing, MdocFolder);
        if (_mdocListing.PassDue)
        {
            if (_mdocListing.List(token) is not { } pass) return;
            if (pass.Failure is { } ex) { _mdocProblem = "Can't read the mdoc folder: " + ex.Message; _logger.Warning(ex, "Warp Tomo mdoc discovery failed"); return; }
            _mdocProblem = "";
        }
        else if (_mdocListing.RecheckDue) _mdocListing.Recheck(token);
        else return;
        found = _mdocListing.TakeFound();
        lock (_sync)
            foreach (var (path, name, source, moved) in found)
            {
                if (name.StartsWith('~') || name.StartsWith('.')) { _mdocListing.Ignore(path); continue; }
                if (moved != null)
                {
                    _mdocByPath.Remove(moved.Path); _mdocLooks.Remove(moved.Path);
                    if (_seriesByMdoc.Remove(moved.Path, out var series)) { series.MdocPath = path; _seriesByMdoc[path] = series; _seriesChanged = true; }
                    if (_observedThisRun.Remove(moved.Path, out var observedAt)) _observedThisRun[path] = observedAt;
                    moved.Path = path; moved.SourceWriteTicks = source.WriteTicks; moved.GoneAt = null; _mdocByPath[path] = moved;
                }
                else if (!_mdocByPath.ContainsKey(path))
                {
                    var m = new WarpTomoMdoc { Path = path, Name = name, SourceLength = source.Length, SourceWriteTicks = source.WriteTicks, Settled = true, DiscoveredAt = Clock() };
                    _mdocs.Add(m); _mdocByPath[path] = m;
                }
                _mdocListing.Forget(path); _mdocsChanged = true;
            }
    }

    /// <summary>How long a header that could not be opened waits before it is read again.</summary>
    internal TimeSpan HeaderRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
    // Under the lock: tilts whose header could not be opened, and when to try again.
    private readonly Dictionary<int, DateTime> _headerRetryAt = new();

    /// <summary>
    /// Reads the frame size of settled tilts that have none yet from their headers, outside the lock; the motion grid and
    /// so every stage key need it. A header that is read but invalid fails the tilt; one that cannot be opened (a
    /// file-system error) is read again after <see cref="HeaderRetryInterval"/>.
    /// </summary>
    private void MeasureTilts(CancellationToken token)
    {
        (int Index, string Path, long Length, long WriteTicks)[] unmeasured;
        DateTime now = DateTime.UtcNow;
        lock (_sync) unmeasured = _tilts.Where(t => t.InputReady && !t.Failed && t.WidthPx == 0 && !(_headerRetryAt.TryGetValue(t.Index, out var at) && at > now))
                                        .Take(32).Select(t => (t.Index, t.InputPath, t.SourceLength, t.SourceWriteTicks)).ToArray();
        foreach (var (index, path, length, writeTicks) in unmeasured)
        {
            token.ThrowIfCancellationRequested();
            global::Warp.Tools.int3 dims = default; string invalid = null, unreadable = null;
            try { dims = global::Warp.Headers.MapHeader.ReadFromFile(path).Dimensions; if (dims.X <= 0 || dims.Y <= 0) invalid = "Its header gives no frame size."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = ex.Message; }
            catch (Exception ex) when (ex is not OperationCanceledException) { invalid = ex.Message; }
            lock (_sync)
            {
                var t = _tilts[index];
                if (t.InputPath != path || t.SourceLength != length || t.SourceWriteTicks != writeTicks || t.WidthPx != 0) continue;
                if (unreadable != null)
                {
                    _headerRetryAt[index] = DateTime.UtcNow + HeaderRetryInterval;
                    t.Error = "The movie's header cannot be opened yet: " + unreadable;
                }
                else
                {
                    _headerRetryAt.Remove(index);
                    if (invalid != null) { t.Failed = true; t.Error = "The movie's header cannot be read: " + invalid; }
                    else { (t.WidthPx, t.HeightPx) = (dims.X, dims.Y); t.Error = ""; }
                }
                _changedRows.Add(index);
            }
        }
    }

    private string[] PendingStages(WarpTomoTilt t) => _stages.Pending(stage => Current(t, stage), _ => false);
    /// <summary>Under the lock. Each task is written before anything is marked for it, so one that cannot be written leaves its tilt waiting.</summary>
    private void IssueTasks(CancellationToken token)
    {
        string lane = RunsOn("", tilts: true); var live = _dispatchers[lane];
        // Each worker process holds one task: twice as many keep its read-ahead busy.
        int window = Math.Max(64, 2 * (WorkerProcesses?.Invoke(lane) ?? 0) + 1), perTick = Math.Max(16, window / 4), submitted = 0;
        int inFlight = live.InFlight.Values.Count(task => task is TiltTask);
        foreach (var t in _tilts)
        {
            if (inFlight + submitted >= window || submitted >= perTick) break;
            token.ThrowIfCancellationRequested();
            if (t.Failed || !t.InputReady || t.WidthPx == 0 || t.ActiveStage.Length > 0) continue;
            string[] stages = PendingStages(t); if (stages.Length == 0) continue;
            var keys = KeysOf(t.WidthPx, t.HeightPx);
            var processing = Processing(Settings, t.WidthPx, t.HeightPx); var options = processing.Options();
            // An average made with its halves pending writes them too.
            bool halvesWithAverage = stages.Contains("average") && stages.Contains("halves");
            var (commands, ends) = MovieCommands.Batch(stages.Select(stage => stage switch
            {
                "motion" => MovieCommands.Motion(t.InputPath, t.ProcessingPath, processing, options),
                "average" => MovieCommands.Average(t.InputPath, t.ProcessingPath, t.AveragePath, WarpSession.PreviewPath(t.AveragePath), WarpSession.PreviewSize, halvesWithAverage, processing, options),
                "halves" => halvesWithAverage ? [] : MovieCommands.Halves(t.InputPath, t.ProcessingPath, processing, options),
                "ctf" => MovieCommands.Ctf(t.InputPath, t.ProcessingPath, processing, options),
                _ => throw new InvalidOperationException("Unknown tilt stage " + stage)
            }).ToArray());
            var task = MovieCommands.Task($"{_runId}-{t.Index:D8}-{stages[0]}-{Guid.NewGuid():N}", stages[0], processing, _gainRevision?.Token, _defectsRevision?.Token, commands);
            task.MaxRuntimeSeconds = WarpSession.MovieTaskSeconds(stages.Length);
            live.Enqueue(task, new TiltTask(t.Index, stages.Select((stage, i) => new TaskStage(stage, keys[stage], ends[i])).ToArray(), t.SourceLength, t.SourceWriteTicks));
            t.ActiveStage = string.Join(" → ", stages.Select(StageLabel)); _changedRows.Add(t.Index); submitted++;
        }
    }
    private static string StageLabel(string stage) => stage switch { "motion" => "motion", "average" => "average", "halves" => "halves", "ctf" => "CTF", _ => stage };

    private void CollectCompletions(CancellationToken token)
    {
        foreach (var dispatcher in _dispatchers.Values)
        {
            KeyValuePair<string, LaneTask>[] pending; Dictionary<string, string> inputs;
            lock (_sync)
            {
                pending = dispatcher.InFlight.Where(p => p.Value is TiltTask).ToArray();
                inputs = pending.ToDictionary(p => p.Key, p => _tilts[((TiltTask)p.Value).Tilt].InputPath);
            }
            // Read before taking the lock: a failed task's record, and the raw movie's size and time.
            foreach (var (id, laneTask, success, record, unreadable, recordFile) in dispatcher.Collect(pending, 16, token))
            {
                var task = (TiltTask)laneTask;
                var found = FileStats.Of(new FileInfo(inputs[id]));
                lock (_sync)
                {
                    if (!dispatcher.InFlight.ContainsKey(id)) continue;
                    bool failed = false; var t = _tilts[task.Tilt];
                    try
                    {
                        // Only a movie that is there with other contents outdates what the task made; one that cannot be read
                        // just now keeps it, and discovery notices if it returns changed.
                        if (found is { } source && (source.Length != task.SourceLength || source.WriteTicks != task.SourceWriteTicks) || t.SourceLength != task.SourceLength || t.SourceWriteTicks != task.SourceWriteTicks)
                        {
                            ClearResults(t); t.InputReady = false; t.ActiveStage = "";
                            if (found is { } now) { t.SourceLength = now.Length; t.SourceWriteTicks = now.WriteTicks; _movieListing.Unsettled(t.InputPath, now); }
                            _changedRows.Add(t.Index); continue;
                        }
                        if (unreadable != null) ExceptionDispatchInfo.Throw(unreadable);
                        // A failed task keeps the stages it finished. A stage made under keys the settings no longer give is
                        // left out, and so is its failure.
                        int finished = int.MaxValue; string error = null;
                        if (!success) { finished = record?.CompletedCommands ?? 0; error = record?.Error ?? "Worker task exhausted retries."; }
                        bool averaged = false, fitted = false; var keys = KeysOf(t.WidthPx, t.HeightPx);
                        foreach (var stage in task.Stages)
                        {
                            bool taken = TiltStageTaken(stage, keys);
                            if (stage.End > finished) { if (!taken) error = null; break; }
                            if (!taken) continue;
                            ReadResult(t, stage.Stage);
                            t.Completed[stage.Stage] = stage.Key;
                            averaged |= stage.Stage is "motion" or "average"; fitted |= stage.Stage == "ctf";
                        }
                        if (averaged) t.AverageRevision++;
                        if (fitted) t.CtfRevision++;
                        if (error != null) throw new IOException(error);
                        t.ActiveStage = ""; t.Failed = false; t.Error = ""; _changedRows.Add(t.Index);
                        LastResultAt = DateTime.UtcNow;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failed = true; t.ActiveStage = ""; t.Failed = true; t.Error = ex.Message; _changedRows.Add(t.Index);
                        _logger.Warning(ex, "Warp Tomo task {Task} failed", id);
                    }
                    // A finished task's log is not needed any more; a failed one's tells why. Records are pruned after the next save.
                    finally
                    {
                        dispatcher.Remove(id); _stateFile.DeleteAfterSave(recordFile);
                        if (success && !failed) _stateFile.DeleteAfterSave(dispatcher.LogFile(id));
                        _models.Release(); _processingChanged = true;
                    }
                }
            }
        }
    }

    /// <summary>Reads what a finished stage measured into the tilt; a result that is missing or unreadable fails it.</summary>
    private static void ReadResult(WarpTomoTilt t, string stage)
    {
        if (!File.Exists(t.MetadataPath)) throw new IOException("Worker did not produce the tilt's metadata.");
        var metadata = new Movie(t.ProcessingPath);
        if (metadata.MetaLoadError != null) throw new InvalidDataException("Tilt metadata cannot be read: " + metadata.MetaLoadError.Message);
        switch (stage)
        {
            case "motion":
                if (metadata.OptionsMovement == null) throw new InvalidDataException("Motion metadata is missing.");
                t.MotionAngstrom = (double)metadata.MeanFrameMovement; break;
            case "average":
                if (!File.Exists(t.AveragePath)) throw new IOException("Aligned average is missing.");
                break;
            // A movie of too few frames after the skips has no halves: the stage is done without them.
            case "halves": t.HalvesReady = File.Exists(metadata.AverageOddPath) && File.Exists(metadata.AverageEvenPath); break;
            case "ctf":
                if (metadata.OptionsCTF == null) throw new InvalidDataException("CTF metadata is missing.");
                t.CtfAngstrom = WarpSession.CtfFit(metadata.CTFResolutionEstimate); t.CtfSignal = metadata.CTFSignal;
                t.DefocusMicrometer = (double)metadata.CTF.Defocus; t.AstigmatismMicrometer = (double)metadata.CTF.DefocusDelta; t.AstigmatismAngleDegrees = (double)metadata.CTF.DefocusAngle;
                t.DefocusGrid = metadata.GridCTFDefocus is { Values.Length: > 0 } grid ? new(grid.Dimensions.X, grid.Dimensions.Y, grid.Dimensions.Z, grid.Values.ToArray()) : null;
                break;
        }
    }
}
