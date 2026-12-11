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
        Held: 0, Growing: 2, AwaitingMovies: 0, FailedSeries: [], Particles: 12_345, TiltRate: null,
        ByState: new(Growing: 2, Processing: 7, Held: 0, Done: 29, Excluded: 2, Failed: 0),
        Checkpoint: new(WarpTomoCheckpointPhase.Settled, 3, 3, 84.3, false, false, false, "", new()),
        Denoiser: WarpTomoDenoiserStatus.Unknown with { Enabled = true, Version = 2, HasModel = true });

    [Fact]
    public async Task TheCardShowsTheSeriesByStateAndTheSessionsFigures()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet));

        // The pie's total is every series; the legend lists the states with series, in pipeline order.
        Assert.Matches("<text[^>]*class=\"total\">40</text>", html);
        Assert.Equal(["Growing 2", "Processing 7", "Done 29", "Excluded 2"],
            Regex.Matches(html, "<li><i [^>]*></i><span>([^<]+)</span><b>([^<]+)</b></li>").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}"));
        Assert.Contains("<dt>Last tilt</dt><dd>3 min ago</dd>", html);
        Assert.Contains("<dt>Tilts</dt><dd>360</dd>", html);
        Assert.Contains("<dt>Tomograms</dt><dd>31</dd>", html);
        Assert.Contains("<dt>Particles</dt><dd>12,345</dd>", html);
        Assert.Contains("<dt>Denoiser</dt><dd>Model v2</dd>", html);
        Assert.Contains("<dt>Tilt axis · hand</dt><dd>84.3° · not flipped</dd>", html);
        Assert.DoesNotContain("<dt>Failed</dt>", html);
        Assert.DoesNotContain("class=\"warning\"", html);
    }

    [Fact]
    public async Task HeldSeriesAndFailuresShowInThePieAndFailuresCountSeriesAndTiltMovies()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet with
        {
            Held = 3, Failed = 1, Particles = null,
            FailedSeries = [new(4, "TS_04", "align"), new(9, "TS_09", "reconstruct")],
            ByState = new(0, 5, 3, 28, 2, 2),
            Checkpoint = new(WarpTomoCheckpointPhase.NeedsInput, 3, 3, null, null, false, true, "", new())
        }));

        Assert.Contains("<li><i style=\"background:#9aa0a6\"></i><span>Held</span><b>3</b></li>", html);
        Assert.Contains("<li><i style=\"background:#d94a4a\"></i><span>Failed</span><b>2</b></li>", html);
        Assert.Contains("<div class=\"danger\"><dt>Failed</dt><dd>2 series · 1 tilt movie</dd></div>", html);
        Assert.Contains("<div class=\"warning\" title=\"Tilt axis & defocus handedness checkpoint: needs a value\"><dt>Tilt axis · hand</dt><dd>needs a value</dd>", html);
        Assert.Contains("<dt>Particles</dt><dd>—</dd>", html);
    }

    [Fact]
    public async Task ANewSessionShowsNoCountsYet()
    {
        await using var h = await Harness.CreateAsync();

        string html = Unscoped(await h.RenderAsync(Quiet with
        {
            Series = 0, Imported = 0, Tomograms = 0, LastInputAt = null, Particles = null, ByState = new(0, 0, 0, 0, 0, 0),
            Checkpoint = WarpTomoCheckpointStatus.Unknown with { Needed = 3 }, Denoiser = WarpTomoDenoiserStatus.Unknown
        }));

        Assert.Contains("aria-label=\"No series yet\"", html);
        Assert.DoesNotContain("<li>", html);
        Assert.Contains("<dt>Tomograms</dt><dd>—</dd>", html);
        Assert.Contains("<dt>Denoiser</dt><dd>Off</dd>", html);
        Assert.Contains("<dt>Tilt axis · hand</dt><dd>tilt axis: 0 of 3 aligned</dd>", html);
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
        public async Task<string> RenderAsync(WarpTomoSessionSummary summary)
        {
            Directory.CreateDirectory(_job.Identity.SessionDirectory);
            await File.WriteAllTextAsync(Path.Combine(_job.Identity.SessionDirectory, WarpTomoSession.SummaryFile), JsonSerializer.Serialize(summary));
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
