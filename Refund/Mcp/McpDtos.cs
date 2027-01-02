namespace Refund.Mcp;

/// <summary>Serializable shapes returned by the read-only MCP tools.</summary>
public record ProjectDto(int Id, string Alias, string Role, string? Emoji, string? Notes);
public record SpaceDto(int Id, string Alias, string? Emoji, string? Notes);
public record JobDto(int Id, string Alias, string TypeName, string Status, string? Notes = null);

/// <summary>A job's configured value for one parameter.</summary>
public record JobParamDto(string Name, object? Value, bool Advanced);

/// <summary>The job/port on the other end of an edge.</summary>
/// <param name="SelectedClasses">For inputs from multi-class sources: the class IDs the job receives, repeated as
/// often as selected. Null when the source carries no classes or they are not known yet.</param>
public record JobConnectionDto(int JobId, string PortName, IReadOnlyList<int>? SelectedClasses = null);

/// <summary>A job port and the ports it is connected to (upstream for inputs, downstream for outputs).</summary>
public record JobPortDto(string Name, string ResourceType, IReadOnlyList<JobConnectionDto> ConnectedTo);

public record JobDetailDto(
    int Id,
    string Alias,
    string TypeName,
    string TypeGuid,
    string Status,
    IReadOnlyList<JobParamDto> Parameters,
    IReadOnlyList<JobPortDto> Inputs,
    IReadOnlyList<JobPortDto> Outputs,
    JobPoolDto? Pool = null,
    JobRemovalDto? Removal = null,
    string? Notes = null);

/// <summary>A clear or delete of the job's files in progress: its phase, and the files deleted of those counted (Total is
/// null while the phase has no count).</summary>
public record JobRemovalDto(string? Phase, long Done, long? Total);

/// <summary>Current attempt's worker target and observations, separate from future-run parameters. The counts are
/// sums over the attempt's worker groups; Groups lists each one.</summary>
public record JobPoolDto(int DesiredSize, int Running, int Pending, int Stopping, int Submitted, bool CanResize, int Unknown,
    IReadOnlyList<JobPoolGroupDto> Groups);
/// <summary>One worker group of the current attempt; resize_job_pool accepts targets from MinimumSize up.</summary>
public record JobPoolGroupDto(string Name, int DesiredSize, int MinimumSize, int Running, int Pending, int Stopping, int Unknown, int Submitted);
/// <summary>A downloadable result artifact of a job at a given iteration.
/// (Port, Name, Iteration) is the key passed to get_job_result_link.</summary>
public record JobResultDto(string Port, string Name, string Description, int Iteration);

/// <summary>A snapshot of a job's log stream tail. Exists=false when the job has not produced
/// that stream yet (distinct from an empty file).</summary>
public record JobLogDto(bool Exists, int Lines, string Text);

/// <summary>A snapshot of a job's cleaned per-iteration log tail (Relay's processed log, distinct from
/// raw stdout). Iteration is the iteration actually read — resolved to the latest available when the
/// caller didn't specify one, or -1 when no log exists.</summary>
public record JobIterationLogDto(bool Exists, int Iteration, int Lines, string Text);

/// <summary>An absolute download URL for one named job result.</summary>
public record ResultLinkDto(string Name, string FileName, string Url);

public record JobTypeParamDto(string Name, string Label, string Type, string? Help, bool Advanced);

/// <summary>Lean job-type listing entry. Category is the full context-menu path, e.g.
/// "Tilt-series.Reconstruction.Map". Call get_job_type for parameters and ports.</summary>
public record JobTypeSummaryDto(string TypeGuid, string TypeName, string Category);

/// <summary>A declared port on a job type. MinItems/MaxItems are set for inputs, null for outputs.</summary>
public record JobTypePortDto(string Name, string Alias, string ResourceType, int? MinItems, int? MaxItems);

/// <summary>Full detail for one job type: parameter schema plus input/output ports.</summary>
public record JobTypeDetailDto(
    string TypeGuid,
    string TypeName,
    string Category,
    IReadOnlyList<JobTypeParamDto> Parameters,
    IReadOnlyList<JobTypePortDto> Inputs,
    IReadOnlyList<JobTypePortDto> Outputs);

/// <summary>A job queue the agent may target with queue_job. Type is "local" or "cluster".</summary>
public record QueueDto(int Id, string Alias, string Type);

/// <summary>A view within a space; create_job targets a view by id.</summary>
public record ViewDto(int Id, string Alias, string? Emoji, string? Notes);

/// <summary>Result of a create_* tool.</summary>
public record CreatedDto(int Id, string Alias);

/// <summary>Generic success result for mutating tools without a created entity.</summary>
public record OkDto(bool Ok);
