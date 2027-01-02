namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Without embeddings, the router asks each skill in turn whether it claims the message. ModesSkill
/// answers from the catalog and needs no model, but it declined these corpus prompts, so they reached
/// the model fallback and ended as "service unavailable" on every daily run.
/// </summary>
[TestFixture]
public sealed class ModesSkillKeywordFallbackTests
{
    private static readonly ModesSkill Skill = new(NullLogger<ModesSkill>.Instance);

    // Each expected text comes from the prompt's own `contains` in the GaApi corpus.
    [TestCase("What are the modes of the major scale", "Mixolydian")]
    [TestCase("What are the modes of melodic minor", "Lydian Dominant")]
    [TestCase("What are the modes of harmonic minor", "Phrygian")]
    [TestCase("What are the byzantine modes", "Byzantine")]
    [TestCase("Phrygian dominant", "Phrygian Dominant")]
    [TestCase("Tell me about Hijaz", "Phrygian Dominant")]
    [TestCase("What is the altered scale", "Altered")]
    [TestCase("What is the whole tone scale", "Whole Tone")]
    [TestCase("What is the diminished scale", "Diminished")]
    [TestCase("List atonal modal families", "200 families")]
    [TestCase("List symmetric atonal families", "symmetric")]
    public async Task ClaimsAndAnswersWithoutEmbeddings(string message, string expected)
    {
        Assert.That(Skill.CanHandle(message), Is.True);
        Assert.That((await Skill.ExecuteAsync(message)).Result.Contains(expected, StringComparison.Ordinal), Is.True);
    }

    // The first skill to claim a message gets it, so these must reach the skills registered later.
    [TestCase("what is a major third")]
    [TestCase("what is the perfect fifth")]
    [TestCase("major third")]
    [TestCase("tell me about a major seventh chord")]
    [TestCase("What is the interval class vector of C E G")]
    [TestCase("Which mode fits Cmaj7")]
    [TestCase("Phrygian dominant over G7")]
    [TestCase("improvise with phrygian dominant")]
    [TestCase("What are the modes of C major")]
    // One bare word that is also a scale name, and a misspelt family the skill would answer wrongly.
    [TestCase("Chinese")]
    [TestCase("modes of melodi minor")]
    public void LeavesOtherQuestionsAlone(string message) =>
        Assert.That(Skill.CanHandle(message), Is.False);
}
