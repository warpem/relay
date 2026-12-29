using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Refund.DataModel;

/// <summary>
/// How many times each class of a multi-class source reaches the target input. Classes are
/// identified by their one-based ID rather than by position, and classes the selection does not
/// list use <see cref="Unlisted"/>. The class list itself is never stored: it is read from the
/// source whenever the selection is applied, so a selection survives upstream reconfiguration.
/// </summary>
public sealed class ClassSelection : IEquatable<ClassSelection>
{
    public const int MaxCount = 99;

    public IReadOnlyDictionary<int, int> Counts { get; }

    public int Unlisted { get; }

    public ClassSelection(IReadOnlyDictionary<int, int> counts, int unlisted = 1)
    {
        if (unlisted is < 0 or > MaxCount)
            throw new ArgumentOutOfRangeException(nameof(unlisted));
        var copy = new SortedDictionary<int, int>();
        foreach (var (id, count) in counts ?? new Dictionary<int, int>())
        {
            if (id < 1) throw new ArgumentOutOfRangeException(nameof(counts), "Class IDs start at 1.");
            if (count is < 0 or > MaxCount) throw new ArgumentOutOfRangeException(nameof(counts));
            if (count != unlisted) copy[id] = count;
        }
        Counts = new ReadOnlyDictionary<int, int>(copy);
        Unlisted = unlisted;
    }

    /// <summary>Exactly one class, regardless of how many classes the source gains later.</summary>
    public static ClassSelection Single(int classId) => new(new Dictionary<int, int> { [classId] = 1 }, unlisted: 0);

    public int CountFor(int classId) => Counts.TryGetValue(classId, out int count) ? count : Unlisted;

    public ClassSelection WithCount(int classId, int count)
    {
        var counts = Counts.ToDictionary(p => p.Key, p => p.Value);
        counts[classId] = count;
        return new ClassSelection(counts, Unlisted);
    }

    /// <summary>The source's class IDs, each repeated as often as this selection includes it.</summary>
    public List<int> Expand(IEnumerable<int> classIds) =>
        classIds.SelectMany(id => Enumerable.Repeat(id, CountFor(id))).ToList();

    /// <summary>Whether every class appears exactly once, so the source passes through unchanged.</summary>
    public bool IsIdentityFor(IEnumerable<int> classIds) => classIds.All(id => CountFor(id) == 1);

    public JsonNode ToJson()
    {
        var counts = new JsonObject();
        foreach (var (id, count) in Counts)
            counts[id.ToString(CultureInfo.InvariantCulture)] = count;
        return new JsonObject { ["Counts"] = counts, ["Unlisted"] = Unlisted };
    }

    public static ClassSelection FromJson(JsonNode node)
    {
        if (node is not JsonObject obj) return null;
        var counts = new Dictionary<int, int>();
        if (obj["Counts"] is JsonObject countsNode)
            foreach (var (key, value) in countsNode)
                counts[int.Parse(key, CultureInfo.InvariantCulture)] = value!.GetValue<int>();
        return new ClassSelection(counts, obj["Unlisted"]?.GetValue<int>() ?? 1);
    }

    public bool Equals(ClassSelection other) =>
        other != null && Unlisted == other.Unlisted && Counts.Count == other.Counts.Count &&
        Counts.All(p => other.Counts.TryGetValue(p.Key, out int count) && count == p.Value);

    public override bool Equals(object obj) => obj is ClassSelection other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Unlisted);
        foreach (var (id, count) in Counts) { hash.Add(id); hash.Add(count); }
        return hash.ToHashCode();
    }

    public static bool operator ==(ClassSelection a, ClassSelection b) => a?.Equals(b) ?? b is null;
    public static bool operator !=(ClassSelection a, ClassSelection b) => !(a == b);
}
