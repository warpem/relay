using System.Reflection;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Common.Import.ImportMap;
using Refund.Jobs.Refinement.Masks.CreateMask;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;

namespace Refund.Tests.Services;

/// <summary>Copying factory definitions as markup, into other projects and within their space.</summary>
[Collection("JobRegistry")]
public sealed class FactoryDefinitionCopyTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-factory-copy-" + Guid.NewGuid());
    private DataManager _manager = null!;
    private ReadOnlyUser _user = null!;
    private ReadOnlySpace _source = null!;
    private ReadOnlyView _sourceView = null!;
    private ReadOnlySpace _target = null!;
    private ReadOnlyView _targetView = null!;

    public async Task InitializeAsync()
    {
        JobRegistry.EnsurePopulated();
        Directory.CreateDirectory(Path.Combine(_directory, "a"));
        Directory.CreateDirectory(Path.Combine(_directory, "b"));
        _manager = new DataManager(new RelayConfiguration
        {
            UsersPath = Path.Combine(_directory, "users.json"),
            ProjectsPath = Path.Combine(_directory, "projects.json"),
            QueuesPath = Path.Combine(_directory, "queues.json")
        });
        _user = await _manager.CreateUser(new User { Name = "Copier" });
        _source = await _manager.CreateSpace(_user, await _manager.CreateProject(_user),
                                             new Space { RootDirectory = Path.Combine(_directory, "a") });
        _sourceView = await _manager.CreateView(_user, _source);
        _target = await _manager.CreateSpace(_user, await _manager.CreateProject(_user),
                                             new Space { RootDirectory = Path.Combine(_directory, "b") });
        _targetView = await _manager.CreateView(_user, _target);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Field<DataRepository>(_manager, "_dataRepository").Dispose();
            Field<UserRepository>(_manager, "_userRepository").Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    /// <summary>ImportMap → CreateMask, with a second CreateMask's input fixed to a job outside the factory.</summary>
    private async Task<ReadOnlyFactoryDefinition> CreateDefinitionAsync(string alias = "Masking")
    {
        var external = await _manager.CreateJob(_user, _sourceView, new ImportMap().TypeGuid);
        var definition = await _manager.CreateFactoryDefinition(_user, _source);
        int localQueue = _manager.LocalQueue.Id;
        await _manager.UpdateFactoryDefinition(_user, _source, definition, mutable =>
        {
            mutable.Alias = alias;
            mutable.SubJobs.Add(new ImportMap { Id = 1, Alias = "Import" });
            mutable.SubJobs.Add(new CreateMask { Id = 2 });
            mutable.SubJobs.Add(new CreateMask { Id = 3 });
            mutable.InternalEdges.Add(new FactoryEdge($"1.{ImportMap.PortOutMap}", $"2.{CreateMask.PortInMap}"));
            mutable.ExternalEdges.Add(new FactoryExternalEdge(3, CreateMask.PortInMap, external.Id, ImportMap.PortOutMap));
            mutable.ExposedProperties.Add(new ExposedProperty { SubJobId = 2, PropertyName = nameof(CreateMask.BinarizationThreshold), CustomName = "Threshold" });
            mutable.ExposedProperties.Add(new ExposedProperty { SubJobId = 2, PropertyName = "Retired", CustomName = "Retired" });
            mutable.QueueAssignments[2] = localQueue;
            mutable.QueueAssignments[3] = 999;
        });
        return definition;
    }

    /// <summary>Copies the definition's markup and pastes it into <paramref name="target"/>, through its text.</summary>
    private async Task<(ReadOnlyFactoryDefinition Copy, JobGraphPastePlan Plan)> PasteAsync(
        ReadOnlyFactoryDefinition definition, ReadOnlySpace target)
    {
        var markup = JobGraphMarkup.Parse(await _manager.CopyFactoryDefinitionMarkup(_source, definition));
        var plan = await _manager.PlanJobMarkupPaste(target, markup);
        return (await _manager.CreateFactoryDefinitionFromMarkup(_user, target, markup), plan);
    }

    [Fact]
    public async Task PastingIntoAnotherProjectKeepsTheBlueprintAndExposesSpaceSpecificLinks()
    {
        var definition = await CreateDefinitionAsync();

        var (copy, plan) = await PasteAsync(definition, _target);

        Assert.Same(copy, Assert.Single(_target.FactoryDefinitions));
        Assert.Equal("Masking", copy.Alias);
        Assert.Equal(new[] { (1, "Import"), (2, ""), (3, "") },
                     copy.SubJobs.Select(j => (j.Id, j.Alias ?? "")).ToArray());
        Assert.Equal(definition.InternalEdges, copy.InternalEdges);
        // Exposures of parameters the sub-job doesn't have are dropped.
        Assert.Equal(nameof(CreateMask.BinarizationThreshold), Assert.Single(copy.ExposedProperties).PropertyName);
        Assert.Contains(plan.Warnings, w => w.Contains("'Retired'"));

        // The external job belongs to the source space; its input becomes an input of the definition.
        Assert.Empty(copy.ExternalEdges);
        var exposed = Assert.Single(copy.ExposedPortsIn);
        Assert.Equal((3, CreateMask.PortInMap), (exposed.SubJobId, exposed.PortName));
        Assert.Contains(plan.Warnings, w => w.Contains("becomes an input of the definition"));

        // Queues that exist here are kept; others are dropped with a warning.
        Assert.Equal(_manager.LocalQueue.Id, copy.QueueAssignments[2]);
        Assert.False(copy.QueueAssignments.ContainsKey(3));
        Assert.Contains(plan.Warnings, w => w.Contains("ID 999"));

        // The source is unchanged, and the copy is independent of it.
        Assert.Single(definition.ExternalEdges);
        Assert.Empty(definition.ExposedPortsIn);
        Assert.NotSame(definition.SubJobs[0], copy.SubJobs[0]);

        // The copy is editable and instantiates in the target project.
        await _manager.RenameFactoryDefinition(_user, _target, copy, "Masking v2");
        var instance = await _manager.CreateFactoryInstance(_user, _targetView, copy.Id);
        Assert.Equal(3, instance.SubJobIds.Count);
        Assert.Single(_target.Edges);
        Assert.Empty(_source.FactoryInstances);
    }

    [Fact]
    public async Task PastedDefinitionsGetUniqueNames()
    {
        var definition = await CreateDefinitionAsync();

        await PasteAsync(definition, _target);
        await PasteAsync(definition, _target);
        await PasteAsync(definition, _target);

        Assert.Equal(new[] { "Masking", "Masking (2)", "Masking (3)" },
                     _target.FactoryDefinitions.Select(d => d.Alias).ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, _target.FactoryDefinitions.Select(d => d.Id).ToArray());
    }

    [Fact]
    public async Task PastingIntoTheSourceSpaceKeepsExternalEdges()
    {
        var definition = await CreateDefinitionAsync();

        var (copy, _) = await PasteAsync(definition, _source);

        Assert.Equal("Masking (2)", copy.Alias);
        Assert.Equal(definition.ExternalEdges, copy.ExternalEdges);
        Assert.Empty(copy.ExposedPortsIn);
    }

    [Fact]
    public async Task CloningGoesThroughTheSamePath()
    {
        var definition = await CreateDefinitionAsync();

        var clone = await _manager.CloneFactoryDefinition(_user, _source, definition);

        Assert.Equal("Clone of Masking", clone.Alias);
        Assert.Equal(definition.ExternalEdges, clone.ExternalEdges);
        Assert.Equal(definition.InternalEdges, clone.InternalEdges);
        Assert.Equal(_manager.LocalQueue.Id, clone.QueueAssignments[2]);
    }

    [Fact]
    public async Task DefinitionMarkupIsNotPastedAsJobs()
    {
        var definition = await CreateDefinitionAsync();
        string text = await _manager.CopyFactoryDefinitionMarkup(_source, definition);

        // Relays that predate definition markup refuse it instead of creating its sub-jobs as jobs.
        Assert.Contains("\"Version\": 2", text);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            _manager.CreateJobsFromMarkup(_user, _targetView, JobGraphMarkup.Parse(text)));
        Assert.Empty(_target.Jobs);
    }
}
