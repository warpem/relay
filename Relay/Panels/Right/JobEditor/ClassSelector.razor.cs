using Microsoft.AspNetCore.Components;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.JobResources;
using Refund.Utils;

namespace Relay.Panels.Right.JobEditor;

/// <summary>
/// Chooses which classes of a multi-class source reach one input connection. Map inputs take a
/// count per class (0 excludes it, more than 1 repeats it), single-class inputs take exactly one
/// class, and particle inputs include or exclude each class. The class list is read from the
/// source on every render, so it follows upstream reconfiguration.
/// </summary>
public partial class ClassSelector : ComponentBase
{
    private enum Mode { Counter, Single, Include }

    private sealed record ClassEntry(int Id, string PreviewPath);

    [Parameter, EditorRequired] public ReadOnlyPortOut Source { get; set; }

    [Parameter] public ClassSelection Selection { get; set; }

    /// <summary>Whether the target reads exactly one class.</summary>
    [Parameter] public bool SingleClass { get; set; }

    [Parameter] public bool Disabled { get; set; }

    [Parameter] public EventCallback<ClassSelection> SelectionChanged { get; set; }

    private List<ClassEntry> _classes = [];
    private Mode _mode;
    private int? _chosen;
    private string _cacheKey;

    protected override void OnParametersSet()
    {
        _mode = Source?.ResourceType == typeof(ParticleSet) ? Mode.Include
            : SingleClass ? Mode.Single
            : Mode.Counter;
        var ids = Source?.GetClassIds() ?? [];
        // A single class leaves nothing to choose, except how often a map is repeated.
        bool show = ids.Count > 1 || (ids.Count == 1 && (_mode == Mode.Counter || Selection != null));
        var previews = show ? Source.GetClassPreviewPaths() : null;
        _classes = show ? ids.Distinct().Select(id => new ClassEntry(id, previews.GetValueOrDefault(id))).ToList() : [];
        // A class selected twice (e.g. before the target switched to one reference) is not a valid choice.
        var received = _classes.SelectMany(c => Enumerable.Repeat(c.Id, CountFor(c.Id))).ToList();
        _chosen = received.Count == 1 ? received[0] : null;
        _cacheKey = Source?.Job.UpdateDate.Ticks.ToString();
    }

    private int CountFor(int id) => Selection?.CountFor(id) ?? 1;

    private string Summary
    {
        get
        {
            int total = _classes.Count;
            int included = _classes.Count(c => CountFor(c.Id) > 0);
            switch (_mode)
            {
                case Mode.Single:
                    return _chosen is { } id ? $"Class {id}" : null;
                case Mode.Include:
                    return included == total
                        ? total == 1 ? "1 class" : $"All {total} classes"
                        : $"{included} of {StringExtensions.Plural(total, "class", "classes")}";
                default:
                    int maps = _classes.Sum(c => CountFor(c.Id));
                    if (maps == total && included == total)
                        return total == 1 ? null : $"All {total} classes";
                    return maps == included
                        ? $"{included} of {StringExtensions.Plural(total, "class", "classes")}"
                        : $"{StringExtensions.Plural(maps, "map")} from {included} of {StringExtensions.Plural(total, "class", "classes")}";
            }
        }
    }

    private string TileTitle(int id, int count) => _mode switch
    {
        Mode.Single => _chosen == id ? $"Class {id} (chosen)" : $"Use class {id}",
        Mode.Include => count > 0 ? $"Exclude class {id}" : $"Include class {id}",
        _ => count > 0 ? $"Exclude class {id}" : $"Include class {id}"
    };

    private Task Toggle(int id)
    {
        if (_mode == Mode.Single)
            return _chosen == id ? Task.CompletedTask : Change(ClassSelection.Single(id));
        return SetCount(id, CountFor(id) > 0 ? 0 : 1);
    }

    private Task SetCount(int id, int count)
    {
        count = Math.Clamp(count, 0, _mode == Mode.Include ? 1 : ClassSelection.MaxCount);
        var selection = (Selection ?? new ClassSelection(new Dictionary<int, int>())).WithCount(id, count);
        // Every class once, including classes added upstream later, is the same as no selection.
        return Change(selection.Counts.Count == 0 && selection.Unlisted == 1 ? null : selection);
    }

    private Task Change(ClassSelection selection) =>
        selection == Selection ? Task.CompletedTask : SelectionChanged.InvokeAsync(selection);
}
