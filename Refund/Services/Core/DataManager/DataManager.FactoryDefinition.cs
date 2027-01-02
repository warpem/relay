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
    /// Clones a factory definition within its space, through the same markup as copying it elsewhere.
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

                var plan = PlanMarkupPaste(JobGraphMarkup.FromDefinition(originalDef, originalSpace), originalSpace);
                var newDef = CreateDefinitionFromPlan(originalSpace, plan);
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

    /// <summary>Writes markup for a factory definition, for pasting through From markup in any space.</summary>
    public Task<string> CopyFactoryDefinitionMarkup(ReadOnlySpace space, ReadOnlyFactoryDefinition definition) =>
        ExecuteWithLock(() =>
        {
            var originalSpace = ResolveSpace(space.Project.Id, space.Id);
            var originalDef = originalSpace.FindFactoryDefinition(definition.Id)
                ?? throw new Exception($"Factory definition {definition.Id} not found");
            return Task.FromResult(JobGraphMarkup.FromDefinition(originalDef, originalSpace).ToText());
        });

    /// <summary>
    /// Creates the factory definition in <paramref name="markup"/> in the space. It keeps its name, numbered if the
    /// space already has a definition with it.
    /// </summary>
    public async Task<ReadOnlyFactoryDefinition> CreateFactoryDefinitionFromMarkup(
        ReadOnlyUser user, ReadOnlySpace space, JobGraphMarkup markup)
    {
        if (markup.Definition == null)
            throw new ArgumentException("The markup isn't a factory definition.", nameof(markup));

        ReadOnlyFactoryDefinition created = null;
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);
                var plan = PlanMarkupPaste(markup, originalSpace);
                var definition = CreateDefinitionFromPlan(originalSpace, plan);
                definition.Alias = UniqueDefinitionAlias(originalSpace, definition, plan.Definition.Alias);
                definition.UpdateLayouts();
                _dataRepository.MarkSpaceForSave(originalSpace);
                created = definition.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e,
                    "Failed to create a factory definition from markup by user {UserId} in space {SpaceId}",
                    user.Id, space.Id);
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
    /// Materializes a definition paste plan as a new definition with the next free ID in the space. Sub-jobs keep
    /// their definition-local IDs, which the edges, exposures and queue assignments refer to. Runs under the lock.
    /// </summary>
    private static FactoryDefinition CreateDefinitionFromPlan(Space space, JobGraphPastePlan plan)
    {
        if (!plan.CanCreate)
            throw new Exception(plan.Errors.Count > 0 ? string.Join("\n", plan.Errors) : "The markup contains no jobs.");

        var definition = space.CreateFactoryDefinition();
        foreach (var blueprint in plan.Jobs)
        {
            var subJob = Job.CreateBlueprint(blueprint.TypeGuid, blueprint);
            subJob.Id = blueprint.Id;
            subJob.Status = JobStatus.Building;
            subJob.ClearProperties();
            definition.SubJobs.Add(subJob);
        }

        var exposures = plan.Definition.Copy();
        definition.InternalEdges = new List<FactoryEdge>(plan.InternalEdges);
        definition.ExternalEdges = new List<FactoryExternalEdge>(plan.ExternalEdges);
        definition.ExposedPortsIn = exposures.ExposedPortsIn;
        definition.ExposedPortsOut = exposures.ExposedPortsOut;
        definition.ExposedProperties = exposures.ExposedProperties;
        definition.QueueAssignments = exposures.QueueAssignments.ToDictionary(a => a.Key, a => (int?)a.Value);
        return definition;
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
