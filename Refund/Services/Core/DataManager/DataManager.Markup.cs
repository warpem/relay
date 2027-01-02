using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.Core.Repositories;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    /// <summary>
    /// Writes markup for jobs from one space: their parameters, the connections between them, and
    /// the connections from their other parents.
    /// </summary>
    public Task<string> CopyJobMarkup(IEnumerable<ReadOnlyJob> jobs) => ExecuteWithLock(() =>
    {
        var originals = jobs.Select(j => ResolveJob(j.Space.Project.Id, j.Space.Id, j.Id)).ToList();
        return Task.FromResult(JobGraphMarkup.FromJobs(originals).ToText());
    });

    /// <summary>
    /// Previews what pasting <paramref name="markup"/> into the space would create and leave out.
    /// </summary>
    public Task<JobGraphPastePlan> PlanJobMarkupPaste(ReadOnlySpace space, JobGraphMarkup markup) =>
        ExecuteWithLock(() => Task.FromResult(PlanMarkupPaste(markup, ResolveSpace(space.Project.Id, space.Id))));

    /// <summary>
    /// <see cref="JobGraphMarkup.PlanPaste"/>, plus what only this Relay knows: a definition's queue assignments
    /// name queues of the Relay it was copied from, so those that don't exist here are dropped. Runs under the lock.
    /// </summary>
    private JobGraphPastePlan PlanMarkupPaste(JobGraphMarkup markup, Space space)
    {
        var plan = markup.PlanPaste(space);
        if (plan.Definition != null)
            foreach (var (subJobId, queueId) in plan.Definition.QueueAssignments.ToList())
                if (_queueRepository.FindQueue(queueId) == null)
                {
                    plan.Definition.QueueAssignments.Remove(subJobId);
                    var subJob = plan.Jobs.First(j => j.Id == subJobId);
                    string name = string.IsNullOrWhiteSpace(subJob.Alias) ? subJob.TypeName : $"'{subJob.Alias}'";
                    plan.Warnings.Add($"{name} runs where the instance is queued: its queue (ID {queueId}) doesn't exist here.");
                }
        return plan;
    }

    /// <summary>
    /// Creates the jobs in <paramref name="markup"/> in the view (and folder), connected as
    /// <see cref="JobGraphMarkup.PlanPaste"/> decides for the view's space at the time of creation.
    /// </summary>
    /// <returns>The created jobs, in markup order, and the plan that produced them.</returns>
    public async Task<(IReadOnlyList<ReadOnlyJob> Jobs, JobGraphPastePlan Plan)> CreateJobsFromMarkup(
        ReadOnlyUser user, ReadOnlyView view, JobGraphMarkup markup, ReadOnlyFolder targetFolder = null)
    {
        List<Job> created = null;
        JobGraphPastePlan plan = null;
        await ExecuteSpaceChange(view.Space, async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(view.Space.Project.Id, view.Space.Id);
                var originalView = originalSpace.FindView(view.Id) ?? throw new Exception($"View {view.Id} not found");
                Folder folder = null;
                if (targetFolder != null)
                    folder = originalView.FindFolder(targetFolder.Id) ?? throw new Exception($"Folder {targetFolder.Id} not found");

                plan = PlanMarkupPaste(markup, originalSpace);
                if (plan.Definition != null)
                    throw new Exception("This markup is a factory definition, not jobs.");
                created = CreateJobsFromPlan(ResolveUser(user.Id), originalSpace, originalView, folder, plan);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to create jobs from markup by user {UserId} in view {ViewId}", user.Id, view.Id);
                throw;
            }
        });

        var jobs = created.Select(j => j.AsReadOnly()).ToList();
        await PublishCreatedJobs(jobs, view);
        return (jobs, plan);
    }

    /// <summary>
    /// Clones interconnected jobs within their space: connections between them are recreated between
    /// the clones, and connections from other parents are kept.
    /// </summary>
    public async Task CloneJobTree(ReadOnlyUser user, IEnumerable<ReadOnlyJob> jobs, ReadOnlyView view)
    {
        List<Job> created = null;
        await ExecuteSpaceChange(view.Space, async () =>
        {
            try
            {
                var originalSpace = ResolveSpace(view.Space.Project.Id, view.Space.Id);
                var originalView = originalSpace.FindView(view.Id) ?? throw new Exception($"View {view.Id} not found");
                var originals = jobs.Select(j => ResolveJob(j.Space.Project.Id, j.Space.Id, j.Id)).ToList();

                var plan = JobGraphMarkup.FromJobs(originals).PlanPaste(originalSpace);
                created = CreateJobsFromPlan(ResolveUser(user.Id), originalSpace, originalView, null, plan);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to clone job tree by user {UserId} to view {ViewId}", user.Id, view.Id);
                throw;
            }
        });

        await PublishCreatedJobs(created.Select(j => j.AsReadOnly()).ToList(), view);
    }

    /// <summary>
    /// Materializes a paste plan. Runs under the command lock. A job keeps its name unless another job in
    /// the space has it; in the source space, unnamed jobs are named after the job they copy.
    /// </summary>
    private List<Job> CreateJobsFromPlan(User user, Space space, View view, Folder folder, JobGraphPastePlan plan)
    {
        if (!plan.CanCreate)
            throw new Exception(plan.Errors.Count > 0 ? string.Join("\n", plan.Errors) : "The markup contains no jobs.");

        var created = new Dictionary<int, Job>();
        foreach (var blueprint in plan.Jobs)
        {
            var job = _dataRepository.CreateJob(user, space, view, blueprint.TypeGuid, blueprint);
            bool taken = space.Jobs.Any(j => j != job && j.Alias == job.Alias);
            if (string.IsNullOrWhiteSpace(blueprint.Alias) ? plan.IsSourceSpace : taken)
                job.Alias = DataRepository.CloneAlias(space, job, blueprint.Alias, blueprint.Id);
            if (folder != null)
                view.MoveJobToFolder(job, folder);
            created[blueprint.Id] = job;
        }

        foreach (var edge in plan.InternalEdges)
        {
            var (sourceId, sourcePort) = Utils.DiagramLayoutComputer.ParseFactoryEdgeEndpoint(edge.Source);
            var (targetId, targetPort) = Utils.DiagramLayoutComputer.ParseFactoryEdgeEndpoint(edge.Target);
            _dataRepository.CreateEdge(space, created[sourceId].PortsOut[sourcePort],
                                       created[targetId].PortsIn[targetPort], edge.ClassSelection);
        }

        foreach (var edge in plan.ExternalEdges)
            _dataRepository.CreateEdge(space, space.FindJob(edge.ExternalJobId).PortsOut[edge.ExternalPort],
                                       created[edge.SubJobId].PortsIn[edge.SubJobPort], edge.ClassSelection);

        return created.Values.ToList();
    }

    private async Task PublishCreatedJobs(IReadOnlyList<ReadOnlyJob> jobs, ReadOnlyView view)
    {
        foreach (var job in jobs)
            await JobCreated.InvokeHierarchy(job, GroupName.JobHierarchy(view.Space.Project.Id, view.Space.Id, null));

        // Existing parents gained children without raising events; the new jobs have no subscribers yet.
        var createdIds = jobs.Select(j => j.Id).ToHashSet();
        var notified = new HashSet<int>();
        foreach (var parent in jobs.SelectMany(j => j.GetParents()))
            if (!createdIds.Contains(parent.Id) && notified.Add(parent.Id))
                await JobUpdated.InvokeHierarchy(parent, GroupName.JobHierarchy(parent.Space.Project.Id, parent.Space.Id, parent.Id));

        await ViewUpdated.InvokeHierarchy(view, GroupName.ViewHierarchy(view.Space.Project.Id, view.Space.Id, view.Id));
    }
}
