namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Skills;
using GA.Domain.Services.Atonal.Grothendieck;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Multilingual probe of 2026-11-29: "What is the tritone substitution for G7?" listed five ICV
/// neighbours and never Db7, in English and in French; the judge gave it 0 in every run. A
/// dominant's tritone substitute has the same ICV, so the neighbour search cannot find it.
/// </summary>
[TestFixture]
public sealed class ChordSubstitutionTritoneTests
{
    private static readonly ChordSubstitutionSkill Skill =
        new(new GrothendieckService(), NullLogger<ChordSubstitutionSkill>.Instance);

    [TestCase("What is the tritone substitution for G7?", "**Db7** — tritone substitution", "B and F")]
    [TestCase("Substitutes for D7", "**Ab7** — tritone substitution", "F# and C")]
    [TestCase("What can I play instead of Db7?", "**G7** — tritone substitution", "F and B")]
    public async Task DominantSeventh_ListsItsTritoneSubstituteFirst(string question, string substitute, string guideTones)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain(substitute));
            Assert.That(response.Result, Does.Contain($"guide tones {guideTones}"));
            Assert.That(response.Result.IndexOf(substitute, StringComparison.Ordinal),
                Is.LessThan(response.Result.IndexOf("Close by ICV distance", StringComparison.Ordinal)));
        });
    }

    [TestCase("Substitutes for Cmaj7")]
    [TestCase("What can I play instead of Dm7?")]
    public async Task OtherChords_HaveNoTritoneSubstitute(string question)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.That(response.Result, Does.Not.Contain("tritone substitution"));
    }
}
