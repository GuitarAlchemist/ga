namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Plugins;
using GA.Business.ML.Agents.Skills;
using GA.Business.ML.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

/// <summary>
/// The diatonic-chords skill answers with a model that cannot decline, so of the messages the
/// orchestrator reads with a diatonic-chords turn it takes only a fragment naming the new key
/// (eval case conv-key-followup-minor). Live on 2026-12-01, without this check, "How do I develop
/// a good finger vibrato?" and "Thanks!" after "What are the diatonic chords in C major?" were
/// answered by the skill.
/// </summary>
[TestFixture]
public class DiatonicChordsFollowUpTests
{
    private static readonly DiatonicChordsSkill Skill = new(
        Mock.Of<IMcpToolsProvider>(),
        Mock.Of<IChatClientFactory>(),
        NullLoggerFactory.Instance);

    [TestCase("And in its relative minor?")]
    [TestCase("And in G?")]
    [TestCase("What about F major?")]
    [TestCase("and in Bb?")]
    [TestCase("What about F# minor?")]
    [TestCase("And the parallel minor?")]
    public void FragmentNamingAKey_IsAccepted(string message) =>
        Assert.That(Skill.AcceptsFollowUp(message), Is.True);

    [TestCase("How do I develop a good finger vibrato?")]
    [TestCase("Who was Django Reinhardt?")]
    [TestCase("Thanks!")]
    [TestCase("Which of these chords is the dominant?")]
    [TestCase("Can you show me a good exercise to play all of these in A major up the neck?")]
    public void OtherQuestion_IsNotAccepted(string message) =>
        Assert.That(Skill.AcceptsFollowUp(message), Is.False);
}
