using System.Diagnostics;
using System.Text.Json;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Headers;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Tests.WarpTomo;

// The denoiser's training and denoising on the Denoiser lane's mock worker.
public sealed partial class WarpTomoMockWorkerTests
{
    /// <summary>Both checkpoint values known and MissAlignment off, so series go straight to reconstruction; training is short.</summary>
    static WarpTomoSettings DenoiseSettings(WarpTomoSettings s, int first = 5, int every = 10) => Known(s, 84, WarpTomoHandedness.NotFlipped) with
    {
        MissAlignment = new() { Enabled = false },
        Denoising = new() { FirstTrainingAfterTomograms = first, RetrainEveryTomograms = every, TrainingIterations = 100 }
    };
    static bool Denoised(WarpTomoSeries s, int version) => Finished(s) && s.Stages["denoise"] == WarpTomoStageStatus.Done && s.DenoiseModel == version;
    /// <summary>The training the session saved as in flight: its model file, the version it fine-tunes (0 for none) and the model it starts from otherwise.</summary>
    static async Task<(string Output, int BaseModel, string Start)?> SavedTraining(Fixture f)
    {
        await f.Session.FlushAsync();
        using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Identity.SessionDirectory, "warp-tomo.json")));
        if (state.RootElement.GetProperty("PendingTraining") is not { ValueKind: JsonValueKind.Object } pending) return null;
        return (Path.GetFullPath(Path.Combine(f.Identity.SessionDirectory, pending.GetProperty("OutputModel").GetString()!)),
            pending.GetProperty("BaseModel").GetInt32(), pending.GetProperty("Start").GetString()!);
    }
    static async Task<string> SavedModel(Fixture f)
    {
        await f.Session.FlushAsync();
        using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Identity.SessionDirectory, "warp-tomo.json")));
        return Path.GetFullPath(Path.Combine(f.Identity.SessionDirectory, state.RootElement.GetProperty("ModelPath").GetString()!));
    }
    /// <summary>The model file the mock's denoised tomogram was made with, as its header names it.</summary>
    static string DenoisedWith(string tomogram) => new string(((HeaderMRC)MapHeader.ReadFromFile(tomogram)).Labels[1]).TrimEnd('\0')["denoiser ".Length..];
    static (string Tomogram, string Thumbnail) Versioned(Fixture f, string series, int version) => f.Session.DenoisedPaths(series, 4, version);
    static (string, string) DenoisedFiles(WarpTomoSeries s) => (s.DenoisedTomogramPath, s.DenoisedThumbnailPath);
    static WarpTomoSeries Named(Fixture f, string name) => f.Session.Series.Single(s => s.Name == name);
    static string[] TrainedOn(string model)
    {
        using var marker = JsonDocument.Parse(File.ReadAllText(model));
        return [.. marker.RootElement.GetProperty("trainingSeries").EnumerateArray().Select(p => Path.GetFileNameWithoutExtension(p.GetString()!)).Order()];
    }
    /// <summary>The task files on the lane's queue, wherever they are in it.</summary>
    static string[] QueuedTasks(Fixture f, string lane)
    {
        var layout = new QueueLayout(f.Identity.LaneQueue(lane));
        return [.. new[] { layout.Pending, layout.Running, layout.Done, layout.Failed, layout.Poisoned }.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.json", SearchOption.AllDirectories))];
    }

    // The denoiser's first training fine-tunes the pretrained model once 5 tomograms with halves are reconstructed, and the
    // next fine-tunes that version at 15; each version denoises the series without one first, then re-denoises the
    // others. A series' denoising key is the same with either version. Loaded again, nothing is made anew.
    [Fact]
    public async Task TheDenoiserTrainsAtFiveAndFifteenTomogramsAndEachVersionDenoisesEverySeries()
    {
        await using var f = new Fixture(s => DenoiseSettings(s));
        for (int i = 1; i <= 4; i++) f.WriteSeries($"S{i:D2}");
        await f.StartAsync(denoiser: true, denoiserDelayMs: 200);
        await f.UntilAsync(() => f.Session.Series.Count == 4 && f.Session.Series.All(Finished), 120);
        await f.PassesAsync();
        Assert.Equal((true, 0, false, 4, 5), (f.Session.DenoiserStatus.Enabled, f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.Training,
            f.Session.DenoiserStatus.Prepared, f.Session.DenoiserStatus.NextTrainingAt));
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Waiting, s.Stages["denoise"]));
        Assert.Empty(QueuedTasks(f, "denoiser"));

        f.WriteSeries("S05");
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        var first = (await SavedTraining(f))!.Value;
        Assert.Equal((0, TomoDenoising.PretrainedModel), (first.BaseModel, first.Start));
        await f.UntilAsync(() => f.Session.Series.Count == 5 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        Assert.Equal(await SavedModel(f), first.Output);
        Assert.Equal([.. Enumerable.Range(1, 5).Select(i => $"S{i:D2}")], TrainedOn(first.Output));
        Assert.Equal((1, 15), (f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.NextTrainingAt));
        var keys = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed["denoise"]);
        foreach (var s in f.Session.Series)
        {
            Assert.Equal(Versioned(f, s.Name, 1), DenoisedFiles(s));
            Assert.True(File.Exists(s.DenoisedThumbnailPath));
            Assert.Equal(MapHeader.ReadFromFile(s.TomogramPath).Dimensions, MapHeader.ReadFromFile(s.DenoisedTomogramPath).Dimensions);
            Assert.Equal(Path.GetFileName(first.Output), DenoisedWith(s.DenoisedTomogramPath));
        }

        // Ten more: each is denoised with version 1 until version 2 is trained on all 15 from version 1.
        for (int i = 6; i <= 15; i++) f.WriteSeries($"S{i:D2}");
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 180);
        var second = (await SavedTraining(f))!.Value;
        Assert.Equal((1, ""), (second.BaseModel, second.Start));
        Assert.Equal(15, f.Session.Series.Count(s => s.Stages["reconstruct"] == WarpTomoStageStatus.Done));
        // Series that had no denoised tomogram when version 2 arrived are denoised before any is re-denoised.
        var firstTime = new HashSet<string>(); string? redenoisedFirst = null; var olderSeen = new HashSet<string>();
        var watch = Stopwatch.StartNew();
        while (!(f.Session.Series.Count == 15 && f.Session.Series.All(s => Denoised(s, 2))) && watch.Elapsed < TimeSpan.FromSeconds(180))
        {
            foreach (var s in f.Session.Series)
            {
                if (s.DenoiseModel == 1) olderSeen.Add(s.Name);
                if (s.DenoiseModel != 2) continue;
                if (olderSeen.Contains(s.Name)) redenoisedFirst ??= s.Name;
                else if (redenoisedFirst == null) firstTime.Add(s.Name);
                else Assert.Fail($"{s.Name} was denoised for the first time after {redenoisedFirst} was re-denoised.");
            }
            await Task.Delay(50);
        }
        Assert.All(f.Session.Series, s => Assert.True(Denoised(s, 2), s.Name));
        Assert.All(f.Session.Series, s => Assert.Equal((Versioned(f, s.Name, 2), Path.GetFileName(second.Output)), (DenoisedFiles(s), DenoisedWith(s.DenoisedTomogramPath))));
        // Version 1's denoised files go once version 2's replace them.
        await f.UntilAsync(() => f.Session.Series.All(s => !File.Exists(Versioned(f, s.Name, 1).Tomogram) && !File.Exists(Versioned(f, s.Name, 1).Thumbnail)));
        Assert.Equal([.. Enumerable.Range(1, 15).Select(i => $"S{i:D2}")], TrainedOn(second.Output));
        Assert.Equal((2, 25, 0, ""), (f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.NextTrainingAt, f.Session.DenoiserStatus.OlderModel, f.Session.DenoiserStatus.Problem));
        // The version is not in the key: the series denoised with version 1 were re-denoised under the same one.
        Assert.All(keys, k => Assert.Equal(k.Value, f.Session.Series.Single(s => s.Name == k.Key).Completed["denoise"]));
        // Version 1's model is deleted once no task uses it.
        await f.UntilAsync(() => !File.Exists(first.Output));

        var series = f.Session.Series.ToDictionary(s => s.Name);
        await f.StopAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();
        Assert.Equal(2, f.Session.DenoiserStatus.Version);
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal(series[s.Name].Completed, s.Completed);
            Assert.Equal((2, series[s.Name].DenoisedTomogramPath), (s.DenoiseModel, s.DenoisedTomogramPath));
        });
        var written = series.Values.ToDictionary(s => s.Name, s => File.GetLastWriteTimeUtc(s.DenoisedTomogramPath));
        var tasks = QueuedTasks(f, "denoiser");
        await f.StartAsync(denoiser: true);
        await f.PassesAsync(5);
        Assert.All(f.Session.Series, s => Assert.Equal(written[s.Name], File.GetLastWriteTimeUtc(s.DenoisedTomogramPath)));
        Assert.Empty(QueuedTasks(f, "denoiser").Except(tasks));
    }

    // A training a worker finishes while Relay is away is taken as the next version at the next start; one whose worker
    // stopped with it is trained again. The worker holds its training at the first progress report while the hold file exists.
    [Fact]
    public async Task ATrainingInFlightOverAReloadIsTakenOrTrainedAgain()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        string hold = Path.Combine(f.Root, "hold"); File.WriteAllText(hold, "");
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true, denoiserArgs: ["--mock-hold-file", hold]);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        var training = (await SavedTraining(f))!.Value;
        // Claimed by the worker once it reports progress; a stopping run takes back what no worker has claimed.
        await f.UntilAsync(() => File.Exists(TrainingProgress.PathFor(training.Output)), 60);
        await f.StopRunAsync();
        // The worker goes on with its claimed training: its model is written, then its progress file deleted.
        File.Delete(hold);
        await f.UntilAsync(() => File.Exists(training.Output) && !File.Exists(TrainingProgress.PathFor(training.Output)), 60);
        await f.StopAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();
        Assert.Equal((0, training.Output), (f.Session.DenoiserStatus.Version, (await SavedTraining(f))?.Output));

        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        Assert.Equal(training.Output, await SavedModel(f));
        Assert.Single(Directory.GetFiles(Path.Combine(f.Identity.SessionDirectory, "models"), "*.pt"));

        // The next training's worker stops with it: started again, the session trains anew from version 1.
        f.WriteSeries("C"); f.WriteSeries("D");
        await f.StopAsync();
        File.WriteAllText(hold, "");
        await f.StartAsync(denoiser: true, denoiserArgs: ["--mock-hold-file", hold]);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        var interrupted = (await SavedTraining(f))!.Value;
        Assert.Equal((1, ""), (interrupted.BaseModel, interrupted.Start));
        await f.UntilAsync(() => File.Exists(TrainingProgress.PathFor(interrupted.Output)), 60);
        await f.StopAsync();
        File.Delete(hold);
        f.Manager.Remove(f.Identity);
        f.Reload();
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 4 && f.Session.Series.All(s => Denoised(s, 2)), 120);
        Assert.NotEqual(interrupted.Output, await SavedModel(f));
        Assert.False(File.Exists(interrupted.Output));
        Assert.Equal(["A", "B", "C", "D"], TrainedOn(await SavedModel(f)));
    }

    // A training a worker holds when a setting changes the half-tomograms it trains on is left out as it comes back: the
    // tomograms are made anew and the first version is trained from them.
    [Fact]
    public async Task AClaimedTrainingOfOutdatedSettingsIsLeftOut()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        string hold = Path.Combine(f.Root, "hold"); File.WriteAllText(hold, "");
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true, denoiserArgs: ["--mock-hold-file", hold]);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        var training = (await SavedTraining(f))!.Value;
        await f.UntilAsync(() => File.Exists(TrainingProgress.PathFor(training.Output)), 60);
        var reconstructed = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed["reconstruct"]);

        var settings = f.Session.Settings;
        var impact = f.Session.Apply(settings with { Reconstruction = settings.Reconstruction with { InvertContrast = !settings.Reconstruction.InvertContrast } });
        Assert.True(impact.RetrainsDenoiser);
        Assert.Contains(new WarpTomoDiscard("Denoiser training", false, "Denoiser", 1), impact.Discards);
        File.Delete(hold);
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 1) && s.Completed["reconstruct"] != reconstructed[s.Name]), 120);
        Assert.NotEqual(training.Output, await SavedModel(f));
        Assert.Equal(1, f.Session.DenoiserStatus.Version);
    }

    // A setting that changes the half-tomograms the denoiser trained on drops its versions: the tomograms are made anew and
    // the next training starts from the pretrained model again. A setting of the schedule keeps them.
    [Fact]
    public async Task AReconstructionChangeForgetsTheDenoiserAndTrainsAgainFromTheBase()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        await f.StopAsync();
        var before = f.Session.Series.ToDictionary(s => s.Name);

        f.Session.Apply(f.Session.Settings with { Denoising = f.Session.Settings.Denoising with { TrainingIterations = 50, RetrainEveryTomograms = 3 } });
        Assert.Equal(1, f.Session.DenoiserStatus.Version);
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Done, s.Stages["denoise"]));

        f.Session.Apply(f.Session.Settings with { Reconstruction = f.Session.Settings.Reconstruction with { InvertContrast = false } });
        // The denoisings are outdated by their key, so none counts as made with a dropped version.
        Assert.Equal((1, false, 2, 0, 0), (f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.HasModel, f.Session.DenoiserStatus.NextTrainingAt,
            f.Session.DenoiserStatus.DroppedModel, f.Session.DenoiserStatus.OlderModel));
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Outdated, s.Stages["denoise"]));
        await f.StartAsync(denoiser: true, denoiserDelayMs: 200);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        Assert.Equal((0, TomoDenoising.PretrainedModel), ((await SavedTraining(f))!.Value.BaseModel, (await SavedTraining(f))!.Value.Start));
        // The version count goes on, so nothing made with the dropped model passes as the new one's.
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 2)), 120);
        Assert.All(f.Session.Series, s =>
        {
            Assert.NotEqual(before[s.Name].Completed["reconstruct"], s.Completed["reconstruct"]);
            Assert.NotEqual(before[s.Name].Completed["denoise"], s.Completed["denoise"]);
        });
        await f.StopAsync();

        // Another starting model drops them too.
        f.Session.Apply(f.Session.Settings with { Denoising = f.Session.Settings.Denoising with { Base = WarpTomoDenoiserBase.ModelFile, ModelFile = Path.Combine(f.Root, "start.pt") } });
        // Their keys stay, so both count as made with a dropped version.
        Assert.Equal((2, false, 2), (f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.HasModel, f.Session.DenoiserStatus.DroppedModel));
    }

    // With denoising off, the Denoiser lane gets nothing, and reconstruction makes no halves.
    [Fact]
    public async Task WithDenoisingOffTheDenoiserLaneGetsNothing()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 1, every: 1) with { Denoising = new() { Enabled = false, FirstTrainingAfterTomograms = 1 } });
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        var queued = new List<string>();
        var watch = Stopwatch.StartNew();
        while (!(f.Session.Series.Count == 2 && f.Session.Series.All(Finished)) && watch.Elapsed < TimeSpan.FromSeconds(120))
        {
            queued.AddRange(QueuedTasks(f, "denoiser"));
            await Task.Delay(100);
        }
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished));
        await f.PassesAsync();
        queued.AddRange(QueuedTasks(f, "denoiser"));
        Assert.Empty(queued);
        Assert.Equal((false, 0, null), (f.Session.DenoiserStatus.Enabled, f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.NextTrainingAt));
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal(WarpTomoStageStatus.Off, s.Stages["denoise"]);
            Assert.False(s.Completed.ContainsKey("denoise"));
            Assert.False(File.Exists(Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionOddPath(s.Name, 4))));
        });
        Assert.All(f.Session.Tilts, t => Assert.False(t.HalvesReady));
    }

    // A failed training stops training until it is retried; denoising waits meanwhile. Its error is the denoiser's, not
    // the session's problem, and the retry is kept in the history.
    [Fact]
    public async Task AFailedTrainingHoldsUntilItIsRetried()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(failCommand: WorkerCommandNames.TrainTomoDenoiser, failPath: ".pt", denoiser: true);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Problem.Length > 0, 120);
        var status = f.Session.DenoiserStatus;
        Assert.DoesNotContain("Denoiser training failed", status.Problem);
        Assert.Contains("mock", status.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((0, false, null), (status.Version, status.Training, status.NextTrainingAt));
        Assert.Equal("", f.Session.Problem);
        var banners = WarpTomoBanners.Of(f.Session, 1, f.Session.Problem, null, null);
        var training = Assert.Single(banners, b => b.Tone == WarpTomoBannerTone.Danger);
        Assert.Equal(("denoiser", "Training denoiser v1 failed"), (training.Kind, training.Title));
        Assert.DoesNotContain("Denoiser training failed", training.Text);
        Assert.Null(await SavedTraining(f));
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Waiting, s.Stages["denoise"]));
        Assert.Throws<InvalidOperationException>(() => f.Session.RedenoiseOlder());

        // Retried, it is issued again, and fails again on this worker.
        Assert.True(f.Session.RetryDenoiserTraining("tester"));
        Assert.Equal(("", 2), (f.Session.DenoiserStatus.Problem, f.Session.DenoiserStatus.NextTrainingAt));
        Assert.Equal(("tester", "Retried the denoiser training"), (f.Session.Setup.History[^1].By, f.Session.Setup.History[^1].SeriesAction));
        await f.UntilAsync(() => f.Session.DenoiserStatus.Problem.Length > 0, 60);
        await f.StopAsync();

        // A worker that trains makes version 1, and the series are denoised with it.
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 1)), 120);
        Assert.Equal("", f.Session.DenoiserStatus.Problem);
        Assert.False(f.Session.RetryDenoiserTraining());
    }

    // A denoising that fails is kept with the version it failed with, leaves no denoised files, and is tried again with the next.
    [Fact]
    public async Task AFailedDenoisingIsTriedAgainWithTheNextVersion()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 1));
        f.WriteSeries("good"); f.WriteSeries("broken");
        await f.StartAsync(failCommand: WorkerCommandNames.TomoDenoise, failPath: "broken", denoiser: true);
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault(s => s.Name == "broken")?.Stages.GetValueOrDefault("denoise") == WarpTomoStageStatus.Failed
                                 && f.Session.Series.Any(s => s.Name == "good" && s.DenoiseModel > 0), 120);
        var broken = f.Session.Series.Single(s => s.Name == "broken");
        Assert.Equal(("denoise", f.Session.DenoiserStatus.Version), (broken.StageFailure!.Stage, broken.StageFailure.Model));
        Assert.Contains("mock", broken.StageFailure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((0, "", ""), (broken.DenoiseModel, broken.DenoisedTomogramPath, broken.DenoisedThumbnailPath));
        Assert.False(broken.Completed.ContainsKey("denoise"));
        int failedWith = broken.StageFailure.Model;
        Assert.False(File.Exists(Versioned(f, "broken", failedWith).Tomogram));

        // A third tomogram makes the next version, with which the denoising is tried again.
        f.WriteSeries("more");
        await f.UntilAsync(() => f.Session.Series.Count == 3 && f.Session.Series.Where(s => s.Name != "broken").All(s => Denoised(s, failedWith + 1))
                                 && f.Session.Series.Single(s => s.Name == "broken").StageFailure?.Model == failedWith + 1, 120);
        Assert.Equal(WarpTomoStageStatus.Failed, f.Session.Series.Single(s => s.Name == "broken").Stages["denoise"]);
    }

    // A re-denoising the worker reports done without writing fails with its version; the series keeps the older
    // version's denoised tomogram, which still shows as made with an older version.
    [Fact]
    public async Task AFailedRedenoisingKeepsTheOlderDenoisedTomogram()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 1));
        f.WriteSeries("keep"); f.WriteSeries("other");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        await f.StopAsync();
        var kept = Named(f, "keep");
        var (tomogram, model, completed) = (DenoisedFiles(kept), DenoisedWith(kept.DenoisedTomogramPath), kept.Completed["denoise"]);
        var written = File.GetLastWriteTimeUtc(kept.DenoisedTomogramPath);

        await f.StartAsync(denoiser: true, denoiserArgs: ["--mock-skip-path", Path.GetFileNameWithoutExtension(Versioned(f, "keep", 2).Tomogram)]);
        f.WriteSeries("third");
        await f.UntilAsync(() => f.Session.Series.Count == 3 && Named(f, "keep").StageFailure?.Model == 2
                                 && f.Session.Series.Where(s => s.Name != "keep").All(s => Denoised(s, 2)), 120);
        kept = Named(f, "keep");
        Assert.Equal(("denoise", WarpTomoStageStatus.Failed), (kept.StageFailure!.Stage, kept.Stages["denoise"]));
        Assert.Contains("did not write the denoised tomogram", kept.StageFailure.Error);
        Assert.Equal((1, tomogram, model, completed), (kept.DenoiseModel, DenoisedFiles(kept), DenoisedWith(kept.DenoisedTomogramPath), kept.Completed["denoise"]));
        Assert.Equal(written, File.GetLastWriteTimeUtc(kept.DenoisedTomogramPath));
        Assert.False(File.Exists(Versioned(f, "keep", 2).Tomogram));
        await f.UntilAsync(() => !File.Exists(Versioned(f, "other", 1).Tomogram) && !File.Exists(Versioned(f, "other", 1).Thumbnail));
        Assert.Equal((2, 1, 0), (f.Session.DenoiserStatus.Version, f.Session.DenoiserStatus.OlderModel, f.Session.DenoiserStatus.DroppedModel));
    }

    // Without automatic re-denoising, tomograms denoised with an older version keep it until RedenoiseOlder; each
    // training takes the latest tomograms only, as many as TrainOnAtMostTomograms.
    [Fact]
    public async Task OlderVersionsAreRedenoisedOnRequestAndTrainingTakesTheLatestTomograms()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 1) is var d
            ? d with { Denoising = d.Denoising with { RedenoiseAutomatically = false, TrainOnAtMostTomograms = 2 } } : d);
        f.WriteSeries("A");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 1 && Finished(f.Session.Series[0]), 120);
        f.WriteSeries("B");
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        string first = await SavedModel(f);
        Assert.Equal(["A", "B"], TrainedOn(first));

        f.WriteSeries("C");
        await f.UntilAsync(() => f.Session.DenoiserStatus.Version == 2 && f.Session.Series.Count == 3 && f.Session.Series.All(s => s.DenoiseModel > 0 && Finished(s)
                                 && s.Stages["denoise"] == WarpTomoStageStatus.Done), 120);
        Assert.Equal(["B", "C"], TrainedOn(await SavedModel(f)));
        await f.PassesAsync();
        Assert.All(["A", "B"], name => Assert.Equal((1, WarpTomoStageStatus.Done), (Named(f, name).DenoiseModel, Named(f, name).Stages["denoise"])));
        Assert.Equal(f.Session.Series.Count(s => s.DenoiseModel == 1), f.Session.DenoiserStatus.OlderModel);
        Assert.Equal(Path.GetFileName(first), DenoisedWith(Named(f, "A").DenoisedTomogramPath));

        f.Session.RedenoiseOlder();
        Assert.All(["A", "B"], name => Assert.Equal(WarpTomoStageStatus.Outdated, Named(f, name).Stages["denoise"]));
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 2)), 120);
        Assert.Equal(0, f.Session.DenoiserStatus.OlderModel);
    }

    // A session loaded without its model file has no model to denoise with: the next version trains from the starting
    // model, and the tomograms denoised with the lost one keep them until it replaces them.
    [Fact]
    public async Task AModelMissingAtLoadIsTrainedAgainFromTheStartingModel()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        await f.StopAsync();
        File.Delete(await SavedModel(f));
        f.Manager.Remove(f.Identity);
        f.Reload();
        var status = f.Session.DenoiserStatus;
        Assert.Equal((1, false, 2), (status.Version, status.HasModel, status.NextTrainingAt));
        Assert.All(f.Session.Series, s => Assert.Equal((1, WarpTomoStageStatus.Done), (s.DenoiseModel, s.Stages["denoise"])));

        await f.StartAsync(denoiser: true, denoiserDelayMs: 200);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        Assert.Equal((0, TomoDenoising.PretrainedModel), ((await SavedTraining(f))!.Value.BaseModel, (await SavedTraining(f))!.Value.Start));
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 2)), 120);
        Assert.True(f.Session.DenoiserStatus.HasModel);
    }

    // A denoising whose model cannot be loaded fails like any other; one whose model file is gone stops denoising with that
    // version instead, and the next trains from the starting model.
    [Fact]
    public async Task AModelThatGoesMissingInARunIsTrainedAgain()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2));
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        await f.StopAsync();
        string model = await SavedModel(f);
        File.WriteAllText(model, "{}");

        await f.StartAsync(denoiser: true);
        f.WriteSeries("C");
        await f.UntilAsync(() => f.Session.Series.SingleOrDefault(s => s.Name == "C")?.StageFailure != null, 120);
        var failure = Named(f, "C").StageFailure!;
        Assert.Equal(("denoise", 1), (failure.Stage, failure.Model));
        Assert.StartsWith(WarpTomoSession.WorkerInitFailure, failure.Error);
        Assert.True(f.Session.DenoiserStatus.HasModel);
        await f.StopAsync();

        File.Delete(model);
        f.Session.RetrySeriesStage("C");
        await f.StartAsync(denoiser: true, denoiserDelayMs: 200);
        await f.UntilAsync(() => f.Session.DenoiserStatus.Training, 120);
        Assert.Null(Named(f, "C").StageFailure);
        Assert.Equal((0, TomoDenoising.PretrainedModel), ((await SavedTraining(f))!.Value.BaseModel, (await SavedTraining(f))!.Value.Start));
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 2)), 120);
        Assert.Equal(["A", "B", "C"], TrainedOn(await SavedModel(f)));
        Assert.Equal("", f.Session.DenoiserStatus.Problem);
    }

    // A training that fails reading its files is tried again after the retry interval; one that fails on what they hold
    // waits for RetryDenoiserTraining (AFailedTrainingHoldsUntilItIsRetried).
    [Fact]
    public async Task ATrainingThatCannotReadItsFilesIsTriedAgain()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 3));
        f.Session.StageRetryInterval = TimeSpan.FromSeconds(3);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        string odd = Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionOddPath("A", 4)), away = Path.Combine(f.Root, "odd.mrc");
        File.Move(odd, away);

        f.WriteSeries("C");
        await f.UntilAsync(() => f.Session.DenoiserStatus.Problem.Length > 0, 120);
        var status = f.Session.DenoiserStatus;
        Assert.Contains("FileNotFoundException", status.Problem);
        Assert.Equal((0, false, null), (status.Version, status.Training, status.NextTrainingAt));
        File.Move(away, odd);
        await f.UntilAsync(() => f.Session.Series.Count == 3 && f.Session.Series.All(s => Denoised(s, 1)), 120);
        Assert.Equal("", f.Session.DenoiserStatus.Problem);
    }

    // Half-tomograms come with a reconstruction made while denoising is on: turned on, it reconstructs the series again
    // under the same key; turned off, nothing is made again and the denoised tomograms are kept.
    [Fact]
    public async Task TurningDenoisingOnReconstructsForHalvesAndTurningItOffKeepsWhatWasMade()
    {
        await using var f = new Fixture(s => DenoiseSettings(s, first: 2, every: 2) is var d
            ? d with { Reconstruction = d.Reconstruction with { HalvesFrom = WarpTomoHalves.Tilts }, Denoising = d.Denoising with { Enabled = false } } : d);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && f.Session.Series.All(Finished), 120);
        await f.StopAsync();
        Assert.All(f.Session.Series, s => Assert.Null(s.Halves));
        var reconstructed = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed["reconstruct"]);

        f.Session.Apply(f.Session.Settings with { Denoising = f.Session.Settings.Denoising with { Enabled = true } });
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Outdated, s.Stages["reconstruct"]));
        await f.StartAsync(denoiser: true);
        await f.UntilAsync(() => f.Session.Series.All(s => Denoised(s, 1)), 120);
        await f.StopAsync();
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal((WarpTomoHalves.Tilts, reconstructed[s.Name]), (s.Halves, s.Completed["reconstruct"]));
            Assert.True(File.Exists(Path.Combine(f.Session.SeriesDirectory, TiltSeries.ToReconstructionOddPath(s.Name, 4))));
        });
        var denoised = f.Session.Series.ToDictionary(s => s.Name, DenoisedFiles);
        var written = f.Session.Series.ToDictionary(s => s.Name, s => File.GetLastWriteTimeUtc(s.TomogramPath));

        f.Session.Apply(f.Session.Settings with { Denoising = f.Session.Settings.Denoising with { Enabled = false } });
        Assert.All(f.Session.Series, s =>
        {
            Assert.Equal((WarpTomoStageStatus.Done, WarpTomoStageStatus.Done, WarpTomoStageStatus.Off), (s.Stages["reconstruct"], s.Stages["thumbnail"], s.Stages["denoise"]));
            Assert.Equal(denoised[s.Name], DenoisedFiles(s));
            Assert.True(File.Exists(s.DenoisedTomogramPath));
        });
        await f.StartAsync(denoiser: true);
        await f.PassesAsync();
        Assert.Empty(QueuedTasks(f, "live").Concat(QueuedTasks(f, "heavy")).Concat(QueuedTasks(f, "denoiser")));
        Assert.All(f.Session.Series, s => Assert.Equal(written[s.Name], File.GetLastWriteTimeUtc(s.TomogramPath)));
    }
}
