namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

[TestFixture]
public sealed class ModeDisplayMutationGuardTests
{
    [TestCase("Now start it from D. What mode is that?", "D dorian: D – E – F – G – A – B – C.")]
    [TestCase("Transpose it to D.", "D major: D – E – F# – G – A – B – C#.")]
    public async Task RenderedAnswerAgreesWithTheMusicalResult(string question, string expected)
    {
        IOrchestratorSkill skill = new ScaleInfoSkill(NullLogger<ScaleInfoSkill>.Instance);
        ChatHistoryTurn[] history = [new("user", "Spell the C major scale.")];
        var response = await skill.ExecuteAsync(question, history);
        Assert.That(response.Declined, Is.False);
        Assert.That(response.Result, Is.EqualTo(expected));
    }
}
