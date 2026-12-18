namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

[TestFixture]
public sealed class ModeFollowUpPilotTests
{
    private static readonly ChatHistoryTurn[] History =
    [
        new("user", "Spell the C major scale."),
        new("assistant", "C D E F G A B")
    ];

    private static IOrchestratorSkill Skill() => new ScaleInfoSkill(NullLogger<ScaleInfoSkill>.Instance);

    [TestCase("Now start it from D. What mode is that?", "D")]
    [TestCase("Transpose it to D.", "D")]
    [Category("PilotTonicOnly")]
    public async Task TonicOnlyWouldGiveTheSameScoreToBothOperations(string prompt, string tonic)
    {
        var skill = Skill();
        Assert.That(skill.CanHandle(prompt), Is.True);
        var answer = await skill.ExecuteAsync(prompt, History);
        Assert.That(answer.Evidence, Does.Contain($"Tonic: {tonic}"), answer.Result);
    }

    [TestCase("Now start it from D. What mode is that?", "Dorian", "D, E, F, G, A, B, C")]
    [TestCase("Start it on A.", "Aeolian", "A, B, C, D, E, F, G")]
    [TestCase("Transpose it to D.", "Major", "D, E, F#, G, A, B, C#")]
    [TestCase("Transpose it to F.", "Major", "F, G, A, Bb, C, D, E")]
    public async Task RootedOrderAndSpellingDistinguishTheOperations(string prompt, string mode, string notes)
    {
        var answer = await Skill().ExecuteAsync(prompt, History);
        Assert.That(answer.Evidence, Does.Contain($"Mode: {mode}").And.Contain($"Notes: {notes}"), answer.Result);
    }

    [TestCase("Start it from G#.", true)]
    [TestCase("Transpose it to G#.", false)]
    public async Task OnlyTranspositionRequiresAStandardMajorKeyAtTheDestination(string prompt, bool rotation)
    {
        ChatHistoryTurn[] history = [new("user", "Spell the B major scale.")];
        var skill = Skill();

        Assert.That(skill.ClaimsExplicitFollowUp(prompt, history), Is.EqualTo(rotation));
        var answer = await skill.ExecuteAsync(prompt, history);
        Assert.That(answer.Declined, Is.EqualTo(!rotation), answer.Result);
        if (rotation)
            Assert.That(answer.Evidence, Does.Contain("Mode: Aeolian")
                .And.Contain("Notes: G#, A#, B, C#, D#, E, F#"), answer.Result);
    }

    [Test]
    public async Task HistoricalRewriteMustNotBeAnsweredAsCmajor()
    {
        var skill = Skill();
        const string rewrite = "Spell the C major scale starting from D. What mode is that?";
        Assert.That(skill.CanHandle(rewrite), Is.False);
        Assert.That((await skill.ExecuteAsync(rewrite, History)).Declined, Is.True);
    }

    [Test]
    public async Task DeclinesWithoutAValidCurrentParent()
    {
        var skill = Skill();
        Assert.That((await skill.ExecuteAsync("Start it from D.", Array.Empty<ChatHistoryTurn>())).Declined, Is.True);
        Assert.That((await skill.ExecuteAsync("Start it from F#.", History)).Declined, Is.True);
        ChatHistoryTurn[] stale = [.. History, new("user", "Name the notes in G7.")];
        Assert.That((await skill.ExecuteAsync("Start it from D.", stale)).Declined, Is.True);
    }

    [Test]
    public async Task ExplicitScaleRemainsAnOrdinaryScaleRequest()
    {
        var skill = Skill();
        const string prompt = "List the notes of the D major scale.";
        Assert.That(skill.CanHandle(prompt), Is.True);
        Assert.That((await skill.ExecuteAsync(prompt)).Evidence,
            Does.Contain("Notes: D, E, F#, G, A, B, C#"));
    }
}
