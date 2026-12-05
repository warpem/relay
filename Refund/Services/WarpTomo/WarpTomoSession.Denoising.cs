using System.Text.RegularExpressions;
using Refund.Services.LiveSession;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Services.WarpTomo;

/// <summary>
/// The tomogram denoiser, trained on the Denoiser lane: the first fine-tune of the starting model once enough tomograms
/// with half-tomograms are reconstructed, then a fine-tune of the newest version every so many more. Versions are kept
/// apart from the stage keys (<see cref="ModelVersions"/>): a denoised tomogram records the version it was made with, in
/// its file names too, and one made with an older version is re-denoised. The reconstruction settings the half-tomograms
/// are made with, the network, its window and the starting model drop the versions, and training starts again from the
/// starting model; changes to the stages before the reconstruction keep them.
/// </summary>
public sealed partial class WarpTomoSession
{
    /// <summary>The denoiser's network: the pretrained 10 Å model's.</summary>
    internal static readonly TomoDenoiserArchitecture DenoiserArchitecture = TomoDenoiserArchitecture.Mini;
    /// <summary>A training, by its model file; the recorded training (<see cref="ModelVersions.Pending"/>) says what it trains on and from.</summary>
    internal sealed record TrainTask(string Output) : LaneTask;

    // Under the lock.
    private int _trainingPercent;
    private volatile WarpTomoDenoiserStatus _denoiserStatus = WarpTomoDenoiserStatus.Unknown;
    public WarpTomoDenoiserStatus DenoiserStatus => _denoiserStatus;

    /// <summary>What the denoiser trains on of the settings: the half-tomograms' reconstruction and the network.</summary>
    internal static ulong ModelKey(WarpTomoSettings s)
    {
        var r = s.Reconstruction; var a = DenoiserArchitecture;
        return StageKey.Fingerprint(new { r.PixelSizeAngstrom, r.NormalizeTilts, r.InvertContrast, r.OnlyFullySampledVoxels, r.HalvesFrom, a.Depth, a.ProgressiveDepth, a.MaxWidth, TomoDenoising.WindowSize });
    }
    /// <summary>The model the first training fine-tunes: the pretrained 10 Å model workers install, or the user's.</summary>
    internal static string StartingModel(WarpTomoSettings s) =>
        s.Denoising.Base == WarpTomoDenoiserBase.PretrainedMini10Angstrom ? TomoDenoising.PretrainedModel : s.Denoising.ModelFile;
    private static bool RetrainsModel(WarpTomoSettings before, WarpTomoSettings after) =>
        ModelKey(before) != ModelKey(after) || StartingModel(before) != StartingModel(after);
    /// <summary>A training's runtime limit: two seconds an iteration on top of the shared base.</summary>
    private static int TrainTaskSeconds(int iterations) => ModelVersions.TrainingTaskSeconds(2L * iterations);

    /// <summary>The tomogram's size in voxels at the reconstruction pixel size, as Warp makes it; null while the import's dimensions are not set.</summary>
    internal static int3? ReconstructionVoxels(WarpTomoSettings s) =>
        s.Microscope.PixelSizeAngstrom is null || s.Import.TomogramXAngstrom is null || s.Import.TomogramYAngstrom is null || s.Import.TomogramZAngstrom is null ? null
        : ReconstructionOptions(SeriesOptions(s)).BinnedVolumeDimensions();

    /// <summary>The denoised tomogram and its slab thumbnail made with denoiser version <paramref name="version"/>.</summary>
    internal (string Tomogram, string Thumbnail) DenoisedPaths(string series, decimal pixel, int version)
    {
        string name = Path.Combine(SeriesDirectory, TiltSeries.ReconstructionDenoisedDirName, TiltSeries.ToTomogramWithPixelSize(series, pixel) + $"_v{version}");
        return (name + ".mrc", name + "_slab.png");
    }
    private static readonly Regex DenoisedFile = new(@"_v\d+(\.mrc|_slab\.png)$", RegexOptions.CultureInvariant);
    /// <summary>
    /// Under the lock, as a run starts with no task in flight: deletes the denoised files no series names any more, those of
    /// a series imported anew or of a run that stopped before they were taken.
    /// </summary>
    private void PruneDenoised()
    {
        string directory = Path.Combine(SeriesDirectory, TiltSeries.ReconstructionDenoisedDirName);
        var kept = _series.SelectMany(s => new[] { s.DenoisedTomogramPath, s.DenoisedThumbnailPath }).Where(p => p.Length > 0)
            .Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (string file in Directory.GetFiles(directory))
                if (DenoisedFile.IsMatch(file) && !kept.Contains(Path.GetFullPath(file))) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.Warning(ex, "Warp Tomo could not remove unused denoised tomograms of {Session}", Identity.Key); }
    }

    /// <summary>Under the lock: the stage was done under its current key.</summary>
    private static bool KeyCurrent(WarpTomoSeries s, string stage) => KeyCurrent(s.StageKeys, s.Completed, stage);
    private static bool KeyCurrent(IReadOnlyDictionary<string, ulong> keys, IReadOnlyDictionary<string, ulong> completed, string stage) =>
        keys.TryGetValue(stage, out ulong key) && StageChain.Current(completed, stage, key);
    /// <summary>
    /// Under the lock: the stage is current. Besides its key, a reconstruction has the half-tomograms denoising trains on
    /// while it is on, and a denoising is not due again with the current version.
    /// </summary>
    private bool StageCurrent(WarpTomoSeries s, string stage, WarpTomoSettings settings) => StageCurrent(s, stage, settings, s.StageKeys);
    /// <summary>Under the lock: the stage is current under <paramref name="keys"/> and <paramref name="settings"/>.</summary>
    private bool StageCurrent(WarpTomoSeries s, string stage, WarpTomoSettings settings, IReadOnlyDictionary<string, ulong> keys) => KeyCurrent(keys, s.Completed, stage)
        && (stage != "reconstruct" || !settings.Denoising.Enabled || s.Halves == settings.Reconstruction.HalvesFrom)
        && (stage != "denoise" || !DenoiseDue(s, settings));

    /// <summary>Under the lock: the imported series whose tomogram is current, with its half-tomograms while denoising is on, oldest import first.</summary>
    private WarpTomoSeries[] TrainingSeries(WarpTomoSettings settings) => _series
        .Where(s => s.State == WarpTomoSeriesState.Imported && StageCurrent(s, "reconstruct", settings))
        .OrderBy(s => s.ImportedAt).ThenBy(s => s.Name, StringComparer.Ordinal).ToArray();
    /// <summary>Under the lock: the count of tomograms with halves the next training starts at; null when none is due.</summary>
    private int? NextTrainingAt(WarpTomoSettings s) =>
        !s.Denoising.Enabled ? null : !_models.HasModel ? s.Denoising.FirstTrainingAfterTomograms
        : s.Denoising.KeepRetraining ? _models.LastTrainingCount + s.Denoising.RetrainEveryTomograms : null;
    private bool TrainingInFlight => _dispatchers[TrainingLane].InFlight.Values.Any(t => t is TrainTask);

    /// <summary>
    /// Whether the series' denoised tomogram is due again with the current version: it was made with a dropped version, is
    /// below the redo floor, or re-denoising is automatic and a newer version exists.
    /// </summary>
    private bool DenoiseDue(WarpTomoSeries s, WarpTomoSettings settings) =>
        _models.Outdates(s.DenoiseModel) || settings.Denoising.RedenoiseAutomatically && _models.HasModel && s.DenoiseModel < _models.Version;
    /// <summary>
    /// The series' denoising is current under its key and due again, with a version older than the current one but not
    /// dropped: it keeps its denoised tomogram meanwhile and comes after first denoisings.
    /// </summary>
    private bool Redenoising(WarpTomoSeries s, WarpTomoSettings settings) =>
        KeyCurrent(s, "denoise") && DenoiseDue(s, settings) && !_models.Dropped(s.DenoiseModel);

    /// <summary>
    /// Under the lock: issues the denoiser's training once it is due, on the Denoiser lane with its GPU to itself and before
    /// any denoising. It fine-tunes the newest version, or the starting model without one, on the latest tomograms with halves.
    /// </summary>
    private void IssueTraining()
    {
        var settings = Settings; var d = settings.Denoising;
        // Series held at the checkpoint may yet be made anew: the denoiser trains on none of them meanwhile.
        if (!d.Enabled || _checkpointStatus.Holds || _models.TrainingHeld(Clock()) || TrainingInFlight) return;
        var ready = TrainingSeries(settings);
        if (NextTrainingAt(settings) is not { } at || ready.Length < at) return;
        var sample = ready.TakeLast(d.TrainOnAtMostTomograms ?? ready.Length).Select(s => SeriesPath(s.Name)).ToArray();
        decimal pixel = ReconstructionOptions(SeriesOptions(settings)).BinnedPixelSizeMean;
        string output = Path.Combine(_models.Folder, $"model-{Guid.NewGuid():N}.pt");
        Directory.CreateDirectory(_models.Folder);
        ulong key = ModelKey(settings); string start = StartingModel(settings);
        var item = new TaskItem
        {
            TaskId = $"{_runId}-train-{Guid.NewGuid():N}", Stage = "train", RequiresGpu = true, Priority = true, Exclusive = true,
            MaxRuntimeSeconds = TrainTaskSeconds(d.TrainingIterations),
            Main = [WorkerCommands.TrainTomoDenoiser(sample, pixel, output, _models.HasModel ? _models.CurrentFile : start, d.TrainingIterations, DenoiserArchitecture)]
        };
        item.ComputeInitFingerprint();
        _dispatchers[TrainingLane].Enqueue(item, new TrainTask(output));
        // Saved with the state: a training that finishes while Relay is away is taken up at the next start (ResumeTraining).
        _models.RecordTraining(output, key, start, ready.Length, false);
        _trainingPercent = 0; _seriesChanged = true;
        _logger.Information("Warp Tomo session {Session}: training denoiser version {Version} on {Count} tomograms", Identity.Key, _models.Version + 1, sample.Length);
    }

    private static readonly string[] TransientErrors = ["System.IO.IOException", "System.IO.FileNotFoundException", "System.IO.DirectoryNotFoundException", "System.UnauthorizedAccessException"];
    /// <summary>
    /// Whether a training failed for want of its files rather than for what they hold: its record is unreadable or its worker
    /// was lost, or it failed reading or writing a file. It is tried again after <see cref="StageRetryInterval"/>.
    /// </summary>
    internal static bool TransientTrainingFailure(string recordError, bool recordUnreadable)
    {
        if (recordUnreadable || recordError == null) return true;
        string error = recordError.StartsWith(WorkerInitFailure, StringComparison.Ordinal) ? recordError[WorkerInitFailure.Length..] : recordError;
        return TransientErrors.Any(e => error.StartsWith(e + ":", StringComparison.Ordinal));
    }
    /// <summary>How a worker's record begins the error of a task whose Init commands failed.</summary>
    internal const string WorkerInitFailure = "init failed: ";

    /// <summary>
    /// Under the lock: takes a finished training's model as the next version. Denoising tasks no worker has claimed are
    /// taken back, so they are issued again with it.
    /// </summary>
    private void AdoptModel(string path, ulong key)
    {
        _models.Adopt(path, key); _trainingPercent = 0;
        _events.Add(new(Clock(), WarpTomoEventKind.Denoiser, $"v{_models.Version}"));
        foreach (var task in _dispatchers[RunsOn("denoise")].Withdraw(t => t is SeriesTask { Model: > 0 }).OfType<SeriesTask>()) task.Series.ActiveStage = "";
        _seriesChanged = _seriesViewDirty = true;
        _logger.Information("Warp Tomo session {Session}: denoiser version {Version} trained", Identity.Key, _models.Version);
    }
    /// <summary>
    /// Under the lock: the training is the one recorded and still what the session would train, on what the settings make
    /// now and from the same model (<see cref="ModelVersions.Continues"/>).
    /// </summary>
    private bool TrainingContinues(TrainTask task) =>
        _models.Pending is { } pending && pending.OutputModel == task.Output && _models.Continues(pending, ModelKey(Settings), StartingModel(Settings));
    /// <summary>Under the lock: takes a finished training, or its failure; one that no longer continues (<see cref="TrainingContinues"/>) is dropped.</summary>
    private void TakeTraining(TrainTask task, string error, bool transient)
    {
        if (!TrainingContinues(task)) { _stateFile.DeleteAfterSave(task.Output); return; }
        if (error == null) AdoptModel(task.Output, _models.Pending.Fingerprint); else FailTraining(error, transient);
    }
    private void FailTraining(string error, bool transient)
    {
        _models.FailTraining(error, transient ? Clock() + StageRetryInterval : null); _trainingPercent = 0;
        _logger.Warning("Warp Tomo session {Session}: denoiser training failed{Retry}: {Error}", Identity.Key, transient ? " and is tried again" : "", error);
    }
    /// <summary>
    /// Under the lock, as a run starts: a training still running when the last run ended is taken if its worker finished it
    /// and it is what the session would train now (see <see cref="ModelVersions.Resume"/>); otherwise the schedule owes it again.
    /// </summary>
    private void ResumeTraining()
    {
        var (finished, _) = _models.Resume(ModelKey(Settings), StartingModel(Settings));
        if (finished != null) AdoptModel(finished.OutputModel, finished.Fingerprint);
    }
    /// <summary>
    /// Outside the lock: a denoising's worker could not load its version's model file because the file is gone, though its
    /// folder is there.
    /// </summary>
    private static bool ModelGone(SeriesTask task, string error) =>
        task.Model > 0 && error != null && error.StartsWith(WorkerInitFailure, StringComparison.Ordinal)
        && !File.Exists(task.ModelFile) && Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(task.ModelFile)));
    /// <summary>
    /// Under the lock: stops denoising with a version whose file is gone; the stage waits for the next version, which trains
    /// from the starting model, as when the session starts without its model file.
    /// </summary>
    private void DropMissingModel(SeriesTask task)
    {
        if (_models.CurrentFile != task.ModelFile) return;
        _models.CurrentFile = "";
        _logger.Warning("Warp Tomo session {Session}: denoiser version {Version} is gone from {Model}; the next version is trained", Identity.Key, task.Model, task.ModelFile);
    }

    /// <summary>Outside the lock: reads how far the training in flight is.</summary>
    private void UpdateTrainingProgress()
    {
        string output;
        lock (_sync) output = _dispatchers[TrainingLane].InFlight.Values.OfType<TrainTask>().FirstOrDefault()?.Output;
        if (output == null || TrainingProgress.TryRead(TrainingProgress.PathFor(output)) is not { } progress) return;
        lock (_sync) if (_models.Pending?.OutputModel == output && progress.Percent != _trainingPercent) { _trainingPercent = progress.Percent; _seriesViewDirty = true; }
    }

    /// <summary>
    /// Trains the denoiser again after its training failed, once it is due; recorded in the history. Returns false, doing
    /// nothing, when no failure holds it any more (a transient one is retried on its own).
    /// </summary>
    public bool RetryDenoiserTraining(string by = "")
    {
        lock (_sync)
        {
            if (_models.TrainingError.Length == 0) return false;
            _models.ClearTrainingFailure(); RecordSeriesAction(by, "Retried the denoiser training", WarpTomoImpact.None); Commanded(); PublishSetup();
        }
        Publish();
        return true;
    }
    /// <summary>Re-denoises the tomograms denoised with a version older than the newest.</summary>
    public WarpTomoImpact RedenoiseOlder(string by = "")
    {
        WarpTomoImpact impact;
        lock (_sync)
        {
            if (!_models.HasModel) throw new InvalidOperationException("The denoiser has no version to denoise with.");
            var older = _series.Where(s => s.State == WarpTomoSeriesState.Imported && KeyCurrent(s, "denoise") && s.DenoiseModel > 0
                && s.DenoiseModel < _models.Version && !_models.Dropped(s.DenoiseModel)).ToDictionary(s => s, _ => "denoise", (IEqualityComparer<WarpTomoSeries>)ReferenceEqualityComparer.Instance);
            impact = Project(Settings, redoFrom: older);
            _models.RedoOlder(); RecordSeriesAction(by, $"Re-denoised {older.Count} tomograms with denoiser version {_models.Version}", impact);
            _seriesChanged = true; Commanded(); PublishSetup();
        }
        Publish();
        return impact;
    }

    /// <summary>Under the lock: the denoiser as published.</summary>
    private void DecideDenoiser(WarpTomoSettings settings, DateTime now)
    {
        var denoised = _series.Where(s => s.State == WarpTomoSeriesState.Imported && s.DenoiseModel > 0 && KeyCurrent(s, "denoise")).ToArray();
        _denoiserStatus = new(settings.Denoising.Enabled, _models.Version, _models.HasModel, TrainingInFlight, _trainingPercent, TrainingSeries(settings).Length,
            _models.TrainingHeld(now) ? null : NextTrainingAt(settings), _models.TrainingError,
            denoised.Count(s => s.DenoiseModel < _models.Version && !_models.Dropped(s.DenoiseModel)), denoised.Count(s => _models.Dropped(s.DenoiseModel)));
    }
}
