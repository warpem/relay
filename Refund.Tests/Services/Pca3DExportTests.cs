using System.Globalization;
using System.Text.Json;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Tests.Jobs;
using Refund.Utils;
using static Refund.Tests.JobExecution.WarpFacade;

namespace Refund.Tests.Services;

/// <summary>Exporting a selection from the pca3d explorer through Relay's job facade.</summary>
[Collection("JobRegistry")]
public sealed class Pca3DExportTests
{
    /// <summary>Relay's facade in a temporary folder with one finished pca3d job, in a folder of its view.</summary>
    private sealed class Facade : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pca3d-export-" + Guid.NewGuid().ToString("N"));
        public DataManager Manager { get; private set; } = null!;
        public ReadOnlyUser User { get; private set; } = null!;
        public ReadOnlyView View { get; private set; } = null!;
        public ReadOnlyFolder Folder { get; private set; } = null!;
        public ReadOnlyBeamPca3D Beam { get; private set; } = null!;
        public const long Stamp = 638000000000000000;

        /// <param name="closure">A closure fixture to put in the job's folder instead of the round-2 copy-format one; its
        /// results are recorded as Relay recorded them before round 3 (no format), so they are read again.</param>
        public static async Task<Facade> Create(string? closure = null)
        {
            JobRegistry.EnsurePopulated();
            var f = new Facade();
            Directory.CreateDirectory(f.Root);
            f.Manager = new(new RelayConfiguration
            {
                UsersPath = Path.Combine(f.Root, "users.json"), ProjectsPath = Path.Combine(f.Root, "projects.json"),
                QueuesPath = Path.Combine(f.Root, "queues.json")
            });
            f.User = await f.Manager.CreateUser(new User { Name = "Owner" });
            var project = await f.Manager.CreateProject(f.User);
            var space = await f.Manager.CreateSpace(f.User, project, new Space { RootDirectory = Path.Combine(f.Root, "space") });
            f.View = await f.Manager.CreateView(f.User, space);
            var beam = (ReadOnlyBeamPca3D)await f.Manager.CreateJob(f.User, f.View, new BeamPca3D().TypeGuid);
            f.Folder = await f.Manager.CreateFolder(f.User, f.View, "Heterogeneity");
            await f.Manager.MoveJobToFolder(f.User, f.View, beam, f.Folder);
            Pca3DTestData.CopyDirectory(closure == null ? Pca3DTestData.Path("select", "sym") : Pca3DTestData.Path("closure", closure),
                beam.BeamDirectory);
            await f.Manager.UpdateJob(f.User, beam, job =>
            {
                var pca = (BeamPca3D)job;
                pca.Components = closure == null ? 3 : 2;
                pca.WorkingGridBox = 8;
                pca.WorkingPixelSize = 4;
                pca.ResultStamp = Stamp;
                pca.HasRunToCompletion = true;
                pca.Status = JobStatus.Finished;
            });
            f.Beam = beam;
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Manager.WarpSessions.Dispose();
            }
            finally
            {
                Field<DataRepository>(Manager, "_dataRepository").Dispose();
                Field<UserRepository>(Manager, "_userRepository").Dispose();
                Directory.Delete(Root, true);
            }
        }
    }

    private static JsonElement Case(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Pca3DTestData.Path("select", "expected.json")));
        return document.RootElement.GetProperty("sets").GetProperty("sym").GetProperty("cases").GetProperty(name).Clone();
    }

    private static Pca3DExportRequest Request(string name = "three", string alias = "") => new()
    {
        ResultStamp = Facade.Stamp.ToString(CultureInfo.InvariantCulture),
        Alias = alias,
        Selection = Pca3DSelection.FromJson(Case(name).GetProperty("selection").GetRawText()),
        Counts = JsonSerializer.Deserialize<Pca3DShownCounts>(Case(name).GetProperty("counts").GetRawText()),
    };

    [Fact]
    public async Task AnExportIsCreatedConnectedInTheResultsFolderAndQueued()
    {
        await using var f = await Facade.Create();
        var events = new List<string>();
        var subscriptions = new List<GroupEventSubscription>
        {
            f.Manager.JobCreated.Add(GroupName.Job(f.Beam.Space.Project.Id, f.Beam.Space.Id, null), e => { lock (events) events.Add("job " + e.Object.Id); return Task.CompletedTask; }),
            f.Manager.EdgeCreated.Add(GroupName.Edge(f.Beam.Space.Project.Id, f.Beam.Space.Id, null), e => { lock (events) events.Add("edge"); return Task.CompletedTask; }),
        };
        int spaceChanges = 0;
        subscriptions.Add(f.Manager.SpaceUpdated.Add(GroupName.Space(f.Beam.Space.Project.Id, f.Beam.Space.Id), _ => { Interlocked.Increment(ref spaceChanges); return Task.CompletedTask; }));

        var request = Request();
        var created = Assert.IsType<ReadOnlyPca3DSelect>(await f.Manager.ExportPca3DSelection(f.User, f.Beam, request, f.View));
        // Subscribers are notified on queues of their own.
        for (var deadline = DateTime.UtcNow.AddSeconds(5); (events.Count < 2 || spaceChanges < 1) && DateTime.UtcNow < deadline;)
            await Task.Delay(10);
        await Task.Delay(100);
        subscriptions.UnsubscribeAndClear();

        Assert.Equal("Lasso + Swapped rectangle + Not a slab", created.Alias);
        Assert.Equal(request.Selection, created.Selection);
        Assert.Equal(request.Counts, created.ShownCounts);
        Assert.Equal(3, created.ComponentCount);
        Assert.Equal(Facade.Stamp, created.SourceResultStamp);
        Assert.Equal(Pca3DFileFingerprint.Of(f.Beam.EmbeddingPath), created.EmbeddingFingerprint);
        Assert.Equal(Pca3DFileFingerprint.Of(f.Beam.ParticlesPath), created.ParticlesFingerprint);
        Assert.Equal(f.Beam.Id, Assert.Single(created.GetParents()).Id);
        var edge = Assert.Single(f.Beam.PortsOut[BeamPca3D.PortOutModel].Edges);
        Assert.Equal(created.Id, edge.Target.Job.Id);
        Assert.Equal(Pca3DSelect.PortInModel, edge.Target.Name);
        Assert.Equal(f.Folder.Id, f.View.FindFolderContainingJob(created.Id)?.Id);
        // Queued on the local queue, where it may already be running.
        Assert.NotEqual(JobStatus.Building, created.Status);
        // Job and edge in one space change; queueing is a command of its own.
        Assert.Equal(new[] { "edge", "job " + created.Id }, events.Order());
        Assert.Equal(1, spaceChanges);

        var exports = Pca3DExportSummary.ListFor(f.Beam);
        var summary = Assert.Single(exports);
        Assert.Equal(created.Id, summary.JobId);
        Assert.Equal(created.AliasOrId, summary.Name);
        Assert.True(Enum.TryParse<JobStatus>(summary.Status, out var status) && status != JobStatus.Building, summary.Status);
        Assert.Equal(request.ResultStamp, summary.SourceResultStamp);
        Assert.Equal(request.Selection, summary.Selection);
        Assert.Equal(request.Counts, summary.ShownCounts);
        Assert.Null(summary.SelectedCount);

        // A named export keeps its name; exports are listed by id.
        var second = await f.Manager.ExportPca3DSelection(f.User, f.Beam, Request("one", "  Right lobe  "), f.View);
        Assert.Equal("Right lobe", second.Alias);
        Assert.Equal(new[] { created.Id, second.Id }, Pca3DExportSummary.ListFor(f.Beam).Select(e => e.JobId));

        // Only jobs still connected to the Model output are exports. The facade's pca3d job has no inputs, so its model
        // is unknown and the queued exports fail; their edges can go once they have.
        for (var deadline = DateTime.UtcNow.AddSeconds(20);
             new[] { created, second }.Any(job => job.Status is not (JobStatus.Failed or JobStatus.Finished)) && DateTime.UtcNow < deadline;)
            await Task.Delay(20);
        Assert.Equal(JobStatus.Failed, created.Status);
        await f.Manager.DeleteEdge(f.Beam.PortsOut[BeamPca3D.PortOutModel].Edges.First(e => e.Target.Job.Id == created.Id));
        Assert.Equal(new[] { second.Id }, Pca3DExportSummary.ListFor(f.Beam).Select(e => e.JobId));
    }

    [Fact]
    public async Task UnfinishedOrChangedResultsAreRefused()
    {
        await using var f = await Facade.Create();
        var stale = Request() with { ResultStamp = "1" };
        Assert.Equal("The results changed since the explorer loaded them. Reopen the job to explore the new results.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportPca3DSelection(f.User, f.Beam, stale, f.View))).Message);

        await f.Manager.UpdateJob(f.User, f.Beam, job => job.Status = JobStatus.Building);
        Assert.Equal("Export needs the finished results.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportPca3DSelection(f.User, f.Beam, Request(), f.View))).Message);

        await f.Manager.UpdateJob(f.User, f.Beam, job => job.Status = JobStatus.Finished);
        File.Delete(f.Beam.EmbeddingPath);
        Assert.Contains("were removed", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Manager.ExportPca3DSelection(f.User, f.Beam, Request(), f.View))).Message);
        Assert.Single(f.Beam.Space.Jobs);
    }

    public static TheoryData<string, string> InvalidRequests() => new()
    {
        { "no gates", "Draw at least one selection" },
        { "too many gates", "at most 32 selections" },
        { "duplicate ids", "an id of its own" },
        { "long name", "1 to 64 characters" },
        { "blank name", "1 to 64 characters" },
        { "bad colour", "no valid colour" },
        { "long lasso", "a lasso has at most 128" },
        { "many vertices", "at most 1024" },
        { "axis out of range", "The selection is not valid" },
        { "inverted filter", "The selection is not valid" },
        { "empty gate", "Selection 'Swapped rectangle' holds no particles of its own" },
        { "counts do not add up", "do not add up" },
        { "missing counts", "does not say what the explorer counted" },
        { "half counts missing", "incomplete" },
        { "long alias", "longer than 80 characters" },
        // A forged request: refused with a message, never an OverflowException or a costly export.
        { "overflowing counts", "do not add up" },
        { "count above the particles", "do not add up" },
        { "many halves", "name half 1, half 2 or both, each once" },
        { "repeated half", "name half 1, half 2 or both, each once" },
        { "no half", "name half 1, half 2 or both, each once" },
        { "no filters", "holds no filters" },
        { "no combine", "combine its selections by union" },
        { "long id", "Selection ids are 1 to 32" },
        { "odd id", "Selection ids are 1 to 32" },
        { "line break in a name", "control characters" },
        { "tab in the alias", "control characters" },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task InvalidRequestsAreRefusedBeforeAnythingIsCreated(string kind, string message)
    {
        await using var f = await Facade.Create();
        var request = Request();
        var gates = request.Selection!.Gates;
        var counts = request.Counts!;
        Pca3DGate Polygon(int vertices, int index) => gates[0] with
        {
            Id = "p" + index,
            Points = Enumerable.Range(0, vertices).Select(v => new Pca3DPoint(Math.Cos(v * 0.1), Math.Sin(v * 0.1))).ToArray()
        };
        request = kind switch
        {
            "no gates" => request with { Selection = request.Selection with { Gates = [] } },
            "too many gates" => request with { Selection = request.Selection with { Gates = Enumerable.Range(0, 33).Select(i => gates[1] with { Id = "g" + i }).ToArray() } },
            "duplicate ids" => request with { Selection = request.Selection with { Gates = [gates[0], gates[1] with { Id = gates[0].Id }, gates[2]] } },
            "long name" => request with { Selection = request.Selection with { Gates = [gates[0] with { Name = new string('x', 65) }, gates[1], gates[2]] } },
            "blank name" => request with { Selection = request.Selection with { Gates = [gates[0] with { Name = "   " }, gates[1], gates[2]] } },
            "bad colour" => request with { Selection = request.Selection with { Gates = [gates[0] with { Color = "orange" }, gates[1], gates[2]] } },
            "long lasso" => request with { Selection = request.Selection with { Gates = [Polygon(129, 0), gates[1], gates[2]] } },
            "many vertices" => request with { Selection = request.Selection with { Gates = Enumerable.Range(0, 9).Select(i => Polygon(120, i)).ToArray() } },
            "axis out of range" => request with { Selection = request.Selection with { Gates = [gates[0] with { AxisY = 3 }, gates[1], gates[2]] } },
            "inverted filter" => request with { Selection = request.Selection with { Filters = request.Selection.Filters with { ValidOnly = false } } },
            "empty gate" => request with
            {
                Counts = counts with
                {
                    PerGate = [counts.PerGate[0] + counts.PerGate[1], 0, counts.PerGate[2]],
                    PerGateByHalf = [[counts.PerGateByHalf[0][0] + counts.PerGateByHalf[1][0], 0], [0, 0], counts.PerGateByHalf[2]]
                }
            },
            "counts do not add up" => request with { Counts = counts with { Eligible = counts.Eligible + 1 } },
            "missing counts" => request with { Counts = null },
            "half counts missing" => request with { Counts = counts with { UnionByHalf = [counts.Union] } },
            "long alias" => request with { Alias = new string('a', 81) },
            "overflowing counts" => request with { Counts = counts with { PerGate = [long.MaxValue, 1, 1] } },
            "count above the particles" => request with { Counts = counts with { Complement = counts.Rows + 1 } },
            "many halves" => request with { Selection = request.Selection with { Filters = request.Selection.Filters with { Halves = [.. Enumerable.Repeat(0, 20000), 1] } } },
            "repeated half" => request with { Selection = request.Selection with { Filters = request.Selection.Filters with { Halves = [0, 0] } } },
            "no half" => request with { Selection = request.Selection with { Filters = request.Selection.Filters with { Halves = [] } } },
            "no filters" => request with { Selection = request.Selection with { Filters = null! } },
            "no combine" => request with { Selection = request.Selection with { Combine = null! } },
            "long id" => request with { Selection = request.Selection with { Gates = [gates[0] with { Id = new string('g', 33) }, gates[1], gates[2]] } },
            "odd id" => request with { Selection = request.Selection with { Gates = [gates[0] with { Id = "g 1" }, gates[1], gates[2]] } },
            "line break in a name" => request with { Selection = request.Selection with { Gates = [gates[0] with { Name = "Right\nlobe" }, gates[1], gates[2]] } },
            "tab in the alias" => request with { Alias = "Right\tlobe" },
            _ => throw new ArgumentException(kind),
        };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Manager.ExportPca3DSelection(f.User, f.Beam, request, f.View));
        Assert.Contains(message, failure.Message);
        Assert.Single(f.Beam.Space.Jobs);
        Assert.Empty(f.Beam.Space.Edges);
    }

    [Fact]
    public void ALongDefaultAliasIsShortened()
    {
        var request = Request();
        var gates = request.Selection!.Gates.Select((g, i) => g with { Name = new string((char)('a' + i), 40) }).ToArray();
        string alias = Pca3DSelect.ValidateRequest(request with { Selection = request.Selection with { Gates = gates } }, 3);
        Assert.Equal(80, alias.Length);
        Assert.EndsWith("…", alias);
        Assert.StartsWith(new string('a', 40) + " + ", alias);
    }

    private const string ExplorerRequest = """
        {"resultStamp": "639003456789012345", "alias": "Right lobe + Top lobe",
         "selection": {"gates": [{"id": "g1a2b3c4d", "name": "Right lobe", "color": "#eb6834", "shape": "rect", "axisX": 0,
                       "axisY": 1, "rect": {"x0": 0.5, "x1": 1.8, "y0": -0.6, "y1": 0.6}, "invert": false}],
                       "combine": "union", "filters": {"validOnly": true, "amplitudeMin": 0.8}},
         "counts": {"rows": 4000, "eligible": 3865, "union": 734, "complement": 3131, "perGate": [734],
                    "unionByHalf": [363, 371], "complementByHalf": [1573, 1558], "perGateByHalf": [[363, 371]]}}
        """;

    [Fact]
    public void TheExplorersRequestReadsWithBothHubOptions()
    {
        // Blazor's interop options: camelCase, case-insensitive; and the web defaults.
        var interop = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, MaxDepth = 32 };
        foreach (var options in new[] { interop, new JsonSerializerOptions(JsonSerializerDefaults.Web) })
        {
            var request = JsonSerializer.Deserialize<Pca3DExportRequest>(ExplorerRequest, options)!;
            Assert.Equal("639003456789012345", request.ResultStamp);
            Assert.Equal("Right lobe + Top lobe", request.Alias);
            var gate = Assert.Single(request.Selection!.Gates);
            Assert.Equal(Pca3DGateShape.Rect, gate.Shape);
            Assert.Equal(1.8, gate.Rect!.X1);
            Assert.Equal(0.8, request.Selection.Filters.AmplitudeMin);
            Assert.Equal(3131, request.Counts!.Complement);
            Assert.Equal(new long[] { 363, 371 }, request.Counts.PerGateByHalf[0]);
            Assert.Equal("Right lobe + Top lobe", Pca3DSelect.ValidateRequest(request, 2));
        }
        string reply = JsonSerializer.Serialize(new Pca3DExportReply { Ok = true, JobId = 12, JobName = "J12: Right lobe" }, interop);
        Assert.Equal("""{"ok":true,"jobId":12,"jobName":"J12: Right lobe","error":null}""", reply);
    }

    [Fact]
    public void ExplorerDataCarriesTheStampIdsAndLimits()
    {
        JobRegistry.EnsurePopulated();
        var project = new Project { Id = 3 };
        var space = new Space { Id = 4, Project = project, RootDirectory = Path.GetTempPath() };
        var beam = new BeamPca3D { Id = 9, Space = space, Components = 2, ResultStamp = 638123456789012345, HasRunToCompletion = true, Status = JobStatus.Finished };
        var data = Pca3DExplorerData.For((ReadOnlyBeamPca3D)beam.AsReadOnly(), path => "/api/file/" + Path.GetFileName(path))!;
        Assert.Equal(3, data.ProjectId);
        Assert.Equal(4, data.SpaceId);
        Assert.Equal("638123456789012345", data.ResultStamp);
        Assert.True(data.CanExport);
        var json = JsonSerializer.SerializeToElement(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal("638123456789012345", json.GetProperty("resultStamp").GetString());
        Assert.Equal(3, json.GetProperty("projectId").GetInt32());
        var limits = json.GetProperty("limits");
        Assert.Equal(32, limits.GetProperty("maxGates").GetInt32());
        Assert.Equal(128, limits.GetProperty("maxPolygonVertices").GetInt32());
        Assert.Equal(1024, limits.GetProperty("maxTotalVertices").GetInt32());
        Assert.Equal(64, limits.GetProperty("maxNameLength").GetInt32());
        Assert.Equal(80, limits.GetProperty("maxAliasLength").GetInt32());
        Assert.Equal(49152, limits.GetProperty("maxRequestBytes").GetInt32());
    }

    [Fact]
    public void CountDifferencesAreDescribed()
    {
        var counts = Request().Counts!;
        Assert.Null(counts.FirstDifference(counts with { PerGate = counts.PerGate.ToArray() }));
        Assert.Equal("selection 2: Relay counted 6, the explorer showed 7",
            counts.FirstDifference(counts with { PerGate = [counts.PerGate[0], 7, counts.PerGate[2]] }));
        Assert.Equal("complement in half 1: Relay counted 1, the explorer showed 0",
            counts.FirstDifference(counts with { ComplementByHalf = [0, 0] }));
        Assert.Equal("selection 3 in half 2: Relay counted 0, the explorer showed 1",
            counts.FirstDifference(counts with { PerGateByHalf = [counts.PerGateByHalf[0], counts.PerGateByHalf[1], [2, 1]] }));
        Assert.Equal("selections: Relay counted 3, the explorer showed 2",
            counts.FirstDifference(counts with { PerGate = counts.PerGate.Take(2).ToArray() }));
        Assert.Equal("eligible particles: Relay counted 14, the explorer showed 1,400",
            counts.FirstDifference(counts with { Eligible = 1400 }));
    }

    // ---- Round 3: closure results ----

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The explorer's request for the golden d4 export selection in a pose mode.</summary>
    private static Pca3DExportRequest ClosureRequest(string poses = "repose")
    {
        var fixture = Pca3DClosureTestData.Fixture("d4");
        var kase = fixture.GetProperty("cases").GetProperty("export");
        return new Pca3DExportRequest
        {
            ResultStamp = Facade.Stamp.ToString(CultureInfo.InvariantCulture),
            Poses = poses,
            Sites = 8,
            Characters = Pca3DClosureTestData.Ints(fixture.GetProperty("characters")),
            Selection = Pca3DClosureTestData.Selection(kase.GetProperty("selection"), requestIds: true),
            Counts = JsonSerializer.Deserialize<Pca3DShownCounts>(kase.GetProperty("modes").GetProperty(poses).GetProperty("counts").GetRawText()),
        };
    }

    private static Pca3DLatentLayout D4Layout => Pca3DClosureTestData.Layout(Pca3DClosureTestData.Fixture("d4"));

    [Fact]
    public void TheClosureRequestReadsWithBothHubOptions()
    {
        const string json = """
            {"resultStamp": "639003456789012345", "alias": "Site 1 PC1 up", "poses": "repose", "sites": 2,
             "characters": [1, 1, 1, 1, 1, 1],
             "selection": {"gates": [{"id": "g1a2b3c4d", "name": "Site 1 PC1 up", "color": "#eb6834", "shape": "rect",
                           "axisX": 0, "axisY": 3, "rect": {"x0": 0.5, "x1": 2.5, "y0": -2.5, "y1": 2.5}, "invert": false}],
                           "combine": "union", "filters": {"validOnly": true, "amplitudeMin": 0.8}},
             "counts": {"rows": 4000, "eligible": 3842, "union": 2000, "unionParticles": 1800, "complement": 2042,
                        "perGate": [2000], "perGateParticles": [1800], "unionByHalf": [1000, 1000],
                        "unionParticlesByHalf": [900, 900], "complementByHalf": [1021, 1021], "perGateByHalf": [[1000, 1000]]}}
            """;
        var interop = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, MaxDepth = 32 };
        foreach (var options in new[] { interop, Web })
        {
            var request = JsonSerializer.Deserialize<Pca3DExportRequest>(json, options)!;
            Assert.Equal("repose", request.Poses);
            Assert.Equal(2, request.Sites);
            Assert.Equal(new[] { 1, 1, 1, 1, 1, 1 }, request.Characters);
            Assert.Equal(1800, request.Counts!.UnionParticles);
            Assert.Equal(new long[] { 1800 }, request.Counts.PerGateParticles);
            Assert.Equal(new long[] { 900, 900 }, request.Counts.UnionParticlesByHalf);
            var layout = Pca3DLatentLayout.FromOperators(Pca3DClosureTestData.Operators("C2"), 3);
            Assert.Equal("Site 1 PC1 up", Pca3DSelect.ValidateRequest(request, layout));
        }
    }

    public static TheoryData<string, string> InvalidClosureRequests() => new()
    {
        { "no poses", "re-posed copies ('repose') or keep the original poses ('original')" },
        { "odd poses", "re-posed copies ('repose')" },
        { "no sites", "symmetry sites, but the results have 8" },
        { "other sites", "The explorer loaded 2 symmetry sites, but the results have 8" },
        { "no characters", "The site-sum signs differ from this job's results; reload the explorer." },
        { "short characters", "The site-sum signs differ" },
        { "other characters", "The site-sum signs differ" },
        { "non-canonical gate", "reads site 2 first; a selection must read site 1 first (or only sum axes)" },
        { "axis beyond the sums", "out of range for 18 axes" },
        { "no particle counts", "incomplete" },
        { "counts of the other mode", "do not add up" },
        { "particles above rows", "do not add up" },
        { "empty gate", "holds no rows of its own" },
        { "slab with an axisY", "is a slab, which has no axisY" },
        { "slab with an axisY beyond the axes", "is a slab, which has no axisY" },
    };

    [Theory]
    [MemberData(nameof(InvalidClosureRequests))]
    public void InvalidClosureRequestsAreRefused(string kind, string message)
    {
        var request = ClosureRequest();
        var counts = request.Counts!;
        var gates = request.Selection!.Gates;
        var characters = request.Characters!.ToArray();
        characters[10] = -characters[10];
        request = kind switch
        {
            "no poses" => request with { Poses = null },
            "odd poses" => request with { Poses = "sideways" },
            "no sites" => request with { Sites = null },
            "other sites" => request with { Sites = 2 },
            "no characters" => request with { Characters = null },
            "short characters" => request with { Characters = request.Characters!.Take(8).ToArray() },
            "other characters" => request with { Characters = characters },
            "non-canonical gate" => request with { Selection = request.Selection with { Gates = [gates[0] with { AxisX = 2, AxisY = 0 }, .. gates.Skip(1)] } },
            "axis beyond the sums" => request with { Selection = request.Selection with { Gates = [.. gates.Take(2), gates[2] with { AxisX = 18 }] } },
            "no particle counts" => request with { Counts = counts with { UnionParticles = null } },
            "counts of the other mode" => request with { Poses = "original" },
            "particles above rows" => request with { Counts = counts with { PerGateParticles = [counts.PerGate[0] + 1, .. counts.PerGateParticles!.Skip(1)] } },
            // Invariance and the canonical check would read it (the invariant ΣPC1 slab with a site Y, say).
            "slab with an axisY" => request with { Selection = request.Selection with { Gates = [gates[0], gates[1] with { AxisY = 8 }, gates[2]] } },
            "slab with an axisY beyond the axes" => request with { Selection = request.Selection with { Gates = [gates[0], gates[1] with { AxisY = 999 }, gates[2]] } },
            "empty gate" => request with
            {
                Counts = counts with
                {
                    Union = counts.Union - counts.PerGate[1], PerGate = [counts.PerGate[0], 0, counts.PerGate[2]],
                    PerGateParticles = [counts.PerGateParticles![0], 0, counts.PerGateParticles[2]],
                    PerGateByHalf = [counts.PerGateByHalf[0], [0, 0], counts.PerGateByHalf[2]],
                    UnionByHalf = [counts.UnionByHalf[0] - counts.PerGateByHalf[1][0], counts.UnionByHalf[1] - counts.PerGateByHalf[1][1]],
                }
            },
            _ => throw new ArgumentException(kind),
        };
        var failure = Assert.Throws<InvalidOperationException>(() => Pca3DSelect.ValidateRequest(request, D4Layout));
        Assert.Contains(message, failure.Message);
    }

    [Fact]
    public void ForgedCountsOnSixtySitesAreRefusedWithoutOverflowing()
    {
        // 32 gates of an icosahedral result, each claiming 2^53 · 60 rows: within the per-row bound, but summing them
        // would overflow a long. Every count is bounded by 2^53 (the browser's exact integers) first.
        const long most = 1L << 53;
        var gates = Enumerable.Range(0, Pca3DExportLimits.MaxGates)
            .Select(g => new Pca3DGate
            {
                Id = "g" + g, Name = "Gate " + (g + 1), Color = "#eb6834", Shape = Pca3DGateShape.Slab, AxisX = 0,
                Slab = new Pca3DSlab { Lo = 0, Hi = 1 },
            })
            .ToArray();
        var selection = new Pca3DSelection { Gates = gates, Filters = new() };
        var counts = new Pca3DShownCounts
        {
            Rows = most, Eligible = most, Union = most * 60, UnionParticles = most, Complement = 0,
            PerGate = Enumerable.Repeat(most * 60, gates.Length).ToArray(), PerGateParticles = Enumerable.Repeat(most, gates.Length).ToArray(),
            UnionByHalf = [0, 0], UnionParticlesByHalf = [0, 0], ComplementByHalf = [0, 0],
            PerGateByHalf = Enumerable.Repeat<IReadOnlyList<long>>(new long[] { 0, 0 }, gates.Length).ToArray(),
        };
        var failure = Assert.Throws<InvalidOperationException>(() => Pca3DSelect.CheckCounts(counts, selection, Pca3DPoses.Repose, 60));
        Assert.Contains("do not add up", failure.Message);
        // At the bound itself the counts are summed and refused because they do not add up, not by an overflow.
        var atBound = counts with { Union = most, PerGate = Enumerable.Repeat(most, gates.Length).ToArray() };
        Assert.Contains("do not add up", Assert.Throws<InvalidOperationException>(() =>
            Pca3DSelect.CheckCounts(atBound, selection, Pca3DPoses.Repose, 60)).Message);
    }

    [Fact]
    public void OneSiteRequestsKeepTheRound2Rules()
    {
        // Without poses, sites or characters, as round-2 explorers sent them; the round-3 explorer sends "original", 1, null.
        var request = Request();
        Assert.Equal("Lasso + Swapped rectangle + Not a slab", Pca3DSelect.ValidateRequest(request, 3));
        Assert.Equal("Lasso + Swapped rectangle + Not a slab",
            Pca3DSelect.ValidateRequest(request with { Poses = "original", Sites = 1, Characters = null }, 3));
        Assert.Equal("Lasso + Swapped rectangle + Not a slab", Pca3DSelect.ValidateRequest(request with { Poses = "repose", Sites = 0 }, 3));
        Assert.Contains("symmetry sites", Assert.Throws<InvalidOperationException>(() => Pca3DSelect.ValidateRequest(request with { Sites = 2 }, 3)).Message);
        Assert.Contains("site-sum signs", Assert.Throws<InvalidOperationException>(() =>
            Pca3DSelect.ValidateRequest(request with { Characters = [1, -1, 1] }, 3)).Message);
        // Particle counts that disagree with the rows of one site are refused.
        var counts = request.Counts!;
        var withParticles = counts with
        {
            UnionParticles = counts.Union, PerGateParticles = counts.PerGate.ToArray(), UnionParticlesByHalf = counts.UnionByHalf.ToArray(),
        };
        Pca3DSelect.ValidateRequest(request with { Counts = withParticles }, 3);
        Assert.Contains("do not add up", Assert.Throws<InvalidOperationException>(() =>
            Pca3DSelect.ValidateRequest(request with { Counts = withParticles with { UnionParticles = counts.Union - 1, Complement = counts.Complement + 1 } }, 3)).Message);
    }

    [Theory]
    [InlineData("repose")]
    [InlineData("original")]
    public async Task AClosureExportFreezesItsLayoutAfterReadingOldResultsAgain(string poses)
    {
        await using var f = await Facade.Create("d4");
        // Collected before Relay read the layout: the export reads summary.json again first.
        Assert.True(f.Beam.NeedsResultsRead);
        var request = ClosureRequest(poses);
        var created = Assert.IsType<ReadOnlyPca3DSelect>(await f.Manager.ExportPca3DSelection(f.User, f.Beam, request, f.View));
        Assert.False(f.Beam.NeedsResultsRead);
        Assert.Equal("closure", f.Beam.ResultFormat);
        Assert.Equal(8, f.Beam.LatentSites);
        Assert.Equal(2, created.ComponentCount);
        Assert.Equal(8, created.Sites);
        Assert.Equal(poses, created.Poses);
        Assert.Equal(request.Characters, created.Characters);
        Assert.Equal(request.Counts, created.ShownCounts);
        Assert.Equal(request.Selection, created.Selection);
        var summary = Assert.Single(Pca3DExportSummary.ListFor(f.Beam));
        Assert.Equal(poses, summary.Poses);
        Assert.Equal(8, summary.Sites);
        string listed = JsonSerializer.Serialize(summary, Web);
        Assert.Contains($"\"poses\":\"{poses}\"", listed);
        Assert.Contains("\"sites\":8", listed);

        // Reading again happens once; a later export of other signs is refused.
        Assert.False(await f.Manager.ReadPca3DResultsAgain(f.User, f.Beam));
        var characters = request.Characters!.ToArray();
        characters[2] = -1;
        characters[10] = 1;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Manager.ExportPca3DSelection(f.User, f.Beam, request with { Characters = characters }, f.View));
        Assert.Contains("site-sum signs differ", failure.Message);
    }

    [Fact]
    public async Task RoundTwoExportsListAsOriginalPosesOnOneSite()
    {
        await using var f = await Facade.Create();
        await f.Manager.ExportPca3DSelection(f.User, f.Beam, Request(), f.View);
        var summary = Assert.Single(Pca3DExportSummary.ListFor(f.Beam));
        Assert.Equal("original", summary.Poses);
        Assert.Equal(1, summary.Sites);
    }
}
