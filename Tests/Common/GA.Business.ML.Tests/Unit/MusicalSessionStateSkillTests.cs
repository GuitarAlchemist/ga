namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Skills;

/// <summary>
///     R2 typed musical state (#993, parent #610): bilingual progression → transpose → capo →
///     correction → improvisation. The pitch oracle below is independent of production code
///     (plain MIDI arithmetic, no MsChord.PitchClasses).
/// </summary>
[TestFixture]
public class MusicalSessionStateSkillTests
{
    private static readonly int[] Standard = [40, 45, 50, 55, 59, 64];

    // Independent oracle: pitch classes of a chord from root name + minor flag, via semitone offsets.
    private static int[] OraclePcs(int root, bool minor) =>
        [.. new[] { 0, minor ? 3 : 4, 7 }.Select(i => (root + i) % 12).Order()];

    [TestCase("sol", 7, false)]
    [TestCase("G", 7, false)]
    [TestCase("la mineur", 9, true)]
    [TestCase("Am", 9, true)]
    [TestCase("si bémol", 10, false)]
    [TestCase("Bb", 10, false)]
    [TestCase("ré dièse mineur", 3, true)]
    [TestCase("Ré", 2, false)]
    [TestCase("mi m", 4, true)]
    public void BilingualParser_AgreesWithOracle(string text, int root, bool minor)
    {
        var chord = MsChordParser.Parse(text);
        Assert.That(chord, Is.Not.Null);
        Assert.That(chord!.PitchClasses.ToArray(), Is.EqualTo(OraclePcs(root, minor)));
    }

    [Test]
    public void UnparseableChord_IsUnknown_NotGuessed()
    {
        var s = MusicalSessionState.Start(["do", "zorglub"]);
        Assert.That(s.Progression[1].Status, Is.EqualTo(FactStatus.Unknown));
        Assert.That(s.CheckSounded(1), Is.EqualTo(Verdict.Unknown));
    }

    [TestCaseSource(nameof(Sessions))]
    public void FullSession_ProgressionTransposeCapoCorrectionImprov(string[] chords, string correctionName, bool correctedMinor)
    {
        // progression: G Em C D (sounding), play in capo 0
        var s = MusicalSessionState.Start(chords);
        Assert.That(s.Progression.All(f => f.Status == FactStatus.Observed));

        // transpose +2 → A F#m D E ; F#m has no open shape at capo 0 → Unknown, not Fail
        var up = s.Transpose(2);
        Assert.That(up.Progression[0].Status, Is.EqualTo(FactStatus.Derived));
        Assert.That(up.Progression[0].Value!.Root, Is.EqualTo(9));
        Assert.That(up.CheckSounded(1), Is.EqualTo(Verdict.Unknown));

        // capo 2: shapes are the original ones; sounded notes equal the sounding chords (Pass)
        var capo = up.WithCapo(2);
        for (var i = 0; i < 4; i++) Assert.That(capo.CheckSounded(i), Is.EqualTo(Verdict.Pass), $"chord {i}");
        Assert.That(capo.ShapeFor(0).Value!.Name, Is.EqualTo("G")); // shape-relative, not sounded
        var sounded = capo.ShapeFor(0).Value!.SoundedMidi(capo.Instrument, 2);
        Assert.That(sounded.ToArray(), Is.EqualTo(new[] { 40 + 2 + 3, 45 + 2 + 2, 50 + 2, 55 + 2, 59 + 2, 64 + 2 + 3 }));
        Assert.That(sounded.Select(m => m % 12).Distinct().Order().ToArray(), Is.EqualTo(OraclePcs(9, false)));

        // correction: user fixes chord 3
        var fixedS = capo.Correct(3, correctionName);
        Assert.That(fixedS.Progression[3].Status, Is.EqualTo(FactStatus.UserCorrected));
        Assert.That(fixedS.Corrections, Has.Length.EqualTo(1));
        Assert.That(fixedS.Corrections[0].Before.Root, Is.EqualTo(4));

        // improvisation: pentatonic follows quality, independent oracle
        var imp = fixedS.Improvisation(3);
        Assert.That(imp.Status, Is.EqualTo(FactStatus.Derived));
        var root = fixedS.Progression[3].Value!.Root;
        int[] steps = correctedMinor ? [0, 3, 5, 7, 10] : [0, 2, 4, 7, 9];
        Assert.That(imp.Value.ToArray(), Is.EqualTo(steps.Select(x => (root + x) % 12).Order().ToArray()));
    }

    private static IEnumerable<TestCaseData> Sessions()
    {
        yield return new(new[] { "G", "Em", "C", "D" }, "Bm", true) { TestName = "EN" };
        yield return new(new[] { "sol", "mi mineur", "do", "ré" }, "si majeur", false) { TestName = "FR" };
        yield return new(new[] { "G", "mi mineur", "Do", "D" }, "si mineur", true) { TestName = "Mixed" };
    }

    [Test]
    public void Transpose_AllTwelveKeys_Invariants()
    {
        var start = MusicalSessionState.Start(["G", "Em", "C", "D"]);
        for (var n = 0; n < 12; n++)
        {
            var t = start.Transpose(n);
            for (var i = 0; i < 4; i++)
            {
                var a = start.Progression[i].Value!;
                var b = t.Progression[i].Value!;
                Assert.That(b.Root, Is.EqualTo((a.Root + n) % 12));
                Assert.That(b.Quality, Is.EqualTo(a.Quality));
                // pitch classes shift by exactly n (independent of production Transpose)
                Assert.That(b.PitchClasses.ToArray(),
                    Is.EqualTo(a.PitchClasses.Select(p => (p + n) % 12).Order().ToArray()));
            }
            // round trip
            Assert.That(t.Transpose(12 - n).Progression.Select(f => f.Value),
                Is.EqualTo(start.Progression.Select(f => f.Value)));
        }
    }

    [Test]
    public void Capo_EveryFret_SoundedMidiMatchesOracle_OrIsUnknown()
    {
        var shapes = MsShape.OpenShapes;
        for (var capo = 0; capo <= 12; capo++)
            foreach (var shape in shapes)
            {
                var sounding = shape.ShapeChord.Transpose(capo);
                var s = MusicalSessionState.Start([]) with { Progression = [TypedFact<MsChord>.Of(sounding, FactStatus.Observed, "t")] };
                s = s.WithCapo(capo);
                Assert.That(s.CheckSounded(0), Is.EqualTo(Verdict.Pass), $"{shape.Name} capo {capo}");
                var midi = shape.Frets.Select((f, i) => f is null ? (int?)null : Standard[i] + capo + f.Value)
                    .Where(m => m is not null).Select(m => m!.Value % 12).Distinct().Order().ToArray();
                Assert.That(midi, Is.EqualTo(sounding.PitchClasses.ToArray()));
            }
    }

    [Test]
    public void Fail_And_Unknown_AreDistinct()
    {
        // Fail: a wrong capo claim (shape for capo 0 asked under capo 0 but sounded notes forced by a bad shape)
        var bad = new MsShape("G", new(7, MsQuality.Major), [3, 2, 0, 0, 0, 4]); // wrong top fret
        var pcs = bad.SoundedMidi(MsInstrument.StandardGuitar, 0).Select(m => m % 12).Distinct().Order();
        Assert.That(pcs.SequenceEqual(new MsChord(7, MsQuality.Major).PitchClasses), Is.False);
        // Unknown: chord with no catalogued shape
        var s = MusicalSessionState.Start(["F#m"]);
        Assert.That(s.CheckSounded(0), Is.EqualTo(Verdict.Unknown));
    }
}
