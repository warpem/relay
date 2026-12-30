using System.Reflection;
using Refund.DataModel;
using Refund.UIFields;

namespace Refund.Tests.UIFields;

/// <summary>
/// Catches text passed positionally into the wrong attribute slot, such as help text in a unit,
/// which renders as "Number of fiducials (Target number of fiducials for etomo to find…)".
/// </summary>
[Collection("JobRegistry")]
public class UiFieldArgumentTests
{
    // Longest legitimate unit today: "unbinned pixels".
    private const int MaxUnitLength = 16;
    private const int MaxUnitWords = 2;

    public UiFieldArgumentTests() => JobRegistry.EnsurePopulated();

    private static IEnumerable<(Type Type, PropertyInfo Property, UiFieldBase Field)> AllFields() =>
        Job.TypeUiFields.SelectMany(t => t.Value.Select(f => (t.Key, f.Key, f.Value)));

    private static string Slot(UiFieldBase field, string name) =>
        field.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(field) as string;

    [Fact]
    public void Units_AreUnits()
    {
        var offenders = AllFields()
            .Select(f => (f.Type, f.Property, Unit: Slot(f.Field, "Unit")))
            .Where(f => !string.IsNullOrEmpty(f.Unit) && (f.Unit.Length > MaxUnitLength || f.Unit.Split(' ').Length > MaxUnitWords))
            .Select(f => $"{f.Type.Name}.{f.Property.Name}: unit '{f.Unit}'")
            .ToList();

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void CliNames_HaveNoWhitespace()
    {
        var offenders = AllFields()
            .Where(f => f.Field.CliName != null && f.Field.CliName.Any(char.IsWhiteSpace))
            .Select(f => $"{f.Type.Name}.{f.Property.Name}: CLI name '{f.Field.CliName}'")
            .ToList();

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void DataDelegates_Resolve()
    {
        var offenders = AllFields()
            .Where(f => !string.IsNullOrEmpty(f.Field.DataDelegateName) && f.Field.DataDelegate == null)
            .Select(f => $"{f.Type.Name}.{f.Property.Name}: data delegate '{f.Field.DataDelegateName}'")
            .ToList();

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }
}
