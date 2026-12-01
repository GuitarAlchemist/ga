namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Answers the 8-turn session eval (Tools/chatbot-eval/cases/sessions.yaml) found wrong on
/// 2026-12-01: the 12-bar blues answered with the genre page instead of its chords, the scale
/// follow-up that lost the blues, and "an open G chord" answered with the Open G tuning.
/// (The missing tritone substitute of G7 is fixed by #957.)
/// </summary>
[TestFixture]
public class LongSessionAnswersTests
{
    [TestCase("I want to jam over a 12-bar blues in A. What are the chords?", "**A7**", "**D7**", "**E7**")]
    [TestCase("Chords for a blues in Bb", "**Bb7**", "**Eb7**", "**F7**")]
    [TestCase("What are the chords of an E blues?", "**E7**", "**A7**", "**B7**")]
    [TestCase("12-bar in the key of F#, which chords?", "**F#7**", "**B7**", "**C#7**")]
    public async Task GenreEssentials_BluesInAKey_AnswersItsChords(string message, string i, string iv, string v)
    {
        var answer = (await new GenreEssentialsSkill(NullLogger<GenreEssentialsSkill>.Instance).ExecuteAsync(message)).Result;

        Assert.That(answer, Does.Contain(i).And.Contain(iv).And.Contain(v));
        Assert.That(answer, Does.Contain("Bars 9–12"));
    }

    [Test]
    public async Task GenreEssentials_BluesWithoutAKey_ReturnsThePageWithoutItsAuthoringNote()
    {
        var answer = (await new GenreEssentialsSkill(NullLogger<GenreEssentialsSkill>.Instance)
            .ExecuteAsync("What defines blues harmony?")).Result;

        Assert.That(answer, Does.Contain("12-bar blues form"));
        Assert.That(answer, Does.Not.Contain("Catalog skill"), "the page is for the user, not the model");
    }

    [Test]
    public void BluesForm_ArticleBeforeTwelveBar_IsNotAKey() =>
        Assert.That(BluesForm.Find("I want to jam over a 12-bar blues"), Is.Null);

    // A minor blues uses minor chords (Am7 Dm7 Em7), not the dominant sevenths of BluesForm.
    [TestCase("What are the chords for a 12-bar blues in A minor?")]
    [TestCase("Chords for a blues in Am")]
    [TestCase("What are the chords of an A minor blues?")]
    [TestCase("Chords of a minor blues in C")]
    public void BluesForm_MinorBlues_IsNotTheDominantForm(string message) =>
        Assert.That(BluesForm.Find(message), Is.Null);

    [Test]
    public async Task Improvisation_ScaleFollowUp_NamingAnotherKey_UsesThatKey()
    {
        var skill = new ImprovisationSkill(NullLogger<ImprovisationSkill>.Instance, null!);
        IReadOnlyList<ChatHistoryTurn> history = [new("user", "Let's jam over a 12-bar blues in A.")];

        var answer = (await skill.ExecuteAsync("Which scale should I use for a blues in the key of D?", history)).Result;

        Assert.That(answer, Does.Contain("**D minor pentatonic** (D F G A C)"));
    }

    [Test]
    public async Task Improvisation_ScaleFollowUp_AfterAMinorBlues_DoesNotUseAnEarlierMajorOne()
    {
        IOrchestratorSkill skill = new ImprovisationSkill(
            NullLogger<ImprovisationSkill>.Instance, new GA.Business.ML.Search.TypedMusicalQueryExtractor());
        IReadOnlyList<ChatHistoryTurn> history =
        [
            new("user", "Let's jam over a 12-bar blues in A."),
            new("user", "Now a blues in E minor."),
        ];

        var response = await skill.ExecuteAsync("Which scale should I use to solo over it?", history);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.True, "the agent reading the conversation answers a minor blues");
            Assert.That(response.Result, Does.Not.Contain("blues in **A**"));
        });
    }

    [Test]
    public async Task Improvisation_ScaleFollowUp_UsesTheEarlierBlues()
    {
        var skill = new ImprovisationSkill(NullLogger<ImprovisationSkill>.Instance, null!);
        IReadOnlyList<ChatHistoryTurn> history =
        [
            new("user", "I want to jam over a 12-bar blues in A. What are the chords?"),
            new("assistant", "A 12-bar blues in **A** uses three dominant-seventh chords: **A7**, **D7** and **E7**."),
        ];

        var answer = (await skill.ExecuteAsync("Which scale should I use to solo over it?", history)).Result;

        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain("**A minor pentatonic** (A C D E G)"));
            Assert.That(answer, Does.Contain("**A blues scale** (A C D Eb E G)"));
            Assert.That(answer, Does.Contain("**A major pentatonic** (A B C# E F#)"));
            Assert.That(answer, Does.Contain("**D Mixolydian** over D7"));
        });
    }

    [TestCase("How do I play an open G chord?", "Open **G major**: `3-2-0-0-0-3`")]
    [TestCase("And an open C chord?", "Open **C major**: `x-3-2-0-1-0`")]
    [TestCase("How do I finger an E minor chord in open position?", "Open **E minor**: `0-2-2-0-0-0`")]
    [TestCase("Show me the Am chord", "Open **A minor**: `x-0-2-2-1-0`")]
    public async Task BeginnerChords_OneOpenChord_AnswersItsShape_EvenOnAFollowUp(string message, string expected)
    {
        var skill = new BeginnerChordsSkill(NullLogger<BeginnerChordsSkill>.Instance);
        IReadOnlyList<ChatHistoryTurn> history = [new("user", "I'm a complete beginner. Which open chords should I learn first?")];

        var answer = await skill.ExecuteAsync(message, history);

        Assert.That(answer.Declined, Is.False);
        Assert.That(answer.Result, Does.StartWith(expected));
    }

    [TestCase("Which open chords should I learn first?")]
    [TestCase("A chord for a sad song, please?")]
    [TestCase("Is a C chord easier than a G chord?")]
    public async Task BeginnerChords_NoSingleCatalogueChord_ReturnsTheList(string message)
    {
        var answer = (await new BeginnerChordsSkill(NullLogger<BeginnerChordsSkill>.Instance).ExecuteAsync(message)).Result;

        Assert.That(answer, Does.StartWith("Here are eight open-position chords"));
    }

    [TestCase("How do I play an open G chord?")]
    [TestCase("What notes are in the open D chord?")]
    public async Task AlternateTunings_OpenChord_IsNotTheOpenTuning(string message)
    {
        var answer = await new AlternateTuningsSkill(NullLogger<AlternateTuningsSkill>.Instance).ExecuteAsync(message);

        Assert.That(answer.Declined, Is.True, answer.Result);
    }

    [TestCase("How do I tune to open G?")]
    [TestCase("open D tuning notes")]
    public async Task AlternateTunings_OpenTuning_StillAnswers(string message)
    {
        var answer = await new AlternateTuningsSkill(NullLogger<AlternateTuningsSkill>.Instance).ExecuteAsync(message);

        Assert.That(answer.Declined, Is.False, answer.Result);
    }

    [Test]
    public async Task Improvisation_FollowUpNamingAChord_KeepsTheChordPath()
    {
        var skill = new ImprovisationSkill(NullLogger<ImprovisationSkill>.Instance, null!);
        IReadOnlyList<ChatHistoryTurn> history = [new("user", "Let's jam over a 12-bar blues in A.")];

        var answer = (await skill.ExecuteAsync("Which scale over Am F C G?", history)).Result;

        Assert.That(answer, Does.Not.Contain("12-bar blues"));
    }
}
