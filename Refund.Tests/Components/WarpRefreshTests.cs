using System.Reflection;
using Microsoft.JSInterop;
using Refund.Components.SingleAxisScatter;
using Refund.Jobs.Fs.Warp;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using static Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.Components;

/// <summary>
/// While processing, the session publishes a new plot version about every second, mostly because tasks were dispatched,
/// and every open view refreshes: the Monitor's plots send the browser their points again only when a plotted point
/// changed, and the movie table sorts and filters by statuses it finds once per refresh.
/// </summary>
public sealed class WarpRefreshTests
{
    [Fact]
    public async Task AstigmatismPlotResendsPointsOnlyWhenOneChanged()
    {
        using var f = new Fixture(3);
        var module = new RecordingModule();
        var plot = Plot(f, module);
        await RenderAsync(plot, true);
        Assert.Equal(1, module.Calls("setData"));

        // A new version in which no plotted point moved or changed colour.
        int version = f.Session.PlotVersion;
        f.Session.SetDisposition([1], WarpDisposition.Auto);
        Assert.NotEqual(version, f.Session.PlotVersion);
        await RenderAsync(plot, false);
        Assert.Equal(1, module.Calls("setData"));

        // Excluding a movie changes its colour.
        f.Session.SetDisposition([1], WarpDisposition.Exclude);
        await RenderAsync(plot, false);
        Assert.Equal(2, module.Calls("setData"));
    }

    // A publish can land between a render's OnParametersSet and OnAfterRenderAsync: the points then sent are newer than
    // the parameters, and the scale has to fit them, as no later render sends them again.
    [Fact]
    public async Task AstigmatismScaleFitsThePointsSent()
    {
        using var f = new Fixture(3);
        var module = new RecordingModule();
        var plot = Plot(f, module);
        await RenderAsync(plot, true);
        Assert.Equal(.2, module.Radius);

        f.Session.SetDisposition([0], WarpDisposition.Auto);
        Invoke(plot, "OnParametersSet");
        f.Movies[2].Astigmatism = .3;
        f.Session.SetDisposition([2], WarpDisposition.Auto);
        await (Task)Invoke(plot, "OnAfterRenderAsync", false)!;
        // The render the publish causes.
        await RenderAsync(plot, false);
        Assert.Equal(.5, module.Radius);
    }

    [Fact]
    public void TrendPointsStayEqualWhenNoPlottedValueChanged()
    {
        using var f = new Fixture(3);
        var trends = new WarpTrends { Session = f.Session, Update = _ => Task.CompletedTask };
        Invoke(trends, "OnParametersSet");
        var before = Points(trends).Select(p => p.ToList()).ToArray();
        Assert.All(before, p => Assert.Equal(3, p.Count));

        f.Session.SetDisposition([1], WarpDisposition.Auto);
        Invoke(trends, "OnParametersSet");
        // SingleAxisScatter compares points by value, colour and metadata reference, and resends them when any differs.
        Assert.All(Points(trends).Zip(before), pair => Assert.True(pair.First.SequenceEqual(pair.Second)));

        f.Session.SetDisposition([1], WarpDisposition.Exclude);
        Invoke(trends, "OnParametersSet");
        Assert.All(Points(trends).Zip(before), pair => Assert.False(pair.First.SequenceEqual(pair.Second)));
    }

    // A point keeps only its movie's index: kept from an earlier projection, a row would outlive the session's next copy.
    [Fact]
    public async Task TrendPointsCarryOnlyTheirMovieIndex()
    {
        using var f = new Fixture(3);
        int selected = -1;
        var trends = new WarpTrends { Session = f.Session, Update = _ => Task.CompletedTask, SelectedIndexChanged = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<int>(this, i => selected = i) };
        Invoke(trends, "OnParametersSet");
        Assert.All(Points(trends), track => Assert.Equal(new object[] { 0, 1, 2 }, track.Select(p => p.Metadata)));
        await (Task)Invoke(trends, "OnPointClicked", Points(trends)[0][2])!;
        Assert.Equal(2, selected);
    }

    // Trend points stay equal while no plotted value changes, so the band has to reach the browser on its own when a
    // filter changes.
    [Fact]
    public async Task ScatterSendsAChangedBandWithUnchangedPoints()
    {
        var scatter = new SingleAxisScatter();
        var module = new RecordingModule();
        SetField(scatter, "_module", module);
        var points = new List<ScatterPoint> { new(1, System.Drawing.Color.Green), new(2, System.Drawing.Color.Green) };
        Task SetAsync(double min, double yMax)
        {
            scatter.Points = points; scatter.RangeHighlightMin = min; scatter.RangeHighlightMax = 5; scatter.YAxisMax = yMax;
            return (Task)Invoke(scatter, "OnParametersSetAsync")!;
        }
        await SetAsync(0, 10);
        int sent = module.Calls("updateScatterPlot");
        await SetAsync(0, 10);
        Assert.Equal(sent, module.Calls("updateScatterPlot"));
        await SetAsync(1.5, 10);
        Assert.Equal(sent + 1, module.Calls("updateScatterPlot"));
        await SetAsync(1.5, 20);
        Assert.Equal(sent + 2, module.Calls("updateScatterPlot"));
    }

    // Warp reports no resolution estimate (fit quality never held above 0.3 for an oscillation) as no value: such a
    // movie has a CTF result, just not this number.
    [Fact]
    public void TrendsTellAMissingCtfEstimateFromAPendingOne()
    {
        using var f = new Fixture(3);
        foreach (var movie in f.Movies) movie.Ctf = double.NaN;
        f.Movies[2].Done = WarpStage.Motion;
        f.Session.SetDisposition([0, 1, 2], WarpDisposition.Auto);
        var trends = new WarpTrends { Session = f.Session, Update = _ => Task.CompletedTask, SelectedIndex = 1 };
        Invoke(trends, "OnParametersSet");
        Assert.Equal("#2 no estimate", Invoke(trends, "SelectedReading", 0));
        Assert.Equal("#2 10.0", Invoke(trends, "SelectedReading", 1));
        Assert.True(Field<bool>(trends, "_hasWindowCtfResults"));
        Assert.Equal(1, Field<int>(trends, "_latestCtfIndex"));
        Assert.All(Points(trends)[0], p => Assert.Null(p.Value));
        trends.SelectedIndex = 2;
        Assert.Equal("#3 pending", Invoke(trends, "SelectedReading", 0));
    }

    // A missing estimate from a fit with older settings is as outdated as a reading would be.
    [Fact]
    public void TrendsMarkAMissingCtfEstimateFromOlderSettings()
    {
        using var f = new Fixture(2);
        f.Movies[1].Ctf = double.NaN;
        f.Movies[1].Completed["ctf"] = 0;
        f.Movies[0].Completed["ctf"] = 0;
        f.Session.SetDisposition([0, 1], WarpDisposition.Auto);
        var trends = new WarpTrends { Session = f.Session, Update = _ => Task.CompletedTask, SelectedIndex = 1 };
        Invoke(trends, "OnParametersSet");
        Assert.Equal("#2 no estimate (previous settings)", Invoke(trends, "SelectedReading", 0));
        trends.SelectedIndex = 0;
        Assert.Equal("#1 4.00 (previous settings)", Invoke(trends, "SelectedReading", 0));
    }

    [Fact]
    public void MovieTableSortsAndFiltersBySelection()
    {
        using var f = new Fixture(3);
        f.Session.SetDisposition([1], WarpDisposition.Exclude);
        var state = new WarpMovies.ViewState { SortColumn = "selection" };
        var table = new WarpMovies { Session = f.Session, Update = _ => Task.CompletedTask, State = state };
        Invoke(table, "OnParametersSet");
        var matches = Field<List<WarpMovie>>(table, "_matches");
        // Movie 2's CTF fit (6 Å) is outside the default filter range.
        Assert.Equal(["Accepted", "Excluded", "Filtered"], matches.Select(m => (string)Invoke(table, "Selection", m)!));
        Assert.Equal([0, 1, 2], matches.Select(m => m.Index));

        state.Descending = true;
        Invoke(table, "OnParametersSet");
        Assert.Equal([2, 1, 0], matches.Select(m => m.Index));

        state.Status = "Excluded";
        Invoke(table, "OnParametersSet");
        Assert.Equal([1], matches.Select(m => m.Index));
    }

    private static List<ScatterPoint>[] Points(WarpTrends trends) => Field<List<ScatterPoint>[]>(trends, "_points");

    private static async Task RenderAsync(WarpAstigmatismPlot plot, bool first)
    {
        Invoke(plot, "OnParametersSet");
        await (Task)Invoke(plot, "OnAfterRenderAsync", first)!;
    }

    private static object? Invoke(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static WarpAstigmatismPlot Plot(Fixture f, RecordingModule module)
    {
        var plot = new WarpAstigmatismPlot { Session = f.Session, Update = _ => Task.CompletedTask, Movie = f.Session.Movies[0] };
        typeof(WarpAstigmatismPlot).GetProperty("Js", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(plot, new ImportRuntime(module));
        return plot;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "warp-plots-" + Guid.NewGuid().ToString("N"));
        private readonly LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> _manager = new();
        public WarpSession Session { get; }
        public List<WarpMovie> Movies { get; }

        /// <summary>A session with <paramref name="count"/> movies processed through extraction.</summary>
        public Fixture(int count)
        {
            Directory.CreateDirectory(_root);
            Session = _manager.GetOrCreate(new LiveSessionIdentity(1, 2, 3, _root, Path.Combine(_root, "tasks")));
            Session.Apply(new WarpSettings().In(path: _root));
            var movies = Movies = Field<List<WarpMovie>>(Session, "_movies");
            var keys = WarpTestSettings.StageKeysOf(Session);
            for (int i = 0; i < count; i++)
                movies.Add(new WarpMovie { Index = i, Id = i.ToString(), Name = $"{i}.eer", InputPath = Path.Combine(_root, $"{i}.eer"), Done = WarpStage.All, Completed = new(keys),
                    Ctf = 4 + i, CtfSignal = 10, Motion = 1, Particles = 5 + i, Defocus = 1, Astigmatism = .05 * (i + 1), AstigmatismAngle = 30 * i });
            Session.SetDisposition(Enumerable.Range(0, count), WarpDisposition.Auto);
        }

        public void Dispose()
        {
            _manager.Dispose();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private sealed class ImportRuntime(IJSObjectReference module) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            identifier == "import" ? ValueTask.FromResult((TValue)(object)module) : throw new InvalidOperationException(identifier);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class RecordingModule : IJSObjectReference
    {
        private readonly List<string> _calls = [];
        public int Calls(string identifier) => _calls.Count(c => c == identifier);
        /// <summary>The plot scale the browser last received.</summary>
        public double? Radius { get; private set; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            _calls.Add(identifier);
            if (identifier == "setData") Radius = (double)args![2]!;
            if (identifier == "setView") Radius = (double)args![1]!;
            return ValueTask.FromResult(default(TValue)!);
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
