using System.Collections.ObjectModel;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobQueues;
using Refund.Services.Core.Repositories;

namespace Refund.Services.Core.DataManager;

/// <summary>
/// The DataManager is the central service that manages all data access and manipulation in the Relay system.
/// It serves as the single point of truth for all application state, coordinating access to projects, spaces,
/// jobs, users, and queues. The DataManager handles data persistence, concurrency control, and change notification.
/// 
/// The class is structured as a set of partial class files organized by entity type, with this file containing
/// the core infrastructure and common functionality.
/// </summary>
public partial class DataManager
{
    private readonly DataRepository _dataRepository;
    private readonly UserRepository _userRepository;
    private readonly QueueRepository _queueRepository;
    /// <summary>
    /// Global lock to ensure thread safety when modifying data.
    /// This lock is acquired before any operation that modifies the data model
    /// to prevent race conditions and ensure consistency.
    /// </summary>
    private readonly SemaphoreSlim _globalLock = new(1, 1);

    /// <summary>
    /// Gets a read-only collection of all projects in the system.
    /// Projects are wrapped in read-only wrappers to prevent accidental modification.
    /// </summary>
    public ReadOnlyCollection<ReadOnlyProject> Projects => 
        _dataRepository.Projects.Select(p => p.AsReadOnly()).ToList().AsReadOnly();
    
    /// <summary>
    /// Gets a read-only collection of all users in the system.
    /// Users are wrapped in read-only wrappers to prevent accidental modification.
    /// </summary>
    public ReadOnlyCollection<ReadOnlyUser> Users => 
        _userRepository.Users.Select(u => u.AsReadOnly()).ToList().AsReadOnly();
    
    /// <summary>
    /// Gets the read-only reference to the local job queue.
    /// The local queue is used for executing jobs on the same machine where Relay is running.
    /// </summary>
    public ReadOnlyJobQueue LocalQueue => _queueRepository.LocalQueue.AsReadOnly();

    /// <summary>Every execution attempt the runtime holds now (queued, running or finishing), for diagnostics.</summary>
    public IReadOnlyList<Refund.JobExecution.ExecutionAttemptSnapshot> ExecutionAttempts => _queueRepository.ExecutionAttempts;
    
    /// <summary>
    /// Gets a read-only collection of all cluster queues configured in the system.
    /// Cluster queues are used for executing jobs on remote computing clusters.
    /// </summary>
    public ReadOnlyCollection<ReadOnlyJobQueue> ClusterQueues => _queueRepository.ClusterQueues
                                                                                 .Select(q => q.AsReadOnly())
                                                                                 .ToList()
                                                                                 .AsReadOnly();

    #region Group events with read-only types
    
    #region User events

    /// <summary>
    /// Raised when a user is created <br/>
    /// The only valid group is "" because there are no types above users in the hierarchy
    /// </summary>
    public GroupEvent<ReadOnlyUser> UserCreated { get; } = new();

    /// <summary>
    /// Raised when a user is updated <br/>
    /// Valid groups are "U*" and "U{userId}"
    /// </summary>
    public GroupEvent<ReadOnlyUser> UserUpdated { get; } = new();

    /// <summary>
    /// Raised when a user is deleted <br/>
    /// Valid groups are "U*" and "U{userId}"
    /// </summary>
    public GroupEvent<ReadOnlyUser> UserDeleted { get; } = new();
    
    #endregion
    
    #region Project events

    /// <summary>
    /// Raised when a project is created <br/>
    /// The only valid group is "" because there are no types above projects in the hierarchy
    /// </summary>
    public GroupEvent<ReadOnlyProject> ProjectCreated { get; } = new();

    /// <summary>
    /// Raised when a project is updated <br/>
    /// Valid groups are "P*" and "P{projectId}"
    /// </summary>
    public GroupEvent<ReadOnlyProject> ProjectUpdated { get; } = new();

    /// <summary>
    /// Raised when a project is deleted <br/>
    /// Valid groups are "P*" and "P{projectId}"
    /// </summary>
    public GroupEvent<ReadOnlyProject> ProjectDeleted { get; } = new();
    
    #endregion
    
    #region Space events

    /// <summary>
    /// Raised when a space is created <br/>
    /// Valid groups are "P*" and "P{projectId}"
    /// </summary>
    public GroupEvent<ReadOnlySpace> SpaceCreated { get; } = new();

    /// <summary>
    /// Raised when a space is updated <br/>
    /// Valid groups are "P*_S*", "P{projectId}_S*", "P{projectId}_S{spaceId}"
    /// </summary>
    public GroupEvent<ReadOnlySpace> SpaceUpdated { get; } = new();

    /// <summary>
    /// Raised when a space is deleted <br/>
    /// Valid groups are "P*_S*", "P{projectId}_S*", "P{projectId}_S{spaceId}"
    /// </summary>
    public GroupEvent<ReadOnlySpace> SpaceDeleted { get; } = new();
    
    #endregion
    
    #region Job events

    /// <summary>
    /// Raised when a job is created <br/>
    /// Valid groups are "P*_S*", "P{projectId}_S*", "P{projectId}_S{spaceId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobCreated { get; } = new();

    /// <summary>
    /// Raised when a job is updated <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobUpdated { get; } = new();

    /// <summary>
    /// Raised when a job is deleted <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobDeleted { get; } = new();

    /// <summary>
    /// Raised while a job's files are cleared or deleted, when its <see cref="ReadOnlyJob.Removal"/> changed, at most every
    /// <see cref="RemovalProgressInterval"/>. Everything else sees a removal end through the ordinary events: a clear's
    /// <see cref="JobUpdated"/> to Building or Failed, a delete's <see cref="JobDeleted"/> (or <see cref="JobUpdated"/> if it
    /// fails). <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobRemovalProgress { get; } = new();
        
    /// <summary>
    /// Raised when a job is queued, i.e. transitions to JobStatus.Waiting <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobQueued { get; } = new();
        
    /// <summary>
    /// Raised when a job is finished <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobFinished { get; } = new();
        
    /// <summary>
    /// Raised when a job fails <br/>
    /// Valid groups are "P*_S*_J*", "P{projectId}_S*_J*", "P{projectId}_S{spaceId}_J*", "P{projectId}_S{spaceId}_J{jobId}"
    /// </summary>
    public GroupEvent<ReadOnlyJob> JobFailed { get; } = new();
    
    #endregion
    
    #region Edge events

    /// <summary>
    /// Raised when an edge is created <br/>
    /// Valid groups are "P*_S*", "P{projectId}_S*", "P{projectId}_S{spaceId}"
    /// </summary>
    public GroupEvent<ReadOnlyEdge> EdgeCreated { get; } = new();

    /// <summary>
    /// Raised when an edge is updated <br/>
    /// Valid groups are "P*_S*_E*", "P{projectId}_S*_E*", "P{projectId}_S{spaceId}_E*", "P{projectId}_S{spaceId}_E{edgeId}"
    /// </summary>
    public GroupEvent<ReadOnlyEdge> EdgeUpdated { get; } = new();

    /// <summary>
    /// Raised when an edge is deleted <br/>
    /// Valid groups are "P*_S*_E*", "P{projectId}_S*_E*", "P{projectId}_S{spaceId}_E*", "P{projectId}_S{spaceId}_E{edgeId}"
    /// </summary>
    public GroupEvent<ReadOnlyEdge> EdgeDeleted { get; } = new();
    
    #endregion
    
    #region View events

    /// <summary>
    /// Raised when a view is created <br/>
    /// Valid groups are "P*_S*", "P{projectId}_S*", "P{projectId}_S{spaceId}"
    /// </summary>
    public GroupEvent<ReadOnlyView> ViewCreated { get; } = new();

    /// <summary>
    /// Raised when a view is updated <br/>
    /// Valid groups are "P*_S*_V*", "P{projectId}_S*_V*", "P{projectId}_S{spaceId}_V*", "P{projectId}_S{spaceId}_V{viewId}"
    /// </summary>
    public GroupEvent<ReadOnlyView> ViewUpdated { get; } = new();

    /// <summary>
    /// Raised when a view is deleted <br/>
    /// Valid groups are "P*_S*_V*", "P{projectId}_S*_V*", "P{projectId}_S{spaceId}_V*", "P{projectId}_S{spaceId}_V{viewId}"
    /// </summary>
    public GroupEvent<ReadOnlyView> ViewDeleted { get; } = new();

    #endregion

    #region FactoryDefinition events

    public GroupEvent<ReadOnlyFactoryDefinition> FactoryDefinitionCreated { get; } = new();
    public GroupEvent<ReadOnlyFactoryDefinition> FactoryDefinitionUpdated { get; } = new();
    public GroupEvent<ReadOnlyFactoryDefinition> FactoryDefinitionDeleted { get; } = new();

    #endregion

    #region FactoryInstance events

    public GroupEvent<ReadOnlyFactoryInstance> FactoryInstanceCreated { get; } = new();
    public GroupEvent<ReadOnlyFactoryInstance> FactoryInstanceUpdated { get; } = new();
    public GroupEvent<ReadOnlyFactoryInstance> FactoryInstanceDeleted { get; } = new();

    #endregion

    #region JobQueue events
        
    /// <summary>
    /// Raised when a queue is created
    /// The only valid group is "" because there are no types above queues in the hierarchy
    /// </summary>
    public GroupEvent<ReadOnlyJobQueue> QueueCreated { get; } = new();

    /// <summary>
    /// Raised when a queue is updated
    /// Valid groups are "Q*" and "Q{queueId}"
    /// </summary>
    public GroupEvent<ReadOnlyJobQueue> QueueUpdated { get; } = new();

    /// <summary>
    /// Raised when a queue is deleted
    /// Valid groups are "Q*" and "Q{queueId}"
    /// </summary>
    public GroupEvent<ReadOnlyJobQueue> QueueDeleted { get; } = new();
    
    #endregion

    #endregion

    /// <summary>
    /// Initializes a new instance of the DataManager class.
    /// This constructor sets up all repositories, loads existing data, and initializes background processes
    /// for data persistence and job queue monitoring.
    /// </summary>
    /// <param name="config">The application configuration containing paths to data storage files</param>
    /// <param name="dropUnloadableSpaces">Allow startup by removing spaces that fail to load.</param>
    public DataManager(RelayConfiguration config, bool dropUnloadableSpaces = false)
    {
        // Initialize and load user repository first, as other entities reference users
        _userRepository = new UserRepository(config.UsersPath);
        _userRepository.LoadUsers();

        // Initialize and load data repository with projects, spaces, and jobs
        _dataRepository = new DataRepository(config.ProjectsPath);
        _dataRepository.LoadAll(_userRepository.Users, dropUnloadableSpaces);

        _queueRepository = new QueueRepository(
            config.QueuesPath,
            async (job, action) =>
        {
            // Execution owns this job until its terminal projection is saved. The repository
            // serializes data writes; do not re-enter the command lock from the runtime gate.
            _dataRepository.UpdateJob(job.UpdatedBy, job, action);
            await JobUpdated.InvokeHierarchy(job.AsReadOnly(),
                GroupName.JobHierarchy(job.Space.Project.Id, job.Space.Id, job.Id));
        }, RunLocalJobAsync);
        _queueRepository.LoadQueues(_dataRepository);

        // Detect and remove any cyclic edges that would cause infinite recursion
        // during resource resolution (e.g. PortIn.GetSingleResource → PortOut.GetResource loop)
        foreach (var project in _dataRepository.Projects)
            foreach (var space in project.Spaces)
            {
                var removedEdges = space.RemoveCyclicEdges();
                foreach (var edge in removedEdges)
                {
                    Console.WriteLine($"WARNING: Removed cyclic edge {edge.Id} in {project.Alias}/{space.Id} " +
                        $"(job {edge.Source.Job.Id} -> job {edge.Target.Job.Id}). " +
                        $"Cycles in the job graph cause infinite recursion.");
                }
                if (removedEdges.Count > 0)
                {
                    space.UpdateLayouts();
                    _dataRepository.MarkSpaceForSave(space);
                }
            }

        // Start background auto-save processes for all repositories
        // These ensure that data changes are persisted to disk at regular intervals
        _userRepository.StartAutoSave(500);
        _dataRepository.StartAutoSave(500);
        ClusterQueue.StatusPollInterval = TimeSpan.FromSeconds(
            Math.Max(0, config.Scheduler?.StatusPollIntervalSeconds ?? 0));
        _queueRepository.StartDaemon(1_000);
    }

    #region Entity resolution helpers

    private User ResolveUser(int userId)
        => _userRepository.FindUser(userId) ?? throw new Exception($"User {userId} not found");

    private Project ResolveProject(int projectId)
        => _dataRepository.FindProject(projectId) ?? throw new Exception($"Project {projectId} not found");

    private Space ResolveSpace(int projectId, int spaceId)
        => _dataRepository.FindSpace(projectId, spaceId) ?? throw new Exception($"Space {spaceId} not found");

    private View ResolveView(int projectId, int spaceId, int viewId)
        => _dataRepository.FindView(projectId, spaceId, viewId) ?? throw new Exception($"View {viewId} not found");

    private Job ResolveJob(int projectId, int spaceId, int jobId)
        => _dataRepository.FindJob(projectId, spaceId, jobId) ?? throw new Exception($"Job {jobId} not found");

    private Edge ResolveEdge(int projectId, int spaceId, int edgeId)
        => _dataRepository.FindEdge(projectId, spaceId, edgeId) ?? throw new Exception($"Edge {edgeId} not found");

    private JobQueue ResolveQueue(int queueId)
        => _queueRepository.FindQueue(queueId) ?? throw new Exception($"Queue {queueId} not found");

    private static void TouchView(View view, User user)
    {
        view.UpdateDate = DateTime.Now;
        view.UpdatedBy = user;
    }

    #endregion

    #region Private helper methods

    /// <summary>
    /// Executes an asynchronous function that returns a value while holding the global lock.
    /// This method ensures thread safety for operations that modify data and return a result.
    /// </summary>
    /// <typeparam name="T">The return type of the function</typeparam>
    /// <param name="action">The asynchronous function to execute while holding the lock</param>
    /// <returns>The result of the action</returns>
    private async Task<T> ExecuteWithLock<T>(Func<Task<T>> action)
    {
        // Claim commands in call order, but never run synchronous repository or
        // filesystem work on the caller's synchronization context (e.g. Blazor).
        await _globalLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            _globalLock.Release();
        }
    }

    /// <summary>
    /// Executes an asynchronous function with no return value while holding the global lock.
    /// This method ensures thread safety for operations that modify data but don't return a result.
    /// </summary>
    /// <param name="action">The asynchronous function to execute while holding the lock</param>
    private Task ExecuteWithLock(Func<Task> action) => ExecuteWithLock(async () =>
    {
        await action().ConfigureAwait(false);
        return true;
    });

    private bool HasPendingExecution(Job job) =>
        job.Status == JobStatus.Waiting ||
        (job.Status.IsUnsettled() && job.Status != JobStatus.Clearing) ||
        _queueRepository.HasExecutionAttempt(job);

    private void EnsureNoPendingExecutions(IEnumerable<Job> jobs, string target, bool allowClearingDependents = false,
        bool allowWaitingDependents = false)
    {
        // Clearing owns the target's files, but does not consume its parents' outputs.
        // Other mutations (such as deleting a space) must still wait for clears to finish.
        bool CanWaitForParent(Job parent, Job child) =>
            allowWaitingDependents && parent.Status != JobStatus.Finished &&
            child.Status == JobStatus.Waiting && _queueRepository.IsWaitingForDependencies(child);

        // A dependency waiter cannot advance while its parent is unfinished. Do not
        // exempt Preparing/Queued attempts, which also project to the Waiting status.
        if (jobs.Any(job => job.Status == JobStatus.Clearing || HasPendingSessionExport(job) || HasPendingExecution(job) ||
                            job.GetChildren().Any(child =>
                                (HasPendingExecution(child) && !CanWaitForParent(job, child)) ||
                                (!allowClearingDependents && child.Status == JobStatus.Clearing))))
            throw new InvalidOperationException(
                $"{target} has pending execution work or active dependent jobs. Abort active jobs and wait for completion first.");
    }

    /// <summary>
    /// Completes a space edit, refreshes all derived layouts from the final graph,
    /// and publishes one space notification after releasing the command lock.
    /// Layout computers reuse cached results when their inputs have not changed.
    /// </summary>
    private async Task ExecuteSpaceChange(ReadOnlySpace space, Func<Task> action)
    {
        await ExecuteWithLock(async () =>
        {
            var originalSpace = ResolveSpace(space.Project.Id, space.Id);
            await action();
            originalSpace.UpdateLayouts();
            _dataRepository.MarkSpaceForSave(originalSpace);
        });

        await SpaceUpdated.InvokeHierarchy(space, GroupName.SpaceHierarchy(space.Project.Id, space.Id));
    }

    public async Task ResetDiagramLayout(ReadOnlyView view, ReadOnlyFolder? folder)
    {
        await ExecuteSpaceChange(view.Space, async () =>
        {
            View originalView = _dataRepository.FindView(view.Space.Project.Id, view.Space.Id, view.Id);
            Space originalSpace = originalView.Space;

            if (folder != null)
            {
                var originalFolder = originalView.FindFolder(folder.Id);
                originalFolder?.ResetDiagramLayout(originalSpace);
            }
            else
            {
                originalView.ResetDiagramLayout(originalSpace);
            }
        });

        await ViewUpdated.InvokeHierarchy(view, GroupName.ViewHierarchy(view.Space.Project.Id, view.Space.Id, view.Id));
    }

    public async Task ResetFactoryInstanceDiagramLayout(ReadOnlyFactoryInstance instance)
    {
        await ExecuteSpaceChange(instance.Space, async () =>
        {
            var originalSpace = ResolveSpace(instance.Space.Project.Id, instance.Space.Id);
            var originalInst = originalSpace.FindFactoryInstance(instance.Id)
                ?? throw new Exception($"Factory instance {instance.Id} not found");

            originalInst.ResetDiagramLayout(originalSpace);
        });

        await FactoryInstanceUpdated.InvokeHierarchy(instance,
            GroupName.FactoryInstanceHierarchy(instance.Space.Project.Id, instance.Space.Id, instance.Id));
    }

    #endregion

    #region Find methods

    /// <summary>
    /// Finds a project by its unique identifier.
    /// </summary>
    /// <param name="projectId">The unique identifier of the project to find</param>
    /// <returns>A read-only wrapper of the found project, or null if no project with the specified ID exists</returns>
    public ReadOnlyProject FindProject(int projectId)
    {
        var project = _dataRepository.FindProject(projectId);
        return project?.AsReadOnly();
    }

    /// <summary>
    /// Finds a user by their unique identifier.
    /// </summary>
    /// <param name="userId">The unique identifier of the user to find</param>
    /// <returns>A read-only wrapper of the found user, or null if no user with the specified ID exists</returns>
    public ReadOnlyUser FindUser(int userId)
    {
        var user = _userRepository.FindUser(userId);
        return user?.AsReadOnly();
    }

    /// <summary>
    /// Finds a user by their username.
    /// </summary>
    /// <param name="username">The username of the user to find</param>
    /// <returns>A read-only wrapper of the found user, or null if no user with the specified username exists</returns>
    public ReadOnlyUser FindUser(string username)
    {
        var user = _userRepository.FindUser(username);
        return user?.AsReadOnly();
    }

    /// <summary>
    /// Finds a space by its project and space identifiers.
    /// </summary>
    /// <param name="projectId">The unique identifier of the project containing the space</param>
    /// <param name="spaceId">The unique identifier of the space to find within the project</param>
    /// <returns>A read-only wrapper of the found space, or null if no space with the specified IDs exists</returns>
    public ReadOnlySpace FindSpace(int projectId, int spaceId)
    {
        var space = _dataRepository.FindSpace(projectId, spaceId);
        return space?.AsReadOnly();
    }

    /// <summary>
    /// Finds a job by its project, space, and job identifiers.
    /// </summary>
    /// <param name="projectId">The unique identifier of the project containing the job</param>
    /// <param name="spaceId">The unique identifier of the space containing the job</param>
    /// <param name="jobId">The unique identifier of the job to find within the space</param>
    /// <returns>A read-only wrapper of the found job, or null if no job with the specified IDs exists</returns>
    public ReadOnlyJob FindJob(int projectId, int spaceId, int jobId)
    {
        var job = _dataRepository.FindJob(projectId, spaceId, jobId);
        return job?.AsReadOnly();
    }

    /// <summary>
    /// Finds an edge by its project, space, and edge identifiers.
    /// </summary>
    /// <param name="projectId">The unique identifier of the project containing the edge</param>
    /// <param name="spaceId">The unique identifier of the space containing the edge</param>
    /// <param name="edgeId">The unique identifier of the edge to find within the space</param>
    /// <returns>A read-only wrapper of the found edge, or null if no edge with the specified IDs exists</returns>
    public ReadOnlyEdge FindEdge(int projectId, int spaceId, int edgeId)
    {
        var edge = _dataRepository.FindEdge(projectId, spaceId, edgeId);
        return edge?.AsReadOnly();
    }

    /// <summary>
    /// Finds a view by its project, space, and view identifiers.
    /// </summary>
    /// <param name="projectId">The unique identifier of the project containing the view</param>
    /// <param name="spaceId">The unique identifier of the space containing the view</param>
    /// <param name="viewId">The unique identifier of the view to find within the space</param>
    /// <returns>A read-only wrapper of the found view, or null if no view with the specified IDs exists</returns>
    public ReadOnlyView FindView(int projectId, int spaceId, int viewId)
    {
        var view = _dataRepository.FindView(projectId, spaceId, viewId);
        return view?.AsReadOnly();
    }

    /// <summary>
    /// Finds a cluster queue by its unique identifier.
    /// </summary>
    /// <param name="queueId">The unique identifier of the cluster queue to find</param>
    /// <returns>A read-only wrapper of the found cluster queue, or null if no queue with the specified ID exists</returns>
    public ReadOnlyJobQueue FindClusterQueue(int queueId)
    {
        var queue = _queueRepository.FindQueue(queueId);
        return queue?.AsReadOnly();
    }

    #endregion

    /// <summary>
    /// Stops execution monitoring and terminates Relay-owned work.
    /// </summary>
    public async Task ShutdownAsync()
    {
        await _queueRepository.ShutdownAsync();
        WarpSessions.Dispose();
        WarpTomoSessions.Dispose();
        // Measurements wait up to a few minutes to be written; don't lose them on a normal shutdown.
        FlushChanges();
    }
}
