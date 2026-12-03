#nullable enable
using System.Globalization;
using System.Text.Json.Serialization;
using Refund.DataModel;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Utils;

namespace Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;

// What the pca3d explorer sends to Relay when it exports a selection, what Relay answers, and what Relay tells the
// explorer about existing exports. Plain System.Text.Json records with explicit camelCase names, so they read the
// same with Blazor's interop options and with JsonSerializerDefaults.Web, and a [RelayProperty] of one of them is
// stored in that same JSON. Immutable, with value equality over their sequences, so AdoptState and ReadOnly wrappers
// can share them.

/// <summary>
/// Bounds on what one export may hold. An export request must fit one SignalR message (64 KB) with room to spare,
/// and the explorer refuses larger ones before sending.
/// </summary>
public static class Pca3DExportLimits
{
    public const int MaxGates = 32;
    public const int MaxPolygonVertices = 128;
    public const int MaxTotalVertices = 1024;
    public const int MaxNameLength = 64;
    public const int MaxAliasLength = 80;
    public const int MaxRequestBytes = 48 * 1024;

    /// <summary>The limits as the explorer reads them.</summary>
    public sealed record Values(
        [property: JsonPropertyName("maxGates")] int MaxGates,
        [property: JsonPropertyName("maxPolygonVertices")] int MaxPolygonVertices,
        [property: JsonPropertyName("maxTotalVertices")] int MaxTotalVertices,
        [property: JsonPropertyName("maxNameLength")] int MaxNameLength,
        [property: JsonPropertyName("maxAliasLength")] int MaxAliasLength,
        [property: JsonPropertyName("maxRequestBytes")] int MaxRequestBytes);

    public static Values Current { get; } =
        new(MaxGates, MaxPolygonVertices, MaxTotalVertices, MaxNameLength, MaxAliasLength, MaxRequestBytes);
}

/// <summary>
/// The counts of a selection as the explorer showed them (<c>evaluateSelection(...).counts</c> in pca3d-gates.js),
/// or as Relay counted them while exporting. Per-half counts cover halves 0 and 1. With symmetry, <see cref="Union"/>,
/// <see cref="PerGate"/> and their halves count rows (a particle has a row per matching site in the re-posed mode), the
/// <c>*Particles</c> counts distinct particles; exports made before those existed (one site) leave them null.
/// </summary>
public sealed record Pca3DShownCounts
{
    [JsonPropertyName("rows")] public long Rows { get; init; }
    [JsonPropertyName("eligible")] public long Eligible { get; init; }
    [JsonPropertyName("union")] public long Union { get; init; }

    [JsonPropertyName("unionParticles"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? UnionParticles { get; init; }

    [JsonPropertyName("complement")] public long Complement { get; init; }
    [JsonPropertyName("perGate")] public IReadOnlyList<long> PerGate { get; init; } = [];

    [JsonPropertyName("perGateParticles"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? PerGateParticles { get; init; }

    [JsonPropertyName("unionByHalf")] public IReadOnlyList<long> UnionByHalf { get; init; } = [];

    [JsonPropertyName("unionParticlesByHalf"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? UnionParticlesByHalf { get; init; }

    [JsonPropertyName("complementByHalf")] public IReadOnlyList<long> ComplementByHalf { get; init; } = [];
    [JsonPropertyName("perGateByHalf")] public IReadOnlyList<IReadOnlyList<long>> PerGateByHalf { get; init; } = [];

    /// <summary>Whether the particle counts are there (every round-3 explorer sends them).</summary>
    [JsonIgnore]
    public bool HasParticleCounts => UnionParticles != null && PerGateParticles != null && UnionParticlesByHalf != null;

    public static Pca3DShownCounts From(Pca3DSelectionCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        return new()
        {
            Rows = counts.Rows,
            Eligible = counts.Eligible,
            Union = counts.Union,
            UnionParticles = counts.UnionParticles,
            Complement = counts.Complement,
            PerGate = counts.PerGate.ToArray(),
            PerGateParticles = counts.PerGateParticles.ToArray(),
            UnionByHalf = counts.UnionByHalf.ToArray(),
            UnionParticlesByHalf = counts.UnionParticlesByHalf.ToArray(),
            ComplementByHalf = counts.ComplementByHalf.ToArray(),
            PerGateByHalf = counts.PerGateByHalf.Select(halves => (IReadOnlyList<long>)halves.ToArray()).ToArray(),
        };
    }

    /// <summary>
    /// The first count in which these (Relay's) differ from <paramref name="browser"/> (the explorer's), described for
    /// the user, e.g. "selected rows: Relay counted 1,707, the explorer showed 1,706"; null when every count is equal.
    /// The particle counts are compared when the explorer sent them; counts without them (an export made before they
    /// existed, one site) keep that time's names ("selected particles", "gate 2").
    /// </summary>
    public string? FirstDifference(Pca3DShownCounts browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        static string Describe(string what, long relay, long shown) =>
            $"{what}: Relay counted {relay.ToString("N0", CultureInfo.InvariantCulture)}, " +
            $"the explorer showed {shown.ToString("N0", CultureInfo.InvariantCulture)}";
        static string? List(string what, Func<int, string> item, IReadOnlyList<long>? relay, IReadOnlyList<long>? shown)
        {
            relay ??= [];
            shown ??= [];
            if (relay.Count != shown.Count)
                return Describe(what, relay.Count, shown.Count);
            for (int i = 0; i < relay.Count; i++)
                if (relay[i] != shown[i])
                    return Describe(item(i), relay[i], shown[i]);
            return null;
        }

        bool particles = browser.HasParticleCounts;
        string rows = particles ? " rows" : "";
        if (Rows != browser.Rows) return Describe("particles", Rows, browser.Rows);
        if (Eligible != browser.Eligible) return Describe("eligible particles", Eligible, browser.Eligible);
        if (Union != browser.Union) return Describe(particles ? "selected rows" : "selected particles", Union, browser.Union);
        if (particles && UnionParticles != browser.UnionParticles)
            return Describe("selected particles", UnionParticles ?? 0, browser.UnionParticles ?? 0);
        if (Complement != browser.Complement) return Describe("complement", Complement, browser.Complement);
        if (List("selections", g => $"selection {g + 1}{rows}", PerGate, browser.PerGate) is { } perGate) return perGate;
        if (particles && List("selections", g => $"selection {g + 1} particles", PerGateParticles, browser.PerGateParticles) is { } gateParticles)
            return gateParticles;
        if (List("halves of the selection", h => $"selected {(particles ? "rows" : "particles")} in half {h + 1}", UnionByHalf,
                browser.UnionByHalf) is { } union)
            return union;
        if (particles && List("halves of the selection", h => $"selected particles in half {h + 1}", UnionParticlesByHalf,
                browser.UnionParticlesByHalf) is { } unionParticles)
            return unionParticles;
        if (List("halves of the complement", h => $"complement in half {h + 1}", ComplementByHalf, browser.ComplementByHalf) is { } complement)
            return complement;
        var relayHalves = PerGateByHalf ?? [];
        var shownHalves = browser.PerGateByHalf ?? [];
        if (relayHalves.Count != shownHalves.Count)
            return Describe("selections split by half", relayHalves.Count, shownHalves.Count);
        for (int g = 0; g < relayHalves.Count; g++)
        {
            int gate = g;
            if (List($"halves of selection {gate + 1}", h => $"selection {gate + 1}{rows} in half {h + 1}", relayHalves[g], shownHalves[g]) is { } split)
                return split;
        }
        return null;
    }

    public bool Equals(Pca3DShownCounts? other) =>
        other is not null && Rows == other.Rows && Eligible == other.Eligible && Union == other.Union &&
        UnionParticles == other.UnionParticles && Complement == other.Complement &&
        Pca3DSequences.Equal(PerGate, other.PerGate) && Pca3DSequences.Equal(PerGateParticles, other.PerGateParticles) &&
        Pca3DSequences.Equal(UnionByHalf, other.UnionByHalf) &&
        Pca3DSequences.Equal(UnionParticlesByHalf, other.UnionParticlesByHalf) &&
        Pca3DSequences.Equal(ComplementByHalf, other.ComplementByHalf) &&
        Pca3DSequences.EqualNested(PerGateByHalf, other.PerGateByHalf);

    public override int GetHashCode() =>
        HashCode.Combine(Rows, Eligible, Union, UnionParticles, Complement, Pca3DSequences.Hash(PerGate));
}

/// <summary>What the explorer sends to export its draft: the frozen selection and the counts it showed for it.</summary>
public sealed record Pca3DExportRequest
{
    /// <summary>The results' stamp the explorer loaded (<c>BeamPca3D.ResultStamp</c>, invariant ticks).</summary>
    [JsonPropertyName("resultStamp")] public string ResultStamp { get; init; } = "";

    /// <summary>The export job's alias; empty uses the gate names.</summary>
    [JsonPropertyName("alias")] public string Alias { get; init; } = "";

    /// <summary>"repose" (a row per matching site, re-posed) or "original" (a row per particle); required with symmetry.</summary>
    [JsonPropertyName("poses")] public string? Poses { get; init; }

    /// <summary>The sites G of the explorer's layout; required with symmetry.</summary>
    [JsonPropertyName("sites")] public int? Sites { get; init; }

    /// <summary>
    /// The sign characters of the sum axes the gates were drawn on, K·G values of ±1 (<c>[k·G + g]</c>), required with
    /// symmetry; null with one site.
    /// </summary>
    [JsonPropertyName("characters")] public IReadOnlyList<int>? Characters { get; init; }

    [JsonPropertyName("selection")] public Pca3DSelection? Selection { get; init; }

    [JsonPropertyName("counts")] public Pca3DShownCounts? Counts { get; init; }

    public bool Equals(Pca3DExportRequest? other) =>
        other is not null && ResultStamp == other.ResultStamp && Alias == other.Alias && Poses == other.Poses &&
        Sites == other.Sites && Pca3DSequences.Equal(Characters, other.Characters) && Equals(Selection, other.Selection) &&
        Equals(Counts, other.Counts);

    public override int GetHashCode() => HashCode.Combine(ResultStamp, Alias, Poses, Sites, Selection, Counts);
}

/// <summary>Relay's answer to an export request. Never an exception: <see cref="Error"/> says what went wrong.</summary>
public sealed record Pca3DExportReply
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("jobId")] public int? JobId { get; init; }
    [JsonPropertyName("jobName")] public string? JobName { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }

    public static Pca3DExportReply Failed(string error) => new() { Ok = false, Error = error };
}

/// <summary>A file's length and last write (UTC ticks), telling the file a selection was made on from a later one.</summary>
public sealed record Pca3DFileFingerprint
{
    [JsonPropertyName("length")] public long Length { get; init; }
    [JsonPropertyName("writeTicks")] public long WriteTicks { get; init; }

    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    public static Pca3DFileFingerprint Of(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException($"{Path.GetFileName(path)} does not exist.", path);
        return new() { Length = info.Length, WriteTicks = info.LastWriteTimeUtc.Ticks };
    }
}

/// <summary>An export of a pca3d result, as the explorer lists and outlines it.</summary>
public sealed record Pca3DExportSummary
{
    [JsonPropertyName("jobId")] public int JobId { get; init; }

    /// <summary>The job's alias, or its id without one.</summary>
    [JsonPropertyName("name")] public string Name { get; init; } = "";

    /// <summary>The job's status (<see cref="JobStatus"/> name).</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>The results the selection was made on (invariant ticks); outlines are shown only for the current ones.</summary>
    [JsonPropertyName("sourceResultStamp")] public string SourceResultStamp { get; init; } = "";

    [JsonPropertyName("selection")] public Pca3DSelection? Selection { get; init; }

    /// <summary>"repose" or "original" ("original" for exports made before pose modes existed).</summary>
    [JsonPropertyName("poses")] public string Poses { get; init; } = Pca3DSelect.PosesOriginal;

    /// <summary>The sites G of the layout the selection was made on (1 for exports made before sites existed).</summary>
    [JsonPropertyName("sites")] public int Sites { get; init; } = 1;

    /// <summary>The counts the explorer showed when it exported.</summary>
    [JsonPropertyName("shownCounts")] public Pca3DShownCounts? ShownCounts { get; init; }

    /// <summary>Particles in the Selected output, once the finished job counted them.</summary>
    [JsonPropertyName("selectedCount")] public long? SelectedCount { get; init; }

    /// <summary>Particles in the Complement output, once the finished job counted them.</summary>
    [JsonPropertyName("complementCount")] public long? ComplementCount { get; init; }

    /// <summary>The exports of a pca3d job: its children connected to its Model output, by id. Reads no files.</summary>
    public static IReadOnlyList<Pca3DExportSummary> ListFor(ReadOnlyBeamPca3D job)
    {
        if (job == null || !job.PortsOut.TryGetValue(BeamPca3D.BeamPca3D.PortOutModel, out var model))
            return [];
        return model.Edges
            .Select(edge => edge.Target?.Job)
            .OfType<ReadOnlyPca3DSelect>()
            .Where(child => child.Status != JobStatus.Deleted)
            .DistinctBy(child => child.Id)
            .OrderBy(child => child.Id)
            .Select(child => new Pca3DExportSummary
            {
                JobId = child.Id,
                Name = child.AliasOrId,
                Status = child.Status.ToString(),
                SourceResultStamp = child.SourceResultStamp.ToString(CultureInfo.InvariantCulture),
                Selection = child.Selection,
                Poses = child.Poses ?? Pca3DSelect.PosesOriginal,
                Sites = Math.Max(1, child.Sites),
                ShownCounts = child.ShownCounts,
                SelectedCount = child.SelectedCount,
                ComplementCount = child.ComplementCount,
            })
            .ToArray();
    }
}

internal static class Pca3DSequences
{
    public static bool Equal<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < a.Count; i++)
            if (!comparer.Equals(a[i], b[i]))
                return false;
        return true;
    }

    public static bool EqualNested<T>(IReadOnlyList<IReadOnlyList<T>>? a, IReadOnlyList<IReadOnlyList<T>>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!Equal(a[i], b[i]))
                return false;
        return true;
    }

    public static int Hash<T>(IReadOnlyList<T>? a)
    {
        if (a is null) return 0;
        var hash = new HashCode();
        hash.Add(a.Count);
        foreach (var item in a)
            hash.Add(item);
        return hash.ToHashCode();
    }
}
