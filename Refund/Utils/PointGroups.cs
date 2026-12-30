using System.Text.RegularExpressions;

namespace Refund.Utils;

/// <summary>Point-group names accepted by the processing tools, case-insensitive.</summary>
public static class PointGroups
{
    // RELION's and Warp's groups. Neither implements I5; Warp caps n at 99.
    private static readonly Regex Any = new(@"^(C[1-9][0-9]?[HV]?|CI|CS|S[1-9][0-9]?|D[1-9][0-9]?[HV]?|T[DH]?|OH?|I[1-4]?H?)$",
                                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Beam's groups: proper rotations only, as in beam.symmetry.canonical_point_group.
    private static readonly Regex Proper = new(@"^([CD][1-9][0-9]?|T|O|I[1-4]?)$",
                                               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsPointGroup(string name, bool properOnly = false) =>
        name != null && (properOnly ? Proper : Any).IsMatch(name);

    /// <summary>
    /// The groups in <paramref name="value"/>: one name, or with <paramref name="allowList"/> a comma-separated list
    /// whose entries may be padded with spaces (Beam strips them).
    /// </summary>
    public static string[] Split(string value, bool allowList) =>
        allowList ? value.Split(',').Select(g => g.Trim()).ToArray() : [value];

    /// <summary>A message for an invalid value, or null. An empty value is left to the field's own rules.</summary>
    public static string Error(string value, bool properOnly = false, bool allowList = false)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        if (Split(value, allowList).FirstOrDefault(g => !IsPointGroup(g, properOnly)) is not { } invalid)
            return null;

        string name = invalid.Length == 0 ? "An empty entry" : $"'{invalid}'";
        return properOnly
            ? $"{name} is not a proper point group. Use Cn or Dn (n = 1–99), T, O, I, or I1–I4."
            : $"{name} is not a point group. Use Cn or Dn (n = 1–99), T, O, I, I1–I4, or an improper group such as Cnv, Dnh or Oh.";
    }
}
