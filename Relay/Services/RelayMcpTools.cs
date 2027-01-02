using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Mcp;
using Refund.Services.Core.DataManager;
using Refund.Utils;

namespace Relay.Services;

/// <summary>
/// MCP tools exposing the calling user's Relay data. Every method resolves the current user from
/// the authenticated principal and returns only data that user can see; mutating tools additionally
/// check the token's per-tier <see cref="AccessLevel"/> grants (stashed by the Pat auth handler).
/// </summary>
[McpServerToolType]
public class RelayMcpTools(IHttpContextAccessor contextAccessor, DataManager dataManager, Refund.Services.FileService fileService)
{
    private ReadOnlyUser CurrentUser()
    {
        var username = contextAccessor.HttpContext?.User?.Identity?.Name
            ?? throw new InvalidOperationException("No authenticated user.");
        return dataManager.FindUser(username)
            ?? throw new InvalidOperationException("Authenticated user not found.");
    }

    private PatGrants Grants() =>
        contextAccessor.HttpContext?.Items["PatGrants"] is PatGrants g
            ? g
            : new PatGrants(AccessLevel.None, AccessLevel.None, AccessLevel.None);

    private bool Can(PermTier tier, AccessLevel level) => PatAuthorization.Allows(Grants(), tier, level);

    private void Require(PermTier tier, AccessLevel level)
    {
        if (!Can(tier, level))
            throw new McpException($"This token lacks {level} access for {tier} operations.");
    }

    /// <summary>
    /// Runs a DataManager mutation and surfaces its (business-rule) exception message to the agent.
    /// DataManager throws plain exceptions for validation/state errors; the MCP host masks
    /// non-McpException messages with a generic string, so we re-wrap them as McpException.
    /// </summary>
    private static async Task<T> Invoke<T>(Func<Task<T>> op)
    {
        try { return await op(); }
        catch (McpException) { throw; }
        catch (Exception ex) { throw new McpException(ex.Message); }
    }

    private static async Task Invoke(Func<Task> op)
    {
        try { await op(); }
        catch (McpException) { throw; }
        catch (Exception ex) { throw new McpException(ex.Message); }
    }

    // ---- Read tools ---------------------------------------------------------

    [McpServerTool(Name = "list_projects"), Description("List the projects the current user can access.")]
    public IReadOnlyList<ProjectDto> ListProjects()
    {
        var user = CurrentUser();
        if (!Can(PermTier.Project, AccessLevel.Read)) return [];
        return dataManager.GetUserProjects(user)
            .Select(p => RelayMcpProjections.ToDto(p, user.Id))
            .ToList();
    }

    [McpServerTool(Name = "list_spaces"), Description("List the spaces in a project the current user can access.")]
    public IReadOnlyList<SpaceDto> ListSpaces(
        [Description("The project id.")] int projectId)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Space, AccessLevel.Read)) return [];
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        if (project == null) return [];
        return project.Spaces.Select(RelayMcpProjections.ToDto).ToList();
    }

    [McpServerTool(Name = "list_views"), Description("List the views in a space; create_job targets a view by id.")]
    public IReadOnlyList<ViewDto> ListViews(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Space, AccessLevel.Read)) return [];
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) return [];
        return space.Views.Select(RelayMcpProjections.ToDto).ToList();
    }

    [McpServerTool(Name = "list_jobs"), Description("List the jobs in a space, with their status.")]
    public IReadOnlyList<JobDto> ListJobs(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return [];
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        var space = project?.FindSpace(spaceId);
        if (space == null) return [];
        return space.Jobs.Select(RelayMcpProjections.ToDto).ToList();
    }

    [McpServerTool(Name = "get_job"), Description("Get details for a single job.")]
    public JobDetailDto? GetJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return null;
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        var job = project?.FindSpace(spaceId)?.FindJob(jobId);
        return job == null ? null : RelayMcpProjections.ToDetailDto(job);
    }

    private JobLogDto ReadJobLog(int projectId, int spaceId, int jobId, int lines, bool stdout)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return new JobLogDto(false, 0, "");
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) return new JobLogDto(false, 0, "");

        int clamped = Math.Clamp(lines, 1, 1000);
        string path = Path.Combine(job.DirectoryPath, stdout ? job.NameStdOut : job.NameStdErr);
        if (!File.Exists(path)) return new JobLogDto(false, 0, "");

        string[] tail = JobTools.ReadLogTail(path, clamped);
        return new JobLogDto(true, tail.Length, string.Join("\n", tail));
    }

    [McpServerTool(Name = "get_job_stdout"), Description("Get the last N lines of a job's stdout (progress-bar lines collapsed to their final state).")]
    public JobLogDto GetJobStdout(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Max lines to return (default 100, max 1000).")] int lines = 100)
        => ReadJobLog(projectId, spaceId, jobId, lines, stdout: true);

    [McpServerTool(Name = "get_job_stderr"), Description("Get the last N lines of a job's stderr (progress-bar lines collapsed to their final state).")]
    public JobLogDto GetJobStderr(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Max lines to return (default 100, max 1000).")] int lines = 100)
        => ReadJobLog(projectId, spaceId, jobId, lines, stdout: false);

    [McpServerTool(Name = "get_job_log"), Description("Get the last N lines of a job's cleaned per-iteration log (Relay's processed log, distinct from raw stdout; available for jobs that have no raw stdout). Defaults to the latest available iteration.")]
    public JobIterationLogDto GetJobLog(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Optional iteration; omit for the latest available iteration.")] int? iteration = null,
        [Description("Max lines to return (default 100, max 1000).")] int lines = 100)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return new JobIterationLogDto(false, -1, 0, "");
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) return new JobIterationLogDto(false, -1, 0, "");

        int iter = iteration ?? job.LogsAvailableIteration;
        if (iter < 0) return new JobIterationLogDto(false, -1, 0, "");

        int clamped = Math.Clamp(lines, 1, 1000);
        string path = job.LogFilePath(iter);
        if (!File.Exists(path)) return new JobIterationLogDto(false, iter, 0, "");

        string[] tail = JobTools.ReadLogTail(path, clamped);
        return new JobIterationLogDto(true, iter, tail.Length, string.Join("\n", tail));
    }

    // Collects (portName, downloadable) pairs for a job at one iteration. A single failing port is
    // skipped rather than failing the whole listing (mirrors JobProperties.UpdateResults in the UI).
    private static List<(string Port, Downloadable Downloadable)> EnumerateDownloadables(ReadOnlyJob job, int iteration)
    {
        var result = new List<(string, Downloadable)>();
        foreach (var port in job.PortsOut.Values)
        {
            try
            {
                var downloadables = port.GetResource(iteration)?.GetDownloadables();
                if (downloadables == null) continue;
                foreach (var d in downloadables)
                    result.Add((port.Name, d));
            }
            catch { /* skip this port */ }
        }
        return result;
    }

    [McpServerTool(Name = "list_job_results"), Description("List a job's downloadable results for an iteration (default: the latest iteration with results).")]
    public IReadOnlyList<JobResultDto> ListJobResults(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Optional iteration; omit for the latest iteration with results.")] int? iteration = null)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return [];
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) return [];

        int iter = RelayMcpProjections.ResolveResultIteration(iteration, job.LogsAvailableIteration, job.HasResultFilesForIteration);
        if (iter < 0) return [];
        if (job.HasBeenCleaned && !job.HasResultFilesForIteration(iter))
            throw new McpException($"Iteration {iter}'s result files were removed when the job's intermediate files were cleaned.");

        return EnumerateDownloadables(job, iter)
            .Select(x => RelayMcpProjections.ToResultDto(x.Port, x.Downloadable, iter))
            .ToList();
    }

    [McpServerTool(Name = "get_job_result_link"), Description("Get an absolute download URL for one named result of a job (see list_job_results).")]
    public ResultLinkDto? GetJobResultLink(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("The output port name (from list_job_results).")] string port,
        [Description("The result name (from list_job_results).")] string name,
        [Description("Optional iteration; omit for the latest iteration with results.")] int? iteration = null)
    {
        var user = CurrentUser();
        if (!Can(PermTier.Job, AccessLevel.Read)) return null;
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");

        int iter = RelayMcpProjections.ResolveResultIteration(iteration, job.LogsAvailableIteration, job.HasResultFilesForIteration);
        if (iter < 0) throw new McpException("Job has no results.");
        if (job.HasBeenCleaned && !job.HasResultFilesForIteration(iter))
            throw new McpException($"Iteration {iter}'s result files were removed when the job's intermediate files were cleaned.");

        var match = RelayMcpProjections.MatchDownloadable(EnumerateDownloadables(job, iter), port, name);
        if (match == null) throw new McpException($"No result named '{name}' on port '{port}' for iteration {iter}.");

        string fileName = match.GetFileName(projectId, spaceId);
        string relative = fileService.GetDownloadUrl(match.ServerPath, fileName);
        var request = contextAccessor.HttpContext?.Request;
        string url = request != null ? $"{request.Scheme}://{request.Host}{relative}" : relative;
        return new ResultLinkDto(match.Name, fileName, url);
    }

    [McpServerTool(Name = "list_job_types"), Description("List all job types (guid, name, and full context-menu category path). Call get_job_type for a type's parameters and ports.")]
    public IReadOnlyList<JobTypeSummaryDto> ListJobTypes()
    {
        _ = CurrentUser(); // require authentication
        return RelayMcpProjections.BuildJobTypeSummaries();
    }

    [McpServerTool(Name = "get_job_type"), Description("Get the parameter schema and input/output ports for a single job type.")]
    public JobTypeDetailDto? GetJobType(
        [Description("The job type guid (from list_job_types).")] string typeGuid)
    {
        _ = CurrentUser(); // require authentication
        return RelayMcpProjections.BuildJobTypeDetail(typeGuid);
    }

    [McpServerTool(Name = "list_queues"), Description("List job queues available for queue_job (local and cluster).")]
    public IReadOnlyList<QueueDto> ListQueues()
    {
        _ = CurrentUser(); // require authentication
        var result = new List<QueueDto> { RelayMcpProjections.ToDto(dataManager.LocalQueue) };
        result.AddRange(dataManager.ClusterQueues.Select(RelayMcpProjections.ToDto));
        return result;
    }

    // ---- Project / space mutation tools -------------------------------------

    [McpServerTool(Name = "create_project"), Description("Create a new project owned by the current user.")]
    public async Task<CreatedDto> CreateProject(
        [Description("Optional project name/alias.")] string? alias = null,
        [Description("Optional emoji shown on the project card, e.g. \"🧊\".")] string? emoji = null,
        [Description("Optional notes or description for the project.")] string? notes = null)
    {
        var user = CurrentUser();
        Require(PermTier.Project, AccessLevel.EditRun);
        Project? template = null;
        if (!string.IsNullOrWhiteSpace(alias) || !string.IsNullOrWhiteSpace(emoji) || !string.IsNullOrWhiteSpace(notes))
        {
            template = new Project();
            if (!string.IsNullOrWhiteSpace(alias)) template.Alias = alias;
            if (!string.IsNullOrWhiteSpace(emoji)) template.HeroImage = emoji;
            if (!string.IsNullOrWhiteSpace(notes)) template.Notes = notes;
        }
        var project = await Invoke(() => dataManager.CreateProject(user, template));
        return new CreatedDto(project.Id, project.Alias);
    }

    [McpServerTool(Name = "delete_project"), Description("Delete a project and everything in it.")]
    public async Task<OkDto> DeleteProject(
        [Description("The project id.")] int projectId)
    {
        var user = CurrentUser();
        Require(PermTier.Project, AccessLevel.Manage);
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        if (project == null) throw new McpException($"Project {projectId} not found.");
        await Invoke(() => dataManager.DeleteProject(project));
        return new OkDto(true);
    }

    [McpServerTool(Name = "create_space"), Description("Create a new space in a project. The space directory must already exist and be writable.")]
    public async Task<CreatedDto> CreateSpace(
        [Description("The project id.")] int projectId,
        [Description("Absolute path to the directory on disk where this space's data will be stored. Must already exist and be writable.")] string rootDirectory,
        [Description("Optional space name/alias.")] string? alias = null,
        [Description("Optional emoji shown on the space card, e.g. \"🏖️\".")] string? emoji = null,
        [Description("Optional notes or description for the space.")] string? notes = null)
    {
        var user = CurrentUser();
        Require(PermTier.Space, AccessLevel.EditRun);
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        if (project == null) throw new McpException($"Project {projectId} not found.");
        if (string.IsNullOrWhiteSpace(rootDirectory)) throw new McpException("rootDirectory is required.");
        if (!Directory.Exists(rootDirectory)) throw new McpException($"Directory does not exist: {rootDirectory}");
        // Refuse if a space.relay already exists in this directory — creating here would clobber it.
        // (The UI distinguishes "reconnect" from "already connected"; for the API, both are errors:
        // use reconnect_space to attach an existing space file, or choose an empty directory.)
        string spaceFilePath = Path.Combine(rootDirectory, "space.relay");
        if (File.Exists(spaceFilePath))
        {
            bool alreadyConnected = dataManager.Projects.Any(p =>
                p.Spaces.Any(s => Path.GetFullPath(Path.Combine(s.RootDirectory, "space.relay")) ==
                                  Path.GetFullPath(spaceFilePath)));
            if (alreadyConnected)
                throw new McpException($"A Relay space already exists in that directory and is connected to a project. Choose a different directory.");
            throw new McpException($"A disconnected Relay space already exists in that directory (space.relay found). Use reconnect_space to attach it, or choose an empty directory.");
        }
        var template = new Space { RootDirectory = rootDirectory };
        if (!string.IsNullOrWhiteSpace(alias)) template.Alias = alias;
        if (!string.IsNullOrWhiteSpace(emoji)) template.HeroImage = emoji;
        if (!string.IsNullOrWhiteSpace(notes)) template.Notes = notes;
        var space = await Invoke(() => dataManager.CreateSpace(user, project, template));
        // Mirror the GUI's space-creation flow: a space needs a default view before jobs can be
        // placed in it (create_job targets a view), and DataManager.CreateSpace makes none.
        var viewEmoji = string.IsNullOrWhiteSpace(emoji) ? "🪟" : emoji;
        await Invoke(() => dataManager.CreateView(user, space, new View { Alias = "View 1", HeroImage = viewEmoji }));
        return new CreatedDto(space.Id, space.Alias);
    }

    [McpServerTool(Name = "reconnect_space"), Description("Attach an existing space (a directory that already contains a space.relay file) to a project. Any jobs that were left running at disconnect time are marked as Failed.")]
    public async Task<CreatedDto> ReconnectSpace(
        [Description("The project id.")] int projectId,
        [Description("Absolute path to the space.relay file, or to the directory that contains it.")] string path)
    {
        var user = CurrentUser();
        Require(PermTier.Space, AccessLevel.EditRun);
        var project = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId);
        if (project == null) throw new McpException($"Project {projectId} not found.");
        if (string.IsNullOrWhiteSpace(path)) throw new McpException("path is required.");
        // Accept either the directory or the file itself.
        string spacePath = Path.GetFileName(path).Equals("space.relay", StringComparison.OrdinalIgnoreCase)
            ? path
            : Path.Combine(path, "space.relay");
        if (!File.Exists(spacePath)) throw new McpException($"No space.relay file found at: {spacePath}");
        // Refuse if already connected to any project.
        bool alreadyConnected = dataManager.Projects.Any(p =>
            p.Spaces.Any(s => Path.GetFullPath(Path.Combine(s.RootDirectory, "space.relay")) ==
                              Path.GetFullPath(spacePath)));
        if (alreadyConnected)
            throw new McpException("That space is already connected to a project.");
        var space = await Invoke(() => dataManager.ReconnectSpace(user, project, spacePath));
        return new CreatedDto(space.Id, space.Alias);
    }

    [McpServerTool(Name = "create_view"), Description("Create a new view in a space. Views are visual canvases that hold jobs; create_job targets a view by id.")]
    public async Task<CreatedDto> CreateView(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("Optional view name/alias.")] string? alias = null,
        [Description("Optional emoji shown on the view tab, e.g. \"🪟\".")] string? emoji = null,
        [Description("Optional notes or description for the view.")] string? notes = null)
    {
        var user = CurrentUser();
        Require(PermTier.Space, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found in project {projectId}.");
        var template = new View();
        if (!string.IsNullOrWhiteSpace(alias)) template.Alias = alias;
        if (!string.IsNullOrWhiteSpace(emoji)) template.HeroImage = emoji;
        if (!string.IsNullOrWhiteSpace(notes)) template.Notes = notes;
        var view = await Invoke(() => dataManager.CreateView(user, space, template));
        return new CreatedDto(view.Id, view.Alias);
    }

    [McpServerTool(Name = "delete_space"), Description("Delete a space and everything in it.")]
    public async Task<OkDto> DeleteSpace(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId)
    {
        var user = CurrentUser();
        Require(PermTier.Space, AccessLevel.Manage);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found.");
        await Invoke(() => dataManager.DeleteSpace(user, space));
        return new OkDto(true);
    }

    // ---- Job lifecycle tools ------------------------------------------------

    [McpServerTool(Name = "create_job"), Description("Create a job of the given type in a space's view.")]
    public async Task<CreatedDto> CreateJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The view id (from list_views).")] int viewId,
        [Description("The job type guid (from list_job_types).")] string typeGuid)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        var view = space?.FindView(viewId);
        if (view == null) throw new McpException($"View {viewId} not found in space {spaceId}.");
        var job = await Invoke(() => dataManager.CreateJob(user, view, typeGuid));
        return new CreatedDto(job.Id, job.AliasOrId);
    }

    [McpServerTool(Name = "configure_job"), Description("Set one or more parameter values on a job (see list_job_types for names).")]
    public async Task<OkDto> ConfigureJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Map of parameter name to value.")] Dictionary<string, JsonElement> parameters)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");

        IReadOnlyList<(System.Reflection.PropertyInfo Prop, object? Value)> assignments;
        try { assignments = RelayMcpParameterPatch.Resolve(job.GetOriginalType(), parameters); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }

        await Invoke(() => dataManager.UpdateJobParameters(user, job, j =>
        {
            foreach (var (prop, value) in assignments) prop.SetValue(j, value);
        }));
        return new OkDto(true);
    }

    [McpServerTool(Name = "update_job_info"), Description("Set a job's alias (display name) and/or notes, e.g. to record what an A/B test arm changes. Omit a field to leave it unchanged; pass an empty string to clear it. Notes replace the existing text, so read them with get_job and append when preserving earlier content. Works on running and queued jobs; it does not affect execution.")]
    public async Task<OkDto> UpdateJobInfo(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("New alias, or empty to clear. Omit to keep the current one.")] string? alias = null,
        [Description("New notes, or empty to clear. Omit to keep the current ones.")] string? notes = null)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        if (alias == null && notes == null) throw new McpException("Provide alias and/or notes.");
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");

        await Invoke(() => dataManager.UpdateJob(user, job, j =>
        {
            if (alias != null) j.Alias = alias.Trim();
            if (notes != null) j.Notes = notes;
        }));
        return new OkDto(true);
    }

    [McpServerTool(Name = "resize_job_pool"), Description("Set the worker count of one worker group of a running pooled job. A group's count cannot go below its minimum: at least 1 for a job's first group, while later groups declare their own, which may be 0 (get_job's Pool.Groups lists each group's MinimumSize). Excess workers are canceled immediately, without waiting for their tasks to finish. Changes only the current run; a target above the group's highest so far adds that many workers' share of the group's submission limit; shrinking and growing back adds none. Use get_job to inspect the current pool.")]
    public async Task<OkDto> ResizeJobPool(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Desired number of workers in the group, at least the group's minimum.")] int desiredSize,
        [Description("The worker group to resize, by name. Omit it for a job with one worker group.")] string group = null)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        await Invoke(() => dataManager.ResizeJobPool(user, job, desiredSize, group));
        return new OkDto(true);
    }

    [McpServerTool(Name = "abort_job"), Description("Abort a running or queued job.")]
    public async Task<OkDto> AbortJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        await Invoke(() => dataManager.AbortJob(user, job));
        return new OkDto(true);
    }

    [McpServerTool(Name = "delete_job"), Description("Delete a job.")]
    public async Task<OkDto> DeleteJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.Manage);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        await Invoke(() => dataManager.DeleteJob(user, job));
        return new OkDto(true);
    }

    [McpServerTool(Name = "clone_job"), Description("Clone a job (copies parameters and input connections) into a view.")]
    public async Task<CreatedDto> CloneJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id to clone.")] int jobId,
        [Description("Optional target view id (from list_views); omit for the space's first view.")] int? viewId = null)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found.");
        var job = space.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        var view = viewId.HasValue ? space.FindView(viewId.Value) : space.Views.FirstOrDefault();
        if (view == null)
            throw new McpException(viewId.HasValue ? $"View {viewId} not found in space {spaceId}." : $"Space {spaceId} has no views.");
        var clone = await Invoke(() => dataManager.CloneJob(user, job, view));
        return new CreatedDto(clone.Id, clone.AliasOrId);
    }

    [McpServerTool(Name = "clear_job"), Description("Clear a job's results and reset it to Building (keeps its parameters).")]
    public async Task<OkDto> ClearJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.Manage);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        await Invoke(() => dataManager.ClearJob(user, job));
        return new OkDto(true);
    }

    // ---- Edge + queue tools -------------------------------------------------

    [McpServerTool(Name = "connect_jobs"), Description("Connect an output port of one job to an input port of another.")]
    public async Task<OkDto> ConnectJobs(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("Source (upstream) job id.")] int fromJobId,
        [Description("Source output port name.")] string fromPort,
        [Description("Target (downstream) job id.")] int toJobId,
        [Description("Target input port name.")] string toPort)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        var fromJob = space?.FindJob(fromJobId);
        var toJob = space?.FindJob(toJobId);
        if (space == null || fromJob == null || toJob == null) throw new McpException("Space or job not found.");
        if (!fromJob.PortsOut.TryGetValue(fromPort, out var outPort)) throw new McpException($"Output port '{fromPort}' not found on job {fromJobId}.");
        if (!toJob.PortsIn.TryGetValue(toPort, out var inPort)) throw new McpException($"Input port '{toPort}' not found on job {toJobId}.");
        await Invoke(() => dataManager.CreateEdge(space, outPort, inPort));
        return new OkDto(true);
    }

    [McpServerTool(Name = "select_input_classes"), Description(
        "Choose which classes of a multi-class source (e.g. 3D classes or their particles) an input receives. " +
        "Classes are one-based IDs; counts above 1 repeat a map, e.g. for supervised classification, and particle " +
        "inputs only distinguish 0 (excluded) from included. Classes not listed get 'unlisted'. Omit counts and " +
        "leave unlisted at 1 to pass every class once. The target job must be in Building.")]
    public async Task<OkDto> SelectInputClasses(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("Source (upstream) job id.")] int fromJobId,
        [Description("Source output port name.")] string fromPort,
        [Description("Target (downstream) job id.")] int toJobId,
        [Description("Target input port name.")] string toPort,
        [Description("Class ID → count, e.g. {\"1\": 0, \"3\": 2}.")] Dictionary<string, int>? counts = null,
        [Description("Count for classes not listed in counts.")] int unlisted = 1)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found.");
        var edge = space.Edges.FirstOrDefault(e =>
            e.Source.Job.Id == fromJobId && e.Source.Name == fromPort &&
            e.Target.Job.Id == toJobId && e.Target.Name == toPort);
        if (edge == null) throw new McpException("No such edge.");
        ClassSelection selection;
        try
        {
            var parsed = (counts ?? new()).ToDictionary(
                p => int.Parse(p.Key, System.Globalization.CultureInfo.InvariantCulture), p => p.Value);
            selection = parsed.Count == 0 && unlisted == 1 ? null : new ClassSelection(parsed, unlisted);
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            throw new McpException($"Invalid class selection: {e.Message}");
        }
        await Invoke(() => dataManager.UpdateEdgeClassSelection(edge, selection));
        return new OkDto(true);
    }

    [McpServerTool(Name = "disconnect_jobs"), Description("Remove the edge between two job ports.")]
    public async Task<OkDto> DisconnectJobs(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("Source (upstream) job id.")] int fromJobId,
        [Description("Source output port name.")] string fromPort,
        [Description("Target (downstream) job id.")] int toJobId,
        [Description("Target input port name.")] string toPort)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found.");
        var edge = space.Edges.FirstOrDefault(e =>
            e.Source.Job.Id == fromJobId && e.Source.Name == fromPort &&
            e.Target.Job.Id == toJobId && e.Target.Name == toPort);
        if (edge == null) throw new McpException("No such edge.");
        await Invoke(() => dataManager.DeleteEdge(edge));
        return new OkDto(true);
    }

    [McpServerTool(Name = "select_3d_classes"), Description("Select classes of a finished 3D classification or initial-model job (Class3D, Initial reference, Beam 3D classification, Beam initial model), as the 'export classes' button does in the UI. Creates and runs a '3D class selection' job next to it; when that finishes, use list_job_results / get_job_result_link on it to download the selected maps (half-maps, average map) and use its Particles output downstream for the selected particles.")]
    public async Task<CreatedDto> Select3DClasses(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The id of the 3D classification or initial-model job.")] int jobId,
        [Description("1-based class numbers to select, as numbered in the job's results (list_job_results shows 'Class N: ...'), as a comma-separated list and/or ranges: \"2\", \"1,3\" or \"2-4\". An initial model with a single class is \"1\".")] string classes,
        [Description("Optional iteration to select from; omit for the latest iteration with results. Beam initial-model jobs only allow their final iteration, and only from a run with Assign particles.")] int? iteration = null,
        [Description("Optional view id (from list_views); omit for the first view that shows the job.")] int? viewId = null)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var space = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId);
        if (space == null) throw new McpException($"Space {spaceId} not found.");
        var job = space.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");
        ReadOnlyView? view = null;
        if (viewId.HasValue)
        {
            view = space.FindView(viewId.Value);
            if (view == null) throw new McpException($"View {viewId} not found in space {spaceId}.");
        }
        int[] parsed;
        try { parsed = RelayMcpProjections.ParseClassList(classes); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }
        var created = await Invoke(() => dataManager.CreateClass3DSelection(user, job, parsed, iteration, view));
        return new CreatedDto(created.Id, created.AliasOrId);
    }

    [McpServerTool(Name = "queue_job"), Description("Queue a job to run. Omit queueId for the local queue; pass a cluster queue id from list_queues. A Warp session takes no queueId: it starts or resumes processing on its GPU worker queue, so first set PoolQueueId (an external GPU scheduler queue from list_queues) and NGpus with configure_job.")]
    public async Task<OkDto> QueueJob(
        [Description("The project id.")] int projectId,
        [Description("The space id.")] int spaceId,
        [Description("The job id.")] int jobId,
        [Description("Optional cluster queue id (from list_queues). Omit or -1 for local.")] int? queueId = null)
    {
        var user = CurrentUser();
        Require(PermTier.Job, AccessLevel.EditRun);
        var job = dataManager.GetUserProjects(user).FirstOrDefault(p => p.Id == projectId)?.FindSpace(spaceId)?.FindJob(jobId);
        if (job == null) throw new McpException($"Job {jobId} not found.");

        if (queueId is null or -1)
        {
            await Invoke(() => dataManager.QueueLocalJob(user, job));
        }
        else
        {
            var queue = dataManager.FindClusterQueue(queueId.Value);
            if (queue == null) throw new McpException($"Cluster queue {queueId} not found.");
            await Invoke(() => dataManager.QueueClusterJob(user, job, queue));
        }
        return new OkDto(true);
    }
}
