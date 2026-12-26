namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

[TestFixture]
public sealed class ModesSkillTests
{
    private static ModesSkill MakeSkill() => new(NullLogger<ModesSkill>.Instance);

    // The 2026-10-03 probe asked this and got a description of Aeolian alone: the longest alias won.
    [Test]
    public async Task TwoModesNamed_ComparesBothAndNamesTheDifferingDegree()
    {
        var response = await MakeSkill().ExecuteAsync("What is the difference between the Dorian and Aeolian modes?");

        Assert.That(response.Result, Does.Contain("**Dorian**").And.Contain("**Aeolian**"));
        Assert.That(response.Result, Does.Contain("degree 6: Dorian `6`, Aeolian `b6`"));
    }

    // "What makes Dorian sound different from natural minor?" got the differing degree and nothing
    // about the sound (chatbot eval free-dorian-sound, judge helpfulness 1 on 6 of 7 runs).
    [Test]
    public async Task TwoModesCompared_SayWhichSoundsBrighterAndWhereToHearIt()
    {
        var response = await MakeSkill().ExecuteAsync("What makes the Dorian mode sound different from natural minor?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Result, Does.Contain("The differing degree is higher in Dorian, so Dorian sounds brighter than Aeolian."));
            Assert.That(response.Result, Does.Contain("land on degree 6: `A` in C Dorian, `Ab` in C Aeolian."));
        });
    }

    [Test]
    public async Task TwoModesHigherOnDifferentDegrees_AreNotRankedByBrightness()
    {
        var response = await MakeSkill().ExecuteAsync("What is the difference between Dorian and harmonic minor?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Result, Does.Contain("Dorian is higher on degree 6"));
            Assert.That(response.Result, Does.Contain("so neither is simply brighter"));
            Assert.That(response.Result, Does.Not.Contain("sounds brighter"));
        });
    }

    [Test]
    public async Task ModeNameInsideALongerName_IsNotASecondMode()
    {
        var response = await MakeSkill().ExecuteAsync("What is Lydian dominant");

        Assert.That(response.Result, Does.StartWith("**Lydian Dominant**"));
        Assert.That(response.Result, Does.Not.Contain("Differences"));
    }

    // The parent scale named as context is not a second mode to compare (Codex review on #800).
    [TestCase("What is Dorian b2 in melodic minor?", "**Dorian b2**")]
    [TestCase("Explain Phrygian dominant from the harmonic minor scale", "**Phrygian Dominant**")]
    [TestCase("Is Lydian the fourth mode of the major scale?", "**Lydian**")]
    public async Task ParentScaleAsContext_DescribesTheModeAlone(string question, string heading)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.StartWith(heading));
        Assert.That(response.Result, Does.Not.Contain("Differences"));
    }

    [TestCase("What is the difference between melodic minor and Dorian b2?")]
    [TestCase("Melodic minor vs Dorian b2")]
    [TestCase("Should I play harmonic minor or Phrygian dominant over E7?")]
    public async Task ParentScaleWithComparisonWording_StillCompares(string question)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Contain("Differences"));
    }

    // A 2026-10-03 baseline question: "E mixolydian" was answered with C Mixolydian's notes.
    [TestCase("What notes are in E mixolydian?", "on E its notes are `E F# G# A B C# D`")]
    [TestCase("What is F# lydian dominant", "on F# its notes are `F# G# A# B# C# D# E`")]
    [TestCase("Show me Bb dorian", "on Bb its notes are `Bb C Db Eb F G Ab`")]
    [TestCase("What is a dorian scale", "on C its notes are `C D Eb F G A Bb`")]
    public async Task SingleMode_IsSpelledOnTheRootTheUserNamed(string question, string expected)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Contain(expected));
    }

    // Formulas used to come from list position, so any scale that skips a letter was wrong:
    // major pentatonic C D E G A printed as "1 2 3 ##4 ##5".
    [TestCase("What is major pentatonic", "`1 2 3 5 6`")]
    [TestCase("What is minor pentatonic", "`1 b3 4 5 b7`")]
    [TestCase("What is the blues scale", "`1 b3 4 #4 5 b7`")]
    [TestCase("What is Dorian", "`1 2 b3 4 5 6 b7`")]
    public async Task SingleMode_FormulaFollowsTheNoteLetters(string question, string formula)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Contain($"(formula {formula})"));
    }

    // A follow-up that names no mode and does not ask about modes ("Which chord does it fit
    // best?" after "What is the Mixolydian mode?") is not a modes request: the skill declines so
    // an agent with the conversation answers, instead of listing the major-scale modes.
    [TestCase("Which chord does it fit best?")]
    [TestCase("How many flats does it have?")]
    public async Task MessageNamingNoModeAndNotAboutModes_Declines(string question)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [TestCase("What are the modes of the major scale")]
    [TestCase("List the diatonic modes")]
    public async Task ModesQuestionWithoutAModeName_StillListsTheMajorScaleModes(string question)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Declined, Is.False);
        Assert.That(response.Result, Does.Contain("Mixolydian"));
    }

    [Test]
    public async Task EveryExamplePrompt_IsAnswered()
    {
        var skill = MakeSkill();
        foreach (var prompt in skill.ExamplePrompts)
            Assert.That((await skill.ExecuteAsync(prompt)).Declined, Is.False, prompt);
    }

    // A 2026-11-28 judged run: Mixolydian was given "Characteristic interval(s): b7, 2, 3, 6",
    // but 2, 3 and 6 are shared with major. Only the degrees that differ from the reference
    // mode (Ionian for a major third, Aeolian for a minor third, as ScaleMode.RefMode does)
    // characterise a mode.
    [TestCase("What is Mixolydian", "Characteristic interval(s) against Ionian (major): `b7`.")]
    [TestCase("What is Lydian", "Characteristic interval(s) against Ionian (major): `#4`.")]
    [TestCase("What is Dorian", "Characteristic interval(s) against Aeolian (natural minor): `6`.")]
    [TestCase("What is Phrygian", "Characteristic interval(s) against Aeolian (natural minor): `b2`.")]
    [TestCase("What is Locrian", "Characteristic interval(s) against Aeolian (natural minor): `b2`, `b5`.")]
    [TestCase("What is harmonic minor", "Characteristic interval(s) against Aeolian (natural minor): `7`.")]
    public async Task SingleMode_CharacteristicIntervalsDifferFromTheReferenceMode(string question, string expected)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Contain(expected));
    }

    // A judged run of "What is the Mixolydian mode?" then "Which chord does it fit best?" got
    // "On C Mixolydian, that's G7" with a B "in the scale" from the follow-up (chatbot eval
    // conv-mode-then-song). The chord a mode fits is the seventh chord on its tonic.
    [TestCase("What is the Mixolydian mode?", "Chord it fits: `C7` (`C E G Bb`), built on degrees 1, 3, 5 and 7.")]
    [TestCase("What notes are in E mixolydian?", "Chord it fits: `E7` (`E G# B D`)")]
    [TestCase("What is Ionian", "Chord it fits: `Cmaj7` (`C E G B`)")]
    [TestCase("What is Dorian", "Chord it fits: `Cm7` (`C Eb G Bb`)")]
    [TestCase("What is Locrian", "Chord it fits: `Cm7b5` (`C Eb Gb Bb`)")]
    [TestCase("What is harmonic minor", "Chord it fits: `Cm(maj7)` (`C Eb G B`)")]
    public async Task SingleMode_NamesTheSeventhChordOnItsTonic(string question, string expected)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Contain(expected));
    }

    // The follow-up in conv-mode-then-song names no mode: it means the one the user asked about.
    [TestCase("What is the Mixolydian mode?", "C Mixolydian fits `C7` (`C E G Bb`)")]
    [TestCase("What notes are in E dorian?", "E Dorian fits `Em7` (`E G B D`)")]
    public async Task ChordFollowUp_AnswersForTheModeTheUserAskedAbout(string earlier, string expected)
    {
        IReadOnlyList<ChatHistoryTurn> history = [new("user", earlier), new("assistant", "(the mode's spelling)")];

        var response = await MakeSkill().ExecuteAsync("Which chord does it fit best?", history);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain(expected));
        });
    }

    // A tonic named in the follow-up replaces the earlier one (Codex on #952): C7 was the answer.
    [Test]
    public async Task ChordFollowUp_NamingATonic_AnswersOnThatTonic()
    {
        IReadOnlyList<ChatHistoryTurn> history = [new("user", "What is C Mixolydian?"), new("assistant", "(the mode's spelling)")];

        var onE = await MakeSkill().ExecuteAsync("What chord goes with this mode in E?", history);
        var unclear = await MakeSkill().ExecuteAsync("What chord goes with this mode in E or F?", history);

        Assert.Multiple(() =>
        {
            Assert.That(onE.Result, Does.Contain("E Mixolydian fits `E7` (`E G# B D`)"));
            Assert.That(unclear.Declined, Is.True, unclear.Result);
        });
    }

    [Test]
    public async Task ChordFollowUp_WithNoModeEarlier_Declines()
    {
        IReadOnlyList<ChatHistoryTurn> none = [];
        IReadOnlyList<ChatHistoryTurn> chordOnly = [new("user", "What is a G7 chord?"), new("assistant", "G7 is G B D F.")];

        var withoutHistory = await MakeSkill().ExecuteAsync("Which chord does it fit best?", none);
        var withoutMode = await MakeSkill().ExecuteAsync("Which chord does it fit best?", chordOnly);

        Assert.Multiple(() =>
        {
            Assert.That(withoutHistory.Declined, Is.True, withoutHistory.Result);
            Assert.That(withoutMode.Declined, Is.True, withoutMode.Result);
        });
    }

    [TestCase("What is major pentatonic")]
    [TestCase("What is minor pentatonic")]
    [TestCase("What is the blues scale")]
    [TestCase("What is the altered scale")]
    public async Task ScaleWithoutASingleSeventh_NamesNoChord(string question)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Not.Contain("Chord it fits"));
    }

    [TestCase("What is Ionian")]
    [TestCase("What is Aeolian")]
    public async Task ReferenceMode_HasNoCharacteristicIntervalLine(string question)
    {
        var response = await MakeSkill().ExecuteAsync(question);

        Assert.That(response.Result, Does.Not.Contain("Characteristic interval"));
    }

    // The catalogue file labelled the major scale 7-1 until 2026-12-25, so 7-35 named another family.
    [Test]
    public async Task ForteNumberOfTheMajorScale_NamesTheMajorScaleFamily()
    {
        var response = await MakeSkill().ExecuteAsync("Which atonal modal family has Forte number 7-35?");

        Assert.That(response.Result, Does.Contain("Major Scale").And.Contain("<2 5 4 3 6 1>"));
    }
}
