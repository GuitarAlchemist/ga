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

    // A minor blues is i m7 – iv m7 – V7 (Am7 Dm7 E7), not the three dominant sevenths of the major form.
    [TestCase("What are the chords for a 12-bar blues in A minor?", "Am7", "Dm7", "E7")]
    [TestCase("Chords for a blues in Am", "Am7", "Dm7", "E7")]
    [TestCase("What are the chords of an A minor blues?", "Am7", "Dm7", "E7")]
    [TestCase("Chords of a minor blues in C", "Cm7", "Fm7", "G7")]
    public void BluesForm_MinorBlues_IsTheMinorForm(string message, string i, string iv, string v)
    {
        var blues = BluesForm.Find(message);

        Assert.That(blues, Is.Not.Null);
        Assert.That(blues!.Value.Minor, Is.True);
        Assert.That((blues.Value.I, blues.Value.IV, blues.Value.V), Is.EqualTo((i, iv, v)));
    }

    [TestCase("What are the chords for a 12-bar blues in A minor?", "**Am7**", "**Dm7**", "**E7**")]
    [TestCase("Chords for a 12-bar blues in Cm", "**Cm7**", "**Fm7**", "**G7**")]
    [TestCase("12-bar blues in F# minor, which chords?", "**F#m7**", "**Bm7**", "**C#7**")]
    [TestCase("What are the chords of a Bb minor blues?", "**Bbm7**", "**Ebm7**", "**F7**")]
    public async Task GenreEssentials_MinorBluesInAKey_AnswersItsMinorChords(string message, string i, string iv, string v)
    {
        var answer = (await new GenreEssentialsSkill(NullLogger<GenreEssentialsSkill>.Instance).ExecuteAsync(message)).Result;

        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain(i).And.Contain(iv).And.Contain(v));
            Assert.That(answer, Does.Contain("Bars 9–12"));
            Assert.That(answer, Does.Not.Contain("dominant-seventh chords"));
        });
    }

    [Test]
    public async Task GenreEssentials_MinorBluesInA_HasTheMinorLayoutAndTheEm7Variant()
    {
        var answer = (await new GenreEssentialsSkill(NullLogger<GenreEssentialsSkill>.Instance)
            .ExecuteAsync("What are the chords for a 12-bar blues in A minor?")).Result;

        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain("Bars 1–4: Am7 | Am7 | Am7 | Am7"));
            Assert.That(answer, Does.Contain("Bars 5–8: Dm7 | Dm7 | Am7 | Am7"));
            Assert.That(answer, Does.Contain("Bars 9–12: E7 | Dm7 | Am7 | E7"));
            Assert.That(answer, Does.Contain("**Em7**"));
            Assert.That(answer, Does.Contain("its third, G#,"), "E7's third, the leading tone of A");
            Assert.That(answer, Does.Contain("The Thrill Is Gone"));
        });
    }

    [Test]
    public async Task GenreEssentials_MinorBluesInBbMinor_SpellsTheLeadingToneByLetter()
    {
        var answer = (await new GenreEssentialsSkill(NullLogger<GenreEssentialsSkill>.Instance)
            .ExecuteAsync("What are the chords of a Bb minor blues?")).Result;

        Assert.That(answer, Does.Contain("**F7**").And.Contain("its third, A,").And.Contain("**Fm7**"));
    }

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
            Assert.That(response.Declined, Is.False);
            Assert.That(response.Result, Does.Contain("**E minor pentatonic** (E G A B D)"));
            Assert.That(response.Result, Does.Contain("**E Dorian**"));
            Assert.That(response.Result, Does.Not.Contain("blues in **A**"));
            Assert.That(response.Result, Does.Not.Contain("Mixolydian"));
        });
    }

    [Test]
    public async Task Improvisation_ScaleFollowUp_AfterAMinorBlues_GivesDorianAndHarmonicMinor()
    {
        var skill = new ImprovisationSkill(NullLogger<ImprovisationSkill>.Instance, null!);
        IReadOnlyList<ChatHistoryTurn> history =
        [
            new("user", "What are the chords for a 12-bar blues in A minor?"),
            new("assistant", "A 12-bar minor blues in **A minor** uses **Am7** (i), **Dm7** (iv) and **E7** (V)."),
        ];

        var answer = (await skill.ExecuteAsync("Which scale should I use to solo over it?", history)).Result;

        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain("**A minor pentatonic** (A C D E G)"));
            Assert.That(answer, Does.Contain("**A blues scale** (A C D Eb E G)"));
            Assert.That(answer, Does.Contain("**A Dorian** (A B C D E F# G) over Am7"));
            Assert.That(answer, Does.Contain("**D Dorian** (D E F G A B C) over Dm7"));
            Assert.That(answer, Does.Contain("**A harmonic minor** (A B C D E F G#) over E7"));
            Assert.That(answer, Does.Not.Contain("Mixolydian"));
            Assert.That(answer, Does.Not.Contain("major pentatonic"));
        });
    }

    [Test]
    public async Task Improvisation_MinorBluesNamedInTheMessage_OverridesAnEarlierMajorOne()
    {
        var skill = new ImprovisationSkill(NullLogger<ImprovisationSkill>.Instance, null!);
        IReadOnlyList<ChatHistoryTurn> history = [new("user", "Let's jam over a 12-bar blues in A.")];

        var answer = (await skill.ExecuteAsync("Now a 12-bar blues in C minor: which scale should I solo with?", history)).Result;

        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain("**C Dorian** (C D Eb F G A Bb) over Cm7"));
            Assert.That(answer, Does.Contain("**F Dorian** (F G Ab Bb C D Eb) over Fm7"));
            Assert.That(answer, Does.Contain("**C harmonic minor** (C D Eb F G Ab B) over G7"));
            Assert.That(answer, Does.Not.Contain("blues in **A**"));
            Assert.That(answer, Does.Not.Contain("Mixolydian"));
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
