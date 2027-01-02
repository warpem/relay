using System.Reflection;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Common.Notes.Note;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Jobs.Refinement.Classes3D.Class3DSelect;
using Refund.Jobs.Refinement.InitialModel.BeamInit3D;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Select = Refund.Jobs.Refinement.Classes3D.Class3DSelect.Class3DSelect;

namespace Refund.Tests.Mcp;

/// <summary>DataManager.CreateClass3DSelection, the operation behind the select_3d_classes MCP tool.</summary>
[Collection("JobRegistry")]
public sealed class Class3DSelectionTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-select3d-" + Guid.NewGuid().ToString("N"));
    private DataManager _manager = null!;
    private ReadOnlyUser _user = null!;
    private ReadOnlySpace _space = null!;
    private ReadOnlyView _view = null!;

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance)!;

    public async Task InitializeAsync()
    {
        JobRegistry.EnsurePopulated();
        Directory.CreateDirectory(_root);
        _manager = new(new RelayConfiguration
        {
            UsersPath = Path.Combine(_root, "users.json"), ProjectsPath = Path.Combine(_root, "projects.json"), QueuesPath = Path.Combine(_root, "queues.json"),
        });
        var queues = Field<QueueRepository>(_manager, "_queueRepository");
        Field<CancellationTokenSource>(queues, "_daemonCancellation").Cancel();
        try { await Field<Task>(queues, "_daemonTask"); } catch (OperationCanceledException) { }

        _user = await _manager.CreateUser(new User { Name = "Member", Username = "member" });
        var project = await _manager.CreateProject(_user);
        _space = await _manager.CreateSpace(_user, project, new Space { RootDirectory = Path.Combine(_root, "space") });
        _view = await _manager.CreateView(_user, _space);
    }

    public async Task DisposeAsync()
    {
        await _manager.ShutdownAsync();
        Field<DataRepository>(_manager, "_dataRepository").Dispose();
        Field<UserRepository>(_manager, "_userRepository").Dispose();
        Directory.Delete(_root, true);
    }

    private ReadOnlySpace CurrentSpace => _manager.Projects.Single().Spaces.Single();

    private async Task<ReadOnlyJob> FinishedClass3D(int nClasses = 4, int iterations = 3)
    {
        var job = await _manager.CreateJob(_user, _view, new Class3D().TypeGuid, new Class3D { NClasses = nClasses });
        await _manager.UpdateJob(_user, job, j =>
        {
            j.Status = JobStatus.Finished;
            j.VisAvailableIteration = iterations;
            j.LogsAvailableIteration = iterations;
        });
        return CurrentSpace.FindJob(job.Id)!;
    }

    [Fact]
    public async Task CreatesAndConnectsASelectionJob()
    {
        var source = await FinishedClass3D();

        var created = await _manager.CreateClass3DSelection(_user, source, [3, 1, 3]);

        var select = CurrentSpace.FindJob(created.Id)!;
        Assert.Equal(typeof(Select), select.GetOriginalType());
        Assert.Equal(source.Id, select.PortsIn[Select.PortInMaps].Edges.Single().Source.Job.Id);
        Assert.Equal(Class3D.PortOutMaps, select.PortsIn[Select.PortInMaps].Edges.Single().Source.Name);
        Assert.Equal(source.Id, select.PortsIn[Select.PortInParticles].Edges.Single().Source.Job.Id);
        Assert.NotEqual(JobStatus.Building, select.Status); // queued
        var typed = Assert.IsType<ReadOnlyClass3DSelect>(select);
        Assert.Equal([1, 3], typed.SelectedClasses);
        Assert.Equal(3, typed.SelectedIteration);
    }

    [Fact]
    public async Task RejectsClassesOutsideTheIteration()
    {
        var source = await FinishedClass3D(nClasses: 4);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateClass3DSelection(_user, source, [5]));
        Assert.Contains("Class 5 does not exist", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateClass3DSelection(_user, source, [0]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateClass3DSelection(_user, source, []));
        Assert.Single(CurrentSpace.Jobs);
    }

    [Fact]
    public async Task RejectsBeamInitialModelsWithoutParticleAssignment()
    {
        var template = new BeamInit3D();
        int final = template.IterationForUpdate(template.Updates);
        var job = await _manager.CreateJob(_user, _view, template.TypeGuid, template);
        await _manager.UpdateJob(_user, job, j =>
        {
            var beam = (BeamInit3D)j;
            beam.Status = JobStatus.Finished;
            beam.FinalOutputsAvailable = true;
            beam.ParticleAssignmentAvailable = false;
            beam.VisAvailableIteration = final;
            beam.LogsAvailableIteration = final;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _manager.CreateClass3DSelection(_user, CurrentSpace.FindJob(job.Id)!, [1], final));
        Assert.Contains("Assign particles", ex.Message);
        Assert.Single(CurrentSpace.Jobs);
    }

    [Fact]
    public async Task RejectsJobsWithoutResultsAndOtherJobTypes()
    {
        var fresh = await _manager.CreateJob(_user, _view, new Class3D().TypeGuid, new Class3D());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateClass3DSelection(_user, fresh, [1]));
        Assert.Contains("no results", ex.Message);

        var note = await _manager.CreateJob(_user, _view, new Note().TypeGuid, new Note());
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateClass3DSelection(_user, note, [1]));
        Assert.Contains("3D classification and initial-model", ex.Message);
        Assert.Equal(2, CurrentSpace.Jobs.Count);
    }
}
