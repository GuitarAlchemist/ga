namespace GaApi.Tests.Services;

using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Agents.Hooks;
using GA.Business.ML.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;
using ChatResponse = GA.Business.Core.Orchestration.Models.ChatResponse;

/// <summary>
/// DRAFT EVIDENCE for #993 / PR #995 — not merge-ready while it fails.
/// Two-turn capo correction through the real backend entry point
/// (<see cref="ProductionOrchestrator.AnswerAsync"/>, same session id, no History supplied by the
/// caller). Deterministic: unreachable Ollama, fixed chat client, capo-keyword embeddings (not constant: constant ones tie every intent at 1.0 and the +0.06 routing hint is clamped away), recording
/// hook only. Reuses the harness shape of <see cref="OrchestratorCascadeParityTests"/>.
/// </summary>
/// <remarks>
/// Turn 1 states shapes G Em C D with capo 2. Turn 2 corrects only the capo ("not 2, it's 3") and
/// restates no chord. If the backend retained the musical context of turn 1, turn 2's answer would
/// be derived from G Em C D + capo 3 (sounding Bb Gm Eb F). The orchestrator currently keeps no
/// per-session musical state (MusicalSessionState is not wired in), so the correction has nothing
/// to apply to. Expected today: RED.
/// </remarks>
[TestFixture]
public class CapoCorrectionBackendEntryTests
{
    private const string Turn1 = "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?";
    private const string Turn2 = "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?";

    [Test]
    public async Task CapoCorrection_OnTurnTwo_RetainsChordsFromTurnOne_SameSession()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-a";

        var turn1 = await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        TestContext.Out.WriteLine($"turn1 [{turn1.Routing?.RoutingMethod}]: {turn1.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"turn2 [{turn2.Routing?.RoutingMethod}]: {turn2.NaturalLanguageAnswer}");

        // Capo 2 on the shapes G Em C D sounds A F#m D E; corrected to 3 it sounds Bb Gm Eb F, in that order.
        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(turn1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            Assert.That(SoundingChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }));
            Assert.That(ShapeChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }), "same shapes, only the capo moved");
        });
    }

    [Test]
    public async Task CapoCorrection_UsesCallerSuppliedHistory_WhenTheSessionHasNone()
    {
        using var factory = CreateFactory();
        var history = new[]
        {
            new ConversationTurn("user", Turn1, DateTimeOffset.UtcNow),
            new ConversationTurn("assistant", "They sound as A - F#m - D - E.", DateTimeOffset.UtcNow),
        };

        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-correction-history", History: history));

        Assert.That(SoundingChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }));
    }

    [Test]
    public async Task CapoCorrection_InFreshSession_AsksForTheChords_AndDoesNotLeakAcrossSessions()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: "capo-correction-b1"));
        var other = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-correction-b2"));

        Assert.Multiple(() =>
        {
            Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing"), "a fresh session must be asked, not guessed for");
            Assert.That(other.NaturalLanguageAnswer, Does.Not.Contain("Gm").And.Not.Contain("Eb"), "session b2 never stated any chords");
        });
    }

    [Test]
    public async Task CapoCorrection_WhenFirstTurnDoesNotSayShapesOrSounding_AsksAndDoesNotGuess()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-unclear";

        var turn1 = await AnswerAsync(factory, new ChatRequest("G Em C D with a capo on fret 2.", SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        Assert.Multiple(() =>
        {
            Assert.That(turn1.NaturalLanguageAnswer, Does.Contain("the shapes you finger").And.Contain("the chords you want to hear"));
            Assert.That(turn2.NaturalLanguageAnswer, Does.Contain("Which chords are you playing"));
            Assert.That(turn2.NaturalLanguageAnswer, Does.Not.Contain("Gm"));
        });
    }

    // A shape replacement without a capo fret (turn 2) must not be skipped by the replay: turn 3 would
    // otherwise resurrect the stale G Em C D from turn 1.
    [Test]
    public async Task CapoCorrection_AfterShapesAreReplaced_UsesTheReplacementNotTheStaleShapes()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-replaced";

        var turn1 = await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest("Replace the shapes with G Am C D.", SessionId: session));
        var turn3 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        TestContext.Out.WriteLine($"turn2: {turn2.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"turn3: {turn3.NaturalLanguageAnswer}");

        Assert.That(SoundingChords(turn1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
        Assert.That(turn3.NaturalLanguageAnswer, Does.Not.Contain("Gm"), "stale G Em C D resurrected");
        if (SoundingChords(turn3.NaturalLanguageAnswer) is { Length: > 0 } sounding)
        {
            Assert.Multiple(() =>
            {
                Assert.That(sounding, Is.EqualTo(new[] { "Bb", "Cm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Cm", "D#", "F" }));
                Assert.That(ShapeChords(turn3.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Am", "C", "D" }));
            });
        }
        else
        {
            Assert.That(turn3.NaturalLanguageAnswer, Does.Contain("Which chords are you playing").Or.Contain("shapes you finger"));
        }
    }

    [Test]
    public async Task CapoCorrection_AfterShapesAreReplaced_DoesNotLeakIntoAnotherSession()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: "capo-replaced-a"));
        await AnswerAsync(factory, new ChatRequest("Replace the shapes with G Am C D.", SessionId: "capo-replaced-a"));
        var other = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-replaced-b"));

        Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing").And.Not.Contain("Cm").And.Not.Contain("Gm"));
    }

    // DRAFT EVIDENCE: the "fr" cases are RED until French capo fret/intent parsing (#992) is reconciled; the "en" cases are GREEN.
    // Three-turn acceptance, English and French. Each turn is asserted on its own: initial sounding chords,
    // the intentional replacement, and the corrected sounding chords, in order. Routing is decided by
    // keyword-stub embeddings here, so a pass proves the backend state path, NOT production routing.
    private static readonly string[] BbCmEbF = ["Bb", "Cm", "Eb", "F"];
    private static readonly string[] ASharpCmDSharpF = ["A#", "Cm", "D#", "F"];

    [TestCase("en", "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?",
        "Replace the shapes with G Am C D.",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    [TestCase("fr", "Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?",
        "Remplace les formes par G Am C D.",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    public async Task ThreeTurnCapoCorrection_AssertsEachTurn(string lang, string t1, string t2, string t3)
    {
        using var factory = CreateFactory();
        var session = $"capo-three-turn-{lang}";

        var r1 = await AnswerAsync(factory, new ChatRequest(t1, SessionId: session));
        var r2 = await AnswerAsync(factory, new ChatRequest(t2, SessionId: session));
        var r3 = await AnswerAsync(factory, new ChatRequest(t3, SessionId: session));

        TestContext.Out.WriteLine($"[{lang}] t1: {r1.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"[{lang}] t2: {r2.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"[{lang}] t3: {r3.NaturalLanguageAnswer}");

        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(r1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }), "turn 1 sounding");
            Assert.That(IsRelevantReplacementAnswer(r2.NaturalLanguageAnswer), Is.True,
                "turn 2 must acknowledge the replacement G Am C D under capo 2 (sounding, if given, A Bm D E) or ask a relevant clarification; a generic answer fails. Got: " + r2.NaturalLanguageAnswer);
            Assert.That(r3.NaturalLanguageAnswer, Does.Not.Contain("Gm"), "stale G Em C D resurrected");
            Assert.That(SoundingChords(r3.NaturalLanguageAnswer), Is.EqualTo(BbCmEbF).Or.EqualTo(ASharpCmDSharpF), "turn 3 sounding");
            Assert.That(ShapeChords(r3.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Am", "C", "D" }), "turn 3 shapes");
        });
    }

    [TestCase("en", "I play the shapes G Em C D with a capo on fret 2.", "Replace the shapes with G Am C D.", "Correction: the capo is on fret 3, not 2. Same shapes.")]
    [TestCase("fr", "Je joue les formes G Em C D avec un capo à la case 2.", "Remplace les formes par G Am C D.", "Correction : le capo est à la case 3, pas 2. Mêmes formes.")]
    public async Task ThreeTurnCapoCorrection_IsolatedSession_AsksAndLeaksNothing(string lang, string t1, string t2, string t3)
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(t1, SessionId: $"capo-iso-a-{lang}"));
        await AnswerAsync(factory, new ChatRequest(t2, SessionId: $"capo-iso-a-{lang}"));
        var other = await AnswerAsync(factory, new ChatRequest(t3, SessionId: $"capo-iso-b-{lang}"));

        Assert.That(SoundingChords(other.NaturalLanguageAnswer), Is.Empty);
        Assert.That(other.NaturalLanguageAnswer, Does.Not.Contain("Cm").And.Not.Contain("Gm"));
        Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing"));
    }

    // Chords and a fret with no word on shapes vs sounding: both languages must ask, not guess.
    [TestCase("en", "G Em C D with a capo on fret 2.")]
    [TestCase("fr", "G Em C D avec un capo à la case 2.")]
    public async Task AmbiguousIntent_AsksExplicitly(string lang, string message)
    {
        using var factory = CreateFactory();
        var r = await AnswerAsync(factory, new ChatRequest(message, SessionId: $"capo-ambiguous-{lang}"));

        Assert.That(r.NaturalLanguageAnswer, Does.Contain("the shapes you finger").And.Contain("the chords you want to hear"));
        Assert.That(SoundingChords(r.NaturalLanguageAnswer), Is.Empty);
    }

    // A read-only question between the capo statement and the correction is not a musical state update:
    // turn 3 must still use the shapes of turn 1. Turn 2 may be answered by any skill. Keyword-stub routing.
    [TestCase("en", "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?",
        "What are the voicing shapes for G Am C D?",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    [TestCase("fr", "Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?",
        "Quelles sont les formes d'accords pour G Am C D ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    [TestCase("en-plain", "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?",
        "What are the voicings for G Am C D?",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    public async Task ReadOnlyQuestion_BetweenCapoAndCorrection_DoesNotUpdateTheState(string lang, string t1, string t2, string t3)
    {
        using var factory = CreateFactory();
        var session = $"capo-readonly-{lang}";

        var r1 = await AnswerAsync(factory, new ChatRequest(t1, SessionId: session));
        var r2 = await AnswerReadOnlyAsync(factory, new ChatRequest(t2, SessionId: session));
        var r3 = await AnswerAsync(factory, new ChatRequest(t3, SessionId: session));

        TestContext.Out.WriteLine($"[{lang}] t2: {r2}");
        TestContext.Out.WriteLine($"[{lang}] t3: {r3.NaturalLanguageAnswer}");

        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(r1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            Assert.That(SoundingChords(r3.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }), "turn 3 sounding");
            Assert.That(ShapeChords(r3.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }), "turn 3 shapes");
            Assert.That(r3.NaturalLanguageAnswer, Does.Not.Contain("Cm"), "the question's chords must not replace the shapes");
            Assert.That(r3.NaturalLanguageAnswer, Does.Not.Contain("Which chords are you playing").And.Not.Contain("shapes you finger"), "no generic clarification");
        });
    }

    // #995 P1s: a read-only change question, a negated replacement or a what-if between the capo statement and the
    // correction is not a state update. The what-if may be answered locally (C Dm F G) but is never committed: the next
    // actual-state question still returns A F#m D E, and the capo-3 correction keeps the accepted shapes (Bb Gm Eb F).
    // Turn 2 goes through the tolerant helper (the harness voicing skill has no index), so its own answer is NOT asserted
    // except for the what-if, which the capo skill answers itself. Keyword-stub routing, not production routing.
    [TestCase("en-change", "How do I change shapes between G Am C D?", "What do my chords sound like with the capo now?",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    [TestCase("en-negated", "Don't replace the shapes with G Am C D.", "What do my chords sound like with the capo now?",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    [TestCase("en-whatif", "If I tried the shapes G Am C D with capo 5, what would they sound like?", "What do my chords sound like with the capo now?",
        "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?")]
    [TestCase("fr-whatif", "Et si je jouais les formes G Am C D avec un capo à la case 5 ?", "Quels accords sonnent avec le capo maintenant ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    [TestCase("fr-negated", "Ne remplace pas les formes par G Am C D.", "Quels accords sonnent avec le capo maintenant ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    // #995: the French conditional is classified on the original text ("Si je joue"), not after "je joue" -> "I play".
    [TestCase("fr-si-whatif", "Si je joue les formes G Am C D avec un capo en case 5, dis-moi ce qui sonne.", "Quels accords sonnent avec le capo maintenant ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    [TestCase("fr-spoken-negated", "Remplace pas les formes par G Am C D.", "Quels accords sonnent avec le capo maintenant ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes. Que sonne-t-on maintenant ?")]
    public async Task NonUpdateBetweenCapoAndCorrection_IsNotCommitted_ActualStateAndCorrectionUseTheAcceptedShapes(string lang, string nonUpdate, string actualState, string correction)
    {
        using var factory = CreateFactory();
        var session = $"capo-nonupdate-{lang}";
        var t1 = lang.StartsWith("fr")
            ? "Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?"
            : "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?";

        var r1 = await AnswerAsync(factory, new ChatRequest(t1, SessionId: session));
        var r2 = await AnswerReadOnlyAsync(factory, new ChatRequest(nonUpdate, SessionId: session));
        var r3 = await AnswerAsync(factory, new ChatRequest(actualState, SessionId: session));
        var r4 = await AnswerAsync(factory, new ChatRequest(correction, SessionId: session));

        TestContext.Out.WriteLine($"[{lang}] t2: {r2}");
        TestContext.Out.WriteLine($"[{lang}] t3: {r3.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"[{lang}] t4: {r4.NaturalLanguageAnswer}");

        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(r1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            if (lang is "en-whatif" or "fr-si-whatif")
                Assert.That(r2, Does.Contain("C – Dm – F – G"), "the what-if is answered locally from its own chords and fret");
            Assert.That(SoundingChords(r3.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }), "actual state after the non-update");
            Assert.That(ShapeChords(r3.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
            Assert.That(SoundingChords(r4.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }), "capo 3 correction");
            Assert.That(ShapeChords(r4.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
            Assert.That(r4.NaturalLanguageAnswer, Does.Not.Contain("Cm"));
        });
    }

    // #995: a factual statement followed by a comma and a question is still a statement. Turn 1 is answered by the capo
    // skill (stub routing), the later correction must use its chords instead of asking for them.
    [TestCase("en", "I play the shapes G Em C D with a capo on fret 2, what chords actually sound?",
        "Correction: the capo is on fret 3, not 2. Same shapes.")]
    [TestCase("fr", "Je joue les formes G Em C D avec un capo à la case 2, quels accords sonnent ?",
        "Correction : le capo est à la case 3, pas 2. Mêmes formes.")]
    public async Task CommaQuestion_KeepsTheFactualClause_ForALaterCorrection(string lang, string t1, string correction)
    {
        using var factory = CreateFactory();
        var session = $"capo-comma-{lang}";

        var r1 = await AnswerAsync(factory, new ChatRequest(t1, SessionId: session));
        var r2 = await AnswerAsync(factory, new ChatRequest(correction, SessionId: session));

        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(r1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            Assert.That(SoundingChords(r2.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }));
            Assert.That(ShapeChords(r2.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
            Assert.That(r2.NaturalLanguageAnswer, Does.Not.Contain("Which chords are you playing"));
        });
    }

    // Spoken-French minimal pair: "Remplace pas" refuses, "Remplace" instructs. Keyword-stub routing.
    [Test]
    public async Task SpokenFrenchMinimalPair_NegatedKeepsState_PositiveUpdatesIt()
    {
        using var factory = CreateFactory();
        const string t1 = "Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?";
        const string actual = "Quels accords sonnent avec le capo maintenant ?";

        await AnswerAsync(factory, new ChatRequest(t1, SessionId: "capo-spoken-neg"));
        await AnswerReadOnlyAsync(factory, new ChatRequest("Remplace pas les formes par G Am C D.", SessionId: "capo-spoken-neg"));
        var kept = await AnswerAsync(factory, new ChatRequest(actual, SessionId: "capo-spoken-neg"));

        await AnswerAsync(factory, new ChatRequest(t1, SessionId: "capo-spoken-pos"));
        await AnswerAsync(factory, new ChatRequest("Remplace les formes par G Am C D.", SessionId: "capo-spoken-pos"));
        var updated = await AnswerAsync(factory, new ChatRequest(actual, SessionId: "capo-spoken-pos"));

        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(kept.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            Assert.That(ShapeChords(kept.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
            Assert.That(SoundingChords(updated.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "Bm", "D", "E" }));
            Assert.That(ShapeChords(updated.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Am", "C", "D" }));
        });
    }

    // Control: an actual affirmative replacement still takes effect, and the actual-state question reflects it.
    [Test]
    public async Task AffirmativeReplacement_StillTakesEffect_ActualStateIsTheReplacement()
    {
        using var factory = CreateFactory();
        const string session = "capo-affirmative-control";

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: session));
        await AnswerAsync(factory, new ChatRequest("Replace the shapes with G Am C D.", SessionId: session));
        var actual = await AnswerAsync(factory, new ChatRequest("What do my chords sound like with the capo now?", SessionId: session));

        Assert.That(SoundingChords(actual.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "Bm", "D", "E" }));
        Assert.That(ShapeChords(actual.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Am", "C", "D" }));
    }

    // The same question in an independent session never reaches a capo answer built from another session.
    [Test]
    public async Task ReadOnlyQuestion_DoesNotLeakIntoAnotherSession()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: "capo-readonly-iso-a"));
        await AnswerReadOnlyAsync(factory, new ChatRequest("What are the voicing shapes for G Am C D?", SessionId: "capo-readonly-iso-a"));
        var other = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-readonly-iso-b"));

        Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing").And.Not.Contain("Gm").And.Not.Contain("Cm"));
    }

    // Turn 2 product invariant. Output is the English template in both languages: this checks that
    // French INPUT was understood, not that output is localized (not yet implemented).
    private static bool IsRelevantReplacementAnswer(string answer)
    {
        var acknowledges = answer.Contains("G – Am – C – D") && answer.Contains("capo") && System.Text.RegularExpressions.Regex.IsMatch(answer, @"\b2\b");
        var sounding = SoundingChords(answer);
        var soundingOk = sounding.Length == 0 || sounding.SequenceEqual(new[] { "A", "Bm", "D", "E" });
        var clarifies = answer.Contains("the shapes you finger") && answer.Contains("G Am C D");
        return !answer.Contains("Em") && !answer.Contains("Gm") && ((acknowledges && soundingOk) || clarifies);
    }

    // The shapes the answer says to finger.
    private static string[] ShapeChords(string answer) =>
        System.Text.RegularExpressions.Regex.Match(answer, @"the shapes \*\*(?<list>[^*]+)\*\*") is { Success: true } m
            ? m.Groups["list"].Value.Split(" – ")
            : [];

    // The first bold list after "sound as": the chords in the order the answer gives them.
    private static string[] SoundingChords(string answer) =>
        System.Text.RegularExpressions.Regex.Match(answer, @"sound as \*\*(?<list>[^*]+)\*\*") is { Success: true } m
            ? m.Groups["list"].Value.Split(" – ")
            : [];

    // The read-only question is answered by "any appropriate skill". In this harness the voicing skill has no
    // index and throws, so an unavailable skill is tolerated here: only the state it must not change is under test.
    private static async Task<string> AnswerReadOnlyAsync(WebApplicationFactory<Program> factory, ChatRequest request)
    {
        // Only the one known harness failure is tolerated (voicing skill without an embedding index). Any other
        // exception, or a turn that did not reach the conversation history, fails the test: a failed middle turn
        // must not be silently accepted in an end-to-end claim.
        string answer;
        try { answer = (await AnswerAsync(factory, request)).NaturalLanguageAnswer; }
        catch (InvalidOperationException e) when (e.Message.Contains("InitializeEmbeddingsAsync", StringComparison.Ordinal))
        { answer = $"[skill unavailable in harness: {e.Message}]"; }

        using var scope = factory.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<ConversationHistoryStore>().GetHistory(request.SessionId!);
        Assert.That(history.Any(t => t.Role == "user" && t.Content == request.Message), Is.True,
            "the read-only turn must be in the conversation history, or the regression proves nothing");
        return answer;
    }

    private static async Task<ChatResponse> AnswerAsync(WebApplicationFactory<Program> factory, ChatRequest request)
    {
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        return await orchestrator.AnswerAsync(request);
    }

    private static WebApplicationFactory<Program> CreateFactory() =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.UseSetting("IX:External:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                var embeddings = new ConstantEmbeddingGenerator();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(new FixedChatClient());
                // No production hooks: they would persist the answers.
                services.RemoveAll<IChatHook>();
            });
        });

    private sealed class ConstantEmbeddingGeneratorFactory(ConstantEmbeddingGenerator embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    private sealed class ConstantEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(v => new Embedding<float>(
                    IsCapoVocabulary(v) ? new float[] { 1f, 0.5f } : new float[] { 0f, 1f }))));

        // "capo", plus a replacement turn ("Replace the shapes with G Am C D") that continues a capo conversation
        // without naming the capo. A keyword stub, so passing here shows the state path, not production routing.
        private static bool IsCapoVocabulary(string v) =>
            v.Contains("capo", StringComparison.OrdinalIgnoreCase)
            || (v.Contains("replace", StringComparison.OrdinalIgnoreCase) && v.Contains("shapes", StringComparison.OrdinalIgnoreCase))
            || (v.Contains("remplace", StringComparison.OrdinalIgnoreCase) && v.Contains("formes", StringComparison.OrdinalIgnoreCase));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    // Generic reply that never contains chord names, so any chord in an answer came from the backend.
    private sealed class FixedChatClient : IChatClient
    {
        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiChatResponse(new ChatMessage(ChatRole.Assistant, "Please tell me which chords you play.")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Please tell me which chords you play.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
