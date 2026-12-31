namespace GA.Business.ML.Tests.TestInfrastructure;

using System.Text.RegularExpressions;

/// <summary>
///     Replays the examples written in an <c>@ai:</c> annotation against its regex. Four verbs, separated by
///     semicolons, with an optional note in parentheses that nothing checks:
///     <c>accepts "C"</c>, <c>rejects "H7"</c>, <c>finds "Am", "F" in "Am F"</c> (every match, in order) and
///     <c>splits "Cm7" into "C", "m7"</c> (the groups of the first match, in order).
/// </summary>
public static partial class RegexExamples
{
    private const string Strings = """
        "(?:[^"\\]|\\.)*"(?:\s*,\s*"(?:[^"\\]|\\.)*")*
        """;

    [GeneratedRegex($"""\G\s*(?<verb>accepts|rejects|finds|splits)\s+(?<a>{Strings})(?:\s+(?<link>in|into)\s+(?<b>{Strings}))?(?:\s*\([^()]*\))?\s*(?:;|$)""")]
    private static partial Regex Clause();

    [GeneratedRegex("""
        "((?:[^"\\]|\\.)*)"
        """)]
    private static partial Regex Quoted();

    /// <summary>
    ///     What each example should give and gives instead: empty when they all hold, null when the claim is not
    ///     made of examples.
    /// </summary>
    public static List<string>? Failures(Regex regex, string claim)
    {
        List<string> failures = [];
        var position = 0;
        do
        {
            var clause = Clause().Match(claim, position);
            if (!clause.Success)
            {
                return null;
            }

            position += clause.Length;
            var a = Read(clause.Groups["a"].Value);
            var b = Read(clause.Groups["b"].Value);
            switch (clause.Groups["verb"].Value, clause.Groups["link"].Value)
            {
                case ("accepts", ""):
                    failures.AddRange(a.Where(x => !regex.IsMatch(x)).Select(x => $"rejects \"{x}\""));
                    break;
                case ("rejects", ""):
                    failures.AddRange(a.Where(x => regex.IsMatch(x)).Select(x => $"accepts \"{x}\", as \"{regex.Match(x).Value}\""));
                    break;
                case ("finds", "in") when b.Length == 1:
                    Compare(a, [.. regex.Matches(b[0]).Select(m => m.Value)], $"finds {{0}} in \"{b[0]}\"");
                    break;
                case ("splits", "into") when a.Length == 1:
                    Compare(b, [.. regex.Match(a[0]).Groups.Values.Skip(1).Select(g => g.Value)], $"splits \"{a[0]}\" into {{0}}");
                    break;
                default:
                    return null;
            }
        } while (position < claim.Length);

        return failures;

        void Compare(string[] expected, string[] actual, string sentence)
        {
            if (!expected.SequenceEqual(actual))
            {
                failures.Add(string.Format(sentence, actual.Length == 0 ? "nothing" : string.Join(", ", actual.Select(x => $"\"{x}\""))));
            }
        }
    }

    private static string[] Read(string strings) =>
        [.. Quoted().Matches(strings).Select(m => m.Groups[1].Value.Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\"))];
}
