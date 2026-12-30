using System.Collections.ObjectModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.Utils;

namespace Refund.DataModel;

/// <summary>
/// Portable text form of a set of jobs and the connections into them. Jobs carry their parameters but
/// no run state. Connections between the copied jobs are always recreated; connections from parents
/// outside the set name their source space and are recreated only when pasting into that space.
/// </summary>
public sealed class JobGraphMarkup
{
    public const string FormatName = "relay-job-graph";
    public const int FormatVersion = 1;

    /// <summary>Copied jobs as blueprints, keyed by their ID in the source space.</summary>
    public List<Job> Jobs { get; } = new();

    /// <summary>Connections between copied jobs, as "jobId.portName" endpoints.</summary>
    public List<FactoryEdge> InternalEdges { get; } = new();

    /// <summary>Connections from jobs outside the copied set, which exist only in <see cref="Origin"/>.</summary>
    public List<MarkupExternalEdge> ExternalEdges { get; } = new();

    public MarkupOrigin Origin { get; private set; }

    /// <summary>Jobs that couldn't be read, such as types this Relay doesn't have. Any error blocks pasting.</summary>
    public List<string> Errors { get; } = new();

    #region Capture

    /// <summary>
    /// Captures jobs from one space with their parameters and incoming connections.
    /// </summary>
    public static JobGraphMarkup FromJobs(IReadOnlyCollection<Job> jobs)
    {
        if (jobs.Count == 0)
            throw new ArgumentException("Select at least one job.", nameof(jobs));
        var space = jobs.First().Space ?? throw new ArgumentException("Jobs must belong to a space.", nameof(jobs));
        if (jobs.Any(j => j.Space != space))
            throw new ArgumentException("All jobs must be in the same space.", nameof(jobs));

        var markup = new JobGraphMarkup { Origin = MarkupOrigin.For(space) };
        var copied = jobs.Select(j => j.Id).ToHashSet();

        foreach (var job in jobs)
        {
            var blueprint = Job.CreateBlueprint(job.TypeGuid, job);
            blueprint.Id = job.Id;
            blueprint.ClearProperties();
            blueprint.Status = JobStatus.Building;
            blueprint.FactoryInstanceId = null;
            markup.Jobs.Add(blueprint);

            foreach (var (portName, port) in job.PortsIn)
                foreach (var edge in port.Edges)
                {
                    var source = edge.Source.Job;
                    if (copied.Contains(source.Id))
                        markup.InternalEdges.Add(new FactoryEdge($"{source.Id}.{edge.Source.Name}",
                                                                 $"{job.Id}.{portName}", edge.ClassSelection));
                    else
                        markup.ExternalEdges.Add(new MarkupExternalEdge(job.Id, portName, source.Id, edge.Source.Name,
                                                                        source.QualifiedName, edge.ClassSelection));
                }
        }

        return markup;
    }

    #endregion

    #region Text form

    public string ToText()
    {
        var root = new JsonObject
        {
            ["Format"] = FormatName,
            ["Version"] = FormatVersion,
            ["Origin"] = Origin.ToJson(),
            ["Jobs"] = new JsonArray(Jobs.Select(WriteJob).ToArray()),
            ["Edges"] = new JsonArray(InternalEdges.Select(e => e.ToJson()).ToArray()),
            ["ExternalEdges"] = new JsonArray(ExternalEdges.Select(e => e.ToJson()).ToArray())
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonNode WriteJob(Job blueprint)
    {
        var node = Job.ToPolymorphicJson(blueprint);
        var job = node["Job"]!.AsObject();
        foreach (var key in RunStateKeys(blueprint.GetType()))
            job.Remove(key);
        return node;
    }

    /// <summary>
    /// Serialized job fields that describe a run or its bookkeeping rather than the job's parameters.
    /// </summary>
    private static IEnumerable<string> RunStateKeys(Type type)
    {
        yield return nameof(Job.Status);
        yield return nameof(Job.Events);
        yield return nameof(Job.FactoryInstanceId);
        yield return "UpdatedBy";
        yield return "DirectoryName";
        foreach (var property in type.GetProperties().Where(p => p.IsDefined(typeof(Clearable))))
        {
            var attribute = property.GetCustomAttribute<RelayProperty>();
            if (attribute != null)
                yield return attribute.Alias ?? property.Name;
        }
    }

    /// <summary>
    /// Reads markup text. Throws <see cref="FormatException"/> if the text isn't job markup at all;
    /// jobs that can't be read are listed in <see cref="Errors"/>.
    /// </summary>
    public static JobGraphMarkup Parse(string text)
    {
        JsonNode root;
        try
        {
            root = JsonNode.Parse(text ?? "");
        }
        catch (JsonException)
        {
            throw new FormatException("This text isn't job markup.");
        }

        if (root is not JsonObject || root["Format"]?.GetValueKind() != JsonValueKind.String ||
            root["Format"]!.GetValue<string>() != FormatName)
            throw new FormatException("This text isn't job markup.");

        int version = ReadInt(root["Version"]) ?? 0;
        if (version > FormatVersion)
            throw new FormatException($"This markup was written by a newer version of Relay (format version {version}).");

        var markup = new JobGraphMarkup { Origin = MarkupOrigin.FromJson(root["Origin"]) };
        var users = new ReadOnlyCollection<User>([]);
        var ids = new HashSet<int>();

        foreach (var node in root["Jobs"]?.AsArray() ?? [])
        {
            int id = ReadInt(node?["Job"]?["Id"]) ?? throw new FormatException("A job in the markup has no ID.");
            if (!ids.Add(id))
                throw new FormatException($"The markup lists job {id} more than once.");

            string name = node["Job"]?["Alias"]?.GetValue<string>();
            string typeString = node["Type"]?.GetValue<string>() ?? "";
            var typeParts = typeString.Split(',', StringSplitOptions.TrimEntries);
            string label = string.IsNullOrWhiteSpace(name) ? $"Job {id}" : $"'{name}'";
            if (!Job.Types.ContainsKey(typeParts[0]))
            {
                string category = typeParts.Length > 1 ? typeParts[1] : typeParts[0];
                markup.Errors.Add($"{label}: job type '{category}' isn't available in this Relay.");
                continue;
            }

            try
            {
                var blueprint = Job.CreateFromPolymorphicJson(node, null, users, isBlueprint: true);
                // Run state stays out of pasted jobs even if hand-edited markup supplies it.
                blueprint.ClearProperties();
                blueprint.Id = id;
                blueprint.Status = JobStatus.Building;
                blueprint.FactoryInstanceId = null;
                markup.Jobs.Add(blueprint);
            }
            catch (Exception exc)
            {
                markup.Errors.Add($"{label}: couldn't read its parameters ({exc.Message}).");
            }
        }

        foreach (var node in root["Edges"]?.AsArray() ?? [])
            if (node != null)
                markup.InternalEdges.Add(FactoryEdge.FromJson(node));
        foreach (var node in root["ExternalEdges"]?.AsArray() ?? [])
            if (node != null)
                markup.ExternalEdges.Add(MarkupExternalEdge.FromJson(node));

        if (markup.Jobs.Count == 0 && markup.Errors.Count == 0)
            throw new FormatException("The markup contains no jobs.");

        return markup;
    }

    private static int? ReadInt(JsonNode node) =>
        node?.GetValueKind() == JsonValueKind.Number ? node.GetValue<int>() : null;

    #endregion

    #region Paste planning

    /// <summary>
    /// Decides which connections can be recreated in <paramref name="target"/>. Connections from parents
    /// are kept only in the source space, and only while the parent and its output still exist.
    /// </summary>
    public JobGraphPastePlan PlanPaste(Space target)
    {
        var plan = new JobGraphPastePlan
        {
            Jobs = Jobs,
            IsSourceSpace = Origin?.Matches(target) == true
        };
        plan.Errors.AddRange(Errors);
        var byId = Jobs.ToDictionary(j => j.Id);

        foreach (var edge in InternalEdges)
        {
            if (!TryParseEndpoint(edge.Source, out int sourceId, out string sourcePort) ||
                !TryParseEndpoint(edge.Target, out int targetId, out string targetPort) ||
                !byId.TryGetValue(sourceId, out var source) || !byId.TryGetValue(targetId, out var child))
                continue;   // An endpoint job failed to read, which is already an error.

            if (!source.PortsOut.TryGetValue(sourcePort, out var output))
                plan.Warnings.Add($"{Name(source)} has no output '{sourcePort}', so its connection to {Name(child)} was dropped.");
            else if (!child.PortsIn.TryGetValue(targetPort, out var input))
                plan.Warnings.Add($"{Name(child)} has no input '{targetPort}', so its connection from {Name(source)} was dropped.");
            else if (output.ResourceType != input.ResourceType)
                plan.Warnings.Add($"{Name(source)} · {output.Alias} can't connect to {Name(child)} · {input.Alias}, so the connection was dropped.");
            else
                plan.InternalEdges.Add(edge);
        }

        foreach (var edge in ExternalEdges)
        {
            if (!byId.TryGetValue(edge.SubJobId, out var child) || !child.PortsIn.TryGetValue(edge.SubJobPort, out var input))
                continue;

            string inputName = $"{Name(child)} · {input.Alias}";
            string parentName = string.IsNullOrWhiteSpace(edge.ExternalJobName) ? $"J{edge.ExternalJobId}" : edge.ExternalJobName;
            if (!plan.IsSourceSpace)
            {
                plan.Warnings.Add($"{inputName} is left unconnected: its parent {parentName} is in another space.");
                continue;
            }

            var parent = target.FindJob(edge.ExternalJobId);
            if (parent == null)
                plan.Warnings.Add($"{inputName} is left unconnected: its parent {parentName} no longer exists.");
            else if (!parent.PortsOut.TryGetValue(edge.ExternalPort, out var output) || output.ResourceType != input.ResourceType)
                plan.Warnings.Add($"{inputName} is left unconnected: {parent.QualifiedName} has no matching output.");
            else if (Edge.SelectionError(input, output, edge.ClassSelection) is { } selectionError)
                plan.Warnings.Add($"{inputName} is left unconnected: its class selection from {parent.QualifiedName} no longer applies ({selectionError})");
            else
                plan.ExternalEdges.Add(new FactoryExternalEdge(edge.SubJobId, edge.SubJobPort, edge.ExternalJobId,
                                                               edge.ExternalPort, edge.ClassSelection));
        }

        return plan;
    }

    private static string Name(Job job) => string.IsNullOrWhiteSpace(job.Alias) ? job.TypeName : $"'{job.Alias}'";

    private static bool TryParseEndpoint(string endpoint, out int jobId, out string port)
    {
        jobId = 0;
        port = null;
        try
        {
            (jobId, port) = DiagramLayoutComputer.ParseFactoryEdgeEndpoint(endpoint ?? "");
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    #endregion
}

/// <summary>
/// The jobs and connections a paste will create in a particular space, with what it had to leave out.
/// </summary>
public sealed class JobGraphPastePlan
{
    public IReadOnlyList<Job> Jobs { get; init; } = [];
    public List<FactoryEdge> InternalEdges { get; } = new();

    /// <summary>Connections from existing jobs in the target space.</summary>
    public List<FactoryExternalEdge> ExternalEdges { get; } = new();

    /// <summary>Whether the target is the space the markup was copied from.</summary>
    public bool IsSourceSpace { get; init; }

    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public bool CanCreate => Errors.Count == 0 && Jobs.Count > 0;
}

/// <summary>
/// Identifies the space markup was copied from. The key is derived from the space's root directory,
/// so equal project and space numbers in another Relay installation don't match.
/// </summary>
public sealed record MarkupOrigin(int ProjectId, int SpaceId, string SpaceKey)
{
    public static MarkupOrigin For(Space space) => new(space.Project?.Id ?? -1, space.Id, KeyFor(space));

    public bool Matches(Space space) =>
        space.Project?.Id == ProjectId && space.Id == SpaceId && KeyFor(space) == SpaceKey;

    private static string KeyFor(Space space)
    {
        string root = string.IsNullOrWhiteSpace(space.RootDirectory) ? "" : Path.GetFullPath(space.RootDirectory);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16];
    }

    public JsonNode ToJson() => new JsonObject
    {
        ["Project"] = ProjectId,
        ["Space"] = SpaceId,
        ["SpaceKey"] = SpaceKey
    };

    public static MarkupOrigin FromJson(JsonNode node)
    {
        if (node == null)
            return null;
        try
        {
            return new MarkupOrigin(node["Project"]?.GetValue<int>() ?? -1, node["Space"]?.GetValue<int>() ?? -1,
                                    node["SpaceKey"]?.GetValue<string>() ?? "");
        }
        catch (Exception exc) when (exc is InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// A connection from a job outside the copied set. <see cref="ExternalJobName"/> only labels warnings.
/// </summary>
public readonly record struct MarkupExternalEdge(
    int SubJobId,
    string SubJobPort,
    int ExternalJobId,
    string ExternalPort,
    string ExternalJobName,
    ClassSelection ClassSelection = null)
{
    public JsonNode ToJson()
    {
        var node = new JsonObject
        {
            ["Target"] = $"{SubJobId}.{SubJobPort}",
            ["SourceJob"] = ExternalJobId,
            ["SourcePort"] = ExternalPort,
            ["SourceName"] = ExternalJobName
        };
        if (ClassSelection != null)
            node["ClassSelection"] = ClassSelection.ToJson();
        return node;
    }

    public static MarkupExternalEdge FromJson(JsonNode node)
    {
        string target = node["Target"]?.GetValue<string>() ?? "";
        int dot = target.IndexOf('.');
        int subJobId = dot > 0 && int.TryParse(target[..dot], out int id) ? id : 0;
        return new MarkupExternalEdge(subJobId, dot > 0 ? target[(dot + 1)..] : "",
                                      node["SourceJob"]?.GetValue<int>() ?? 0,
                                      node["SourcePort"]?.GetValue<string>() ?? "",
                                      node["SourceName"]?.GetValue<string>() ?? "",
                                      ClassSelection.FromJson(node["ClassSelection"]));
    }
}
