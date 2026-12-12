namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
///     Capo questions as people ask them (issue #888): the fret is often named as "capo on fret 3",
///     and the sounding key is named the way a key signature spells it.
/// </summary>
[TestFixture]
public class CapoSkillTests
{
    private static readonly CapoSkill Capo = new(NullLogger<CapoSkill>.Instance);

    [TestCase("With a capo on fret 3, what key does a G shape sound in?", "sounds as **Bb**")]
    [TestCase("capo at fret 5, what does a C shape sound like", "sounds as **F**")]
    [TestCase("I play an E shape with the capo on the 2nd fret", "sounds as **F#**")]
    [TestCase("What does a G shape sound like with capo 2", "sounds as **A**")]
    public async Task ShapeWithCapo_NamesTheSoundingKey(string prompt, string expected)
    {
        var response = await Capo.ExecuteAsync(prompt);

        Assert.That(response.Result, Does.Contain(expected));
    }

    [TestCase("A shape with capo 1", "sounds as **Bb**")]
    [TestCase("C shape with capo 1", "sounds as **Db**")]
    [TestCase("C shape with capo 3", "sounds as **Eb**")]
    [TestCase("E shape with capo 4", "sounds as **Ab**")]
    [TestCase("D shape with capo 4", "sounds as **F#**")]
    [TestCase("Em shape with capo 4", "sounds as **G#m**")]
    [TestCase("Am shape with capo 1", "sounds as **Bbm**")]
    public async Task SoundingKey_WithoutAPreference_UsesTheKeySignatureSpelling(string prompt, string expected)
    {
        var response = await Capo.ExecuteAsync(prompt);

        Assert.That(response.Result, Does.Contain(expected));
    }

    // French session (2026-12-07): the router picked this skill for both questions, the skill
    // declined them, and the follow-up got Em voicings instead of the sounding chord.
    [TestCase("J'ai un capodastre en case 3 et je joue une forme d'accord de sol ouvert. Quel accord on entend ?", "sounds as **Bb**")]
    [TestCase("Et avec une forme de mi mineur, toujours capo 3 ?", "sounds as **Gm**")]
    [TestCase("Forme de ré avec le capo sur la 2e case ?", "sounds as **E**")]
    [TestCase("Une forme de la mineur avec un capo en frette 1, ça sonne comment ?", "sounds as **Bbm**")]
    [TestCase("Capodastre à la case 4, forme de do : quel accord ?", "sounds as **E**")]
    [TestCase("forme de si bémol, capo 2", "sounds as **C**")]
    [TestCase("Une forme de la mineur, capo 3 : quel accord on entend ?", "sounds as **Cm**")]
    [TestCase("forme de fa dièse mineur, capo 1", "sounds as **Gm**")]
    [TestCase("forme de fa#, capo 1", "sounds as **G**")]
    [TestCase("forme de fa♯ capo 1", "sounds as **G**")]
    [TestCase("forme de si♭, capo 2", "sounds as **C**")]
    [TestCase("capo 2, forme de sib ?", "sounds as **C**")]
    public async Task FrenchShapeWithCapo_NamesTheSoundingChord(string prompt, string expected)
    {
        var response = await Capo.ExecuteAsync(prompt);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain(expected));
        });
    }

    [Test]
    public async Task FrenchFollowUp_TakesTheFretFromTheHistory()
    {
        IReadOnlyList<ChatHistoryTurn> history =
        [
            new("user", "J'ai un capodastre en case 3 et je joue une forme d'accord de sol ouvert. Quel accord on entend ?"),
            new("assistant", "Bb."),
        ];

        var response = await Capo.ExecuteAsync("Et une forme de mi mineur ?", history);

        Assert.That(response.Result, Does.Contain("sounds as **Gm**"));
    }

    [Test]
    public async Task SongKeyWithCapoOnFret_NamesTheShape()
    {
        var response = await Capo.ExecuteAsync("The song is in A, capo on fret 2, what shape do I play?");

        Assert.That(response.Result, Does.Contain("play a **G shape**"));
    }

    // Long session (2026-11-29): after "I'm working on a song that uses G D Em C.", both
    // follow-ups declined here and the LLM answered "A, B, F#m and D" (D + 2 is E, not B).
    [TestCase("If I put a capo on the 2nd fret and keep the same shapes, what key does it sound in?")]
    [TestCase("What chord names would I play without a capo to sound the same?")]
    public async Task FollowUp_TransposesTheEarlierProgression(string question)
    {
        ChatHistoryTurn[] history =
        [
            new("user", "I'm working on a song that uses G D Em C."),
            new("assistant", "That's I–V–vi–IV in G major."),
            new("user", "If I put a capo on the 2nd fret and keep the same shapes, what key does it sound in?"),
            new("assistant", "It sounds in A major."),
        ];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync(question, history.Take(question.StartsWith("If") ? 2 : 4).ToList());

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain("**G – D – Em – C** sound as **A – E – F#m – D**"));
            Assert.That(response.Result, Does.Contain("**A major**"));
        });
    }

    // Codex on #955: chords in the question win over the earlier ones, and a question that asks
    // for the shapes keeping the earlier (sounding) key is transposed down, not up.
    [Test]
    public async Task FollowUp_ProgressionInTheQuestion_WinsOverTheEarlierOne()
    {
        ChatHistoryTurn[] history = [new("user", "The song uses G D Em C."), new("assistant", "G major.")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync("Now I'm playing C F G; what do these sound like with capo 2?", history);

        Assert.That(response.Result, Does.Contain("**C – F – G** sound as **D – G – A**"));
    }

    [Test]
    public async Task FollowUp_KeepingTheSameKey_GivesTheShapesBelow()
    {
        ChatHistoryTurn[] history = [new("user", "The song uses G D Em C."), new("assistant", "G major.")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync("What shapes should I play with capo 2 to keep it in the same key?", history);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain("play the shapes **F – C – Dm – Bb**"));
        });
    }

    [Test]
    public async Task FollowUp_WithNoDirection_Declines()
    {
        ChatHistoryTurn[] history = [new("user", "The song uses G D Em C."), new("assistant", "G major.")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync("And with capo 2?", history);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    // Long session (2026-12-01): after "Transpose G C D up a whole step", "Which fret?" for the
    // same shapes was answered without the fret, or by the voicing agent.
    [TestCase("My singer finds G too low. Transpose G C D up a whole step.", "Could I keep the G, C and D shapes with a capo instead? Which fret?", 2, "A – D – E")]
    [TestCase("Move G C D up 3 semitones.", "Which fret should the capo go on if I keep the same shapes?", 3, "Bb – Eb – F")]
    [TestCase("Can you transpose G C D to Bb?", "What fret do I put the capo on to keep those shapes?", 3, "Bb – Eb – F")]
    [TestCase("Transpose G C D up a fourth.", "Could I use a capo instead? Which fret?", 5, "C – F – G")]
    public async Task FollowUp_WhichFret_KeepsTheShapesAndSoundsTheTransposition(
        string transposition, string question, int fret, string sounding)
    {
        ChatHistoryTurn[] history = [new("user", transposition), new("assistant", "Here are the transposed chords.")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync(question, history);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain($"fret **{fret}**"));
            Assert.That(response.Result, Does.Contain($"**{sounding}**"));
        });
    }

    // A capo only raises the pitch: a transposition down has no capo answer to give.
    [TestCase("Transpose G C D down a whole step.", "Could I keep the shapes with a capo instead? Which fret?")]
    [TestCase("I just bought a capo.", "Which fret should I put it on?")]
    public async Task FollowUp_WhichFret_WithoutAnUpwardTransposition_Declines(string earlier, string question)
    {
        ChatHistoryTurn[] history = [new("user", earlier), new("assistant", "OK.")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync(question, history);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    // The latest transposition decides: a request corrected downward, or a downward request that
    // also names its target key, has no capo answer (a fret of 10 would raise the progression).
    [TestCase("Transpose G C D up a whole step.", "Transpose G C D down a whole step.")]
    [TestCase("What are the chords of G C D?", "Transpose G C D down a whole step to F.")]
    public async Task FollowUp_WhichFret_AfterTheLatestTranspositionWentDown_Declines(string earlier, string latest)
    {
        ChatHistoryTurn[] history =
        [
            new("user", earlier), new("assistant", "OK."),
            new("user", latest), new("assistant", "OK."),
        ];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync("Could I keep the same shapes with a capo instead? Which fret?", history);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task FollowUp_WithoutAnEarlierProgression_Declines()
    {
        ChatHistoryTurn[] history = [new("user", "I just bought a capo."), new("assistant", "Nice!")];
        IOrchestratorSkill skill = Capo;

        var response = await skill.ExecuteAsync("If I put it on the 2nd fret, what changes?", history);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    private static readonly IReadOnlyList<ChatHistoryTurn> CapoTwoGShape =
    [
        new("user", "With a capo on fret 2, what key does a G shape sound in?"),
        new("assistant", "A **G shape** with a capo on fret **2** sounds as **A** (A major)."),
    ];

    // An elliptical follow-up names only what changed; the other argument comes from the
    // previous capo question.
    [TestCase("And a C shape?", "sounds as **D**")]
    [TestCase("and the Em shape?", "sounds as **F#m**")]
    [TestCase("What about capo 4?", "sounds as **B**")]
    public async Task EllipticalFollowUp_TakesTheMissingArgumentFromThePreviousQuestion(string prompt, string expected)
    {
        var response = await Capo.ExecuteAsync(prompt, CapoTwoGShape);

        Assert.That(response.Declined, Is.False);
        Assert.That(response.Result, Does.Contain(expected));
    }

    [TestCase("And a C shape?")]
    [TestCase("What about capo 4?")]
    public async Task EllipticalFollowUp_WithoutHistory_Declines(string prompt)
    {
        var response = await Capo.ExecuteAsync(prompt, []);

        Assert.That(response.Declined, Is.True);
    }

    // A new question that happens to name a fret or a shape is not a continuation of the
    // previous calculation (Codex review on #913).
    [TestCase("Can I use capo 4 on a 12-string?")]
    [TestCase("How do I finger a C shape?")]
    public async Task NewQuestionNamingOneArgument_AfterACapoQuestion_Declines(string prompt)
    {
        var response = await Capo.ExecuteAsync(prompt, CapoTwoGShape);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task UnrelatedFollowUp_AfterACapoQuestion_Declines()
    {
        var response = await Capo.ExecuteAsync("How do I develop a good finger vibrato?", CapoTwoGShape);

        Assert.That(response.Declined, Is.True);
    }

    // ── Replacement and correction turns of a capo conversation (#993) ──────────────────────────────

    private static readonly ChatHistoryTurn[] EnCapoTwo = [new("user", "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?")];
    private static readonly ChatHistoryTurn[] FrCapoTwo = [new("user", "Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?")];

    [Test]
    public async Task ReplacementOfShapes_UnderTheCapoInForce_IsAcceptedAndAnswered()
    {
        var r = await Capo.ExecuteAsync("Replace the shapes with G Am C D.", EnCapoTwo);

        Assert.That(r.Declined, Is.False, r.Result);
        Assert.That(r.Result, Does.Contain("the shapes **G – Am – C – D** sound as **A – Bm – D – E**").And.Contain("fret **2**").And.Not.Contain("Em"));
    }

    [Test]
    public async Task FrenchReplacementOfShapes_UnderTheCapoInForce_IsAcceptedAndAnswered()
    {
        var r = await Capo.ExecuteAsync("Remplace les formes par G Am C D.", FrCapoTwo);

        Assert.That(r.Declined, Is.False, r.Result);
        Assert.That(r.Result, Does.Contain("the shapes **G – Am – C – D** sound as **A – Bm – D – E**"));
    }

    // No capo progression earlier: a standalone replacement must not be taken by the capo skill.
    [TestCase("Replace the shapes with G Am C D.")]
    [TestCase("Remplace les formes par G Am C D.")]
    public async Task StandaloneReplacement_WithoutCapoContext_Declines(string message)
    {
        var r = await Capo.ExecuteAsync(message, []);

        Assert.That(r.Declined, Is.True, r.Result);
    }

    // A capo is in force, but this is not a replacement: a plain chord question or an unrelated one is left alone.
    [TestCase("What are the voicings for G Am C D?")]
    [TestCase("How do I develop a good finger vibrato?")]
    public async Task UnrelatedTurn_AfterACapoStatement_Declines(string message)
    {
        var r = await Capo.ExecuteAsync(message, EnCapoTwo);

        Assert.That(r.Declined, Is.True, r.Result);
    }

    [Test]
    public async Task ReplacementWithoutShapesOrSoundingWording_AsksInsteadOfGuessing()
    {
        var r = await Capo.ExecuteAsync("Replace them with G Am C D.", EnCapoTwo);

        Assert.That(r.Declined, Is.False);
        Assert.That(r.Result, Does.Contain("the shapes you finger").And.Contain("G Am C D").And.Not.Contain("sound as"));
    }

    [TestCase("Correction: the capo is on fret 3, not 2. Same shapes.")]
    [TestCase("Correction : le capo est à la case 3, pas 2. Mêmes formes.")]
    [TestCase("Correction : le capodastre est en case 3, pas 2. Mêmes formes.")]
    public async Task CapoCorrection_EnglishAndFrench_UsesTheEarlierShapes(string message)
    {
        var r = await Capo.ExecuteAsync(message, EnCapoTwo);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**"));
    }

    [Test]
    public async Task CapoCorrection_AfterReplacement_UsesTheReplacement_NotTheStaleShapes()
    {
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", "Replace the shapes with G Am C D.")];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. Same shapes.", history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Am – C – D** sound as **Bb – Cm – Eb – F**").And.Not.Contain("Gm"));
    }

    // A read-only question is not a musical state update: the replay must not apply a chord run that
    // the live turn would decline (#993). Shapes wording alone ("voicing shapes") is not a replacement.
    [TestCase("What are the voicing shapes for G Am C D?")]
    [TestCase("Quelles sont les formes d'accords pour G Am C D ?")]
    [TestCase("What are the voicings for G Am C D?")]
    [TestCase("How does G Am C D sound?")]
    public async Task CapoCorrection_AfterReadOnlyQuestion_KeepsTheOriginalShapes(string question)
    {
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", question)];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. Same shapes.", history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**").And.Not.Contain("Cm"));
    }

    // The question itself is declined by the capo skill (any other skill may answer it).
    [TestCase("What are the voicing shapes for G Am C D?")]
    [TestCase("Quelles sont les formes d'accords pour G Am C D ?")]
    public async Task ReadOnlyQuestion_AfterACapoStatement_Declines(string question)
    {
        var r = await Capo.ExecuteAsync(question, EnCapoTwo);

        Assert.That(r.Declined, Is.True, r.Result);
    }

    // An explicit replacement is still a state update, and so is an ambiguous one (which asks, keeps nothing).
    [Test]
    public async Task CapoCorrection_AfterExplicitReplacement_StillUsesTheReplacement_AfterAnInterveningQuestion()
    {
        ChatHistoryTurn[] history =
        [
            .. EnCapoTwo,
            new("user", "Replace the shapes with G Am C D."),
            new("user", "What are the voicings for G Em C D?"),
        ];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. Same shapes.", history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Am – C – D** sound as **Bb – Cm – Eb – F**"));
    }

    [Test]
    public async Task CapoCorrection_AfterAmbiguousReplacement_StillAsks()
    {
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", "Replace them with G Am C D.")];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. Same shapes.", history);

        Assert.That(r.Result, Does.Contain("Which chords are you playing").And.Not.Contain("Gm"));
    }

    // ── Review P2 findings on 14f1bf9 (#995) ────────────────────────────────────────────────────────

    // (1) A correction that changed the intent keeps it for the next correction. Independent oracle: with
    // KeepSounding the sounding chords never move, so G Em C D stay G Em C D whatever fret is corrected to;
    // a silent revert to KeepShapes would give G+4 = B G#m E F#.
    [Test]
    public async Task SecondCorrection_RetainsTheIntentAppliedByTheFirst()
    {
        ChatHistoryTurn[] history =
        [
            .. EnCapoTwo,
            new("user", "Correction: the capo is on fret 3, not 2; keep it in the same key."),
        ];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 4, not 3.", history);

        Assert.That(r.Result, Does.Contain("sound as **G – Em – C – D**").And.Not.Contain("G#m"), r.Result);
    }

    // The intent a correction states wins over the retained one, and is retained in turn.
    [Test]
    public async Task CorrectionStatingShapes_AfterKeepSounding_SwitchesBack()
    {
        ChatHistoryTurn[] history =
        [
            .. EnCapoTwo,
            new("user", "Correction: the capo is on fret 3, not 2; keep it in the same key."),
            new("user", "Correction: the capo is on fret 4, not 3. I play the same shapes."),
        ];
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 5, not 4.", history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **C – Am – F – G**"), r.Result);
    }

    // (2) One turn that corrects the capo AND names the new shapes: live answer == replayed state.
    private const string CombinedCorrection = "Correction: the capo is on fret 3, not 2. The shapes are G Am C D.";

    [Test]
    public async Task CombinedCorrectionWithNamedShapes_UsesTheNamedShapes()
    {
        var r = await Capo.ExecuteAsync(CombinedCorrection, EnCapoTwo);

        Assert.That(r.Result, Does.Contain("the shapes **G – Am – C – D** sound as **Bb – Cm – Eb – F**").And.Not.Contain("Em"), r.Result);
    }

    [Test]
    public async Task CombinedCorrectionWithNamedShapes_ReplaysToTheSameAcceptedState()
    {
        var live = await Capo.ExecuteAsync(CombinedCorrection, EnCapoTwo);
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", CombinedCorrection)];
        var replayed = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 3. Same shapes.", history);

        Assert.That(live.Result, Does.Contain("**G – Am – C – D** sound as **Bb – Cm – Eb – F**"));
        Assert.That(replayed.Result, Does.Contain("**G – Am – C – D** sound as **Bb – Cm – Eb – F**"), replayed.Result);
    }

    [Test]
    public async Task CombinedCorrectionNamingSoundingChords_RecomputesShapes()
    {
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. I want to hear G Am C D, keep it in the same key.", EnCapoTwo);

        // Independent oracle: sounding G Am C D at capo 3 -> shapes are each chord 3 semitones lower: E F#m A B (not E C#m A B).
        Assert.That(r.Result, Does.Contain("the shapes **E – F#m – A – B** sound as **G – Am – C – D**").And.Contain("fret **3**"), r.Result);
    }

    [Test]
    public async Task CombinedCorrectionNamingSoundingChords_ReplaysToTheSameAcceptedState_AndAnswersTheActualState()
    {
        const string correction = "Correction: the capo is on fret 3, not 2. I want to hear G Am C D, keep it in the same key.";
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", correction)];

        var r = await Capo.ExecuteAsync("What does it sound like with the capo now?", history);

        Assert.That(r.Result, Does.Contain("the shapes **E – F#m – A – B** sound as **G – Am – C – D**").And.Contain("fret **3**"), r.Result);
    }

    // ── Read-only questions, negations and hypotheticals are not state updates (#995 P1s) ────────────────
    // Oracle: G Em C D shapes at capo 2 sound A F#m D E; the same shapes at capo 3 sound Bb Gm Eb F.
    // What-if G Am C D shapes at capo 5 would sound C Dm F G, and must never be committed.
    private const string EnActualState = "What do my chords sound like with the capo now?";
    private const string FrActualState = "Quels accords sonnent avec le capo maintenant ?";

    private static readonly string[] NonUpdatesEn =
    [
        "How do I change shapes between G Am C D?",
        "Don't replace the shapes with G Am C D.",
        "Do not swap the shapes for G Am C D.",
        "If I tried the shapes G Am C D with capo 5, what would they sound like?",
    ];

    private static readonly string[] NonUpdatesFr =
    [
        "Comment changer de formes entre G Am C D ?",
        "Ne remplace pas les formes par G Am C D.",
        "Et si je jouais les formes G Am C D avec un capo à la case 5 ?",
    ];

    [TestCaseSource(nameof(NonUpdatesEn))]
    [TestCaseSource(nameof(NonUpdatesFr))]
    public async Task NonUpdate_IsNotCommitted_ActualStateStillAFsharpmDE(string nonUpdate)
    {
        var fr = NonUpdatesFr.Contains(nonUpdate);
        ChatHistoryTurn[] history = [.. (fr ? FrCapoTwo : EnCapoTwo), new("user", nonUpdate)];

        var actual = await Capo.ExecuteAsync(fr ? FrActualState : EnActualState, history);

        Assert.That(actual.Result, Does.Contain("the shapes **G – Em – C – D** sound as **A – F#m – D – E**").And.Contain("fret **2**"), actual.Result);
    }

    [TestCaseSource(nameof(NonUpdatesEn))]
    [TestCaseSource(nameof(NonUpdatesFr))]
    public async Task NonUpdate_IsNotCommitted_LaterCapoThreeCorrectionKeepsTheAcceptedShapes(string nonUpdate)
    {
        var fr = NonUpdatesFr.Contains(nonUpdate);
        ChatHistoryTurn[] history = [.. (fr ? FrCapoTwo : EnCapoTwo), new("user", nonUpdate)];
        var correction = fr ? "Correction : le capo est à la case 3, pas 2. Mêmes formes." : "Correction: the capo is on fret 3, not 2. Same shapes.";

        var r = await Capo.ExecuteAsync(correction, history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**").And.Not.Contain("Cm"), r.Result);
    }

    // The what-if itself may be answered locally from its own chords and fret.
    [Test]
    public async Task WhatIf_IsAnsweredLocally_WithoutBeingCommitted()
    {
        var r = await Capo.ExecuteAsync("If I tried the shapes G Am C D with capo 5, what would they sound like?", EnCapoTwo);

        Assert.That(r.Declined, Is.False, r.Result);
        Assert.That(r.Result, Does.Contain("**G – Am – C – D** sound as **C – Dm – F – G**"), r.Result);
    }

    // Controls: an affirmative replacement still takes effect, then the actual state is the replacement.
    [Test]
    public async Task AffirmativeReplacement_StillTakesEffect_AndIsTheActualState()
    {
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", "Replace the shapes with G Am C D.")];

        var actual = await Capo.ExecuteAsync(EnActualState, history);

        Assert.That(actual.Result, Does.Contain("the shapes **G – Am – C – D** sound as **A – Bm – D – E**").And.Contain("fret **2**"), actual.Result);
    }

    [Test]
    public async Task AffirmativeFrenchReplacement_StillTakesEffect_AndIsTheActualState()
    {
        ChatHistoryTurn[] history = [.. FrCapoTwo, new("user", "Remplace les formes par G Am C D.")];

        var actual = await Capo.ExecuteAsync(FrActualState, history);

        Assert.That(actual.Result, Does.Contain("the shapes **G – Am – C – D** sound as **A – Bm – D – E**"), actual.Result);
    }

    // A non-update is not taken as a live replacement either.
    [TestCase("How do I change shapes between G Am C D?")]
    [TestCase("Don't replace the shapes with G Am C D.")]
    [TestCase("Ne remplace pas les formes par G Am C D.")]
    public async Task NonUpdate_IsDeclinedLive_NotAnnouncedAsAReplacement(string message)
    {
        var r = await Capo.ExecuteAsync(message, EnCapoTwo);

        Assert.That(r.Declined, Is.True, r.Result);
    }

    // ── #995 follow-up: classify the ORIGINAL text, keep a factual clause before a comma-question ─────────
    private const string FrWhatIfCapoFive = "Si je joue les formes G Am C D avec un capo en case 5, dis-moi ce qui sonne.";

    [Test]
    public async Task FrenchConditional_IsAnsweredLocally_ButNotCommitted()
    {
        var local = await Capo.ExecuteAsync(FrWhatIfCapoFive, FrCapoTwo);
        Assert.That(local.Result, Does.Contain("**G – Am – C – D** sound as **C – Dm – F – G**"), local.Result);

        ChatHistoryTurn[] history = [.. FrCapoTwo, new("user", FrWhatIfCapoFive)];
        var actual = await Capo.ExecuteAsync(FrActualState, history);
        Assert.That(actual.Result, Does.Contain("the shapes **G – Em – C – D** sound as **A – F#m – D – E**").And.Contain("fret **2**"), actual.Result);

        var corrected = await Capo.ExecuteAsync("Correction : le capo est à la case 3, pas 2. Mêmes formes.", history);
        Assert.That(corrected.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**").And.Not.Contain("Cm"), corrected.Result);
    }

    [TestCase("I play the shapes G Em C D with a capo on fret 2, what chords actually sound?", "Correction: the capo is on fret 3, not 2. Same shapes.")]
    [TestCase("Je joue les formes G Em C D avec un capo à la case 2, quels accords sonnent ?", "Correction : le capo est à la case 3, pas 2. Mêmes formes.")]
    public async Task FactualClause_BeforeACommaQuestion_IsAccepted(string statement, string correction)
    {
        var r = await Capo.ExecuteAsync(correction, [new("user", statement)]);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**"), r.Result);
    }

    // A conditional is not split at its comma, and chords named in a question's own clause are never accepted.
    [TestCase("If I play the shapes G Am C D with a capo on fret 5, what would they sound like?")]
    [TestCase("I play the shapes G Em C D with a capo on fret 2, can I use G Am C D?")]
    public async Task ConditionalOrQuestionClause_IsNotAccepted(string nonUpdate)
    {
        ChatHistoryTurn[] history = [.. EnCapoTwo, new("user", nonUpdate)];

        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. Same shapes.", history);

        Assert.That(r.Result, Does.Contain("the shapes **G – Em – C – D** sound as **Bb – Gm – Eb – F**").And.Not.Contain("Cm"), r.Result);
    }

    // Spoken French drops "ne": "Remplace pas" is a refusal, "Remplace" an instruction.
    [Test]
    public async Task SpokenFrenchNegation_KeepsTheState_AndPositiveRemplaceUpdatesIt()
    {
        ChatHistoryTurn[] negated = [.. FrCapoTwo, new("user", "Remplace pas les formes par G Am C D.")];
        var kept = await Capo.ExecuteAsync(FrActualState, negated);
        Assert.That(kept.Result, Does.Contain("the shapes **G – Em – C – D** sound as **A – F#m – D – E**"), kept.Result);

        var live = await Capo.ExecuteAsync("Remplace pas les formes par G Am C D.", FrCapoTwo);
        Assert.That(live.Declined, Is.True, live.Result);

        ChatHistoryTurn[] positive = [.. FrCapoTwo, new("user", "Remplace les formes par G Am C D.")];
        var updated = await Capo.ExecuteAsync(FrActualState, positive);
        Assert.That(updated.Result, Does.Contain("the shapes **G – Am – C – D** sound as **A – Bm – D – E**"), updated.Result);
    }

    [Test]
    public async Task CombinedCorrectionWithAmbiguousRoles_Asks()
    {
        var r = await Capo.ExecuteAsync("Correction: the capo is on fret 3, not 2. G Am C D.", EnCapoTwo);

        Assert.That(r.Result, Does.Contain("the shapes you finger").And.Contain("the chords you want to hear"), r.Result);
        Assert.That(r.Result, Does.Not.Contain("Cm"));
    }
}
