using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// A page in Setup's rail: its title and key values; how many of its settings the draft changes; its first issue; whether
/// its stage is off; how many results of its stage applying redoes, in words for the tooltip; whether it sits on the
/// pipeline's line; whether a divider separates it from the page above; whether it is a branch, a dead end off the page
/// above drawn on a line beside the pipeline's; and, for a checkpoint, how the rail draws it (null for a stage).
/// </summary>
public sealed record SetupRailEntry<TPage>(TPage Page, string Title, string Summary, int Changed, SettingIssue Issue, bool Off, int Redo, string RedoText,
    bool Track, bool DividerBefore = false, bool Branch = false, SetupRailCheckpoint Checkpoint = null);

/// <summary>A checkpoint on the rail, where processing waits for its estimates: how far they are, and whether applying the draft makes them anew.</summary>
public sealed record SetupRailCheckpoint(SetupCheckpointLook Look, bool Anew);

/// <summary>
/// A checkpoint's state as its diamond shows it: collecting its members, estimating or needing a value, settled, settled
/// with part of it being estimated again, failed, or known from the settings.
/// </summary>
public enum SetupCheckpointLook { Collecting, Attention, Settled, Reestimating, Failed, Known }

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

/// <summary>A table of what applying does: its column heads; the first <see cref="Labels"/> columns name the row, every later one holds numbers.</summary>
public sealed record SetupImpactTable(IReadOnlyList<string> Heads, IReadOnlyList<IReadOnlyList<string>> Rows, int Labels = 1);

/// <summary>What an Apply does: one consequence per line, and the details, its tables and facts.</summary>
public sealed record SetupImpactView(IReadOnlyList<string> Consequences, IReadOnlyList<SetupImpactTable> Tables, IReadOnlyList<KeyValuePair<string, string>> Facts)
{
    public static readonly SetupImpactView None = new([], [], []);
    public bool HasDetails => Tables.Count > 0 || Facts.Count > 0;
}

/// <summary>A bar action: its label, and why it is disabled (null when it is not).</summary>
public sealed record SetupBarAction(string Label, string Blocked);

/// <summary>
/// The changes bar as a session's Setup puts it into words. With a draft (<see cref="Drafted"/>): its changes (the first
/// few, the rest counted in <see cref="More"/>), the conflicts, what keeps it from applying (<see cref="Problem"/>, an
/// invalid draft; <see cref="Refusal"/>, a change that cannot apply now), and what applying does. <see cref="Primary"/> is
/// Apply, or Start without a draft while stopped; null when there is no action. With <see cref="Confirm"/> set, the primary
/// action asks first, showing the details. <see cref="Alternative"/> is another way to apply the draft, beside Apply, which
/// always asks first and shows what it does as projected when asked (null when there is none). Without a draft: when
/// settings were last applied and by whom. <see cref="Waits"/> is what a start leaves waiting.
/// </summary>
public sealed record SetupBarView(bool Drafted, int Version, IReadOnlyList<SetupChangeLine> Items, int ChangeCount, string More,
    IReadOnlyList<SetupConflictLine> Conflicts, string Problem, string Refusal, SetupImpactView Impact, IReadOnlyList<string> Waits,
    SetupBarAction Primary, bool Confirm, SetupBarAction Alternative, DateTime? LastAppliedAt, string LastAppliedBy, bool HasHistory);
