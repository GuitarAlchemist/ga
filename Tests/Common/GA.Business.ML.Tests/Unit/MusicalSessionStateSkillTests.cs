namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Skills;
using GA.Core.Functional;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
///     R2 typed musical state (#993, parent #610): bilingual progression → transpose → capo →
///     correction → improvisation. Chords are read by the canonical ChordSymbolParser; the oracles
///     below are hand-written pitch-class and MIDI arithmetic that never calls production theory code.
///     NOT covered: the real chatbot entry point (ProductionOrchestrator) — the state is not wired into it.
/// </summary>
[TestFixture]
public class MusicalSessionStateSkillTests
{
    private static readonly int[] Standard = [40, 45, 50, 55, 59, 64];

    private static MusicalSessionState Ok(Result<MusicalSessionState, SessionError> r)
    {
        Assert.That(r.IsSuccess, Is.True, r.IsFailure ? r.Match(_ => "", e => e.Message) : "");
        return r.GetValueOrDefault()!;
    }

    private static SessionError Refused(Result<MusicalSessionState, SessionError> r)
    {
        Assert.That(r.IsFailure, Is.True, "action must be refused, not silently succeed");
        return r.Match(_ => null!, e => e);
    }

    private static int[] Pcs(params int[] p) => [.. p.Select(x => x % 12).Distinct().Order()];

    private static int[] Roots(MusicalSessionState s) => [.. s.Progression.Select(f => f.Value!.RootPc)];

    private static IEnumerable<TestCaseData> JazzNames()
    {
        yield return new TestCaseData((object)new[] { "Dm9", "G13", "Cmaj9" }).SetName("Jazz_EN");
        yield return new TestCaseData((object)new[] { "ré mineur 9", "sol 13", "do maj9" }).SetName("Jazz_FR");
    }

    private static IEnumerable<TestCaseData> ImprovCases()
    {
        yield return new TestCaseData("Dm9", new[] { 0, 2, 5, 7, 9 }, "minor");
        yield return new TestCaseData("G13", new[] { 2, 4, 7, 9, 11 }, "major");
        yield return new TestCaseData("Cmaj9", new[] { 0, 2, 4, 7, 9 }, "major");
    }

    // Hand-computed pitch-class sets: D F A C E / G B D F A C E / C E G B D (+ uppercase-M cases).
    private static IEnumerable<TestCaseData> ReaderCases()
    {
        yield return new TestCaseData("Dm9", 2, new[] { 0, 2, 4, 5, 9 }).SetName("Reader_Dm9");
        yield return new TestCaseData("G13", 7, new[] { 0, 2, 4, 5, 7, 9, 11 }).SetName("Reader_G13");
        yield return new TestCaseData("Cmaj9", 0, new[] { 0, 2, 4, 7, 11 }).SetName("Reader_Cmaj9");
        yield return new TestCaseData("CM7", 0, new[] { 0, 4, 7, 11 }).SetName("Reader_CM7_uppercase_M_is_major");
        yield return new TestCaseData("Cm7", 0, new[] { 0, 3, 7, 10 }).SetName("Reader_Cm7_lowercase_m_is_minor");
        yield return new TestCaseData("CM", 0, new[] { 0, 4, 7 }).SetName("Reader_CM");
        yield return new TestCaseData("Cm", 0, new[] { 0, 3, 7 }).SetName("Reader_Cm");
        yield return new TestCaseData("ré mineur 9", 2, new[] { 0, 2, 4, 5, 9 }).SetName("Reader_ré_mineur_9");
        yield return new TestCaseData("sol 13", 7, new[] { 0, 2, 4, 5, 7, 9, 11 }).SetName("Reader_sol_13");
        yield return new TestCaseData("do maj9", 0, new[] { 0, 2, 4, 7, 11 }).SetName("Reader_do_maj9");
        yield return new TestCaseData("Do M7", 0, new[] { 0, 4, 7, 11 }).SetName("Reader_Do_M7");
        yield return new TestCaseData("si bémol", 10, new[] { 2, 5, 10 }).SetName("Reader_si_bémol");
        yield return new TestCaseData("ré dièse mineur", 3, new[] { 3, 6, 10 }).SetName("Reader_ré_dièse_mineur");
        yield return new TestCaseData("mi m", 4, new[] { 4, 7, 11 }).SetName("Reader_mi_m");
        yield return new TestCaseData("la mineur", 9, new[] { 0, 4, 9 }).SetName("Reader_la_mineur");
        yield return new TestCaseData("Bb", 10, new[] { 2, 5, 10 }).SetName("Reader_Bb");
    }

    [TestCaseSource(nameof(ReaderCases))]
    public void Reader_UsesCanonicalParser_AndAgreesWithOracle(string text, int root, int[] pcs)
    {
        var chord = SessionChordReader.Read(text);
        Assert.That(chord, Is.Not.Null, text);
        Assert.That(chord!.RootPc, Is.EqualTo(root));
        Assert.That(chord.PitchClasses.ToArray(), Is.EqualTo(pcs));
    }

    [TestCase("zorglub")]
    [TestCase("")]
    [TestCase("Cxyz")]
    [TestCase("h")]
    public void UnreadableChord_IsUnknown_NotGuessed(string text)
    {
        var s = MusicalSessionState.Start(["do", text]);
        Assert.That(s.Progression[1].Status, Is.EqualTo(FactStatus.Unknown));
        Assert.That(s.CheckSounded(1), Is.EqualTo(Verdict.Unknown));
        Assert.That(s.Improvisation(1).Status, Is.EqualTo(FactStatus.Unknown));
    }

    [TestCaseSource(nameof(JazzNames))]
    public void JazzProgression_AllTwelveTranspositions(string[] names)
    {
        var start = MusicalSessionState.Start(names);
        int[][] baseline = [Pcs(2, 5, 9, 0, 4), Pcs(7, 11, 2, 5, 9, 0, 4), Pcs(0, 4, 7, 11, 2)];
        for (var n = 0; n < 12; n++)
        {
            var t = Ok(start.Transpose(n));
            Assert.That(Roots(t), Is.EqualTo(new[] { (2 + n) % 12, (7 + n) % 12, n % 12 }));
            for (var i = 0; i < 3; i++)
            {
                Assert.That(t.Progression[i].Status, Is.EqualTo(FactStatus.Derived));
                Assert.That(t.Progression[i].Value!.PitchClasses.ToArray(),
                    Is.EqualTo(Pcs([.. baseline[i].Select(p => p + n)])), $"n={n} chord {i}");
            }
            Assert.That(Roots(Ok(t.Transpose(12 - n))), Is.EqualTo(Roots(start)));
        }
    }

    [Test]
    public void Transpose_KeepsQualityText_SoUppercaseMStaysMajor()
    {
        var t = Ok(MusicalSessionState.Start(["CM7", "Cm7"]).Transpose(5));
        Assert.That(t.Progression[0].Value!.PitchClasses.ToArray(), Is.EqualTo(Pcs(5, 9, 0, 4)));   // FM7
        Assert.That(t.Progression[1].Value!.PitchClasses.ToArray(), Is.EqualTo(Pcs(5, 8, 0, 3)));   // Fm7
    }

    [Test]
    public void KeepShapes_SoundingHarmonyTransposes()
    {
        var s = Ok(MusicalSessionState.Start(["G", "Em", "C", "D"]).ApplyCapo(2, CapoIntent.KeepShapes));
        Assert.That(Roots(s), Is.EqualTo(new[] { 9, 6, 2, 4 }));           // A F#m D E
        Assert.That(s.Progression.All(f => f.Status == FactStatus.Derived));
        Assert.That(s.Progression[0].Source, Does.Contain("KeepShapes"));
        Assert.That(s.Capo, Is.EqualTo(2));
        // the shapes in hand are the original G Em C D, and they sound as the chords above
        Assert.That(s.ShapeFor(0).Value!.Symbol, Is.EqualTo("G"));
        for (var i = 0; i < 4; i++) Assert.That(s.CheckSounded(i), Is.EqualTo(Verdict.Pass), $"chord {i}");
        // independent MIDI oracle: G shape 3-2-0-0-0-3 under capo 2
        int[] g = [3, 2, 0, 0, 0, 3];
        var midi = g.Select((f, i) => Standard[i] + 2 + f).ToArray();
        Assert.That(s.ShapeFor(0).Value!.SoundedMidi(s.Instrument, 2).ToArray(), Is.EqualTo(midi));
        Assert.That(Pcs(midi), Is.EqualTo(Pcs(9, 1, 4)));                  // A major
    }

    [Test]
    public void KeepSounding_ChordsStay_ShapesRecomputed()
    {
        var s = Ok(MusicalSessionState.Start(["A", "F#m", "D", "E"]).ApplyCapo(2, CapoIntent.KeepSounding));
        Assert.That(Roots(s), Is.EqualTo(new[] { 9, 6, 2, 4 }));
        Assert.That(s.Progression.All(f => f.Status == FactStatus.Observed), "sounding facts are untouched");
        Assert.That(new[] { 0, 1, 2, 3 }.Select(i => s.ShapeFor(i).Value?.Symbol), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
        Assert.That(new[] { 0, 1, 2, 3 }.Select(i => s.CheckSounded(i)), Is.All.EqualTo(Verdict.Pass));
    }

    [Test]
    public void JazzChords_HaveNoCataloguedShape_UnknownNotFail()
    {
        var s = Ok(MusicalSessionState.Start(["Dm9", "G13", "Cmaj9"]).ApplyCapo(2, CapoIntent.KeepSounding));
        Assert.That(new[] { 0, 1, 2 }.Select(i => s.CheckSounded(i)), Is.All.EqualTo(Verdict.Unknown));
    }

    [Test]
    public void CorrectedCapo_KeepShapes_UndoesFirstAction_ThenApplies()
    {
        var s = Ok(MusicalSessionState.Start(["G", "Em", "C", "D"]).ApplyCapo(2, CapoIntent.KeepShapes));
        var fixedS = Ok(s.CorrectCapo(3, CapoIntent.KeepShapes));
        Assert.That(Roots(fixedS), Is.EqualTo(new[] { 10, 7, 3, 5 }));      // shape + 3, not shape + 2 + 3
        Assert.That(fixedS.Capo, Is.EqualTo(3));
        Assert.That(fixedS.CapoFact.Status, Is.EqualTo(FactStatus.UserCorrected));
        Assert.That(fixedS.CapoFact.Source, Does.Contain("correction"));
        Assert.That(fixedS.Progression[0].Source, Does.Contain("capo correction 0→3"));
        Assert.That(fixedS.CapoHistory.Select(c => c.IsCorrection), Is.EqualTo(new[] { false, true }));
        Assert.That(fixedS.ShapeFor(0).Value!.Symbol, Is.EqualTo("G"));
        Assert.That(fixedS.CheckSounded(3), Is.EqualTo(Verdict.Pass));
    }

    [Test]
    public void CorrectedCapo_IntentChange_KeepShapesToKeepSounding()
    {
        var s = Ok(MusicalSessionState.Start(["B", "G#m", "E", "F#"]).ApplyCapo(2, CapoIntent.KeepShapes));
        Assert.That(Roots(s), Is.EqualTo(new[] { 1, 10, 6, 8 }));
        // "no — I meant keep these chords, capo 4": the chords are what the user stated
        var fixedS = Ok(s.CorrectCapo(4, CapoIntent.KeepSounding));
        Assert.That(Roots(fixedS), Is.EqualTo(new[] { 11, 8, 4, 6 }));
        Assert.That(fixedS.Progression.All(f => f.Status == FactStatus.Observed));
        Assert.That(new[] { 0, 1, 2, 3 }.Select(i => fixedS.ShapeFor(i).Value?.Symbol), Is.EqualTo(new[] { "G", "Em", "C", "D" }));
        Assert.That(new[] { 0, 1, 2, 3 }.Select(i => fixedS.CheckSounded(i)), Is.All.EqualTo(Verdict.Pass));
        Assert.That(fixedS.CapoFact.Status, Is.EqualTo(FactStatus.UserCorrected));
    }

    [Test]
    public void CorrectedCapo_CanBeCorrectedAgain_FromTheSameStart()
    {
        var s = Ok(MusicalSessionState.Start(["G", "D"]).ApplyCapo(2, CapoIntent.KeepShapes));
        var twice = Ok(Ok(s.CorrectCapo(3, CapoIntent.KeepShapes)).CorrectCapo(5, CapoIntent.KeepShapes));
        Assert.That(Roots(twice), Is.EqualTo(new[] { 0, 7 }));              // G+5=C, D+5=G
    }

    // Held-out: a capo correction must never discard an unrelated user change made after the capo.
    // Undoing "the previous capo" by restoring a snapshot would silently drop an intervening transpose
    // or chord correction, so the ambiguous correction is refused and the state is left untouched.
    private static IEnumerable<TestCaseData> InterveningEdits()
    {
        yield return new TestCaseData(new Func<MusicalSessionState, MusicalSessionState>(
            s => Ok(s.Transpose(2)))).SetName("CapoCorrection_AfterTranspose_Refused");
        yield return new TestCaseData(new Func<MusicalSessionState, MusicalSessionState>(
            s => Ok(s.CorrectChord(1, "Am")))).SetName("CapoCorrection_AfterChordCorrection_Refused");
    }

    [TestCaseSource(nameof(InterveningEdits))]
    public void CapoCorrection_AfterInterveningEdit_IsRefused_AndKeepsTheEdit(Func<MusicalSessionState, MusicalSessionState> edit)
    {
        var edited = edit(Ok(MusicalSessionState.Start(["G", "Em", "C", "D"]).ApplyCapo(2, CapoIntent.KeepShapes)));
        var rootsBefore = Roots(edited);

        var refusal = Refused(edited.CorrectCapo(3, CapoIntent.KeepShapes));

        Assert.That(refusal.Code, Is.EqualTo("ambiguous-capo-correction"));
        Assert.That(Roots(edited), Is.EqualTo(rootsBefore));               // immutable: the edit survives
        Assert.That(edited.Capo, Is.EqualTo(2));
        Assert.That(edited.CapoHistory, Has.Length.EqualTo(1));
        // an explicit new capo action is still allowed and applies on top of the edit
        var explicitCapo = Ok(edited.ApplyCapo(3, CapoIntent.KeepShapes));
        Assert.That(Roots(explicitCapo), Is.EqualTo(rootsBefore.Select(r => (r + 1) % 12)));
        // and once a capo action follows the edit, it is correctable again
        Assert.That(explicitCapo.CorrectCapo(4, CapoIntent.KeepShapes).IsSuccess, Is.True);
    }

    [Test]
    public void InvalidOrUnknownActions_AreRefused()
    {
        var s = MusicalSessionState.Start(["G", "D"]);
        Assert.That(Refused(s.ApplyCapo(13, CapoIntent.KeepShapes)).Code, Is.EqualTo("invalid-capo-fret"));
        Assert.That(Refused(s.ApplyCapo(-1, CapoIntent.KeepSounding)).Code, Is.EqualTo("invalid-capo-fret"));
        Assert.That(Refused(s.ApplyCapo(2, (CapoIntent)99)).Code, Is.EqualTo("unknown-capo-intent"));
        Assert.That(Refused(s.CorrectCapo(2, CapoIntent.KeepShapes)).Code, Is.EqualTo("no-capo-action"));
        Assert.That(Refused(s.CorrectChord(5, "A")).Code, Is.EqualTo("invalid-index"));
        Assert.That(Refused(s.CorrectChord(0, "zorglub")).Code, Is.EqualTo("unparseable-chord"));
        var empty = MusicalSessionState.Start([]);
        Assert.That(Refused(empty.Transpose(2)).Code, Is.EqualTo("empty-progression"));
        Assert.That(Refused(empty.ApplyCapo(2, CapoIntent.KeepShapes)).Code, Is.EqualTo("empty-progression"));
    }

    [Test]
    public void ChordCorrection_IsLoggedAndSupersedes()
    {
        var s = Ok(MusicalSessionState.Start(["sol", "mi mineur", "do", "ré"]).CorrectChord(3, "Bm"));
        Assert.That(s.Progression[3].Status, Is.EqualTo(FactStatus.UserCorrected));
        Assert.That(s.Corrections, Has.Length.EqualTo(1));
        Assert.That(s.Corrections[0].Before.RootPc, Is.EqualTo(2));
        Assert.That(s.Improvisation(3).Value.ToArray(), Is.EqualTo(Pcs(11, 2, 4, 6, 9)));
    }

    [TestCaseSource(nameof(ImprovCases))]
    public void Improvisation_FollowsTheChordsThird(string chord, int[] pcs, string kind)
    {
        var imp = MusicalSessionState.Start([chord]).Improvisation(0);
        Assert.That(imp.Value.ToArray(), Is.EqualTo(pcs));
        Assert.That(imp.Source, Does.StartWith(kind));
    }

    // Held-out cross-check against the existing CapoSkill (its own arithmetic and spelling), English only.
    [Test]
    public async Task AgreesWithCapoSkill_OnBothIntents()
    {
        var capo = new CapoSkill(NullLogger<CapoSkill>.Instance);

        // keep shapes: a G shape with capo 2 sounds as A
        var sounds = await capo.ExecuteAsync("I play a G shape with capo 2, what does it sound like");
        Assert.That(sounds.Result, Does.Contain("sounds as **A**"));
        var keepShapes = Ok(MusicalSessionState.Start(["G"]).ApplyCapo(2, CapoIntent.KeepShapes));
        Assert.That(keepShapes.Progression[0].Value!.RootPc, Is.EqualTo(9));

        // keep sounding: song in A, capo 2 → G shape
        var shape = await capo.ExecuteAsync("The song is in A, capo on fret 2, what shape do I play?");
        Assert.That(shape.Result, Does.Contain("play a **G shape**"));
        var keepSounding = Ok(MusicalSessionState.Start(["A"]).ApplyCapo(2, CapoIntent.KeepSounding));
        Assert.That(keepSounding.ShapeFor(0).Value!.Symbol, Is.EqualTo("G"));
    }

    [Test]
    public void EveryCatalogShape_UnderEveryCapo_SoundsItsChord()
    {
        foreach (var shape in OpenShape.Catalog)
            for (var capo = 0; capo <= 12; capo++)
            {
                var sounding = SessionChordReader.Read(shape.Symbol)!.Transpose(capo)!;
                var s = Ok(MusicalSessionState.Start([sounding.Symbol]).ApplyCapo(capo, CapoIntent.KeepSounding));
                Assert.That(s.CheckSounded(0), Is.EqualTo(Verdict.Pass), $"{shape.Symbol} capo {capo}");
                var oracle = shape.Frets.Select((f, i) => f is null ? (int?)null : Standard[i] + capo + f.Value)
                    .Where(m => m is not null).Select(m => m!.Value % 12).Distinct().Order().ToArray();
                Assert.That(oracle, Is.EqualTo(sounding.PitchClasses.ToArray()));
            }
    }

    [Test]
    public void WrongShape_Fails_NotUnknown()
    {
        var bad = new OpenShape("G", [3, 2, 0, 0, 0, 4]);   // wrong top fret
        var pcs = bad.SoundedMidi(MsInstrument.StandardGuitar, 0).Select(m => m % 12).Distinct().Order().ToArray();
        Assert.That(pcs, Is.Not.EqualTo(Pcs(7, 11, 2)));
    }

    // ── Slash inside a quality suffix vs a true slash bass (review P2 on 14f1bf9) ───────────────────

    private static string[] Symbols(MusicalSessionState s) => [.. s.Progression.Select(f => f.Value?.Symbol ?? "?")];

    // C6/9 (read by the canonical parser) keeps its quality; C/E moves its bass with the root.
    [TestCase("C6/9", 0, "C6/9")]
    [TestCase("C6/9", 2, "D6/9")]
    [TestCase("C/E", 2, "D/F#")]
    [TestCase("C/E", 0, "C/E")]
    [TestCase("G6/9", 5, "C6/9")]
    public void Transpose_DistinguishesSlashInSuffixFromSlashBass(string chord, int semitones, string expected)
    {
        var t = Ok(MusicalSessionState.Start([chord]).Transpose(semitones));
        Assert.That(t.Progression[0].IsKnown, Is.True, $"{chord} +{semitones} must stay a known chord");
        Assert.That(Symbols(t), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void SixNine_InverseRoundTrip_AndCapoArithmetic()
    {
        var up = Ok(MusicalSessionState.Start(["C6/9"]).Transpose(2));
        var back = Ok(up.Transpose(-2));
        Assert.That(Symbols(back), Is.EqualTo(new[] { "C6/9" }));

        // KeepShapes: shape C6/9 at capo 2 sounds D6/9. KeepSounding: sounding D6/9 at capo 2 -> shape C6/9.
        var keepShapes = Ok(MusicalSessionState.Start(["C6/9"]).ApplyCapo(2, CapoIntent.KeepShapes));
        Assert.That(Symbols(keepShapes), Is.EqualTo(new[] { "D6/9" }));
        var keepSounding = Ok(MusicalSessionState.Start(["D6/9"]).ApplyCapo(2, CapoIntent.KeepSounding));
        Assert.That(Symbols(keepSounding), Is.EqualTo(new[] { "D6/9" }));
        Assert.That(keepSounding.Progression[0].Value!.Transpose(-2)!.Symbol, Is.EqualTo("C6/9"));
    }
}
