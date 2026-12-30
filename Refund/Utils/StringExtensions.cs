using System.Globalization;
using System.Text.RegularExpressions;

namespace Refund.Utils;

public static class StringExtensions
{
    public static string ReplaceRegex(this string input, string pattern, string replacement)
    {
        // Insert the replacement literally. The single-string Regex.Replace overload treats the
        // replacement as a substitution template where "$$" means a literal "$", "${name}" is a
        // group reference, etc. — which silently corrupts shell content like "$$" (PID) or
        // "${VAR:-default}". Using a MatchEvaluator inserts the value verbatim.
        return Regex.Replace(input, pattern, _ => replacement);
    }

    /// <summary>"1 job", "1,234 jobs"; pass <paramref name="plural"/> for irregular nouns.</summary>
    public static string Plural(int count, string noun, string plural = null) =>
        $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? noun : plural ?? noun + "s")}";
}
