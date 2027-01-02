using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    /// <summary>
    /// Creates a new empty factory definition in the specified space.
    /// </summary>
    public async Task<ReadOnlyFactoryDefinition> CreateFactoryDefinition(
        ReadOnlyUser user, ReadOnlySpace space)
    {
        ReadOnlyFactoryDefinition created = null;

        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);

                var def = originalSpace.CreateFactoryDefinition();
                def.Alias = $"Factory {def.Id}";

                def.UpdateLayouts();
                _dataRepository.MarkSpaceForSave(originalSpace);
                created = def.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to create factory definition in space {SpaceId} by user {UserId}",
                    space.Id, user.Id);
                throw;
            }
        });

        await FactoryDefinitionCreated.InvokeHierarchy(created,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, null));
        await SpaceUpdated.InvokeHierarchy(space,
            GroupName.SpaceHierarchy(space.Project.Id, space.Id));

        return created;
    }

    /// <summary>
    /// Renames a factory definition. Allowed even when instances exist.
    /// </summary>
    public async Task RenameFactoryDefinition(
        ReadOnlyUser user, ReadOnlySpace space, ReadOnlyFactoryDefinition definition, string alias)
    {
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);
                var originalDef = originalSpace.FindFactoryDefinition(definition.Id)
                    ?? throw new Exception($"Factory definition {definition.Id} not found");

                originalDef.Alias = alias;
                _dataRepository.MarkSpaceForSave(originalSpace);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to rename factory definition {DefinitionId} by user {UserId}",
                    definition.Id, user.Id);
                throw;
            }
        });

        await FactoryDefinitionUpdated.InvokeHierarchy(definition,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, definition.Id));
    }

    /// <summary>
    /// Updates a factory definition by applying the specified action.
    /// </summary>
    public async Task UpdateFactoryDefinition(
        ReadOnlyUser user, ReadOnlySpace space, ReadOnlyFactoryDefinition definition,
        Action<FactoryDefinition> updateAction)
    {
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);
                var originalDef = originalSpace.FindFactoryDefinition(definition.Id)
                    ?? throw new Exception($"Factory definition {definition.Id} not found");

                // Guard: cannot edit if instances exist
                if (originalSpace.FactoryInstances.Any(i => i.DefinitionId == definition.Id))
                    throw new Exception(
                        "Cannot edit a factory definition that has existing instances. Clone the definition to create a modified version.");

                updateAction(originalDef);
                originalDef.UpdateLayouts();
                _dataRepository.MarkSpaceForSave(originalSpace);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to update factory definition {DefinitionId} by user {UserId}",
                    definition.Id, user.Id);
                throw;
            }
        });

        await FactoryDefinitionUpdated.InvokeHierarchy(definition,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, definition.Id));
    }

    /// <summary>
    /// Deletes a factory definition. Blocked if any instances reference it.
    /// </summary>
    public async Task DeleteFactoryDefinition(
        ReadOnlyUser user, ReadOnlySpace space, ReadOnlyFactoryDefinition definition)
    {
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);
                var originalDef = originalSpace.FindFactoryDefinition(definition.Id)
                    ?? throw new Exception($"Factory definition {definition.Id} not found");

                // Guard: cannot delete if instances exist
                if (originalSpace.FactoryInstances.Any(i => i.DefinitionId == definition.Id))
                    throw new Exception(
                        "Cannot delete a factory definition that has existing instances. Delete instances first.");

                originalSpace.DeleteFactoryDefinition(originalDef);
                _dataRepository.MarkSpaceForSave(originalSpace);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to delete factory definition {DefinitionId} by user {UserId}",
                    definition.Id, user.Id);
                throw;
            }
        });

        await FactoryDefinitionDeleted.InvokeHierarchy(definition,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, definition.Id));
        await SpaceUpdated.InvokeHierarchy(space,
            GroupName.SpaceHierarchy(space.Project.Id, space.Id));
    }

    /// <summary>
    /// Deep-clones a factory definition. The clone is always in Building status.
    /// </summary>
    public async Task<ReadOnlyFactoryDefinition> CloneFactoryDefinition(
        ReadOnlyUser user, ReadOnlySpace space, ReadOnlyFactoryDefinition definition)
    {
        ReadOnlyFactoryDefinition cloned = null;

        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);
                var originalDef = originalSpace.FindFactoryDefinition(definition.Id)
                    ?? throw new Exception($"Factory definition {definition.Id} not found");

                var newDef = CopyDefinitionInto(originalDef, originalSpace, keepExternalEdges: true);
                newDef.Alias = $"Clone of {originalDef.Alias}";

                newDef.UpdateLayouts();
                _dataRepository.MarkSpaceForSave(originalSpace);
                cloned = newDef.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to clone factory definition {DefinitionId} by user {UserId}",
                    definition.Id, user.Id);
                throw;
            }
        });

        await FactoryDefinitionCreated.InvokeHierarchy(cloned,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, null));
        await SpaceUpdated.InvokeHierarchy(space,
            GroupName.SpaceHierarchy(space.Project.Id, space.Id));

        return cloned;
    }

    /// <summary>
    /// Copies factory definitions into a space of another project (or another space of the same project), so a
    /// tested pipeline can be reused elsewhere. Each copy keeps its alias (numbered if the target already has one
    /// with that name). Fixed external edges name jobs of the source space, so they are dropped; the sub-job ports
    /// they connected are exposed on the copy instead, so instances can be wired up in the target space.
    /// </summary>
    /// <returns>The copies, in the order of <paramref name="definitions"/>.</returns>
    public async Task<IReadOnlyList<ReadOnlyFactoryDefinition>> CopyFactoryDefinitions(
        ReadOnlyUser user, ReadOnlySpace sourceSpace, IEnumerable<ReadOnlyFactoryDefinition> definitions,
        ReadOnlySpace targetSpace)
    {
        var copies = new List<ReadOnlyFactoryDefinition>();
        var definitionList = definitions.ToList();

        await ExecuteWithLock(async () =>
        {
            try
            {
                var accessible = GetUserProjects(user).Select(p => p.Id).ToHashSet();
                if (!accessible.Contains(sourceSpace.Project.Id) || !accessible.Contains(targetSpace.Project.Id))
                    throw new Exception("You need access to both projects to copy factory definitions between them.");

                var originalSource = ResolveSpace(sourceSpace.Project.Id, sourceSpace.Id);
                var originalTarget = ResolveSpace(targetSpace.Project.Id, targetSpace.Id);
                bool sameSpace = ReferenceEquals(originalSource, originalTarget);

                var originals = definitionList.Select(d => originalSource.FindFactoryDefinition(d.Id)
                    ?? throw new Exception($"Factory definition {d.Id} not found")).ToList();

                foreach (var originalDef in originals)
                {
                    var newDef = CopyDefinitionInto(originalDef, originalTarget, keepExternalEdges: sameSpace);
                    newDef.Alias = UniqueDefinitionAlias(originalTarget, newDef, originalDef.Alias);
                    newDef.UpdateLayouts();
                    copies.Add(newDef.AsReadOnly());
                }

                _dataRepository.MarkSpaceForSave(originalTarget);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to copy factory definitions from space {SourceSpaceId} to space {TargetSpaceId} by user {UserId}",
                    sourceSpace.Id, targetSpace.Id, user.Id);
                throw;
            }
        });

        foreach (var copy in copies)
            await FactoryDefinitionCreated.InvokeHierarchy(copy,
                GroupName.FactoryDefinitionHierarchy(targetSpace.Project.Id, targetSpace.Id, null));
        await SpaceUpdated.InvokeHierarchy(targetSpace,
            GroupName.SpaceHierarchy(targetSpace.Project.Id, targetSpace.Id));

        return copies;
    }

    /// <summary>
    /// Deep-copies a definition into <paramref name="target"/> as a new definition with the next free ID there.
    /// Sub-job blueprints keep their definition-local IDs, so internal edges, exposures, queue assignments and the
    /// layout stay valid. External edges are kept only within the same space; otherwise the ports they connected
    /// are exposed instead.
    /// </summary>
    private static FactoryDefinition CopyDefinitionInto(FactoryDefinition originalDef, Space target, bool keepExternalEdges)
    {
        // Create new definition and copy scalar state via JSON round-trip
        var newDef = target.CreateFactoryDefinition();
        var correctId = newDef.Id; // Save ID assigned by CreateFactoryDefinition
        var json = originalDef.ToJson();
        newDef.ReadFromJson(json); // Copies scalar properties but overwrites Id
        newDef.Id = correctId; // Restore the correct new ID

        // Clone sub-job blueprints without materializing them in the space.
        // Preserve the blueprint-local IDs (1, 2, 3...) so that InternalEdges,
        // ExposedPorts, QueueAssignments, and DiagramLayout references stay valid.
        newDef.SubJobs.Clear();
        foreach (var blueprint in originalDef.SubJobs)
        {
            var clonedBlueprint = Job.CreateBlueprint(blueprint.TypeGuid, blueprint);
            clonedBlueprint.Id = blueprint.Id; // Preserve blueprint-local ID
            clonedBlueprint.Status = JobStatus.Building;
            clonedBlueprint.ClearProperties();
            newDef.SubJobs.Add(clonedBlueprint);
        }

        // Copy collections
        newDef.InternalEdges = new List<FactoryEdge>(originalDef.InternalEdges);
        newDef.ExposedPortsIn = originalDef.ExposedPortsIn.Select(p =>
            ExposedPort.FromJson(p.ToJson())).ToList();
        newDef.ExposedPortsOut = originalDef.ExposedPortsOut.Select(p =>
            ExposedPort.FromJson(p.ToJson())).ToList();
        newDef.ExposedProperties = originalDef.ExposedProperties.Select(p =>
            ExposedProperty.FromJson(p.ToJson())).ToList();
        // Queues are shared by all projects, so assignments stay meaningful anywhere.
        newDef.QueueAssignments = new Dictionary<int, int?>(originalDef.QueueAssignments);

        if (keepExternalEdges)
        {
            newDef.ExternalEdges = new List<FactoryExternalEdge>(originalDef.ExternalEdges);

            // Deep-copy DiagramLayout via JSON round-trip to avoid sharing the reference
            newDef.DiagramLayout = originalDef.DiagramLayout != null
                ? FactoryDefinition.DeserializeDiagramLayout(
                    FactoryDefinition.SerializeDiagramLayout(originalDef.DiagramLayout).AsObject())
                : null;
        }
        else
        {
            // External job IDs mean other (or no) jobs in the target space.
            newDef.ExternalEdges = new List<FactoryExternalEdge>();
            foreach (var edge in originalDef.ExternalEdges)
            {
                var subJob = newDef.SubJobs.FirstOrDefault(j => j.Id == edge.SubJobId);
                if (subJob == null)
                    continue;

                if (subJob.PortsIn.TryGetValue(edge.SubJobPort, out var portIn))
                {
                    if (!newDef.ExposedPortsIn.Any(p => p.SubJobId == subJob.Id && p.PortName == portIn.Name))
                        newDef.ExposedPortsIn.Add(new ExposedPort
                        {
                            SubJobId = subJob.Id,
                            PortName = portIn.Name,
                            CustomName = portIn.Alias,
                            ResourceType = portIn.ResourceType.Name
                        });
                }
                else if (subJob.PortsOut.TryGetValue(edge.SubJobPort, out var portOut))
                {
                    if (!newDef.ExposedPortsOut.Any(p => p.SubJobId == subJob.Id && p.PortName == portOut.Name))
                        newDef.ExposedPortsOut.Add(new ExposedPort
                        {
                            SubJobId = subJob.Id,
                            PortName = portOut.Name,
                            CustomName = portOut.Alias,
                            ResourceType = portOut.ResourceType.Name
                        });
                }
            }

            // The layout draws the dropped external jobs; UpdateLayouts computes it afresh.
            newDef.DiagramLayout = null;
        }

        return newDef;
    }

    /// <summary><paramref name="alias"/>, or "alias (2)", "alias (3)"... if another definition in the space has it.</summary>
    private static string UniqueDefinitionAlias(Space space, FactoryDefinition definition, string alias)
    {
        var taken = space.FactoryDefinitions.Where(d => d != definition).Select(d => d.Alias).ToHashSet();
        if (!taken.Contains(alias))
            return alias;

        int n = 2;
        while (taken.Contains($"{alias} ({n})"))
            n++;
        return $"{alias} ({n})";
    }

    /// <summary>
    /// Creates a factory definition by extracting selected jobs and their edges.
    /// Selected jobs become sub-job blueprints. Edges between them become internal edges.
    /// Incoming edges from non-selected jobs become external edges.
    /// </summary>
    public async Task<ReadOnlyFactoryDefinition> CreateFactoryDefinitionFromJobs(
        ReadOnlyUser user, ReadOnlySpace space,
        IEnumerable<ReadOnlyJob> selectedJobs, IEnumerable<ReadOnlyEdge> selectedEdges)
    {
        ReadOnlyFactoryDefinition created = null;

        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);

                var selectedJobIds = new HashSet<int>(selectedJobs.Select(j => j.Id));

                var def = originalSpace.CreateFactoryDefinition();
                def.Alias = "New Factory";

                // Clone selected jobs as blueprints with local IDs
                var realIdToBlueprintId = new Dictionary<int, int>();
                int blueprintId = 1;
                foreach (var roJob in selectedJobs)
                {
                    var originalJob = originalSpace.FindJob(roJob.Id)
                        ?? throw new Exception($"Job {roJob.Id} not found");

                    var blueprint = Job.CreateBlueprint(originalJob.TypeGuid, originalJob);
                    blueprint.Id = blueprintId;
                    blueprint.Status = JobStatus.Building;
                    blueprint.ClearProperties();

                    def.SubJobs.Add(blueprint);
                    realIdToBlueprintId[roJob.Id] = blueprintId;
                    blueprintId++;
                }

                // Classify edges
                foreach (var roEdge in selectedEdges)
                {
                    var edge = originalSpace.FindEdge(roEdge.Id);
                    if (edge == null) continue;

                    int sourceJobId = edge.Source.Job.Id;
                    int targetJobId = edge.Target.Job.Id;

                    bool sourceSelected = selectedJobIds.Contains(sourceJobId);
                    bool targetSelected = selectedJobIds.Contains(targetJobId);

                    if (sourceSelected && targetSelected)
                    {
                        // Internal edge
                        def.InternalEdges.Add(new FactoryEdge(
                            $"{realIdToBlueprintId[sourceJobId]}.{edge.Source.Name}",
                            $"{realIdToBlueprintId[targetJobId]}.{edge.Target.Name}",
                            edge.ClassSelection));
                    }
                }

                // Capture incoming external edges (from non-selected parents to selected children)
                foreach (var roJob in selectedJobs)
                {
                    var originalJob = originalSpace.FindJob(roJob.Id);
                    if (originalJob == null) continue;

                    foreach (var portIn in originalJob.PortsIn.Values)
                    {
                        foreach (var edge in portIn.Edges)
                        {
                            if (!selectedJobIds.Contains(edge.Source.Job.Id))
                            {
                                def.ExternalEdges.Add(new FactoryExternalEdge(
                                    realIdToBlueprintId[roJob.Id],
                                    portIn.Name,
                                    edge.Source.Job.Id,
                                    edge.Source.Name,
                                    edge.ClassSelection));
                            }
                        }
                    }
                }

                def.UpdateLayouts();
                _dataRepository.MarkSpaceForSave(originalSpace);
                created = def.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to create factory definition from jobs by user {UserId}", user.Id);
                throw;
            }
        });

        await FactoryDefinitionCreated.InvokeHierarchy(created,
            GroupName.FactoryDefinitionHierarchy(space.Project.Id, space.Id, null));
        await SpaceUpdated.InvokeHierarchy(space,
            GroupName.SpaceHierarchy(space.Project.Id, space.Id));

        return created;
    }
}
