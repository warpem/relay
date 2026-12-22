using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Fs.Warp;
using Refund.Jobs.LiveSession;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Session;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Refund.Tests.JobExecution;
using Refund.UIFields;
using static Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.Components;

/// <summary>The Warp session view, rendered statically against a real session and Relay's job facade.</summary>
[Collection("JobRegistry")]
public sealed class WarpExpandedViewTests
{
    // Training sample sets the derived TrainAfter, the target pixel size the derived BinTimes.
    [Theory]
    [InlineData(nameof(WarpSettings.TrainCount), "6")]
    [InlineData(nameof(WarpSettings.TargetPixelSize), "2")]
    public async Task AppliedSetupChangeLeavesNothingUnsaved(string property, string value)
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var type = typeof(WarpSettings).GetProperty(property)!.PropertyType;
        object typed = Convert.ChangeType(value, type, CultureInfo.InvariantCulture);

        await h.CallAsync(h.Setup!, "Edit", property, typed);
        string drafted = await h.HtmlAsync();
        Assert.Contains("1 unapplied change", drafted);
        Assert.Contains("class=\"tab-draft\"", drafted);
        // A session without movies starts with its draft.
        Assert.Contains("Apply and start", drafted);

        await h.Manager.ApplyWarpDraft(h.User, h.Job, h.Session.Setup.DraftVersion);
        await h.CallAsync(h.View, "StateHasChanged");
        Assert.Equal(typed, typeof(WarpSettings).GetProperty(property)!.GetValue(h.Session.Settings));
        string html = await h.HtmlAsync();
        // Settings applied before any movie arrived are not a change to look back on.
        Assert.Equal("All settings applied", Regex.Replace(Regex.Replace(Regex.Match(html, "id=\"changes-clean\"[^>]*>(.*?)</span>", RegexOptions.Singleline).Groups[1].Value, "<[^>]+>", ""), "\\s+", " ").Trim());
        Assert.DoesNotContain("unapplied change", html);
        Assert.DoesNotContain("tab-draft", html);
        var start = StartButton(html);
        Assert.False(start.Disabled, start.Title);
    }

    [Fact]
    public async Task PickingSetupShowsTheRingWidthAndAppliesTheHoleDiameter()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        await h.OpenSetupAsync(WarpSetupPage.Picking);
        string html = await h.HtmlAsync();
        Assert.Contains("id=\"setting-InnerDiameter-row\"", html);
        await h.CallAsync(h.Setup!, "Edit", nameof(WarpSettings.InnerDiameter), 60m);
        Assert.Contains("Ring width 40", await h.HtmlAsync());
        await h.Manager.ApplyWarpDraft(h.User, h.Job, h.Session.Setup.DraftVersion);
        Assert.Equal(60m, h.Job.Settings.InnerDiameter);
    }

    // Score bounds apply at once, also while processing runs; they never wait for a stop.
    [Fact]
    public async Task ParticleBoundsApplyWhileProcessingRuns()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        await h.Manager.StartLiveSession(h.User, h.Job);
        await h.CallAsync(h.View, "JobUpdated");
        SetField(h.View, "_bounds", new WarpParticleBounds(.5, 1, 0, null));
        await h.CallAsync(h.View, "ApplyBounds");
        Assert.Null(Field<string>(h.View, "_boundsError"));
        Assert.Equal(new WarpParticleBounds(.5, 1, 0, null), h.Session.Settings.ParticleBounds);
        await h.Manager.StopLiveSession(h.User, h.Job);
    }

    // A click on the board's card opens the view before the browser's location reaches the job's page.
    [Fact]
    public async Task AViewOpenedFromTheBoardKeepsItsStateInTheUrl()
    {
        await using var h = await Harness.CreateAsync(fromBoard: true);
        await h.OpenAsync();
        await h.Dispatch(() => { h.Navigation.NavigateTo(h.Relay.Path); return Task.CompletedTask; });
        await h.CallAsync(h.View, "StateHasChanged");
        Assert.Equal($"https://relay.test{h.Relay.Path}?view=Setup&page=Summary", h.Navigation.Uri);

        await h.CallAsync(h.View, "ChangeView", "Movies");
        await h.CallAsync(h.View, "WriteLocation");
        Assert.Equal($"https://relay.test{h.Relay.Path}?view=Movies", h.Navigation.Uri);
    }

    // Training starts once enough movies have current training halves (TrainingReady), not CTF results alone.
    [Fact]
    public async Task SetupReportsTrainingReadinessFromTrainingHalves()
    {
        await using var h = await Harness.CreateAsync();
        await h.Manager.ApplyWarpSettings(h.User, h.Job, h.Job.Settings with { TrainCount = 2 });
        var session = h.Manager.WarpSessions.GetOrCreate(h.Job.Identity, h.Job.Settings);
        for (int i = 0; i < 3; i++) AddCtfMovie(session, i).TrainingPairReady = i == 0;
        session.SetDisposition([0, 1, 2], WarpDisposition.Auto);
        typeof(WarpSession).GetProperty(nameof(WarpSession.Running))!.SetValue(session, true);
        Assert.Equal(3, session.StageCounts[1]);
        Assert.Equal(1, session.TrainingMoviesReady);

        await h.OpenAsync();
        await h.OpenSetupAsync(WarpSetupPage.Denoising);
        string html = await h.HtmlAsync();
        Assert.Contains("Collecting training data: 1 of 2 movies", html);
        var train = Button(html, "Train now");
        Assert.True(train.Disabled);
        // Before the first model, averages are exported again for their halves: any movie can still add training data.
        Assert.Equal("Needs training data from 2 movies; 1 so far", train.Title);
    }

    // The run label reads like the job's status on its card and line (WarpJob.StatusLabel).
    [Theory]
    [InlineData(JobStatus.Building, "Not started")]
    [InlineData(JobStatus.Aborting, "Pausing")]
    [InlineData(JobStatus.Finalizing, "Stopping")]
    [InlineData(JobStatus.Aborted, "Paused")]
    [InlineData(JobStatus.Interrupted, "Paused")]
    [InlineData(JobStatus.Finished, "Paused")]
    [InlineData(JobStatus.Failed, "Stopped by error")]
    public async Task RunLabelFollowsTheJobStatus(JobStatus status, string label)
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        Field<WarpJob>(h.Job, "_job").Status = status;
        await h.CallAsync(h.View, "JobUpdated");
        string html = await h.HtmlAsync();
        Assert.Equal(label, RunLabel(html));
        Assert.Equal(h.Job.StatusLabel(status) == label, status != JobStatus.Building);
        // An error stopped processing without the session knowing why (it was not loaded then): the view still says so.
        Assert.Equal(status == JobStatus.Failed, System.Net.WebUtility.HtmlDecode(html).Contains("An error stopped processing; the job's error log has the details."));
    }

    // An error before processing starts (here the session cannot create its processing folder) fails the run without a
    // session problem; the job's error log says why.
    [Fact]
    public async Task ErrorStoppedSessionShowsWhy()
    {
        await using var h = await Harness.CreateAsync(execute: true);
        await h.OpenAsync();
        File.WriteAllText(Path.Combine(h.Job.Identity.SessionDirectory, "processing"), "not a folder");
        await h.Manager.StartLiveSession(h.User, h.Job, h.Manager.GetWarpWorkerQueues()[0].Id, 1);
        var job = Field<WarpJob>(h.Job, "_job");
        // Execution records the error once the run's attempt has ended.
        for (int i = 0; i < 2000 && (job.Status != JobStatus.Failed || h.Manager.ExecutionAttempts.Any(a => a.Job.JobId == job.Id)); i++) await Task.Delay(10);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Empty(h.Session.Problem);

        await h.CallAsync(h.View, "JobUpdated");
        string html = await h.HtmlAsync();
        Assert.Equal("Stopped by error", RunLabel(html));
        string processing = Path.Combine(h.Job.Identity.SessionDirectory, "processing");
        Assert.Contains($"Processing stopped: The file '{processing}' already exists.", System.Net.WebUtility.HtmlDecode(html));
    }

    // The trends show which folder each stretch of movies came from, once there is more than one.
    [Fact]
    public async Task TrendsShowWhichFolderEachStretchOfMoviesCameFrom()
    {
        await using (var one = await Harness.CreateAsync())
        {
            var single = one.Manager.WarpSessions.GetOrCreate(one.Job.Identity, one.Job.Settings);
            for (int i = 0; i < 5; i++) AddCtfMovie(single, i);
            typeof(WarpSession).GetMethod("Publish", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(single, null);
            await one.OpenAsync();
            string html = await one.HtmlAsync();
            Assert.Contains("session-trends", html);
            Assert.DoesNotContain("folder-band", html);
        }
        await using var two = await Harness.CreateAsync();
        var session = two.Manager.WarpSessions.GetOrCreate(two.Job.Identity, two.Job.Settings);
        for (int i = 0; i < 5; i++) AddCtfMovie(session, i).Folder = i < 3 ? 1 : 2;
        typeof(WarpSession).GetMethod("Publish", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
        await two.OpenAsync();
        var runs = Regex.Matches(await two.HtmlAsync(), "class=\"folder-run\" style=\"flex-grow:(\\d+);[^\"]*\"[^>]*>(\\d+)<").Select(m => (m.Groups[2].Value, m.Groups[1].Value));
        Assert.Equal([("1", "3"), ("2", "2")], runs);
    }

    // A dropped model (its inputs changed) is replaced by the next one, not the first.
    [Fact]
    public async Task ForgottenModelIsReplacedByTheNextOne()
    {
        await using var h = await Harness.CreateAsync();
        var session = h.Manager.WarpSessions.GetOrCreate(h.Job.Identity, h.Job.Settings);
        AddCtfMovie(session, 0);
        session.SetDisposition([0], WarpDisposition.Auto);
        Assert.Equal(1, session.AwaitingDenoiser);
        await h.OpenAsync();
        await h.OpenSetupAsync(WarpSetupPage.Denoising);
        string html = await h.HtmlAsync();
        Assert.Contains("until the first model is trained", html);
        Assert.Contains("The first model is", html);

        // As ForgetModel leaves it: the version stays, the model is gone.
        Field<ModelVersions>(session, "_models").Version = 2;
        Assert.False(session.HasModel);
        await h.CallAsync(h.View, "StateHasChanged");
        html = await h.HtmlAsync();
        Assert.Contains("until the next model is trained", html);
        Assert.Contains("The next model is", html);
        Assert.DoesNotContain("first model", html);
    }

    // QueueRepository can mark a job Interrupted without its execution attempt, leaving the last pool figures and warning;
    // a clear keeps the job unsettled, with the last run's figures too.
    [Fact]
    public async Task StoppedJobShowsNoWorkers()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var job = Field<WarpJob>(h.Job, "_job");
        job.Status = JobStatus.Interrupted;
        job.PoolDesiredSize = 4;
        job.PoolWorkersRunning = 1;
        job.ExecutionWarning = "The scheduler did not report the state of 2 workers.";
        await h.CallAsync(h.View, "JobUpdated");

        string html = await h.HtmlAsync();
        Assert.DoesNotContain("of 4 running", html);
        Assert.DoesNotContain("did not report", html);
        string card = await h.RenderAsync<WarpCardContent>(new() { [nameof(WarpCardContent.Job)] = h.Job });
        Assert.DoesNotContain("of 4 running", card);
        job.Status = JobStatus.Clearing;
        Assert.Null(SessionText.Workers(h.Job));
    }

    // The service reports the job now open; another Warp job's view replaces this one, which must not take that job.
    [Fact]
    public async Task UpdatesOfAnotherJobLeaveTheView()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var other = (ReadOnlyWarpJob)await h.Manager.CreateJob(h.User, h.Relay.View, WarpJob.GuidString);
        typeof(RelaySession).GetProperty("JobId")!.SetValue(h.Relay, other.Id);
        Assert.Equal(other.Id, h.Relay.Job?.Id);

        await h.CallAsync(h.View, "JobUpdated");
        Assert.Equal(h.Job.Id, Property<ReadOnlyWarpJob>(h.View, "Job").Id);
    }

    [Fact]
    public async Task TheHeaderCountsMoviesFoundButNotYetAdded()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        Assert.DoesNotContain("stat-rate incoming", await h.HtmlAsync());
        SetField(h.Session, "_discoveryProgress", new WarpDiscoveryProgress(10234, 0, false, DateTime.UtcNow.AddSeconds(29.5)));
        await h.CallAsync(h.View, "StateHasChanged");
        string html = await h.HtmlAsync();
        Assert.Contains("10,234 found", html);
        Assert.Contains("the next look starts in 30 s", html);
        SetField(h.Session, "_discoveryProgress", new WarpDiscoveryProgress(0, 500, false, null));
        await h.CallAsync(h.View, "StateHasChanged");
        Assert.Contains("adding 500", await h.HtmlAsync());
    }

    // A Warp job is set up and started from its expanded view, so a new one's card says so instead of staying blank.
    [Fact]
    public async Task ABuildingCardSaysToOpenTheJob()
    {
        await using var h = await Harness.CreateAsync();
        Assert.Equal(JobStatus.Building, h.Job.Status);
        Assert.Contains("Open to configure and run", await h.RenderAsync<WarpCardContent>(new() { [nameof(WarpCardContent.Job)] = h.Job }));
        Field<WarpJob>(h.Job, "_job").Status = JobStatus.Aborted;
        Assert.DoesNotContain("Open to configure and run", await h.RenderAsync<WarpCardContent>(new() { [nameof(WarpCardContent.Job)] = h.Job }));
    }

    [Fact]
    public async Task HeaderAndCardShowWorkerHealth()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        Assert.DoesNotContain("submitted", await h.HtmlAsync());

        var job = Field<WarpJob>(h.Job, "_job");
        job.Status = JobStatus.Running;
        job.PoolDesiredSize = 4;
        job.PoolWorkersAlive = 1;
        job.PoolWorkersRunning = 0;
        job.PoolWorkersSubmitted = 9;
        job.ExecutionWarning = "The scheduler did not report the state of 2 workers.";
        await h.CallAsync(h.View, "JobUpdated");

        string html = await h.HtmlAsync();
        Assert.Contains("0 of 4 running", html);
        Assert.Contains("1 pending", html);
        Assert.Contains("9 submitted", html);
        Assert.Contains("The scheduler did not report the state of 2 workers.", html);

        string card = await h.RenderAsync<WarpCardContent>(new() { [nameof(WarpCardContent.Job)] = h.Job });
        Assert.Contains("0 of 4 running", card);
        Assert.Contains("The scheduler did not report the state of 2 workers.", card);
    }

    // The service delivers job updates from thread-pool threads, from a snapshot that can outlive the view.
    [Fact]
    public async Task JobUpdateAfterDisposalLeasesNothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var view = h.View;
        var jobUpdated = Method(typeof(WarpExpandedView), "JobUpdated", 0).CreateDelegate<Func<Task>>(view);
        // As a clear does: the next session for the job is a new one.
        h.Manager.WarpSessions.Remove(h.Job.Identity);
        await h.Dispatch(() => view.DisposeAsync().AsTask());

        await Task.Run(jobUpdated);

        Assert.Equal(0, h.Manager.WarpSessions.LoadedSessions.Where(s => s.Key == h.Job.Identity.Key).Sum(s => s.Leases));
        foreach (var loaded in h.Manager.WarpSessions.LoadedSessions.Where(s => s.Key == h.Job.Identity.Key))
            Assert.DoesNotContain(ChangedHandlers(h.Manager.WarpSessions.GetOrCreate(loaded.Identity)), d => d.Target == view);
    }

    // The view initializes a dispatcher turn after it starts rendering; closed before then, it leases nothing, so the
    // session can be unloaded once idle.
    [Fact]
    public async Task AViewClosedBeforeItInitializesLeasesNothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAndCloseBeforeInitializationAsync();

        Assert.Equal(0, h.Manager.WarpSessions.LoadedSessions.Where(s => s.Key == h.Job.Identity.Key).Sum(s => s.Leases));
        Assert.Null(Property<WarpSession>(h.View, "Session"));
        var service = h.Services.GetRequiredService<ExpandedJobViewService>();
        var handlers = typeof(ExpandedJobViewService).GetField(nameof(ExpandedJobViewService.OnJobUpdated), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service) as Delegate;
        Assert.DoesNotContain(handlers?.GetInvocationList() ?? [], d => d.Target == h.View);
    }

    [Fact]
    public async Task JobUpdateChangesTheViewOnItsDispatcherOnly()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var old = h.Session;
        var jobUpdated = Method(typeof(WarpExpandedView), "JobUpdated", 0).CreateDelegate<Func<Task>>(h.View);
        h.Manager.WarpSessions.Remove(h.Job.Identity);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var busy = Task.Run(() => h.Dispatch(() => { entered.Set(); release.Wait(); return Task.CompletedTask; }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Task update;
        try
        {
            update = Task.Run(jobUpdated);
            await Task.Delay(200);
            Assert.Same(old, h.Session);
        }
        finally { release.Set(); }
        await busy;
        await update;

        Assert.NotSame(old, h.Session);
        Assert.Equal(1, h.Manager.WarpSessions.LoadedSessions.Single(s => s.Key == h.Job.Identity.Key).Leases);
        Assert.Single(ChangedHandlers(h.Session), d => d.Target == h.View);
    }

    // A clear that fails writes the exception last, its stack trace after the message: a frame is no reason to show.
    [Theory]
    [InlineData("Failed to clear job:\nSystem.IO.IOException: Disk quota exceeded\n   at System.IO.FileSystem.DeleteFile(String fullPath)\n   at Refund.DataManager.ClearJob()\n")]
    [InlineData("System.InvalidOperationException: Outer\n ---> System.IO.IOException: Inner\n   at Refund.A()\n   --- End of inner exception stack trace ---\n")]
    public async Task FailureEndingInAStackTraceShowsTheErrorLogPointer(string log)
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(h.Job.ErrorFilePath)!);
        File.WriteAllText(h.Job.ErrorFilePath, log);
        Field<WarpJob>(h.Job, "_job").Status = JobStatus.Failed;
        await h.CallAsync(h.View, "JobUpdated");
        string html = System.Net.WebUtility.HtmlDecode(await h.HtmlAsync());
        Assert.Contains("An error stopped processing; the job's error log has the details.", html);
        Assert.DoesNotContain("Processing stopped:", html);
    }

    // The worker applies the camera orientation to the gain references and to the defect map, but EER movies are read
    // without the defect map (Warp's EER loader takes only the gain): Setup offers the orientation wherever one is used.
    [Theory]
    [InlineData(true, false, "*.tif", true)]
    [InlineData(false, true, "*.tif", true)]
    [InlineData(false, false, "*.tif", false)]
    [InlineData(true, true, "FoilHole*_EER.EER", true)]
    [InlineData(false, true, "*.eer", false)]
    public async Task CameraOrientationIsSetWhereverAReferenceIsUsed(bool gain, bool defects, string pattern, bool shown)
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        await h.OpenSetupAsync(WarpSetupPage.Input);
        await h.CallAsync(h.Setup!, "EditFolder", 1, new Func<WarpInputFolder, WarpInputFolder>(f => f with { Pattern = pattern }));
        await h.CallAsync(h.Setup!, "Edit", nameof(WarpSettings.CorrectGain), gain);
        await h.CallAsync(h.Setup!, "Edit", nameof(WarpSettings.CorrectDefects), defects);
        string html = await h.HtmlAsync();
        Assert.Equal(shown, html.Contains("id=\"setting-GainFlipY-row\""));
        // EER movies alone are never defect-corrected, so the defect switch is not offered for them.
        Assert.Equal(!pattern.EndsWith("eer", StringComparison.OrdinalIgnoreCase), html.Contains("id=\"setting-CorrectDefects-row\""));
        // The gain reference is chosen per folder.
        Assert.Equal(gain, html.Contains("Gain reference</th>"));
    }

    // Several folders: each row says what its discovery found, and a folder with movies is removed rather than deleted.
    [Fact]
    public async Task FolderRowsShowWhatEachFolderFound()
    {
        await using var h = await Harness.CreateAsync();
        var session = h.Manager.WarpSessions.GetOrCreate(h.Job.Identity, h.Job.Settings);
        string second = Path.Combine(h.Root, "second");Directory.CreateDirectory(second);
        await h.Manager.ApplyWarpSettings(h.User, h.Job, session.Settings with { Folders = [session.Settings.Folders[0], new() { Number = 2, Path = second }] });
        AddCtfMovie(session, 0).Folder = 2;
        typeof(WarpSession).GetMethod("Publish", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
        await h.OpenAsync();
        await h.OpenSetupAsync(WarpSetupPage.Input);
        string html = await h.HtmlAsync();
        Assert.Contains("data-folder=\"2\"", html);
        Assert.Contains("1 movie", Regex.Match(html, "<tr class=\"folder-meta[^\"]*\" data-folder=\"2\"[^>]*>.*?</tr>", RegexOptions.Singleline).Value);

        await h.CallAsync(h.Setup!, "RemoveFolder", 2, 1);
        Assert.True(h.Session.Setup.Draft!.Folders.Single(f => f.Number == 2).Removed);
        // A new folder takes the next number, never one given before.
        await h.CallAsync(h.Setup!, "AddFolder", h.Session.Setup.Draft);
        Assert.Equal([1, 2, 3], h.Session.Setup.Draft!.Folders.Select(f => f.Number));
        Assert.Contains("folder 3 added", await h.HtmlAsync());
    }

    // Picker coordinates count rows from the average's first, which its PNG thumbnail (Image.WritePNG) puts at the bottom.
    [Fact]
    public async Task ExportCardDrawsParticlesOverThemOnTheThumbnail()
    {
        await using var h = await Harness.CreateAsync();
        var export = (ReadOnlyWarpExportJob)await h.Manager.CreateJob(h.User, h.Relay.View, new WarpParticlesExportJob().TypeGuid);
        var job = Field<WarpExportJob>(export, "_job");
        job.Manifest = new WarpExportManifest("particles.star", true, 1, 1, new WarpSettings { Diameter = 40, TargetPixelSize = 2 }, "", DateTime.UtcNow,
            "processed_items.json", true, "", "", new(), "movies.txt", new(false, 1, 0), "*.eer", "", false);
        job.Status = JobStatus.Finished;
        Directory.CreateDirectory(Path.GetDirectoryName(export.CardPath)!);
        File.WriteAllText(export.CardPath, System.Text.Json.JsonSerializer.Serialize(new WarpExportCard(1, 1, null, null, null, null,
            [new WarpExportCardSample("m.png", 64, 48, [60], [2])])));

        string card = await h.RenderAsync<WarpExportCardContent>(new() { [nameof(WarpExportCardContent.Job)] = export });
        var circle = Regex.Match(card, "<circle cx=\"([^\"]*)\" cy=\"([^\"]*)\"");
        Assert.True(circle.Success, card);
        Assert.Equal(("60", "45"), (circle.Groups[1].Value, circle.Groups[2].Value));
    }

    // Every completion raises ResultRevision. The average stage rewrites the average, its thumbnail and preview; junk
    // detection rewrites the mask and draws it into the preview; a changed source movie redoes motion and all after it;
    // only denoising rewrites the denoised micrograph. The Picking view also keys its viewer on the image, so a rewritten
    // one starts afresh and an unchanged one keeps its zoom.
    [Fact]
    public async Task MicrographViewsReloadImagesOnlyWhenTheyAreRewritten()
    {
        await using var h = await Harness.CreateAsync();
        var session = h.Manager.WarpSessions.GetOrCreate(h.Job.Identity, h.Job.Settings);
        Func<Action<WarpSession>, Task> update = _ => Task.CompletedTask;
        Dictionary<string, ulong> Keys(ulong average, ulong junk, bool picked = false) => picked
            ? new() { ["motion"] = 1, ["average"] = average, ["junk"] = junk, ["pick"] = 9 } : new() { ["motion"] = 1, ["average"] = average, ["junk"] = junk };
        var movie = new WarpMovie { Index = 0, Id = "0", Name = "0.eer", AveragePath = Path.Combine(h.Root, "0.mrc"), Done = WarpStage.Motion, MotionRevision = 1, ResultRevision = 1, Completed = Keys(2, 3) };
        async Task<(long? Mask, long? Image, string? Key, string? Path)> Shown(Type view, WarpMovie m)
        {
            h.Created.Clear();
            if (view == typeof(WarpPicking)) await h.RenderAsync<WarpPicking>(new() { ["Session"] = session, ["Movie"] = m, ["Bounds"] = session.Settings.ParticleBounds });
            else await h.RenderAsync<WarpEvidence>(new() { ["Session"] = session, ["Movie"] = m, ["Update"] = update });
            var viewer = h.Created.OfType<Refund.Components.MicrographViewer.MicrographViewer>().Single();
            var picking = h.Created.OfType<WarpPicking>().SingleOrDefault();
            return (viewer.MaskRevision, viewer.ResultRevision, picking == null ? null : (string)typeof(WarpPicking).GetProperty("ViewerKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(picking)!, viewer.MicrographPath);
        }
        foreach (var view in new[] { typeof(WarpEvidence), typeof(WarpPicking) })
        {
            var before = await Shown(view, movie);
            // A later pick, extract or CTF task.
            Assert.Equal(before, await Shown(view, movie with { ResultRevision = 2, PickingRevision = 1, Completed = Keys(2, 3, picked: true) }));
            // Junk detection alone, for a new JunkNet revision or with DetectJunk turned on.
            var junk = await Shown(view, movie with { ResultRevision = 2, Completed = Keys(2, 4) });
            Assert.NotEqual(before.Mask, junk.Mask);
            Assert.NotEqual(before.Image, junk.Image);
            // A new average (frames skipped) whose task failed before junk detection.
            var average = await Shown(view, movie with { ResultRevision = 2, Completed = Keys(5, 3) });
            Assert.Equal(before.Mask, average.Mask);
            Assert.NotEqual(before.Image, average.Image);
            if (view == typeof(WarpPicking)) Assert.NotEqual(before.Key, average.Key);
            // The source movie changed: every stage is redone with the same keys.
            var motion = await Shown(view, movie with { ResultRevision = 2, MotionRevision = 2, Completed = Keys(2, 3) });
            Assert.NotEqual(before.Mask, motion.Mask);
            Assert.NotEqual(before.Image, motion.Image);
        }

        Assert.True(session.Settings.Denoise);
        var enhanced = movie with { EnhancedPath = Path.Combine(h.Root, "0_denoised.mrc"), Done = WarpStage.Motion | WarpStage.Ctf | WarpStage.Enhance,
            Completed = new() { ["motion"] = 1, ["average"] = 2, ["junk"] = 3, ["ctf"] = 4, ["denoise"] = 5 } };
        var shown = await Shown(typeof(WarpPicking), enhanced);
        Assert.Equal(enhanced.EnhancedPath, shown.Path);
        // A later pick or extraction task.
        Assert.Equal(shown, await Shown(typeof(WarpPicking), enhanced with { ResultRevision = 2, PickingRevision = 1, Done = WarpStage.All }));
        // Denoised again, with a newer model under the same key.
        var denoised = await Shown(typeof(WarpPicking), enhanced with { ResultRevision = 2, DenoiseRevision = 1 });
        Assert.NotEqual(shown.Image, denoised.Image);
        Assert.NotEqual(shown.Key, denoised.Key);
        // A new average (its thumbnail shows under the denoised micrograph while it loads).
        Assert.NotEqual(shown.Image, (await Shown(typeof(WarpPicking), enhanced with { ResultRevision = 2, Completed = new(enhanced.Completed) { ["average"] = 6 } })).Image);
    }

    // Where Warp gave no movie in the window a CTF fit resolution, the plot says so rather than staying blank.
    [Fact]
    public async Task TrendsSayWhenNoCtfFitInTheWindowHasAnEstimate()
    {
        await using var h = await Harness.CreateAsync();
        var session = h.Manager.WarpSessions.GetOrCreate(h.Job.Identity, h.Job.Settings);
        var movies = Field<List<WarpMovie>>(session, "_movies");
        for (int i = 0; i < 2; i++) movies.Add(new WarpMovie { Index = i, Id = $"{i}", Name = $"{i}.eer", Done = WarpStage.Motion | WarpStage.Ctf, Ctf = double.NaN, CtfSignal = 10, Motion = 1 });
        session.SetDisposition([0, 1], WarpDisposition.Auto);
        Func<Action<WarpSession>, Task> update = _ => Task.CompletedTask;
        string html = await h.RenderAsync<WarpTrends>(new() { ["Session"] = session, ["Update"] = update });
        Assert.Contains("No CTF resolution estimates in this window", html);
        Assert.DoesNotContain("No CTF results in this window yet", html);
    }

    // Saved settings that later checks reject (here a negative defocus) block Apply; the bounds are not what is wrong.
    [Fact]
    public async Task ParticleBoundsBlockedBySavedSettingsSaySo()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var valid = h.Session.Settings;
        SetField(h.View, "_bounds", new WarpParticleBounds(.6, .5, 0, null));
        await h.CallAsync(h.View, "ApplyBounds");
        Assert.Equal(WarpSession.ValidateSettings(valid with { ParticleBounds = new(.6, .5, 0, null) }), Field<string>(h.View, "_boundsError"));

        typeof(WarpSession).GetProperty(nameof(WarpSession.Settings))!.SetValue(h.Session, valid with { DefocusMin = -1 });
        SetField(h.View, "_bounds", new WarpParticleBounds(.5, 1, 0, null));
        await h.CallAsync(h.View, "ApplyBounds");
        Assert.Equal("Fix the Setup settings first: " + WarpSession.ValidateSettings(valid with { DefocusMin = -1 }), Field<string>(h.View, "_boundsError"));

        // Saved settings rejected only by a check after the bounds' (EER skips) do not take the blame for bad bounds.
        var eer = valid.In(pattern: "*.eer") with { EerGrouping = 10, SkipFirst = 5, SkipLast = 5 };
        Assert.NotNull(WarpSession.ValidateSettings(eer));
        typeof(WarpSession).GetProperty(nameof(WarpSession.Settings))!.SetValue(h.Session, eer);
        SetField(h.View, "_bounds", new WarpParticleBounds(.6, .5, 0, null));
        await h.CallAsync(h.View, "ApplyBounds");
        Assert.Equal(WarpSession.ValidateSettings(valid with { ParticleBounds = new(.6, .5, 0, null) }), Field<string>(h.View, "_boundsError"));
    }

    // Setup offers only what validation accepts: underfocus from 0, at most 128 EER groups; EER skips count groups.
    [Theory]
    [InlineData("*.eer", true)]
    [InlineData("*.tif", false)]
    public async Task SetupFieldsFollowWhatValidationAccepts(string pattern, bool eer)
    {
        await using var h = await Harness.CreateAsync();
        await h.Manager.ApplyWarpSettings(h.User, h.Job, h.Job.Settings.In(pattern: pattern));
        await h.OpenAsync();
        Field<WarpSetupTab.ViewState>(h.View, "_setupState").Advanced = true;
        async Task<string> Html(string page) { await h.OpenSetupAsync(Enum.Parse<WarpSetupPage>(page)); return await h.HtmlAsync(); }
        // The number fields hand their limits to the browser's step buttons and checks, not to the HTML.
        UiFieldBase Described(string property) => h.Created.OfType<UiFieldViewBase>().Select(v => v.FieldDescription).Last(d => d?.CliName == property);
        await Html("Ctf");
        Assert.Equal((0m, 0m), (((UiDecimal)Described("DefocusMin")).Min, ((UiDecimal)Described("DefocusMax")).Min));
        Assert.Equal(eer, (await Html("Microscope")).Contains("id=\"setting-EerGrouping-row\""));
        if (eer) Assert.Equal(128, ((UiInt)Described("EerGrouping")).Max);
        // The note states the rule validation enforces: denoising needs two groups left, for its training halves.
        Assert.Equal(eer, (await Html("Motion")).Contains($"Together the skips leave at least {(h.Session.Settings.Denoise ? 2 : 1)} of the {h.Session.Settings.EerGrouping:N0} EER frame groups"));
    }

    // The Exports tab renders the counts the last refresh took, not a walk over every movie under the session lock.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportsShowTheRefreshedCounts(bool picking)
    {
        await using var h = await Harness.CreateAsync();
        if (!picking) await h.Manager.ApplyWarpSettings(h.User, h.Job, h.Job.Settings with { PickingEnabled = false });
        await h.OpenAsync();
        SetField(h.Session, "_counts", WarpCounts.Empty with { MicrographExport = (7, 0), ParticleExport = (3, 42) });
        SetField(h.View, "_view", "Exports");
        await h.CallAsync(h.View, "StateHasChanged");
        string html = await h.HtmlAsync();
        Assert.Matches("<b[^>]*>7</b> accepted micrographs", html);
        Assert.Matches("<b[^>]*>42</b> particles extracted from <b[^>]*>3</b>", html);
        // Without picking, nothing is waiting to be picked.
        Assert.Equal(picking, html.Contains("4 more await picking or extraction"));
    }

    // Under a particle-count filter a movie is judged once extracted; until then it is neither a result nor rejected.
    [Fact]
    public async Task AcceptedShareLeavesOutMoviesAwaitingTheirParticleCount()
    {
        await using var h = await Harness.CreateAsync();
        await h.OpenAsync();
        var movies = Field<List<WarpMovie>>(h.Session, "_movies");
        movies.Add(new WarpMovie { Index = 0, Id = "0", Name = "0.eer", Done = WarpStage.Motion | WarpStage.Ctf, Ctf = 3, Motion = 1, CtfSignal = 12 });
        movies.Add(new WarpMovie { Index = 1, Id = "1", Name = "1.eer", Done = WarpStage.All, Ctf = 3, Motion = 1, CtfSignal = 12, Particles = 20 });
        // Awaiting their count too, but decided otherwise: kept, excluded, and filtered by CTF.
        movies.Add(new WarpMovie { Index = 2, Id = "2", Name = "2.eer", Done = WarpStage.Motion | WarpStage.Ctf, Ctf = 3, Motion = 1, CtfSignal = 12 });
        movies.Add(new WarpMovie { Index = 3, Id = "3", Name = "3.eer", Done = WarpStage.Motion | WarpStage.Ctf, Ctf = 3, Motion = 1, CtfSignal = 12 });
        movies.Add(new WarpMovie { Index = 4, Id = "4", Name = "4.eer", Done = WarpStage.Motion | WarpStage.Ctf, Ctf = 8, Motion = 1, CtfSignal = 12 });
        h.Session.SetDisposition([0, 1, 2, 3, 4], WarpDisposition.Auto);
        h.Session.SetDisposition([2], WarpDisposition.Keep);
        h.Session.SetDisposition([3], WarpDisposition.Exclude);
        h.Session.FilterMetric("particles-min", 10);
        Assert.True(movies.Where(m => m.Index != 1).All(h.Session.AwaitsParticleCount));
        SetField(h.View, "_window", new WarpTrends.IndexRange(0, 5));
        int Count(string property) => (int)typeof(WarpExpandedView).GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(h.View)!;
        Assert.Equal((4, 2), (Count("WindowResults"), Count("WindowAccepted")));
    }

    // A session cannot be leased while it is being removed (a clear or delete), or while its folder is open as another
    // job's session: the view says so instead of failing, and leases it once it can.
    [Fact]
    public async Task ASessionThatCannotBeOpenedSaysWhy()
    {
        await using var h = await Harness.CreateAsync();
        var removal = h.Manager.WarpSessions.BeginRemoval(h.Job.Identity);
        try
        {
            await h.OpenAsync();
            Assert.Contains("The session is being removed.", await h.HtmlAsync());
        }
        finally { removal.Dispose(); }
        await h.CallAsync(h.View, "JobUpdated");
        Assert.NotNull(Property<WarpSession>(h.View, "Session"));
        Assert.DoesNotContain("The session is being removed.", await h.HtmlAsync());

        // An open view whose session is removed keeps showing it until it can lease the next one.
        var shown = h.Session;
        using (h.Manager.WarpSessions.BeginRemoval(h.Job.Identity))
        {
            await h.CallAsync(h.View, "JobUpdated");
            Assert.Same(shown, h.Session);
        }
    }

    // A checkpoint that cannot be read fails the load, which is not kept: the view says why, and loads it once it can.
    [Fact]
    public async Task ASessionThatCannotBeLoadedSaysWhy()
    {
        await using var h = await Harness.CreateAsync();
        // Creating the job loaded its session: unload it, and wait for the unload (a removal does) to have saved it.
        Assert.Equal(1, h.Manager.WarpSessions.UnloadIdle(DateTime.UtcNow, TimeSpan.Zero));
        h.Manager.WarpSessions.BeginRemoval(h.Job.Identity).Dispose();
        string checkpoint = Path.Combine(h.Job.Identity.SessionDirectory, "warp-mini.json");
        Directory.CreateDirectory(h.Job.Identity.SessionDirectory);
        await File.WriteAllTextAsync(checkpoint, "{ not json");
        await h.OpenAsync();
        Assert.Null(Property<WarpSession>(h.View, "Session"));
        Assert.Contains("The session could not be loaded: ", await h.HtmlAsync());

        File.Delete(checkpoint);
        await h.CallAsync(h.View, "JobUpdated");
        Assert.NotNull(Property<WarpSession>(h.View, "Session"));
        Assert.DoesNotContain("The session could not be loaded", await h.HtmlAsync());
    }

    /// <summary>A movie with current results up to CTF estimation, waiting for the denoiser.</summary>
    private static WarpMovie AddCtfMovie(WarpSession session, int index)
    {
        var movie = new WarpMovie { Index = index, Id = $"{index}", Name = $"{index}.eer", Done = WarpStage.Motion | WarpStage.Ctf,
            Completed = WarpTestSettings.StageKeysOf(session).Where(k => k.Key is "motion" or "average" or "junk" or "ctf").ToDictionary() };
        Field<List<WarpMovie>>(session, "_movies").Add(movie);
        Field<HashSet<int>>(session, "_changedRows").Add(index);
        return movie;
    }

    private static string RunLabel(string html) => Regex.Match(html, "class=\"run-label\"[^>]*><i[^>]*></i>([^<]*)<").Groups[1].Value;
    private static (bool Disabled, string Title) StartButton(string html) => Tag(html, new Regex("<fluent-button id=\"processing-toggle\"[^>]*>"));
    private static (bool Disabled, string Title) Button(string html, string text) => Tag(html, new Regex("<fluent-button[^>]*>(?=\\s*" + Regex.Escape(text) + ")"));
    private static (bool Disabled, string Title) Tag(string html, Regex pattern)
    {
        var match = pattern.Match(html);
        Assert.True(match.Success, "Button not found");
        var title = Regex.Match(match.Value, "title=\"([^\"]*)\"");
        return (Regex.IsMatch(match.Value, "\\sdisabled[\\s>=]"), title.Success ? System.Net.WebUtility.HtmlDecode(title.Groups[1].Value) : "");
    }

    /// <summary>A property of <paramref name="target"/>'s type or one it inherits, public or not (not private to a base type).</summary>
    private static T Property<T>(object target, string name) =>
        (T)target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(target)!;

    /// <summary>The instance method of <paramref name="type"/> or the nearest base type that declares it, public or not.</summary>
    private static MethodInfo Method(Type type, string name, int parameters)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == parameters) is { } method) return method;
        throw new MissingMethodException(type.Name, name);
    }

    private static Delegate[] ChangedHandlers(WarpSession session) =>
        typeof(WarpSession).GetField(nameof(WarpSession.Changed), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session) is Delegate d ? d.GetInvocationList() : [];

    private sealed class Harness : IAsyncDisposable
    {
        private readonly RecordingActivator _activator = new();
        private WarpFacade _f = null!;
        private ServiceProvider _services = null!;
        private HtmlRenderer _renderer = null!;
        private HtmlRootComponent? _root;

        public string Root => _f.Root;
        public DataManager Manager => _f.Manager;
        public ReadOnlyUser User => _f.User;
        public ReadOnlyWarpJob Job => _f.Job;
        public WarpExpandedView View => _activator.View!;
        public WarpSetupTab? Setup => _activator.Setup;
        /// <summary>Every component created since the list was last cleared.</summary>
        public List<IComponent> Created => _activator.Created;
        public RelaySession Relay { get; private set; } = null!;
        public NavigationManager Navigation { get; private set; } = null!;
        /// <summary>The session the view shows.</summary>
        public WarpSession Session => Property<WarpSession>(View, "Session");

        /// <param name="execute">Keep the execution daemon, so queued jobs run; otherwise the tests drive the session themselves.</param>
        /// <param name="fromBoard">Open the view while the browser's location is still the board's, as a click on its card does.</param>
        public static async Task<Harness> CreateAsync(bool execute = false, bool fromBoard = false)
        {
            var h = new Harness { _f = await WarpFacade.Create(execute) };
            await h.Manager.ApplyWarpSettings(h.User, h.Job, new WarpSettings { TrainCount = 4 }.In(path: h.Root));
            await h.Manager.ConfigureLiveSessionWorkers(h.User, h.Job, h._f.Queue.Id, 1, 1, 8);

            var session = h.Relay = new RelaySession(null!, null!, null!, h.Manager, null!);
            foreach (var (name, value) in new (string, object?)[] { ("User", h.User), ("ProjectId", h.Job.Space.Project.Id), ("SpaceId", h.Job.Space.Id), ("ViewId", h._f.View.Id), ("JobId", h.Job.Id) })
                typeof(RelaySession).GetProperty(name)!.SetValue(session, value);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFluentUIComponents();
            services.AddSingleton(h.Manager);
            services.AddSingleton(session);
            services.AddSingleton(new ExpandedJobViewService(h.Manager, session, NullLogger<ExpandedJobViewService>.Instance));
            services.AddSingleton(new FileService(NullLogger<FileService>.Instance));
            services.AddSingleton<IJSRuntime, NoJsRuntime>();
            string board = RelaySession.BuildUrl(new NavigationRequest { ProjectId = session.ProjectId, SpaceId = session.SpaceId, ViewId = session.ViewId });
            services.AddSingleton<NavigationManager>(h.Navigation = new TestNavigation(fromBoard ? board : session.Path));
            services.AddSingleton<ScatterHighlightService>();
            services.AddSingleton<GlobalTooltipService>();
            services.AddSingleton<IComponentActivator>(h._activator);
            h._services = services.BuildServiceProvider();
            h._activator.Services = h._services;
            h._renderer = new HtmlRenderer(h._services, h._services.GetRequiredService<ILoggerFactory>());
            return h;
        }

        /// <summary>The browser's location, following what is navigated to.</summary>
        private sealed class TestNavigation : NavigationManager
        {
            public TestNavigation(string path) => Initialize("https://relay.test/", "https://relay.test" + path);
            protected override void NavigateToCore(string uri, NavigationOptions options)
            {
                Uri = ToAbsoluteUri(uri).ToString();
                NotifyLocationChanged(false);
            }
        }

        public Task OpenAsync() => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            _root = await _renderer.RenderComponentAsync<ViewHost>();
            await _root.Value.QuiescenceTask;
        });

        /// <summary>Starts rendering the view and closes it in the same dispatcher turn, before its initialization runs.</summary>
        public Task OpenAndCloseBeforeInitializationAsync() => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            _root = _renderer.BeginRenderingComponent<WarpExpandedView>();
            await View.DisposeAsync();
            await _root.Value.QuiescenceTask;
        });

        public IServiceProvider Services => _services;

        public Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent =>
            _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await _renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters));
                await root.QuiescenceTask;
                return root.ToHtmlString();
            });

        public Task<string> HtmlAsync() => _renderer.Dispatcher.InvokeAsync(() => _root!.Value.ToHtmlString());

        /// <summary>Opens a Setup page, as a link to it does, and renders the view.</summary>
        public async Task OpenSetupAsync(WarpSetupPage page)
        {
            await CallAsync(View, "OpenSetup", page);
            await CallAsync(View, "StateHasChanged");
        }

        public Task Dispatch(Func<Task> work) => _renderer.Dispatcher.InvokeAsync(work);

        /// <summary>Runs a component's own method on the renderer's dispatcher, as its event handlers run.</summary>
        public async Task CallAsync(object component, string method, params object[] args)
        {
            await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var result = Method(component.GetType(), method, args.Length).Invoke(component, args);
                if (result is Task task) await task;
            });
            await _renderer.Dispatcher.InvokeAsync(() => _root!.Value.QuiescenceTask);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_renderer != null) await _renderer.DisposeAsync();
                if (_services != null) await _services.DisposeAsync();
            }
            finally { await _f.DisposeAsync(); }
        }
    }

    /// <summary>The view as Relay's layout hosts it, beside the provider its fields' tooltips render through.</summary>
    private sealed class ViewHost : ComponentBase
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<FluentTooltipProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<WarpExpandedView>(1);
            builder.CloseComponent();
        }
    }

    private sealed class RecordingActivator : IComponentActivator
    {
        public IServiceProvider Services { get; set; } = null!;
        public WarpExpandedView? View { get; private set; }
        public WarpSetupTab? Setup { get; private set; }
        public List<IComponent> Created { get; } = [];
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(Services, type);
            Created.Add(component);
            if (component is WarpExpandedView view) View = view;
            if (component is WarpSetupTab setup) Setup = setup;
            return component;
        }
    }

    private sealed class NoJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException("Static rendering must not call JavaScript.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
