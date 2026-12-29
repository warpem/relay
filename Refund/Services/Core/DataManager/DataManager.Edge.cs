using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    #region Public methods for data manipulation

    /// <summary>
    /// Creates a new edge connecting two ports in a space.
    /// </summary>
    /// <param name="space">The space in which to create the edge</param>
    /// <param name="from">The source (output) port</param>
    /// <param name="to">The target (input) port</param>
    /// <returns>A read-only wrapper of the created edge</returns>
    /// <exception cref="Exception">Thrown if the space, jobs, or ports cannot be found, or if edge creation fails</exception>
    /// <remarks>
    /// This method establishes a connection between two job ports, representing the flow of data
    /// from the output of one job to the input of another. The edge creation process includes:
    ///
    /// 1. Validating that both source and target jobs exist in the specified space
    /// 2. Validating that the specified ports exist on their respective jobs
    /// 3. Creating the edge in the data model
    /// 4. Raising events for the edge creation and for updates to both connected jobs
    ///
    /// The notification events are hierarchical, allowing subscribers to listen for
    /// changes at various levels of specificity, from specific objects to wildcard patterns.
    /// </remarks>
    public async Task<ReadOnlyEdge> CreateEdge(ReadOnlySpace space, ReadOnlyPort from, ReadOnlyPort to)
    {
        ReadOnlyEdge createdEdge = null;
        ReadOnlyJob sourceJob = null;
        ReadOnlyJob targetJob = null;
        await ExecuteSpaceChange(space, async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);

                Job fromJob = originalSpace.FindJob(from.Job.Id);
                if (fromJob == null)
                    throw new Exception($"Source Job {from.Job.Id} not found.");

                Job toJob = originalSpace.FindJob(to.Job.Id);
                if (toJob == null)
                    throw new Exception($"Target Job {to.Job.Id} not found.");

                EnsureNoPendingExecutions([toJob], $"Job {toJob.QualifiedName}", allowWaitingDependents: true);

                if (!fromJob.PortsOut.ContainsKey(from.Name))
                    throw new Exception($"Source Job {from.Job.Id} doesn't have an output port named {from.Name}.");
                PortOut fromPort = fromJob.PortsOut[from.Name];

                if (!toJob.PortsIn.ContainsKey(to.Name))
                    throw new Exception($"Target Job {to.Job.Id} doesn't have an input port named {to.Name}.");
                PortIn toPort = toJob.PortsIn[to.Name];

                // Enforce resource-type compatibility, matching the GUI's port-connection check.
                if (fromPort.ResourceType != toPort.ResourceType)
                    throw new Exception(
                        $"Cannot connect output '{from.Name}' ({fromPort.ResourceType.Name}) to input " +
                        $"'{to.Name}' ({toPort.ResourceType.Name}): incompatible resource types.");

                Edge newEdge = _dataRepository.CreateEdge(originalSpace, fromPort, toPort);

                createdEdge = newEdge.AsReadOnly();
                sourceJob = from.Job;
                targetJob = to.Job;
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to create edge from {SourceJobId}:{SourcePortName} to {TargetJobId}:{TargetPortName}",
                    from.Job.Id, from.Name, to.Job.Id, to.Name);
                throw;
            }
        });

        // Raise events outside of lock
        await EdgeCreated.InvokeHierarchy(createdEdge, GroupName.EdgeHierarchy(space.Project.Id, space.Id, null));
        await JobUpdated.InvokeHierarchy(sourceJob, GroupName.JobHierarchy(sourceJob.Space.Project.Id, sourceJob.Space.Id, sourceJob.Id));
        await JobUpdated.InvokeHierarchy(targetJob, GroupName.JobHierarchy(targetJob.Space.Project.Id, targetJob.Space.Id, targetJob.Id));

        return createdEdge;
    }

    /// <summary>
    /// Updates an existing edge by applying the specified update action.
    /// </summary>
    /// <param name="edge">The edge to update</param>
    /// <param name="updateAction">The action to apply to the edge</param>
    /// <returns>A read-only wrapper of the updated edge</returns>
    /// <exception cref="Exception">Thrown if the edge cannot be found or if update fails</exception>
    /// <remarks>
    /// This method handles both the data operation and dispatching the appropriate events.
    /// The update action is applied to the mutable edge object within a lock to ensure consistency.
    /// After the update, events are raised to notify all interested subscribers.
    ///
    /// Edge updates are uncommon since edges have few mutable properties, but this method
    /// provides the mechanism for those rare cases when edge properties need to be modified.
    /// The most common use case is annotating an edge with metadata.
    /// </remarks>
    public async Task<ReadOnlyEdge> UpdateEdge(ReadOnlyEdge edge, Action<Edge> updateAction)
    {
        ReadOnlyEdge updatedEdge = null;
        await ExecuteSpaceChange(edge.Space, async () =>
        {
            try
            {
                var originalEdge = ResolveEdge(edge.Space.Project.Id, edge.Space.Id, edge.Id);

                EnsureNoPendingExecutions([originalEdge.Target.Job], "The edge target", allowWaitingDependents: true);
                _dataRepository.UpdateEdge(originalEdge, updateAction);
                updatedEdge = originalEdge.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to update edge {EdgeId} in space {SpaceId}",
                    edge.Id, edge.Space.Id);
                throw;
            }
        });

        // Raise events outside of lock
        await EdgeUpdated.InvokeHierarchy(updatedEdge, GroupName.EdgeHierarchy(edge.Space.Project.Id, edge.Space.Id, edge.Id));

        return updatedEdge;
    }

    /// <summary>
    /// Changes which classes of the edge's source reach its target, and how often. Like other
    /// input changes, this requires the target to be in Building.
    /// </summary>
    public async Task<ReadOnlyEdge> UpdateEdgeClassSelection(ReadOnlyEdge edge, ClassSelection selection)
    {
        ReadOnlyEdge updatedEdge = null;
        ReadOnlyJob targetJob = null;
        await ExecuteSpaceChange(edge.Space, async () =>
        {
            var originalEdge = ResolveEdge(edge.Space.Project.Id, edge.Space.Id, edge.Id);
            var target = originalEdge.Target.Job;
            if (target.Status != JobStatus.Building)
                throw new InvalidOperationException(
                    $"Job {target.QualifiedName} is {target.Status}; clear it before changing its inputs.");
            EnsureNoPendingExecutions([target], $"Job {target.QualifiedName}", allowWaitingDependents: true);

            _dataRepository.UpdateEdge(originalEdge, e => e.ClassSelection = selection);
            updatedEdge = originalEdge.AsReadOnly();
            targetJob = target.AsReadOnly();
        });

        await EdgeUpdated.InvokeHierarchy(updatedEdge, GroupName.EdgeHierarchy(edge.Space.Project.Id, edge.Space.Id, edge.Id));
        // The target's derived settings (e.g. the class count of supervised classification) follow its inputs.
        await JobUpdated.InvokeHierarchy(targetJob, GroupName.JobHierarchy(targetJob.Space.Project.Id, targetJob.Space.Id, targetJob.Id));

        return updatedEdge;
    }

    /// <summary>
    /// Deletes an existing edge connection between jobs.
    /// </summary>
    /// <param name="edge">The edge to delete</param>
    /// <returns>A task that completes when the delete operation is finished</returns>
    /// <exception cref="Exception">Thrown if the edge cannot be found or if deletion fails</exception>
    /// <remarks>
    /// This method handles both the deletion in the data model and dispatching the appropriate events.
    /// The deletion occurs within a lock to ensure consistency. After deletion, events are raised:
    ///
    /// 1. Edge deletion events notify subscribers that the edge has been removed
    /// 2. Job update events notify subscribers that both the source and target jobs have been modified
    ///
    /// Deleting an edge affects the connected jobs by removing the connection between their ports,
    /// potentially changing their execution behavior since inputs may no longer be satisfied.
    /// Jobs connected to the deleted edge may need to be reconfigured or reconnected.
    /// </remarks>
    public async Task DeleteEdge(ReadOnlyEdge edge)
    {
        ReadOnlyEdge deletedEdge = null;
        ReadOnlyJob sourceJob = null;
        ReadOnlyJob targetJob = null;
        await ExecuteSpaceChange(edge.Space, async () =>
        {
            try
            {
                var originalEdge = ResolveEdge(edge.Space.Project.Id, edge.Space.Id, edge.Id);

                EnsureNoPendingExecutions([originalEdge.Target.Job], "The edge target", allowWaitingDependents: true);
                // Store the read-only version before deletion
                deletedEdge = originalEdge.AsReadOnly();
                sourceJob = deletedEdge.Source.Job;
                targetJob = deletedEdge.Target.Job;

                _dataRepository.DeleteEdge(originalEdge);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to delete edge {EdgeId} in space {SpaceId}",
                    edge.Id, edge.Space.Id);
                throw;
            }
        });

        // Raise events outside of lock
        await EdgeDeleted.InvokeHierarchy(deletedEdge, GroupName.EdgeHierarchy(edge.Space.Project.Id, edge.Space.Id, edge.Id));
        await JobUpdated.InvokeHierarchy(sourceJob, GroupName.JobHierarchy(sourceJob.Space.Project.Id, sourceJob.Space.Id, sourceJob.Id));
        await JobUpdated.InvokeHierarchy(targetJob, GroupName.JobHierarchy(targetJob.Space.Project.Id, targetJob.Space.Id, targetJob.Id));
    }

    #endregion
}
