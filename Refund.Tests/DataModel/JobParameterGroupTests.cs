using System.Reflection;
using Refund.DataModel;
using Refund.Jobs.Common.Tools.ExpandSymmetry;
using Refund.UIFields;

namespace Refund.Tests.DataModel;

[Collection("JobRegistry")]
public class JobParameterGroupTests
{
    public JobParameterGroupTests() => JobRegistry.EnsurePopulated();

    [Fact]
    public void TypeWithoutGroups_HasOnlyTheUnnamedGroup()
    {
        Assert.Equal(new[] { string.Empty },
                     Job.TypeParameterCategories[typeof(ExpandSymmetry)].Keys.ToArray());
    }

    [Fact]
    public void EveryType_PutsEachFieldInTheLastGroupItsOwnTypeDeclaredBeforeIt()
    {
        // Each type's group assignment is recomputed here from its own attributes alone: a field
        // belongs to the last [UiFieldGroup] declared at or before it in that type, else to "".
        var mismatches = new List<string>();

        foreach ((Type type, Dictionary<string, List<PropertyInfo>> registered) in Job.TypeParameterCategories)
        {
            string group = string.Empty;
            var expected = new Dictionary<string, List<string>>();

            foreach (var prop in type.GetProperties().Where(p => p.GetCustomAttributes<UiFieldBase>(false).Any()))
            {
                if (prop.GetCustomAttribute<UiFieldGroup>() is { } attribute)
                    group = attribute.Label ?? string.Empty;

                if (!expected.TryGetValue(group, out var names))
                    expected[group] = names = new List<string>();
                names.Add(prop.Name);
            }

            string Describe(IEnumerable<KeyValuePair<string, List<string>>> groups) =>
                string.Join("; ", groups.Select(g => $"'{g.Key}': {string.Join(",", g.Value)}"));

            string actual = Describe(registered.Select(g => KeyValuePair.Create(g.Key, g.Value.Select(p => p.Name).ToList())));
            string wanted = Describe(expected);

            if (actual != wanted)
                mismatches.Add($"{type.Name}: registered [{actual}], expected [{wanted}]");
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }
}
