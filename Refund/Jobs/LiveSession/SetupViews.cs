using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// A page in Setup's rail: its title and key values; how many of its settings the draft changes; its first issue; whether
/// its stage is off; how many results of its stage applying redoes, in words for the tooltip; whether it sits on the
/// pipeline's line; and whether a divider separates it from the page above.
/// </summary>
public sealed record SetupRailEntry<TPage>(TPage Page, string Title, string Summary, int Changed, SettingIssue Issue, bool Off, int Redo, string RedoText,
    bool Track, bool DividerBefore = false);

/// <summary>
/// A changed setting as the changes bar lists it: where it is ("CTF · High-resolution limit") and its value before and
/// after; a setting whose change is told in words (a folder added) has no before. <see cref="Tag"/> marks a change that
/// cannot apply now, e.g. "needs a stop".
/// </summary>
public sealed record SetupChangeLine(string Setting, string Path, string Before, string After, string Tag = null)
{
    public override string ToString() => Before == null ? $"{Path}: {After}" : $"{Path} {Before} → {After}";
}

/// <summary>A draft setting applied otherwise meanwhile: the draft's value and the applied one, who applied it ("" when unnamed) and when.</summary>
public sealed record SetupConflictLine(string Setting, string Name, string Mine, string Applied, string By, string At);

/// <summary>A table of what applying does: its column heads, the first naming the rows; every later column holds numbers.</summary>
public sealed record SetupImpactTable(IReadOnlyList<string> Heads, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>A bar action: its label, and why it is disabled (null when it is not).</summary>
public sealed record SetupBarAction(string Label, string Blocked);

/// <summary>
/// The changes bar as a session's Setup puts it into words. With a draft (<see cref="Drafted"/>): its changes (the first
/// few, the rest counted in <see cref="More"/>), the conflicts, what keeps it from applying (<see cref="Problem"/>, an
/// invalid draft; <see cref="Refusal"/>, a change that cannot apply now), what applying does, one consequence per line,
/// and the details table and facts. <see cref="Primary"/> is Apply, or Start without a draft while stopped; null when
/// there is no action. With <see cref="Confirm"/> set, the primary action asks first, showing the details. Without a draft:
/// when settings were last applied and by whom, and what a start leaves waiting.
/// </summary>
public sealed record SetupBarView(bool Drafted, int Version, IReadOnlyList<SetupChangeLine> Items, int ChangeCount, string More,
    IReadOnlyList<SetupConflictLine> Conflicts, string Problem, string Refusal, IReadOnlyList<string> Consequences, IReadOnlyList<string> Waits,
    SetupBarAction Primary, bool Confirm, IReadOnlyList<SetupImpactTable> Tables, IReadOnlyList<KeyValuePair<string, string>> Facts,
    DateTime? LastAppliedAt, string LastAppliedBy, bool HasHistory)
{
    public bool HasDetails => Tables.Count > 0 || Facts.Count > 0;
}
