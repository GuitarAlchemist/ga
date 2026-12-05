namespace GaApi.Tests.Services;

using System.Text.RegularExpressions;
using GaApi.Services;

/// <summary>
/// The anonymous chord search passes the user's text to a MongoDB regex. It must match that
/// text literally: metacharacters such as parentheses or quantifiers are searched for as
/// written, never run as a pattern.
/// </summary>
[TestFixture]
public class ChordSearchPatternTests
{
    [TestCase("Cmaj7(#11)", "Cmaj7(#11)", true)]
    [TestCase("maj7", "CMAJ7", true)]
    [TestCase("C.*", "Cmaj7", false)]
    [TestCase("(a+)+$", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaab", false)]
    [TestCase("(a+)+$", "x(a+)+$y", true)]
    public void ContainsIgnoringCase_MatchesTheTextLiterally(string query, string candidate, bool expected)
    {
        var pattern = MongoDbService.ContainsIgnoringCase(query);

        Assert.Multiple(() =>
        {
            Assert.That(pattern.Options, Is.EqualTo("i"));
            Assert.That(
                Regex.IsMatch(candidate, pattern.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)),
                Is.EqualTo(expected));
        });
    }
}
