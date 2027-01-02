namespace GA.Business.ML.Tests.Unit;

using System.Reflection;
using System.Text.RegularExpressions;
using GA.Business.ML.Tests.TestInfrastructure;

/// <summary>
///     Keeps the examples in the code true: an annotation marked <c>[T:test … src:examples]</c> says what the regex
///     below it accepts and refuses, and this test asks the regex. Change the regex, and a false example fails here.
/// </summary>
[TestFixture]
public partial class AnnotatedRegexTests
{
    [GeneratedRegex(@"^\s*//\s*@ai:[a-z-]+\s+(?<claim>.+?)\s+\[T:test\b[^\]]*\bsrc:examples\]")]
    private static partial Regex Annotation();

    [GeneratedRegex(@"\b(?:class|record|struct|record\s+struct)\s+(?<name>\w+)")]
    private static partial Regex TypeName();

    [GeneratedRegex(@"\bRegex\s+(?<name>\w+)\s*(?:\(\)|=|\{|;)")]
    private static partial Regex Member();

    private static IEnumerable<TestCaseData> Annotations()
    {
        var root = Root();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Common"), "*.cs", SearchOption.AllDirectories).Order())
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (Annotation().Match(lines[i]) is not { Success: true } annotation)
                {
                    continue;
                }

                // The nearest type above may be a nested one that is already closed, so all are kept, nearest first.
                string[] types = [.. lines[..i].Where(x => !x.TrimStart().StartsWith("//")).SelectMany(x => TypeName().Matches(x)).Select(x => x.Groups["name"].Value).Reverse().Distinct()];
                var member = lines[i..].Where(x => !x.TrimStart().StartsWith("//")).Select(x => Member().Match(x)).FirstOrDefault(x => x.Success)?.Groups["name"].Value ?? "";
                yield return new TestCaseData(types, member, annotation.Groups["claim"].Value)
                    .SetName($"{Path.GetFileNameWithoutExtension(file)}.{member}, line {i + 1}");
            }
        }
    }

    [TestCaseSource(nameof(Annotations))]
    public void ItsExamplesHold(string[] types, string member, string claim)
    {
        var regex = types.Select(type => Find(type, member)).FirstOrDefault(x => x is not null);
        Assert.That(regex, Is.Not.Null, $"no regex named {member} found below it: an annotated regex has to be a field, a property or a [GeneratedRegex] method");
        Assert.That(RegexExamples.Failures(regex!, claim), Is.Not.Null.And.Empty, claim);
    }

    private static Regex? Find(string type, string member)
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var dll in Directory.EnumerateFiles(AppContext.BaseDirectory, "GA.*.dll"))
        {
            foreach (var t in Types(Assembly.LoadFrom(dll)).Where(t => t.Name == type))
            {
                if ((t.GetMethod(member, all, []) is { } method ? method.Invoke(null, null) : t.GetField(member, all)?.GetValue(null) ?? t.GetProperty(member, all)?.GetValue(null)) is Regex regex)
                {
                    return regex;
                }
            }
        }

        return null;
    }

    private static IEnumerable<Type> Types(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.OfType<Type>();
        }
    }

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "AllProjects.slnx")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("AllProjects.slnx not found above the test folder");
    }
}
