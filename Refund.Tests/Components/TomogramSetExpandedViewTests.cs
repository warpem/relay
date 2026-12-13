using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Refund.Components.SingleAxisScatter;
using Refund.Components.ThumbnailPanel;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Ts.Reconstruction;
using Refund.Jobs.Ts.Reconstruction.Denoising;
using Refund.Jobs.Ts.Reconstruction.ReconstructTomograms;
using Refund.Jobs.Ts.Selection.SelectTomograms;
using Refund.Services;
using Refund.Services.Core.Session;
using Refund.Tests.JobExecution;
using Refund.Utils;

namespace Refund.Tests.Components;

[Collection("JobRegistry")]
public class TomogramSetExpandedViewTests
{
    [Fact]
    public async Task Reconstruct_ShowsNamedTomogramsWithStatisticsAndDetails()
    {
        await using var h = await Harness.CreateAsync();
        h.WriteReconstructed(3);

        await h.OpenAsync<ReconstructTomogramsExpandedView>(h.Reconstruct);

        Assert.Equal(["TS_01", "TS_02", "TS_03"], h.Thumbnails.Select(t => t.DisplayName));
        Assert.All(h.Thumbnails, t => Assert.True(t.Check));
        Assert.Equal([41d, 42d, 43d], h.Field<List<ScatterPoint>>("_pointsNTilts").Select(p => p.Value!.Value));
        Assert.Equal(3, h.Field<List<List<ScatterPoint>>>("_pointsDefocus").Count);
        Assert.Empty(h.Field<List<ScatterPoint>>("_pointsThickness"));

        await h.SelectAsync(1);

        Assert.Equal("TS_02", h.Field<string>("_selectedName"));
        Assert.Equal(Path.Combine(h.Reconstruct.DirectoryPath, "reconstruction", "TS_02_10.00Apx.mrc"),
                     h.Field<string>("_selectedVolumePath"));
        var summary = h.Field<List<(string Label, string Value)>>("_selectedSummary");
        Assert.Contains(("Tilts", "42"), summary);
        Assert.Contains(("Tilt range", "-60.0° to 60.0°"), summary);
        Assert.Contains(("Defocus", "3.200 µm"), summary);

        // A reload keeps the selection on the same tomogram
        h.WriteReconstructed(4);
        await h.UpdateAsync();
        Assert.Equal(4, h.Thumbnails.Count);
        Assert.Same(h.Thumbnails[1], h.Field<ThumbnailData>("_selectedThumbnail"));
    }

    [Fact]
    public async Task Deselection_IsStoredOnTheJobAndExportedAsFinishedSelection()
    {
        await using var h = await Harness.CreateAsync();
        h.WriteReconstructed(3);
        await h.OpenAsync<ReconstructTomogramsExpandedView>(h.Reconstruct);

        await h.CheckAsync(1, false);
        await h.UpdateAsync();

        Assert.Equal(["TS_02"], h.Reconstruct.DeselectedTomograms);
        Assert.Equal([true, false, true], h.Thumbnails.Select(t => t.Check));

        await h.InvokeAsync("ExportSelection");

        var selection = Assert.IsType<ReadOnlySelectTomograms>(
            Assert.Single(h.Reconstruct.Space.Jobs, j => j is ReadOnlySelectTomograms));
        Assert.Equal(["TS_02"], selection.DeselectedTomograms);
        Assert.True(selection.IsInteractiveFinished);
        var edge = Assert.Single(selection.PortsIn[SelectTomograms.PortInTomogramSet].Edges);
        Assert.Equal(h.Reconstruct.Id, edge.Source.Job.Id);

        await h.CheckAsync(1, true);
        await h.UpdateAsync();
        Assert.Empty(h.Reconstruct.DeselectedTomograms);
        Assert.All(h.Thumbnails, t => Assert.True(t.Check));
    }

    [Fact]
    public async Task Denoise_ListsItsOwnTomogramsWithStatisticsOfTheReconstruction()
    {
        await using var h = await Harness.CreateAsync();
        h.WriteReconstructed(3);
        // Noise2Map only lists the names of the maps it has denoised
        File.WriteAllText(h.Denoise.ResProcessedItemsJson, JsonSerializer.Serialize(
            new[] { 1, 3 }.Select(i => new { Path = $"TS_{i:00}.tomostar", ProcessingStatus = 1 })));

        await h.OpenAsync<DenoisingExpandedView>(h.Denoise);

        Assert.Equal(["TS_01", "TS_03"], h.Thumbnails.Select(t => t.DisplayName));
        Assert.Equal([41d, 43d], h.Field<List<ScatterPoint>>("_pointsNTilts").Select(p => p.Value!.Value));

        await h.SelectAsync(1);
        Assert.Equal(Path.Combine(h.Denoise.DirectoryPath, "denoised", "TS_03_10.00Apx.mrc"),
                     h.Field<string>("_selectedVolumePath"));

        await h.CheckAsync(0, false);
        await h.UpdateAsync();
        Assert.Equal(["TS_01"], h.Denoise.DeselectedTomograms);
        Assert.Empty(h.Reconstruct.DeselectedTomograms);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly RecordingActivator _activator = new();
        private WarpFacade _f = null!;
        private ServiceProvider _services = null!;
        private HtmlRenderer _renderer = null!;

        public ReadOnlyReconstructTomograms Reconstruct { get; private set; } = null!;
        public ReadOnlyDenoising Denoise { get; private set; } = null!;
        public List<ThumbnailData> Thumbnails => Field<List<ThumbnailData>>("_allThumbnails");

        public static async Task<Harness> CreateAsync()
        {
            var h = new Harness { _f = await WarpFacade.Create() };
            var manager = h._f.Manager;

            h.Reconstruct = (ReadOnlyReconstructTomograms)await manager.CreateJob(h._f.User, h._f.View, new ReconstructTomograms().TypeGuid);
            h.Denoise = (ReadOnlyDenoising)await manager.CreateJob(h._f.User, h._f.View, new Denoising().TypeGuid);

            // The reconstruction only describes its tomograms once it has tilt series to work on
            await manager.UpdateJob(h._f.User, h.Reconstruct, job =>
            {
                var input = job.PortsIn[ReconstructTomograms.PortInTiltSeriesSet];
                input.Edges.Add(new Edge
                {
                    Source = new PortOut(job, typeof(TiltSeriesSet), "source", "source", _ => new TiltSeriesSet()),
                    Target = input
                });
            });
            await manager.CreateEdge(h.Reconstruct.Space,
                                     h.Reconstruct.PortsOut[ReconstructTomograms.PortOutTomogramSet],
                                     h.Denoise.PortsIn[Denoising.PortInTomogramSet]);

            Directory.CreateDirectory(Path.Combine(h.Reconstruct.DirectoryPath, "reconstruction"));
            Directory.CreateDirectory(h.Denoise.DirectoryPath);

            var session = new RelaySession(null!, null!, null!, manager, null!);
            foreach (var (name, value) in new (string, object?)[]
                     {
                         ("User", h._f.User), ("ProjectId", h.Reconstruct.Space.Project.Id),
                         ("SpaceId", h.Reconstruct.Space.Id), ("ViewId", h._f.View.Id)
                     })
                typeof(RelaySession).GetProperty(name)!.SetValue(session, value);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddFluentUIComponents();
            services.AddSingleton(manager);
            services.AddSingleton(session);
            services.AddSingleton(new ExpandedJobViewService(manager, session, NullLogger<ExpandedJobViewService>.Instance));
            services.AddSingleton(new FileService(NullLogger<FileService>.Instance));
            services.AddSingleton<IJSRuntime, NoJsRuntime>();
            services.AddSingleton<ScatterHighlightService>();
            services.AddSingleton<GlobalTooltipService>();
            services.AddSingleton<IComponentActivator>(h._activator);
            h._services = services.BuildServiceProvider();
            h._activator.Services = h._services;
            h._renderer = new HtmlRenderer(h._services, h._services.GetRequiredService<ILoggerFactory>());
            return h;
        }

        /// <summary>Lists <paramref name="count"/> reconstructed tomograms the way WarpTools does.</summary>
        public void WriteReconstructed(int count) =>
            File.WriteAllText(Reconstruct.ResProcessedItemsJson, JsonSerializer.Serialize(
                Enumerable.Range(1, count).Select(i => new
                {
                    Path = $"TS_{i:00}.tomostar",
                    ProcessingStatus = 1,
                    Tilts = Enumerable.Range(0, 40 + i).Select(t => $"TS_{i:00}_{t:000}.eer").ToArray(),
                    MinTilt = -60.0,
                    MaxTilt = 60.0,
                    MaxShiftX = 10.0 * i,
                    MaxShiftY = 5.0 * i,
                    MinDefocus = 3.0,
                    MeanDefocus = 3.0 + 0.1 * i,
                    MaxDefocus = 4.0,
                    CtfResolution = 8.5
                })));

        public Task OpenAsync<TView>(ReadOnlyJob job) where TView : TomogramSetExpandedView =>
            _renderer.Dispatcher.InvokeAsync(async () =>
            {
                await _renderer.RenderComponentAsync<TView>();
                await InvokeViewAsync("HandleJobChanged", job);
            });

        public Task UpdateAsync() => InvokeAsync("HandleJobUpdated");
        public Task SelectAsync(int index) => InvokeAsync("SelectTomogram", index, false);
        public Task CheckAsync(int index, bool check) =>
            InvokeAsync("ThumbnailCheckChanged", new ThumbnailData { Index = index, Check = check });

        public Task InvokeAsync(string method, params object[] args) =>
            _renderer.Dispatcher.InvokeAsync(() => InvokeViewAsync(method, args));

        public T Field<T>(string name) => (T)typeof(TomogramSetExpandedView)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_activator.View)!;

        private Task InvokeViewAsync(string method, params object[] args) => (Task)typeof(TomogramSetExpandedView)
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_activator.View, args)!;

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _services.DisposeAsync();
            await _f.DisposeAsync();
        }
    }

    private sealed class RecordingActivator : IComponentActivator
    {
        public IServiceProvider Services { get; set; } = null!;
        public TomogramSetExpandedView? View { get; private set; }

        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)ActivatorUtilities.CreateInstance(Services, type);
            if (component is TomogramSetExpandedView view) View = view;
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
