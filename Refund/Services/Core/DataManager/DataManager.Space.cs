using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.LiveSession;
using Serilog;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    #region Public methods for data manipulation

    /// <summary>
    /// Creates a new space within a project.
    /// </summary>
    /// <param name="user">The user creating the space</param>
    /// <param name="project">The project in which to create the space</param>
    /// <param name="template">Optional template space to copy properties from</param>
    /// <returns>A read-only wrapper of the created space</returns>
    /// <exception cref="Exception">Thrown if user or project cannot be found, or if space creation fails</exception>
    /// <remarks>
    /// This method handles both the data operation and dispatching the appropriate events.
    /// It creates a new space with a unique ID, optionally copying properties from a template,
    /// and raises events to notify subscribers about the new space.
    ///
    /// A space serves as a container for jobs and their connections, representing a complete
    /// data processing workflow. Each space is created with a default view that provides
    /// a visual representation of the job graph. The space has its own directory structure
    /// for storing job data and resources.
    /// </remarks>
    public async Task<ReadOnlySpace> CreateSpace(ReadOnlyUser user, ReadOnlyProject project, Space template = null)
    {
        ReadOnlySpace createdSpace = null;
        var roots = string.IsNullOrEmpty(template?.RootDirectory) ? null : await AttachedRoots(template.RootDirectory);
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalProject = ResolveProject(project.Id);
                if (roots != null) EnsureRootNotAttached(roots);

                Space newSpace = _dataRepository.CreateSpace(originalUser, originalProject, template);
                createdSpace = newSpace.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to create space for user {UserId} in project {ProjectId}", user.Id, project.Id);
                throw;
            }
        });

        // Raise events outside of lock
        await SpaceCreated.InvokeHierarchy(createdSpace, GroupName.SpaceHierarchy(project.Id, null));

        return createdSpace;
    }

    /// <summary>
    /// Reconnects an existing space from disk to a project.
    /// </summary>
    /// <param name="user">The user reconnecting the space</param>
    /// <param name="project">The project to reconnect the space to</param>
    /// <param name="spacePath">The path to the space file</param>
    /// <returns>A read-only wrapper of the reconnected space</returns>
    /// <exception cref="Exception">Thrown if user or project cannot be found, or if reconnection fails</exception>
    /// <remarks>
    /// This method loads a space from disk and adds it to the specified project.
    /// If the space ID conflicts with an existing space in the project, a new ID is assigned.
    /// The space retains all its jobs, connections, and other data, but is now associated with
    /// the specified project.
    /// </remarks>
    public async Task<ReadOnlySpace> ReconnectSpace(ReadOnlyUser user, ReadOnlyProject project, string spacePath)
    {
        ReadOnlySpace reconnectedSpace = null;
        var roots = string.IsNullOrEmpty(spacePath) ? null : await AttachedRoots(Path.GetDirectoryName(Path.GetFullPath(spacePath)) ?? "");
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalProject = ResolveProject(project.Id);
                if (roots != null) EnsureRootNotAttached(roots);

                // Delegate to the DataRepository to handle the actual reconnection
                Space space = _dataRepository.ReconnectSpace(originalUser, originalProject, spacePath, _userRepository.Users);
                foreach (var job in space.Jobs.Where(job =>
                             job.Status == JobStatus.Waiting || job.Status.IsUnsettled()))
                {
                    job.Status = JobStatus.Interrupted;
                    job.AddEvent(EventType.Interrupted, originalUser);
                }
                reconnectedSpace = space.AsReadOnly();
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to reconnect space from {SpacePath} for user {UserId} in project {ProjectId}", spacePath, user.Id, project.Id);
                throw;
            }
        });

        // Raise events outside of lock
        await SpaceCreated.InvokeHierarchy(reconnectedSpace, GroupName.SpaceHierarchy(project.Id, null));

        return reconnectedSpace;
    }

    /// <summary>
    /// Updates an existing space by applying the specified update action.
    /// </summary>
    /// <param name="user">The user updating the space</param>
    /// <param name="space">The space to update</param>
    /// <param name="updateAction">The action to apply to the space</param>
    /// <returns>A task that completes when the update operation is finished</returns>
    /// <exception cref="Exception">Thrown if user or space cannot be found, or if update fails</exception>
    /// <remarks>
    /// This method handles both the data operation and dispatching the appropriate events.
    /// The update action is applied to the mutable space object within a lock to ensure consistency.
    /// After the update, events are raised to notify all interested subscribers.
    ///
    /// Space updates typically involve modifying metadata such as the alias (display name),
    /// description, or other properties that don't affect the underlying job structure.
    /// More complex operations like adding or removing jobs are handled by specialized methods.
    /// </remarks>
    public async Task UpdateSpace(ReadOnlyUser user, ReadOnlySpace space, Action<Space> updateAction)
    {
        await ExecuteSpaceChange(space, async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);

                _dataRepository.UpdateSpace(originalUser, originalSpace, updateAction);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to update space {SpaceId} by user {UserId}", space.Id, user.Id);
                throw;
            }
        });
    }

    /// <summary>
    /// Deletes an existing space from a project.
    /// </summary>
    /// <param name="user">The user deleting the space</param>
    /// <param name="space">The space to delete</param>
    /// <returns>A task that completes when the delete operation is finished</returns>
    /// <exception cref="Exception">Thrown if user or space cannot be found, or if deletion fails</exception>
    /// <remarks>
    /// This method handles both the logical deletion in the data model and dispatching the appropriate events.
    /// The deletion occurs within a lock to ensure consistency. After deletion, events are raised to notify
    /// all interested subscribers.
    ///
    /// Deleting a space will remove all jobs, edges, and views contained within it. This operation
    /// is not reversible, and all data associated with the space (including job outputs and resources)
    /// will be permanently lost. The physical deletion of files is handled asynchronously to avoid
    /// blocking the UI during large space deletions.
    /// </remarks>
    public async Task DeleteSpace(ReadOnlyUser user, ReadOnlySpace space)
    {
        await ExecuteWithLock(async () =>
        {
            try
            {
                var originalUser = ResolveUser(user.Id);
                var originalSpace = ResolveSpace(space.Project.Id, space.Id);

                EnsureNoPendingExecutions(
                    originalSpace.Jobs,
                    $"Space {originalSpace.Alias}");

                foreach (var sessionJob in originalSpace.Jobs.OfType<LiveSessionJob>())
                    sessionJob.BeginSessionRemoval(this).Dispose();
                _dataRepository.DeleteSpace(originalUser, originalSpace);
            }
            catch (Exception e)
            {
                Log.ForContext<DataManager>().Error(e, "Failed to delete space {SpaceId} by user {UserId}", space.Id, user.Id);
                throw;
            }
        });

        // Raise events outside of lock
        await SpaceDeleted.InvokeHierarchy(space, GroupName.SpaceHierarchy(space.Project.Id, space.Id));
    }

    // Two spaces on one folder would run two copies of its jobs on the same files (two Warp sessions on one queue and
    // checkpoint), so a space is attached only to a folder no other space uses, compared through links. Resolving links
    // touches every attached space's file system, so it happens outside the command lock (one stale mount must not hold
    // up every command); under the lock, only spaces attached since are resolved.
    private sealed record RootCheck(string Root, Dictionary<string, string> Resolved);

    private async Task<RootCheck> AttachedRoots(string root)
    {
        var attached = await ExecuteWithLock(() => Task.FromResult(_dataRepository.Projects.SelectMany(p => p.Spaces)
            .Select(s => s.RootDirectory).Where(r => !string.IsNullOrEmpty(r)).Distinct().ToList()));
        return await Task.Run(() => new RootCheck(CanonicalDirectory(root), attached.ToDictionary(r => r, CanonicalDirectory)));
    }

    // Under the command lock.
    private void EnsureRootNotAttached(RootCheck check)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (_dataRepository.Projects.SelectMany(p => p.Spaces).Any(s => !string.IsNullOrEmpty(s.RootDirectory) && string.Equals(
                check.Resolved.TryGetValue(s.RootDirectory, out var resolved) ? resolved : CanonicalDirectory(s.RootDirectory), check.Root, comparison)))
            throw new InvalidOperationException("That folder is already used by a connected space.");
    }

    /// <summary>The folder's path with every symbolic link in it resolved, so two spellings of one folder compare equal.</summary>
    internal static string CanonicalDirectory(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (int hops = 0; hops < 64; hops++)
        {
            string root = Path.GetPathRoot(full) ?? "", current = root;
            FileSystemInfo target = null;
            foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                try { target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                if (target != null) break;
            }
            if (target == null) return full;
            // The rest of the path follows the link, and the target may go through links itself: start over from there.
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(target.FullName, Path.GetRelativePath(current, full))));
        }
        return full;
    }

    #endregion
}
