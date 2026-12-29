using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;

namespace Refund.DataModel;

/// <summary>
/// Represents a connection between an output port of one job and an input port of another job.
/// Edges define the flow of data through the processing graph, connecting a source output port
/// to a target input port.
/// </summary>
public class Edge : RelayBase
{
    /// <summary>
    /// Cache of read-only wrappers for edges, using weak references to avoid memory leaks.
    /// </summary>
    private static readonly ConditionalWeakTable<Edge, ReadOnlyEdge> ReadOnlyCache = new();
    
    /// <summary>
    /// The space containing this edge.
    /// </summary>
    public Space Space { get; set; } = null;

    /// <summary>
    /// Unique identifier for this edge within its containing space.
    /// </summary>
    [RelayProperty(Order = 0)]
    public int Id { get; set; } = -1;

    /// <summary>
    /// The source (output) port from which data flows.
    /// </summary>
    public PortOut Source;
    
    /// <summary>
    /// The target (input) port to which data flows.
    /// </summary>
    public PortIn Target;

    /// <summary>
    /// Which classes of a multi-class source reach the target, and how often. Null passes the
    /// source through unchanged.
    /// </summary>
    public ClassSelection ClassSelection;

    /// <summary>The source's resource as the target receives it, after the class selection.</summary>
    public Resource GetResource(int iteration = -1)
    {
        var resource = Source.GetResource(iteration);
        if (ClassSelection == null || resource == null)
            return resource;
        if (resource is MapList maps)
            return ClassSelection.IsIdentityFor(maps.ClassIds) ? maps : maps.Select(ClassSelection);
        if (resource is ParticleSet particles && FiltersParticles)
            return SelectedParticles(particles);
        return resource;
    }

    /// <summary>Class IDs the target receives, repeated as selected; null when the source's classes are unknown.</summary>
    public List<int> SelectedClassIds() => SelectClassIds(Source, ClassSelection);

    public static List<int> SelectClassIds(PortOut source, ClassSelection selection)
    {
        var ids = source?.GetClassIds();
        if (ids == null)
            return null;
        if (selection == null)
            return ids.ToList();
        // Particles are included or excluded; repeating them would duplicate particles.
        if (source.ResourceType == typeof(ParticleSet))
            return ids.Where(id => selection.CountFor(id) > 0).ToList();
        return selection.Expand(ids);
    }

    /// <summary>Why a selection cannot be used by a target port, or null when it can.</summary>
    public static string SelectionError(PortIn target, PortOut source, ClassSelection selection)
    {
        var available = source?.GetClassIds();
        if (available == null || available.Count == 0)
            return null;
        var selected = SelectClassIds(source, selection);
        if (target.AcceptsSingleClass() && selected.Count != 1)
            return "Choose one class.";
        if (selected.Count == 0)
            return "No classes selected.";
        return null;
    }

    /// <summary>
    /// Whether the selection removes classes from a particle source. Such an input is staged as a
    /// filtered copy in the target's directory, because the source's STAR file lists every class.
    /// </summary>
    public bool FiltersParticles
    {
        get
        {
            if (ClassSelection == null || Source.ResourceType != typeof(ParticleSet) || Source.ClassMaps == null)
                return false;
            var ids = Source.GetClassIds();
            return ids == null
                ? ClassSelection.Unlisted == 0 || ClassSelection.Counts.Values.Any(count => count == 0)
                : ids.Any(id => ClassSelection.CountFor(id) == 0);
        }
    }

    /// <summary>Where a filtered particle input is staged.</summary>
    public string SelectedInputDirectory =>
        Path.Combine(Target.Job.DirectoryPath, "inputs", "edges", Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private ParticleSet SelectedParticles(ParticleSet source)
    {
        var result = source.Copy();
        result.ParticlesSingleStarPath = Path.Combine(SelectedInputDirectory, "particles.star");
        result.ParticlesMultiStarDirectory = "";
        result.ToMultiStarPath = null;
        result.ItemCount = null;
        if (!string.IsNullOrEmpty(source.OptimisationSetStarPath))
            result.OptimisationSetStarPath = Path.Combine(SelectedInputDirectory, "optimisation_set.star");
        return result;
    }
        
    /// <summary>
    /// Returns a read-only wrapper for this edge.
    /// The read-only wrapper provides a safe view that prevents accidental modification.
    /// The same wrapper instance is reused for each edge to minimize object creation.
    /// </summary>
    /// <returns>A read-only wrapper for this edge</returns>
    public ReadOnlyEdge AsReadOnly() 
    {
        return ReadOnlyCache.GetValue(this, edge => new ReadOnlyEdge(edge));
    }

    /// <summary>
    /// Serializes this edge to a JSON node.
    /// In addition to the base implementation, this writes the source and target port references
    /// in the format "JobId.PortName".
    /// </summary>
    /// <param name="writer">The JSON node to write to</param>
    public override void WriteToJson(JsonNode writer)
    {
        base.WriteToJson(writer);

        writer["Source"] = $"{Source.Job.Id}.{Source.Name}";
        writer["Target"] = $"{Target.Job.Id}.{Target.Name}";
        if (ClassSelection != null)
            writer["ClassSelection"] = ClassSelection.ToJson();
    }

    /// <summary>
    /// Deserializes this edge from a JSON node.
    /// Resolves source and target port references from the provided collection of jobs.
    /// </summary>
    /// <param name="reader">The JSON node to read from</param>
    /// <param name="jobs">Collection of jobs to resolve port references from</param>
    /// <exception cref="Exception">Thrown if source or target port references cannot be resolved</exception>
    public void ReadFromJson(JsonNode reader, IEnumerable<Job> jobs)
    {
        base.ReadFromJson(reader);

        #region Source

        string[] mixedSource = reader["Source"].Deserialize<string>().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (mixedSource.Length != 2)
            throw new Exception($"Source must be in the form of JobID.PortName; got {reader["Source"].Deserialize<string>()} instead");

        int sourceId = int.Parse(mixedSource[0]);
        Job sourceJob = jobs.FirstOrDefault(j => j.Id == sourceId);

        if(sourceJob == null)
            throw new Exception($"Couldn't find job with ID {sourceId}");
        if (!sourceJob.PortsOut.ContainsKey(mixedSource[1]))
            throw new Exception($"Job {sourceId} doesn't have an output port named {mixedSource[1]}");

        Source = sourceJob.PortsOut[mixedSource[1]];

        #endregion

        #region Target

        string[] mixedTarget = reader["Target"].Deserialize<string>().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (mixedTarget.Length != 2)
            throw new Exception($"Target must be in the form of JobID.PortName; got {reader["Target"].Deserialize<string>()} instead");

        int targetId = int.Parse(mixedTarget[0]);
        Job targetJob = jobs.FirstOrDefault(j => j.Id == targetId);

        if(targetJob == null)
            throw new Exception($"Couldn't find job with ID {targetId}");
        if (!targetJob.PortsIn.ContainsKey(mixedTarget[1]))
            throw new Exception($"Job {targetId} doesn't have an input port named {mixedTarget[1]}");

        Target = targetJob.PortsIn[mixedTarget[1]];

        #endregion

        ClassSelection = ClassSelection.FromJson(reader["ClassSelection"]);
    }

    /// <summary>
    /// Creates a new Edge instance from a JSON node.
    /// Factory method that simplifies edge creation from serialized data.
    /// </summary>
    /// <param name="reader">The JSON node to read from</param>
    /// <param name="jobs">Collection of jobs to resolve port references from</param>
    /// <returns>A new Edge instance with properties set from the JSON node</returns>
    public static Edge CreateFromJson(JsonNode reader, IEnumerable<Job> jobs)
    {
        Edge result = new Edge();
        result.ReadFromJson(reader, jobs);

        return result;
    }

    /// <summary>
    /// Creates a shallow copy of this edge.
    /// The clone will have the same properties as this edge, including the same space reference,
    /// but will be a separate instance.
    /// </summary>
    /// <returns>A shallow copy of this edge</returns>
    public Edge Clone()
    {
        Edge clone = new Edge();
        clone.AdoptState(this);

        clone.Space = Space;
        clone.ClassSelection = ClassSelection;

        return clone;
    }
}