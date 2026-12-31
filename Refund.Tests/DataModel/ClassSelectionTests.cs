using System.Reflection;
using System.Text.Json.Nodes;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Jobs.Refinement.Classes3D.Class3DSelect;
using Refund.Jobs.Refinement.Masks.CreateMask;
using Refund.Jobs.Refinement.Refinement3D.Refine3D;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Refund.Utils;
using Refund.Utils.Star;

namespace Refund.Tests.DataModel;

[Collection("JobRegistry")]
public sealed class ClassSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-classes-" + Guid.NewGuid().ToString("N"));
    private readonly Space _space;
    private int _edgeId;

    public ClassSelectionTests()
    {
        Directory.CreateDirectory(_root);
        JobRegistry.EnsurePopulated();
        _space = new Space { RootDirectory = _root };
    }

    public void Dispose() => Directory.Delete(_root, true);

    private T Make<T>(int id, Action<T> configure = null) where T : Job, new()
    {
        var job = new T { Id = id, Space = _space };
        configure?.Invoke(job);
        return job;
    }

    private Edge Connect(PortOut source, PortIn target, ClassSelection selection = null)
    {
        var edge = new Edge { Id = ++_edgeId, Source = source, Target = target, ClassSelection = selection };
        source.Edges.Add(edge);
        target.Edges.Add(edge);
        return edge;
    }

    private static ClassSelection Counts(params (int Id, int Count)[] counts) =>
        new(counts.ToDictionary(c => c.Id, c => c.Count));

    private static List<string> SelectionErrors(Job job, string port) =>
        job.ValidatePortInputs().GetValueOrDefault(port, []).Where(e => e.EndsWith("Choose one class.") || e.EndsWith("No classes selected.")).ToList();

    [Fact]
    public void SelectionRoundTripsAndForgetsItsOwnDefaults()
    {
        var selection = new ClassSelection(new Dictionary<int, int> { [1] = 0, [2] = 1, [3] = 2 });
        Assert.Equal(new Dictionary<int, int> { [1] = 0, [3] = 2 }, selection.Counts);
        Assert.Equal(selection, ClassSelection.FromJson(JsonNode.Parse(selection.ToJson().ToJsonString())));
        Assert.Equal([2, 3, 3, 4, 7], selection.Expand([1, 2, 3, 4, 7]));
        // A single choice stays single when the source gains classes.
        Assert.Equal([5], ClassSelection.Single(5).Expand(Enumerable.Range(1, 9)));
        Assert.Null(ClassSelection.FromJson(null));
        Assert.Throws<ArgumentOutOfRangeException>(() => Counts((0, 1)));
    }

    [Fact]
    public void MapInputsRepeatAndDropClassesByIdAndDropTheSourceModel()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 4);
        var supervised = Make<Class3DSupervised>(2);
        Connect(classification.PortsOut[Class3D.PortOutMaps], supervised.PortsIn[Class3D.PortInMaps], Counts((1, 0), (3, 2)));

        var maps = supervised.PortsIn[Class3D.PortInMaps].GetSingleResource<MapList>();
        Assert.Equal([2, 3, 3, 4], maps.Maps.Select(m => m.ClassId));
        Assert.Equal(classification.VisMap3d(classification.VisAvailableIteration, 3), maps.Maps[1].AverageVolumePath);
        Assert.Null(maps.Model);
        Assert.Equal(4, supervised.NClasses);

        // Without a selection, or with one that includes every class once, the source passes through unchanged.
        var other = Make<Class3DSupervised>(3);
        var edge = Connect(classification.PortsOut[Class3D.PortOutMaps], other.PortsIn[Class3D.PortInMaps], Counts((2, 1)));
        Assert.NotNull(edge.GetResource() is MapList list ? list.Model : null);
    }

    [Fact]
    public void ClassListsFollowReconfigurationThreeJobsUpstream()
    {
        // Class3D → supervised → supervised → single-reference refinement.
        var classification = Make<Class3D>(1, j => j.NClasses = 4);
        var first = Make<Class3DSupervised>(2);
        var second = Make<Class3DSupervised>(3);
        var refinement = Make<Refine3D>(4);
        Connect(classification.PortsOut[Class3D.PortOutMaps], first.PortsIn[Class3D.PortInMaps], Counts((1, 0), (3, 2)));
        Connect(first.PortsOut[Class3D.PortOutMaps], second.PortsIn[Class3D.PortInMaps], Counts((1, 0)));
        var reference = Connect(second.PortsOut[Class3D.PortOutMaps], refinement.PortsIn[Refine3D.PortInReference]);

        Assert.Equal(3, second.NClasses);
        Assert.Single(SelectionErrors(refinement, Refine3D.PortInReference));

        reference.ClassSelection = ClassSelection.Single(3);
        Assert.Empty(SelectionErrors(refinement, Refine3D.PortInReference));
        Assert.Equal([3], refinement.PortsIn[Refine3D.PortInReference].GetSingleResource<MapList>().Maps.Select(m => m.ClassId));

        // Two classes upstream: the first supervised job gets class 2 once, the second gets nothing.
        classification.NClasses = 2;
        Assert.Equal(1, first.NClasses);
        Assert.Equal(0, second.NClasses);
        Assert.Single(SelectionErrors(second, Class3D.PortInMaps));
        Assert.Empty(refinement.PortsIn[Refine3D.PortInReference].GetSingleResource<MapList>().Maps);

        // More classes than before: classes nobody listed arrive once, the single choice stays single.
        classification.NClasses = 6;
        Assert.Equal([2, 3, 3, 4, 5, 6], first.PortsIn[Class3D.PortInMaps].Edges[0].SelectedClassIds());
        Assert.Equal(5, second.NClasses);
        Assert.Empty(SelectionErrors(refinement, Refine3D.PortInReference));
    }

    [Fact]
    public void SingleClassInputsRejectSeveralClassesButAcceptOneClassSources()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 3);
        var mask = Make<CreateMask>(2);
        var edge = Connect(classification.PortsOut[Class3D.PortOutMaps], mask.PortsIn[CreateMask.PortInMap]);
        Assert.Single(SelectionErrors(mask, CreateMask.PortInMap));
        edge.ClassSelection = Counts((1, 0), (2, 0), (3, 0));
        Assert.Single(SelectionErrors(mask, CreateMask.PortInMap));
        edge.ClassSelection = Counts((1, 0), (3, 0));
        Assert.Empty(SelectionErrors(mask, CreateMask.PortInMap));

        classification.NClasses = 1;
        edge.ClassSelection = null;
        Assert.Empty(SelectionErrors(mask, CreateMask.PortInMap));

        // Unsupervised classification takes one reference; the supervised variant takes any number.
        Assert.True(Make<Class3D>(3).PortsIn[Class3D.PortInMaps].AcceptsSingleClass());
        Assert.False(Make<Class3DSupervised>(4).PortsIn[Class3D.PortInMaps].AcceptsSingleClass());
    }

    [Fact]
    public void BlueprintsListClassesWithoutStorageAndWiredPreviewsFollowFactorySelections()
    {
        var definition = new FactoryDefinition();
        var classification = Job.CreateBlueprint(typeof(Class3D), new Class3D { NClasses = 5 });
        classification.Id = 1;
        var supervised = Job.CreateBlueprint(typeof(Class3DSupervised));
        supervised.Id = 2;
        var refinement = Job.CreateBlueprint(typeof(Refine3D));
        refinement.Id = 3;
        definition.SubJobs.AddRange([classification, supervised, refinement]);
        definition.InternalEdges.Add(new FactoryEdge($"1.{Class3D.PortOutMaps}", $"2.{Class3D.PortInMaps}", Counts((2, 3))));
        definition.InternalEdges.Add(new FactoryEdge($"2.{Class3D.PortOutMaps}", $"3.{Refine3D.PortInReference}", ClassSelection.Single(8)));

        Assert.Equal([1, 2, 3, 4, 5], classification.PortsOut[Class3D.PortOutMaps].GetClassIds());
        Assert.Empty(classification.PortsOut[Class3D.PortOutMaps].GetClassPreviewPaths());

        var wired = definition.CreateWiredPreview(_ => null);
        Assert.Equal(7, wired[2].PortsOut[Class3D.PortOutMaps].GetClassIds().Count);
        var reference = wired[3].PortsIn[Refine3D.PortInReference];
        Assert.Equal("Choose one class.", reference.ClassSelectionError(reference.Edges.Single().Source, ClassSelection.Single(8)));
        Assert.Null(reference.ClassSelectionError(reference.Edges.Single().Source, ClassSelection.Single(7)));

        // The blueprints themselves stay unconnected.
        Assert.All(definition.SubJobs, job => Assert.All(job.PortsIn.Values, port => Assert.Empty(port.Edges)));
        Assert.Equal(0, ((Class3DSupervised)supervised).NClasses);
    }

    [Fact]
    public void EdgeAndFactoryEdgeSerializationKeepsSelections()
    {
        var classification = Make<Class3D>(1);
        var supervised = Make<Class3DSupervised>(2);
        var edge = Connect(classification.PortsOut[Class3D.PortOutMaps], supervised.PortsIn[Class3D.PortInMaps], Counts((2, 0), (4, 3)));
        JsonNode node = new JsonObject();
        edge.WriteToJson(node);
        Assert.Equal(edge.ClassSelection, Edge.CreateFromJson(node, [classification, supervised]).ClassSelection);

        node.AsObject().Remove("ClassSelection");
        Assert.Null(Edge.CreateFromJson(node, [classification, supervised]).ClassSelection);

        var internalEdge = new FactoryEdge("1.Maps", "2.Maps", Counts((1, 0)));
        Assert.Equal(internalEdge.ClassSelection, FactoryEdge.FromJson(internalEdge.ToJson()).ClassSelection);
        var externalEdge = new FactoryExternalEdge(2, "Maps", 7, "Maps", ClassSelection.Single(3));
        Assert.Equal(externalEdge.ClassSelection, FactoryExternalEdge.FromJson(externalEdge.ToJson()).ClassSelection);
        Assert.Null(FactoryEdge.FromJson(JsonNode.Parse("""{"Source":"1.Maps","Target":"2.Maps"}""")).ClassSelection);
    }

    [Fact]
    public void FinalClassMapsDeclarePreviewsAndPreviewsAppearOnceRendered()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 2);
        var final = (MapList)classification.PortsOut[Class3D.PortOutMaps].GetResource();
        Assert.Equal(classification.ClassPreviewPath(2), final.Maps[1].VisualizationPaths[Map.VisTypes.Projections]);
        var intermediate = (MapList)classification.PortsOut[Class3D.PortOutMaps].GetResource(3);
        Assert.DoesNotContain(Map.VisTypes.Projections, intermediate.Maps[0].VisualizationPaths.Keys);

        var particles = classification.PortsOut[Class3D.PortOutParticles];
        Assert.Empty(particles.GetClassPreviewPaths());
        Directory.CreateDirectory(Path.GetDirectoryName(classification.ClassPreviewPath(2))!);
        File.WriteAllBytes(classification.ClassPreviewPath(2), [1]);
        Assert.Equal(new Dictionary<int, string> { [2] = classification.ClassPreviewPath(2) }, particles.GetClassPreviewPaths());
        Assert.Equal([1, 2], particles.GetClassIds());

        var many = Make<Class3D>(3, j => j.NClasses = 3);
        var select = Make<Class3DSelect>(4, j => j.SelectedClasses = [1, 3]);
        Connect(many.PortsOut[Class3D.PortOutMaps], select.PortsIn["Maps"]);
        var selected = (MapList)select.PortsOut.Values.Single(p => p.ResourceType == typeof(MapList)).GetResource();
        Assert.Equal([select.ClassPreviewPath(1), select.ClassPreviewPath(3)],
            selected.Maps.Select(m => m.VisualizationPaths[Map.VisTypes.Projections]));
    }

    private string WriteParticles(string name, params int[] classes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "data_optics\nloop_\n_rlnOpticsGroup\n_rlnOpticsGroupName\n_rlnImagePixelSize\n1 opticsGroup1 1.5\n" +
            "data_particles\nloop_\n_rlnImageName\n_rlnOpticsGroup\n_rlnClassNumber\n" +
            string.Concat(classes.Select((c, i) => $"{i + 1}@{name}.mrcs 1 {c}\n")));
        return path;
    }

    private static List<Dictionary<string, string>> Rows(string path, string table)
    {
        var file = new StreamingStar(path, default);
        var block = file.Blocks.Single(b => b.Name == table);
        var rows = new List<Dictionary<string, string>>();
        file.ReadRows(block, row => rows.Add(block.Columns.Select((c, i) => (c, Value: StreamingStar.Value(row[i])))
            .ToDictionary(p => p.c, p => p.Value)), default);
        return rows;
    }

    private PortOut ClassedParticles(Job producer, ParticleSet particles) =>
        new(producer, typeof(ParticleSet), "Particles", "Particles", _ => particles)
        {
            ClassMaps = producer.PortsOut[Class3D.PortOutMaps]
        };

    [Fact]
    public void ParticleInputsAreFilteredAtStagingAndThenMerged()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 3);
        var source = ClassedParticles(classification, new ParticleSet
        {
            HasData = true, HasClasses = true, ItemCount = 6, ParticlesSingleStarPath = WriteParticles("a.star", 1, 2, 3, 2, 1, 3)
        });
        var unclassed = new PortOut(classification, typeof(ParticleSet), "Other", "Other", _ => new ParticleSet
        {
            HasData = true, ParticlesSingleStarPath = WriteParticles("b.star", 2, 2)
        });
        var target = Make<Class3D>(5);
        var port = target.PortsIn[Class3D.PortInParticles];
        var filtered = Connect(source, port, Counts((2, 0)));
        // A selection on a source without selectable classes changes nothing.
        var passed = Connect(unclassed, port, Counts((2, 0)));

        Assert.True(filtered.FiltersParticles);
        Assert.False(passed.FiltersParticles);
        var description = (ParticleSet)filtered.GetResource();
        Assert.Equal(Path.Combine(filtered.SelectedInputDirectory, "particles.star"), description.ParticlesSingleStarPath);
        Assert.Null(description.ItemCount);

        ClassSelectionInputs.Stage(target, default);
        Assert.Equal(["1", "3", "1", "3"], Rows(description.ParticlesSingleStarPath, "particles").Select(r => r["rlnClassNumber"]));
        Assert.Single(Rows(description.ParticlesSingleStarPath, "optics"));

        ParticleInputs.Stage(target, default);
        var merged = ParticleInputs.Describe(port);
        Assert.Equal(["1", "3", "1", "3", "2", "2"], Rows(merged.ParticlesSingleStarPath, "particles").Select(r => r["rlnClassNumber"]));
    }

    [Fact]
    public void TiltSeriesSelectionsPointTheOptimisationSetAtTheFilteredParticles()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 2);
        string optimisation = Path.Combine(_root, "optimisation.star");
        File.WriteAllText(optimisation, "data_\n_rlnTomoParticlesFile a.star\n_rlnTomoTomogramsFile tomograms.star\n");
        var source = ClassedParticles(classification, new ParticleSet
        {
            HasData = true, HasClasses = true, DataDimensionality = ParticleType.Tiltseries,
            ParticlesSingleStarPath = WriteParticles("a.star", 1, 2), OptimisationSetStarPath = optimisation,
            TomogramsStarPath = Path.Combine(_root, "tomograms.star")
        });
        var target = Make<Refine3D>(5);
        var edge = Connect(source, target.PortsIn[Refine3D.PortInParticles], Counts((1, 0)));

        ClassSelectionInputs.Stage(target, default);
        var staged = target.PortsIn[Refine3D.PortInParticles].GetSingleResource<ParticleSet>();
        Assert.Equal(Path.Combine(edge.SelectedInputDirectory, "optimisation_set.star"), staged.OptimisationSetStarPath);
        Assert.Equal(Path.Combine(_root, "tomograms.star"), staged.TomogramsStarPath);
        var set = new StreamingStar(staged.OptimisationSetStarPath, default).Blocks.Single();
        Assert.Equal(Path.GetRelativePath(_root, staged.ParticlesSingleStarPath),
            StreamingStar.Value(set.Scalars[set.Columns.IndexOf("rlnTomoParticlesFile")]));
        Assert.Equal("tomograms.star", StreamingStar.Value(set.Scalars[set.Columns.IndexOf("rlnTomoTomogramsFile")]));
        Assert.Equal(["2"], Rows(staged.ParticlesSingleStarPath, "particles").Select(r => r["rlnClassNumber"]));
    }

    [Fact]
    public void StagingRejectsSelectionsThatUpstreamChangesInvalidated()
    {
        var classification = Make<Class3D>(1, j => j.NClasses = 3);
        var target = Make<CreateMask>(2);
        Connect(classification.PortsOut[Class3D.PortOutMaps], target.PortsIn[CreateMask.PortInMap], ClassSelection.Single(3));
        ClassSelectionInputs.Stage(target, default);
        classification.NClasses = 2;
        var error = Assert.Throws<InvalidDataException>(() => ClassSelectionInputs.Stage(target, default));
        Assert.Contains("Choose one class.", error.Message);
    }

    [Fact]
    public async Task SelectionsAreEditedOnlyInBuildingAndCarriedIntoFactoryInstances()
    {
        string directory = Path.Combine(_root, "manager");
        Directory.CreateDirectory(directory);
        var manager = new DataManager(new RelayConfiguration
        {
            UsersPath = Path.Combine(directory, "users.json"),
            ProjectsPath = Path.Combine(directory, "projects.json"),
            QueuesPath = Path.Combine(directory, "queues.json")
        });
        try
        {
            var user = await manager.CreateUser(new User { Name = "Class selection test" });
            var project = await manager.CreateProject(user);
            var space = await manager.CreateSpace(user, project, new Space { RootDirectory = directory });
            var view = await manager.CreateView(user, space);

            var classification = await manager.CreateJob(user, view, new Class3D().TypeGuid);
            var mask = await manager.CreateJob(user, view, new CreateMask().TypeGuid);
            var edge = await manager.CreateEdge(space, classification.PortsOut[Class3D.PortOutMaps], mask.PortsIn[CreateMask.PortInMap]);
            await manager.UpdateEdgeClassSelection(edge, ClassSelection.Single(2));
            Assert.Equal(ClassSelection.Single(2), space.FindJob(mask.Id).PortsIn[CreateMask.PortInMap].Edges.Single().ClassSelection);

            mask.Mutable.Status = JobStatus.Finished;
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UpdateEdgeClassSelection(edge, ClassSelection.Single(3)));
            Assert.Equal(ClassSelection.Single(2), edge.ClassSelection);

            var definition = await manager.CreateFactoryDefinition(user, space);
            await manager.UpdateFactoryDefinition(user, space, definition, mutable =>
            {
                mutable.SubJobs.Add(new Class3D { Id = 1 });
                mutable.SubJobs.Add(new CreateMask { Id = 2 });
                mutable.InternalEdges.Add(new FactoryEdge($"1.{Class3D.PortOutMaps}", $"2.{CreateMask.PortInMap}", ClassSelection.Single(4)));
                mutable.SubJobs.Add(new Class3DSupervised { Id = 3 });
                mutable.ExternalEdges.Add(new FactoryExternalEdge(3, Class3D.PortInMaps, classification.Id, Class3D.PortOutMaps, Counts((1, 2))));
            });
            var instance = await manager.CreateFactoryInstance(user, view, definition.Id);
            var subJobs = instance.SubJobs.ToList();
            Assert.Equal(ClassSelection.Single(4), subJobs.Single(j => j.TypeGuid == new CreateMask().TypeGuid)
                .PortsIn[CreateMask.PortInMap].Edges.Single().ClassSelection);
            var supervisedInput = subJobs.Single(j => j.TypeGuid == new Class3DSupervised().TypeGuid).PortsIn[Class3D.PortInMaps].Edges.Single();
            Assert.Equal(Counts((1, 2)), supervisedInput.ClassSelection);
            Assert.Equal([1, 1, 2, 3, 4], supervisedInput.SelectedClassIds());
        }
        finally
        {
            await manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Field<DataRepository>(manager, "_dataRepository").Dispose();
            Field<UserRepository>(manager, "_userRepository").Dispose();
        }
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
}
