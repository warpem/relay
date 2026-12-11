using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Refund.Services.LiveSession;

/// <summary>
/// One setting a change sets: its path in the settings (see <see cref="SettingPaths{TSettings}"/>), and its value before
/// and after as JSON (<see cref="SettingJson.Text(string)"/> shows it).
/// </summary>
public sealed record SettingChange(string Setting, string Before, string After);

[JsonConverter(typeof(JsonStringEnumConverter<SettingIssueKind>))]
public enum SettingIssueKind
{
    /// <summary>A required value is not set.</summary>
    NeedsInput,
    /// <summary>The value is invalid.</summary>
    Error,
    /// <summary>The value works, but likely not as meant.</summary>
    Note
}

/// <summary>What a setting, by its path, lacks or gets wrong; <see cref="Blocks"/> when it keeps processing from starting.</summary>
public sealed record SettingIssue(string Setting, SettingIssueKind Kind, string Message, bool Blocks = true);

/// <summary>Whether processing can start, the start button's label, and what keeps it from starting ("" when nothing does).</summary>
public sealed record StartGate(bool Enabled, string Label, string Reason)
{
    public const string StartProcessing = "Start processing", ApplyAndStart = "Apply and start";
    /// <summary>Starting applies the draft first: the session has nothing processed yet.</summary>
    public bool AppliesDraft => Label == ApplyAndStart;
}

/// <summary>One setting of a draft, by its path, set to <see cref="Value"/>, or reverted to the applied value with <see cref="Reverts"/>.</summary>
public sealed record DraftPatch(string Setting, object Value, bool Reverts = false)
{
    public static DraftPatch Revert(string setting) => new(setting, null, true);
}

/// <summary>
/// A draft setting that settings applied meanwhile set otherwise: the draft's value and the applied one (as
/// <see cref="SettingChange"/> gives values), and who applied it when. Apply waits until it is kept or reverted.
/// </summary>
public sealed record DraftConflict(string Setting, string Mine, string Applied, string By, DateTime At);

/// <summary>
/// A draft setting as saved: its value and the applied value it was edited from, both JSON; and, once settings applied
/// meanwhile set it otherwise, who applied them when.
/// </summary>
public sealed record DraftEdit(string Setting, string Value, string Was, string ConflictBy = null, DateTime? ConflictAt = null);

/// <summary>
/// Apply was refused: the draft is no longer the one whose impact was shown. The settings whose draft value changed
/// since, and who last applied settings meanwhile (null when nobody did; "" when it is not known who).
/// </summary>
public sealed class DraftChangedException(IReadOnlyList<string> settings, string appliedBy)
    : InvalidOperationException("The changes were edited or settings applied meanwhile; review them and apply again.")
{
    public IReadOnlyList<string> Settings { get; } = settings;
    public string AppliedBy { get; } = appliedBy;
}

/// <summary>How settings compare and show: enums by name, decimals without trailing zeros.</summary>
public static class SettingJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, Converters = { new JsonStringEnumConverter(), new StageKey.DecimalByValue() }
    };
    /// <summary>A value's JSON as a change shows it: a string as it is, null as "", anything else as its JSON.</summary>
    public static string Text(JsonElement e) => e.ValueKind switch { JsonValueKind.Undefined or JsonValueKind.Null => "", JsonValueKind.String => e.GetString(), _ => e.GetRawText() };
    public static string Text(string json) { using var document = JsonDocument.Parse(json); return Text(document.RootElement); }
}

/// <summary>
/// One setting of a settings record by its path, "Leaf" or "Section.Leaf": its type, its value, the settings with it set,
/// and its value as JSON text, which compares equal exactly when the values do. A list is one setting.
/// </summary>
public static class SettingPaths<TSettings> where TSettings : class
{
    private static readonly ConcurrentDictionary<string, (PropertyInfo Section, PropertyInfo Leaf)> Properties = new(StringComparer.Ordinal);
    private static (PropertyInfo Section, PropertyInfo Leaf) PropertiesOf(string setting) => Properties.GetOrAdd(setting, path =>
    {
        var parts = path.Split('.');
        PropertyInfo Settable(Type type, string name) => type.GetProperty(name) is { CanWrite: true } p && p.GetCustomAttribute<JsonIgnoreAttribute>() == null ? p : null;
        var (section, leaf) = parts.Length switch
        {
            1 => ((PropertyInfo)null, Settable(typeof(TSettings), parts[0])),
            2 when Settable(typeof(TSettings), parts[0]) is { } s => (s, Settable(s.PropertyType, parts[1])),
            _ => (null, null)
        };
        return leaf != null ? (section, leaf) : throw new ArgumentException($"No setting {path}.", nameof(setting));
    });
    public static bool Exists(string setting)
    {
        try { PropertiesOf(setting); return true; }
        catch (ArgumentException) { return false; }
    }
    public static Type TypeOf(string setting) => PropertiesOf(setting).Leaf.PropertyType;
    public static object Get(TSettings settings, string setting)
    {
        var (section, leaf) = PropertiesOf(setting);
        return leaf.GetValue(section == null ? settings : section.GetValue(settings));
    }
    /// <summary>The settings with one setting set; the records are copied, never changed.</summary>
    public static TSettings Set(TSettings settings, string setting, object value)
    {
        var (section, leaf) = PropertiesOf(setting);
        var root = (TSettings)Copy(settings);
        if (section == null) { leaf.SetValue(root, value); return root; }
        var copy = Copy(section.GetValue(settings));
        leaf.SetValue(copy, value);
        section.SetValue(root, copy);
        return root;
    }
    // A record's compiler-made copy, what `with` calls.
    private static object Copy(object record) => record.GetType().GetMethod("<Clone>$")!.Invoke(record, null);

    public static string Json(string setting, object value) => JsonSerializer.Serialize(value, TypeOf(setting), SettingJson.Options);
    public static string Json(TSettings settings, string setting) => Json(setting, Get(settings, setting));
    public static object FromJson(string setting, string json) => JsonSerializer.Deserialize(json, TypeOf(setting), SettingJson.Options);
    /// <summary>The settings with these settings set from their JSON.</summary>
    public static TSettings With(TSettings settings, IEnumerable<(string Setting, string Value)> edits) =>
        edits.Aggregate(settings, (s, e) => Set(s, e.Setting, FromJson(e.Setting, e.Value)));

    /// <summary>The settings <paramref name="after"/> sets otherwise than <paramref name="before"/>, in their order; a list is one setting.</summary>
    public static IReadOnlyList<SettingChange> Changes(TSettings before, TSettings after)
    {
        var changes = new List<SettingChange>();
        static string Raw(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? "null" : e.GetRawText();
        void Diff(string path, JsonElement a, JsonElement b)
        {
            if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in a.EnumerateObject())
                    Diff(path.Length == 0 ? property.Name : path + "." + property.Name, property.Value, b.TryGetProperty(property.Name, out var other) ? other : default);
                return;
            }
            if (a.ValueKind == b.ValueKind && (a.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || a.GetRawText() == b.GetRawText())) return;
            changes.Add(new(path, Raw(a), Raw(b)));
        }
        Diff("", JsonSerializer.SerializeToElement(before, SettingJson.Options), JsonSerializer.SerializeToElement(after, SettingJson.Options));
        return changes;
    }
}

/// <summary>
/// The settings a session's Setup edits before they are applied, kept as edits of the applied settings, so viewers
/// editing different settings keep each other's. Every edit and every apply makes a new version, which Apply names: a
/// draft changed since the version whose impact was shown is refused. Settings applied meanwhile are taken in: an edit
/// they leave alone stays, one they set to the draft's value leaves the draft, one they set otherwise becomes a conflict.
/// Not thread-safe: the session uses it under its lock and saves <see cref="Edits"/> with its state.
/// </summary>
public sealed class SettingsDraft<TSettings> where TSettings : class
{
    private readonly List<DraftEdit> _edits = [];
    /// <summary>The recent versions' edits and the apply that made a version, if any: what a refused Apply reports.</summary>
    private readonly LinkedList<(int Version, DraftEdit[] Edits, string AppliedBy)> _versions = new();
    public int Version { get; private set; }
    /// <summary>The edits, in the order they were made.</summary>
    public IReadOnlyList<DraftEdit> Edits => _edits;
    public bool IsEmpty => _edits.Count == 0;
    public IReadOnlyList<DraftConflict> Conflicts => _edits.Where(e => e.ConflictAt != null)
        .Select(e => new DraftConflict(e.Setting, SettingJson.Text(e.Value), SettingJson.Text(e.Was), e.ConflictBy ?? "", e.ConflictAt!.Value)).ToArray();

    /// <summary>The draft's settings on top of <paramref name="applied"/>; null while it has no edits.</summary>
    public TSettings Settings(TSettings applied) => _edits.Count == 0 ? null : SettingPaths<TSettings>.With(applied, _edits.Select(e => (e.Setting, e.Value)));
    /// <summary>The settings the draft would have with <paramref name="patches"/> made; changes nothing.</summary>
    public TSettings WithPatches(TSettings applied, IReadOnlyList<DraftPatch> patches)
    {
        var values = Values(patches);
        return SettingPaths<TSettings>.With(applied, _edits.Where(e => values.All(v => v.Setting != e.Setting)).Select(e => (e.Setting, e.Value))
            .Concat(values.Where(v => v.Json != null)));
    }
    private static (string Setting, string Json)[] Values(IReadOnlyList<DraftPatch> patches) =>
        patches.Select(p => (p.Setting, Json: p.Reverts ? null : SettingPaths<TSettings>.Json(p.Setting, p.Value))).ToArray();
    /// <summary>
    /// Sets or reverts settings; a setting set to its applied value leaves the draft, and setting one in conflict keeps
    /// the draft's new value. Returns the new version.
    /// </summary>
    public int Edit(TSettings applied, IReadOnlyList<DraftPatch> patches)
    {
        foreach (var (setting, json) in Values(patches))
        {
            int at = _edits.FindIndex(e => e.Setting == setting);
            string was = SettingPaths<TSettings>.Json(applied, setting);
            if (json == null || json == was) { if (at >= 0) _edits.RemoveAt(at); }
            else if (at >= 0) _edits[at] = new(setting, json, was);
            else _edits.Add(new(setting, json, was));
        }
        return NewVersion(null);
    }
    /// <summary>Reverts every setting; returns the new version.</summary>
    public int Revert() { _edits.Clear(); return NewVersion(null); }
    /// <summary>Refuses an Apply of <paramref name="version"/>: the draft changed since, or it holds conflicts.</summary>
    public void CheckApplicable(int version)
    {
        if (version != Version) throw ChangedSince(version);
        if (_edits.Count(e => e.ConflictAt != null) is > 0 and var conflicts)
            throw new InvalidOperationException(conflicts == 1 ? "Keep or revert the conflicting setting first." : $"Keep or revert the {conflicts} conflicting settings first.");
    }
    /// <summary>What changed since <paramref name="version"/>; a version too old to be kept counts every setting of the draft as changed.</summary>
    private DraftChangedException ChangedSince(int version)
    {
        var then = _versions.FirstOrDefault(v => v.Version == version);
        var before = (then.Edits ?? []).ToDictionary(e => e.Setting, e => e.Value, StringComparer.Ordinal);
        var now = _edits.ToDictionary(e => e.Setting, e => e.Value, StringComparer.Ordinal);
        var settings = before.Keys.Union(now.Keys).Where(k => before.GetValueOrDefault(k) != now.GetValueOrDefault(k)).ToArray();
        return new(settings, _versions.LastOrDefault(v => v.Version > version && v.AppliedBy != null).AppliedBy);
    }
    /// <summary>Takes the edits onto settings <paramref name="by"/> applied at <paramref name="at"/> (see the class remarks).</summary>
    public void Rebase(TSettings applied, string by, DateTime at)
    {
        for (int i = _edits.Count - 1; i >= 0; i--)
        {
            var e = _edits[i]; string now = SettingPaths<TSettings>.Json(applied, e.Setting);
            if (now == e.Was) continue;
            if (now == e.Value) _edits.RemoveAt(i);
            else _edits[i] = e with { Was = now, ConflictBy = by, ConflictAt = at };
        }
        NewVersion(by);
    }
    /// <summary>As a state is restored: its saved edits of settings that still exist and still differ.</summary>
    public void Restore(IEnumerable<DraftEdit> edits, TSettings applied)
    {
        _edits.AddRange((edits ?? []).Where(e => SettingPaths<TSettings>.Exists(e.Setting) && e.Value != SettingPaths<TSettings>.Json(applied, e.Setting)));
        NewVersion(null);
    }
    private int NewVersion(string appliedBy)
    {
        Version++;
        _versions.AddLast((Version, _edits.ToArray(), appliedBy));
        while (_versions.Count > 64) _versions.RemoveFirst();
        return Version;
    }
}
