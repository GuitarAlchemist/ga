namespace GaApi.Tests.Corpus;

using System.Text.Json;
using NUnit.Framework;

[TestFixture]
public class CorpusVerdictsTests
{
    // FallbackChatApplicationService.UnavailableAnswer. It names three prompts of the corpus.
    private const string UnavailableAnswer =
        "Our reasoning service is currently unavailable, so this question could not be answered. " +
        "This is on our side, not your prompt. Try again in a moment, or use a deterministic music-theory query " +
        "(e.g. \"modes of C major\", \"relative minor of G major\", \"transpose C E G to D\") which doesn't depend on the LLM.";

    // The answers RelativeKeySkillTests pins for these two keys.
    private const string RelativeMinorOfEb =
        "The relative minor of **Eb major** is **Cm**.\n\nBoth share the same key signature (3 flats). " +
        "Same notes, different tonal center — the relative minor starts on the 6th degree of the major scale.";
    private const string RelativeMinorOfBb =
        "The relative minor of **Bb major** is **Gm**.\n\nBoth share the same key signature (2 flats). " +
        "Same notes, different tonal center — the relative minor starts on the 6th degree of the major scale.";

    [TestCase(UnavailableAnswer, null)]
    [TestCase("The chatbot can't serve a request right now. Reason: Configured chat provider is unavailable.", null)]
    [TestCase("I couldn't transpose that chord right now. Please try again.", "semantic")]
    [TestCase("whatever the wording becomes", "error-unavailable")]
    [TestCase("whatever the wording becomes", "readiness-blocked")]
    [TestCase("", "fallback-timeout")]
    public void OutageReason_Outage_IsReported(string answer, string? routingMethod) =>
        Assert.That(CorpusVerdicts.OutageReason(answer, routingMethod), Is.Not.Null);

    [TestCase("The modes of C major are Ionian, Dorian, Phrygian.", "semantic")]
    [TestCase("G major has the notes E, G, B.", "keyword")]
    [TestCase("I encountered an error processing your request. Please try again.", "semantic")]
    [TestCase("", null)]
    public void OutageReason_WrongOrAmbiguousAnswer_StaysAnAnswer(string answer, string? routingMethod) =>
        Assert.That(CorpusVerdicts.OutageReason(answer, routingMethod), Is.Null);

    [TestCase(RelativeMinorOfEb, "E major")]
    [TestCase(RelativeMinorOfEb, "C#m")]
    [TestCase(RelativeMinorOfBb, "B major")]
    [TestCase("Cm7 – F7 – Bbmaj7", "Dm")]
    public void ContainsBanned_LookAlikes_AreNotBanned(string answer, string phrase) =>
        Assert.That(CorpusVerdicts.ContainsBanned(answer, phrase), Is.False);

    [TestCase("The relative minor of **E major** is **C#m**.", "E major")]
    [TestCase("The relative minor of **E major** is **C#m**.", "C#m")]
    [TestCase("Cm7 – F7 – Bbmaj7 – Gm7", "Gm")]
    [TestCase("Amm is not a chord", "Amm")]
    [TestCase("Play it over G MIXOLYDIAN", "Mixolydian")]
    public void ContainsBanned_ThePhrase_IsBanned(string answer, string phrase) =>
        Assert.That(CorpusVerdicts.ContainsBanned(answer, phrase), Is.True);

    [Test]
    public void ToJsonLine_CarriesTheThreeVerdicts()
    {
        foreach (var verdict in Enum.GetValues<CorpusVerdict>())
        {
            using var line = JsonDocument.Parse(new CorpusResult("What is \"C7b9\"", "chords", verdict, null).ToJsonLine());
            Assert.That(line.RootElement.GetProperty("verdict").GetString(), Is.EqualTo(verdict.ToString().ToUpperInvariant()));
            Assert.That(line.RootElement.GetProperty("prompt").GetString(), Is.EqualTo("What is \"C7b9\""));
        }
    }
}
