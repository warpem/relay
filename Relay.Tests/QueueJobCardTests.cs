using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.Components.Jobs;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Services.Core.Session;
using Relay.Screens.Main.View;
using Relay.Screens.Overlay.Queues;
using Xunit;
using ClassificationJob = Refund.Jobs.Refinement.Classes3D.Class3D.Class3D;

namespace Relay.Tests;

/// <summary>The queue card's worker rows, rendered statically for a running pooled job.</summary>
[Collection("JobTypes")]
public sealed class QueueJobCardTests
{
    [Fact]
    public async Task AJobWithOneWorkerGroupShowsOneWorkersRow()
    {
        await using var h = await Harness.CreateAsync();
        string html = await h.RenderAsync(job =>
        {
            job.PoolDesiredSize = 2;
            job.PoolGroups = [new WorkerGroupStatus("Workers", 2, 1, 1, 1, 0, 0, 2)];
        });

        var row = Assert.Single(Rows(html));
        Assert.Contains("<span>Workers</span>", row);
        Assert.Contains("aria-label=\"Decrease worker pool size\"", row);
        Assert.Contains("aria-label=\"Increase worker pool size\"", row);
        Assert.Contains("<span class=\"pool-size-value\" aria-live=\"polite\">2</span>", row);
        Assert.DoesNotContain("pool-group", row);
        Assert.Equal([false, false], Disabled(row));
    }

    [Fact]
    public async Task OneWorkerGroupAtItsMinimumCannotShrink()
    {
        await using var h = await Harness.CreateAsync();
        string html = await h.RenderAsync(job =>
        {
            job.PoolDesiredSize = 1;
            job.PoolGroups = [new WorkerGroupStatus("Workers", 1, 1, 1, 0, 0, 0, 1)];
        });

        Assert.Equal([true, false], Disabled(Assert.Single(Rows(html))));
    }

    [Fact]
    public async Task AJobWithSeveralWorkerGroupsShowsARowForEach()
    {
        await using var h = await Harness.CreateAsync();
        string html = await h.RenderAsync(job =>
        {
            job.PoolDesiredSize = 3;
            job.PoolGroups =
            [
                new WorkerGroupStatus("Live", 2, 1, 1, 1, 0, 0, 2),
                new WorkerGroupStatus("Heavy", 0, 0, 0, 0, 1, 1, 3),
                new WorkerGroupStatus("Denoiser", 1, 0, 1, 0, 0, 0, 1)
            ];
        });

        var rows = Rows(html);
        Assert.Equal(3, rows.Length);
        Assert.Contains("<span class=\"pool-group-name\">Live</span>", rows[0]);
        Assert.Contains("aria-label=\"Decrease Live workers\"", rows[0]);
        Assert.Contains("<span class=\"pool-size-value\" aria-live=\"polite\">2</span>", rows[0]);
        Assert.Equal("1 running, 1 pending", Counts(rows[0]));
        Assert.Equal([false, false], Disabled(rows[0]));

        // Heavy may have no workers, so at 0 it cannot shrink further; its retiring workers still show.
        Assert.Contains("<span class=\"pool-group-name\">Heavy</span>", rows[1]);
        Assert.Contains("aria-label=\"Increase Heavy workers\"", rows[1]);
        Assert.Equal("0 running, 0 pending 1 stopping 1 awaiting retry", Counts(rows[1]));
        Assert.Contains("title=\"These submissions have no scheduler receipt.", rows[1]);
        Assert.Equal([true, false], Disabled(rows[1]));

        Assert.Contains("<span class=\"pool-group-name\">Denoiser</span>", rows[2]);
        Assert.Equal([false, false], Disabled(rows[2]));
        Assert.DoesNotContain(rows, row => row.Contains("<span>Workers</span>"));
    }

    [Fact]
    public async Task WorkerRowsWaitForTheJobToRun()
    {
        await using var h = await Harness.CreateAsync();
        string html = await h.RenderAsync(job =>
        {
            job.Status = JobStatus.Finalizing;
            job.PoolDesiredSize = 3;
            job.PoolGroups = [new WorkerGroupStatus("Live", 2, 1, 1, 1, 0, 0, 2), new WorkerGroupStatus("Heavy", 1, 0, 1, 0, 0, 0, 1)];
        });

        Assert.All(Rows(html), row => Assert.Equal([true, true], Disabled(row)));
    }

    // The card's worker rows, without the attributes that scope its isolated CSS.
    private static string[] Rows(string html) =>
        Regex.Matches(Regex.Replace(html, " b-[a-z0-9]{10}", ""), "<div class=\"pool-size-controls\"[^>]*>(.*?)</div>", RegexOptions.Singleline)
            .Select(match => match.Groups[1].Value).ToArray();

    // The text of a group row's counts, which close the row, with its markup removed and spaces collapsed.
    private static string Counts(string row)
    {
        string counts = row[row.IndexOf("<span class=\"pool-group-counts\">", StringComparison.Ordinal)..];
        return Regex.Replace(Regex.Replace(counts, "<[^>]*>", " "), @"\s+", " ").Trim();
    }

    // Whether the row's − and + buttons are disabled.
    private static bool[] Disabled(string row) =>
        Regex.Matches(row, "<fluent-button[^>]*>").Select(match => match.Value.Contains(" disabled")).ToArray();

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-queue-card-" + Guid.NewGuid().ToString("N"));
        private ServiceProvider _services = null!;
        private HtmlRenderer _renderer = null!;
        private DataManager _manager = null!;
        private ReadOnlyUser _user = null!;
        private ReadOnlyJob _job = null!;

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
            h._user = await h._manager.CreateUser(new User { Name = "Queue card test" });
            var project = await h._manager.CreateProject(h._user);
            var space = await h._manager.CreateSpace(h._user, project, new Space { RootDirectory = Path.Combine(h._directory, "space") });
            var view = await h._manager.CreateView(h._user, space);
            h._job = await h._manager.CreateJob(h._user, view, new ClassificationJob().TypeGuid);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFluentUIComponents();
            services.AddSingleton(h._manager);
            services.AddSingleton(new RelaySession(null!, null!, null!, h._manager, null!));
            services.AddSingleton((MenuActionService)RuntimeHelpers.GetUninitializedObject(typeof(MenuActionService)));
            services.AddSingleton<INotificationService>(provider => new RelayNotificationService(provider));
            services.AddSingleton<IJobPreviewRenderer, JobCardPreviewRenderer>();
            services.AddSingleton<IJSRuntime, NoJsRuntime>();
            h._services = services.BuildServiceProvider();
            h._renderer = new HtmlRenderer(h._services, h._services.GetRequiredService<ILoggerFactory>());
            return h;
        }

        /// <summary>Renders the card for the job as a running pooled job, with the projection the change sets.</summary>
        public async Task<string> RenderAsync(Action<ClassificationJob> projection)
        {
            await _manager.UpdateJob(_user, _job, job =>
            {
                var classification = (ClassificationJob)job;
                classification.UseWorkerPool = true;
                classification.Status = JobStatus.Running;
                projection(classification);
            });
            return await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await _renderer.RenderComponentAsync<QueueJobCard>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(QueueJobCard.Job)] = _job }));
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

    private sealed class NoJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException("Static rendering must not call JavaScript.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
