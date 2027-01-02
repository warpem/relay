using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Mcp;
using Refund.Jobs.Refinement.Classes3D.BeamClass3D;
using Refund.Jobs.Refinement.Classes3D.Class3D;
using Refund.Jobs.Refinement.InitialModel.BeamInit3D;
using Refund.Jobs.Refinement.InitialModel.InitialReference3D;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    /// <summary>
    /// Selects classes of a 3D classification or initial-model job, as the job's expanded view does:
    /// creates a <see cref="Jobs.Refinement.Classes3D.Class3DSelect.Class3DSelect"/> next to it, connects the
    /// job's maps and particles (and tilt series, for tilt-series Beam jobs) to it and queues it locally.
    /// The selected maps and particles are then downloadable from the new job's outputs.
    /// </summary>
    /// <param name="user">The user creating the selection.</param>
    /// <param name="source">A Class3D, InitialReference, BeamClass3D or BeamInit3D job.</param>
    /// <param name="classes">1-based class numbers (RELION numbering, as in the job's results).</param>
    /// <param name="iteration">Iteration to select from; null for the job's latest iteration with results.</param>
    /// <param name="view">View to create the job in; null for the first view that shows the source job.</param>
    public async Task<ReadOnlyJob> CreateClass3DSelection(ReadOnlyUser user, ReadOnlyJob source, IReadOnlyCollection<int> classes,
                                                          int? iteration = null, ReadOnlyView view = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(classes);

        int[] selected = classes.Distinct().Order().ToArray();
        if (selected.Length == 0)
            throw new InvalidOperationException("Select at least one class.");

        string mapsPort = null;
        const string particlesPort = "Particles";
        bool tiltSeries = false;
        int iter = -1;
        ReadOnlyView targetView = null;
        ReadOnlyFolder folder = null;

        // Validate against the live job, under the space lock so the answer holds while we read it.
        await ExecuteSpaceChange(source.Space, () =>
        {
            var space = ResolveSpace(source.Space.Project.Id, source.Space.Id);
            var job = space.FindJob(source.Id) ?? throw new InvalidOperationException("The job no longer exists.");

            switch (job)
            {
                case Class3D or InitialReference:
                    mapsPort = "Maps";
                    tiltSeries = false;
                    break;
                case BeamClass3D:
                    mapsPort = "Reference";
                    tiltSeries = ((BeamClass3D)job).IsTiltSeries;
                    break;
                case BeamInit3D init:
                    mapsPort = "Reference";
                    tiltSeries = init.IsTiltSeries;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Job {source.Id} is a {job.TypeName} job; classes can only be selected from 3D classification and initial-model jobs.");
            }

            iter = RelayMcpProjections.ResolveResultIteration(iteration, job.LogsAvailableIteration, job.HasResultFilesForIteration);
            if (iter < 0 || !job.HasResultFilesForIteration(iter))
                throw new InvalidOperationException(job.HasBeenCleaned
                                                        ? $"Iteration {iter}'s result files were removed when the job's intermediate files were cleaned."
                                                        : "The job has no results to select classes from yet.");
            if (job is BeamInit3D beamInit && !beamInit.HasParticleAssignment(iter))
                throw new InvalidOperationException(beamInit.IsFinalUpdate(iter)
                                                        ? "Class selection needs a run with Assign particles."
                                                        : $"Only the final iteration of an initial-model job can be selected from; iteration {iter} is not final.");

            if (job.PortsOut[mapsPort].GetResource(iter) is not MapList maps)
                throw new InvalidOperationException($"Iteration {iter} has no classes.");
            foreach (int c in selected)
                if (c < 1 || c > maps.Maps.Count)
                    throw new InvalidOperationException(
                        $"Class {c} does not exist; iteration {iter} has classes 1 to {maps.Maps.Count}.");

            var chosen = (view != null ? space.FindView(view.Id) : null) is { } requested && requested.Jobs.Any(j => j.Id == job.Id)
                ? requested
                : space.Views.FirstOrDefault(v => v.Jobs.Any(j => j.Id == job.Id))
                  ?? space.Views.FirstOrDefault()
                  ?? throw new InvalidOperationException("The job's space has no view.");
            targetView = chosen.AsReadOnly();
            folder = chosen.FindFolderContainingJob(job.Id)?.AsReadOnly();
            return Task.CompletedTask;
        });

        var template = new Jobs.Refinement.Classes3D.Class3DSelect.Class3DSelect
        {
            SelectedClasses = selected,
            SelectedIteration = iter
        };
        var created = await CreateJob(user, targetView, template.TypeGuid, template, targetFolder: folder)
                      ?? throw new InvalidOperationException("Failed to create the selection job.");

        try
        {
            await CreateEdge(source.Space, source.PortsOut[mapsPort],
                             created.PortsIn[Jobs.Refinement.Classes3D.Class3DSelect.Class3DSelect.PortInMaps]);
            await CreateEdge(source.Space, source.PortsOut[particlesPort],
                             created.PortsIn[Jobs.Refinement.Classes3D.Class3DSelect.Class3DSelect.PortInParticles]);
            if (tiltSeries)
                await CreateEdge(source.Space, source.PortsOut["TiltSeries"], created.PortsIn["TiltSeries"]);

            await QueueLocalJob(user, created);
        }
        catch
        {
            // Don't leave a half-connected selection job behind.
            try { await DeleteJob(user, created); } catch { /* the original error is the useful one */ }
            throw;
        }

        return created;
    }
}
