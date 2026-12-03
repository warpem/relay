using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Common.Notes.Note;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Services.Core.Session;
using Relay.Screens.Main.View;
using Xunit;

namespace Relay.Tests;

/// <summary>The view's job card, rendered statically while the job's files are removed.</summary>
[Collection("JobTypes")]
public sealed class JobCardTests
{
    [Fact]
    public async Task AClearingJobShowsHowManyOfItsFilesAreDeleted()
    {
        await using var h = await Harness.CreateAsync();
        var progress = new RemovalProgress();
        progress.Begin(RemovalProgress.DeletingFiles, 120_000);
        for (int i = 0; i < 41_203; i++) progress.Advance();

        string html = Unscoped(await h.RenderClearingAsync(progress));

        Assert.Contains("<div class=\"removal-progress\" role=\"status\">", html);
        var bar = Regex.Match(html, "<fluent-progress-bar[^>]*>").Value;
        Assert.Contains(" max=\"100\"", bar);
        Assert.Contains(" value=\"34\"", bar);
        Assert.Contains("<span>Deleting files</span>", html);
        Assert.Contains("<span class=\"removal-progress-count\">41,203 of 120,000 files</span>", html);
    }

    [Theory]
    [InlineData(RemovalProgress.SavingSessionState)]
    [InlineData(RemovalProgress.CountingFiles)]
    public async Task PhasesWithoutACountShowAnIndeterminateBar(string phase)
    {
        await using var h = await Harness.CreateAsync();
        var progress = new RemovalProgress();
        progress.Begin(phase);

        string html = Unscoped(await h.RenderClearingAsync(progress));

        var bar = Regex.Match(html, "<fluent-progress-bar[^>]*>").Value;
        Assert.NotEmpty(bar);
        Assert.DoesNotContain(" value=", bar);
        Assert.Contains($"<span>{phase}</span>", html);
        Assert.DoesNotContain("removal-progress-count", html);
    }

    [Fact]
    public async Task AClearingJobWithoutProgressShowsNoBar()
    {
        await using var h = await Harness.CreateAsync();

        string html = await h.RenderClearingAsync(null);

        Assert.DoesNotContain("removal-progress", html);
        Assert.DoesNotContain("<fluent-progress-bar", html);
    }

    // The markup without the attributes that scope isolated CSS.
    private static string Unscoped(string html) => Regex.Replace(html, " b-[a-z0-9]{10}", "");

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-job-card-" + Guid.NewGuid().ToString("N"));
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
            h._user = await h._manager.CreateUser(new User { Name = "Job card test" });
            var project = await h._manager.CreateProject(h._user);
            var space = await h._manager.CreateSpace(h._user, project, new Space { RootDirectory = Path.Combine(h._directory, "space") });
            var view = await h._manager.CreateView(h._user, space);
            h._job = await h._manager.CreateJob(h._user, view, new Note().TypeGuid);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFluentUIComponents();
            services.AddSingleton(h._manager);
            var session = new RelaySession(null!, null!, null!, h._manager, null!);
            await session.SetAuthenticated(true, h._user);
            services.AddSingleton(session);
            var selection = new CardSelectionService(session, h._manager);
            services.AddSingleton(selection);
            services.AddSingleton(new JobEditorService(h._manager, session));
            services.AddSingleton(new MenuActionService(h._manager, session, null!, null!, selection, null!, null!, null!));
            services.AddSingleton<ViewDragDropService>();
            services.AddSingleton<IJSRuntime, NoJsRuntime>();
            h._services = services.BuildServiceProvider();
            h._renderer = new HtmlRenderer(h._services, h._services.GetRequiredService<ILoggerFactory>());
            return h;
        }

        /// <summary>Renders the card for the job while it is Clearing, with <paramref name="progress"/> as its progress.</summary>
        public async Task<string> RenderClearingAsync(RemovalProgress? progress)
        {
            // The clear itself attaches progress; its setter is internal to Refund.
            var setProgress = typeof(Job).GetProperty(nameof(Job.RemovalProgress))!.GetSetMethod(nonPublic: true)!;
            await _manager.UpdateJob(_user, _job, job =>
            {
                job.Status = JobStatus.Clearing;
                setProgress.Invoke(job, [progress]);
            });
            return await _renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await _renderer.RenderComponentAsync<JobCard>(
                    ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(JobCard.Job)] = _job }));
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
