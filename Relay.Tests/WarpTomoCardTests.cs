using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Ts.WarpTomo;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Services.WarpTomo;
using Xunit;

namespace Relay.Tests;

/// <summary>Warp Tomo's job card, rendered statically from the summary a stopped session saved.</summary>
[Collection("JobTypes")]
public sealed class WarpTomoCardTests
{
    private static readonly WarpTomoSessionSummary Quiet = new(Tilts: 360, Processed: 358, Pending: 2, Outdated: 0, Failed: 0, Series: 40,
        Imported: 38, LastInputAt: DateTime.UtcNow.AddMinutes(-3), Running: false, Tomograms: 31, LastTomogramAt: DateTime.UtcNow.AddMinutes(-4),
        Held: 0, Growing: 2, AwaitingMovies: 0, FailedSeries: [], Particles: 12_345, TiltRate: null);

    [Fact]
    public async Task TheCardShowsTheSessionsSeriesTomogramsAndParticles()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet));

        Assert.Contains("<dt>Last tilt</dt><dd>3 min ago</dd>", html);
        Assert.Contains("<dt>Series</dt><dd>38 imported</dd>", html);
        Assert.Contains("<dt>Tomograms</dt><dd>31</dd>", html);
        Assert.Contains("<dt>Particles</dt><dd>12,345</dd>", html);
        Assert.DoesNotContain("<dt>Failed</dt>", html);
        Assert.DoesNotContain("class=\"warning\"", html);
    }

    [Fact]
    public async Task HeldSeriesWarnAndFailuresCountSeriesAndTiltMovies()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet with
        {
            Held = 3, Failed = 1, Particles = null,
            FailedSeries = [new(4, "TS_04", "align"), new(9, "TS_09", "reconstruct")]
        }));

        Assert.Matches("<div class=\"warning\" title=\"3 held at the tilt axis & defocus handedness checkpoint\">\\s*<dt>Series</dt><dd>38 imported · 3 held</dd>", html);
        Assert.Contains("<div class=\"danger\"><dt>Failed</dt><dd>2 series · 1 tilt movie</dd></div>", html);
        Assert.Contains("<dt>Particles</dt><dd>—</dd>", html);
    }

    [Fact]
    public async Task ANewSessionShowsNoCountsYet()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet with { Series = 0, Imported = 0, Tomograms = 0, LastInputAt = null, Particles = null }));

        Assert.Contains("<dt>Series</dt><dd>—</dd>", html);
        Assert.Contains("<dt>Tomograms</dt><dd>—</dd>", html);
    }

    [Fact]
    public async Task ASummarySavedBeforeSeriesFailuresWereCountedShowsNoFailures()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync("""
            {"Tilts":12,"Processed":12,"Pending":0,"Outdated":0,"Failed":0,"Series":2,"Imported":2,"LastInputAt":null,
             "Running":false,"Tomograms":2,"LastTomogramAt":null,"Held":0,"Collecting":0,"AwaitingMovies":0,"Particles":null}
            """));

        Assert.Contains("<dt>Series</dt><dd>2 imported</dd>", html);
        Assert.DoesNotContain("<dt>Failed</dt>", html);
    }

    // The markup without the attributes that scope isolated CSS, its entities decoded.
    private static string Unscoped(string html) => WebUtility.HtmlDecode(Regex.Replace(html, " b-[a-z0-9]{10}", ""));

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-tomo-card-" + Guid.NewGuid().ToString("N"));
        private ServiceProvider _services = null!;
        private HtmlRenderer _renderer = null!;
        private DataManager _manager = null!;
        private ReadOnlyWarpTomoJob _job = null!;

        public static async Task<Harness> CreateAsync()
        {
            if (Job.Types.Count == 0)
                Job.PopulateStatic();
            var h = new Harness();
            Directory.CreateDirectory(h._directory);
            h._manager = new DataManager(new RelayConfiguration
            {
                UsersPath = Path.Combine(h._directory, "users.json"),
                ProjectsPath = Path.Combine(h._directory, "projects.json"),
                QueuesPath = Path.Combine(h._directory, "queues.json")
            });
            var user = await h._manager.CreateUser(new User { Name = "Warp Tomo card test" });
            var project = await h._manager.CreateProject(user);
            var space = await h._manager.CreateSpace(user, project, new Space { RootDirectory = Path.Combine(h._directory, "space") });
            var view = await h._manager.CreateView(user, space);
            var job = await h._manager.CreateJob(user, view, WarpTomoJob.GuidString);
            // A session that ran and paused: the card shows its saved summary rather than the Building hint.
            await h._manager.UpdateJob(user, job, j => j.Status = JobStatus.Aborted);
            h._job = (ReadOnlyWarpTomoJob)job;

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(h._manager);
            h._services = services.BuildServiceProvider();
            h._renderer = new HtmlRenderer(h._services, h._services.GetRequiredService<ILoggerFactory>());
            return h;
        }

        /// <summary>Renders the card with <paramref name="summary"/> saved where the session keeps it.</summary>
        public Task<string> RenderAsync(WarpTomoSessionSummary summary) => RenderAsync(JsonSerializer.Serialize(summary));

        /// <summary>Renders the card with the summary file's text <paramref name="saved"/>.</summary>
        public async Task<string> RenderAsync(string saved)
        {
            Directory.CreateDirectory(_job.Identity.SessionDirectory);
            await File.WriteAllTextAsync(Path.Combine(_job.Identity.SessionDirectory, WarpTomoSession.SummaryFile), saved);
            return await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await _renderer.RenderComponentAsync<WarpTomoCardContent>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(WarpTomoCardContent.Job)] = _job }));
                await root.QuiescenceTask;
                return root.ToHtmlString();
            });
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_renderer != null) await _renderer.DisposeAsync();
                if (_services != null) await _services.DisposeAsync();
                if (_manager != null) await _manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (_manager != null)
                {
                    Field<DataRepository>(_manager, "_dataRepository").Dispose();
                    Field<UserRepository>(_manager, "_userRepository").Dispose();
                }
                Directory.Delete(_directory, recursive: true);
            }
        }

        private static T Field<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    }
}
