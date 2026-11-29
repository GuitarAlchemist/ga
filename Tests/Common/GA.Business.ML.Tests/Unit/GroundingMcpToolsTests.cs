namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Mcp;

/// <summary>
/// Pins the deterministic facts the LLM agents are told to fetch instead of recalling. Each case is
/// an error a judged answer made from memory (2026-11-28 run): Dmaj7 spelled as DmMaj7, Cmaj7→Am7
/// common tones, Dsus4 and open-C shapes read with the wrong note on a string.
/// </summary>
[TestFixture]
public class GroundingMcpToolsTests
{
    [Test]
    public void ChordTones_Dm7VersusDmaj7_DifferInTheThirdAndSeventh()
    {
        var result = GroundingMcpTools.ChordTones("Dm7", "Dmaj7");

        Assert.That(result.Error, Is.Null);
        Assert.That(result.Chords.Select(c => string.Join(" ", c.Notes)), Is.EqualTo(new[] { "D F A C", "D F# A C#" }));
        Assert.That(result.CommonTones, Is.EqualTo(new[] { "D", "A" }));
        Assert.That(result.OnlyInFirst, Is.EqualTo(new[] { "F", "C" }));
        Assert.That(result.OnlyInSecond, Is.EqualTo(new[] { "F#", "C#" }));
    }

    [Test]
    public void ChordTones_Cmaj7ToAm7_KeepsThreeCommonTones()
    {
        var result = GroundingMcpTools.ChordTones("Cmaj7", "Am7");

        Assert.That(result.CommonTones, Is.EqualTo(new[] { "C", "E", "G" }));
        Assert.That(result.OnlyInFirst, Is.EqualTo(new[] { "B" }));
        Assert.That(result.OnlyInSecond, Is.EqualTo(new[] { "A" }));
    }

    [Test]
    public void ChordTones_TritoneSubstitute_SharesTheTritoneAcrossSpellings()
    {
        // G7 = G B D F, Db7 = Db F Ab Cb: B and Cb are the same pitch.
        var result = GroundingMcpTools.ChordTones("G7", "Db7");

        Assert.That(result.CommonTones, Is.EqualTo(new[] { "B = Cb", "F" }));
        Assert.That(result.OnlyInSecond, Is.EqualTo(new[] { "Db", "Ab" }));
    }

    [TestCase("Dsus4", "D G A")]
    [TestCase("Csus2", "C D G")]
    [TestCase("G7", "G B D F")]
    [TestCase("Bm7b5", "B D F A")]
    [TestCase("C6", "C E G A")]
    [TestCase("Ebmaj9", "Eb G Bb D F")]
    [TestCase("F♯m", "F# A C#")]
    [TestCase("Bb", "Bb D F")]
    [TestCase("F#", "F# A# C#")]
    public void ChordTones_SingleChord_SpellsItsNotes(string symbol, string expected)
    {
        var result = GroundingMcpTools.ChordTones(symbol);

        Assert.That(result.Error, Is.Null, symbol);
        Assert.That(string.Join(" ", result.Chords.Single().Notes), Is.EqualTo(expected));
        Assert.That(result.CommonTones, Is.Empty);
    }

    // Suffixes with no named formula: spelled from the domain's compositional chord parser. On
    // 2026-11-28 an agent asked for "B13b9" got an error and told the user the lookup had failed.
    [TestCase("C13b9", "C E G Bb Db F A", "flat ninth")]
    [TestCase("B13b9", "B D# F# A C E G#", "thirteenth")]
    [TestCase("C7#9", "C E G Bb D#", "augmented ninth")]
    [TestCase("C7#11", "C E G Bb F#", "sharp eleventh")]
    [TestCase("C7b13", "C E G Bb Ab", "flat thirteenth")]
    [TestCase("Cmaj7#5", "C E G# B", "augmented fifth")]
    [TestCase("C7sus4", "C F G Bb", "perfect fourth")]
    [TestCase("C9sus4", "C F G Bb D", "ninth")]
    [TestCase("Cadd11", "C E G F", "eleventh")]
    [TestCase("Cm11b5", "C Eb Gb Bb D F", "diminished fifth")]
    public void ChordTones_CompositionalSuffix_SpellsEveryTone(string symbol, string expected, string anInterval)
    {
        var result = GroundingMcpTools.ChordTones(symbol);

        Assert.That(result.Error, Is.Null, symbol);
        Assert.That(string.Join(" ", result.Chords.Single().Notes), Is.EqualTo(expected));
        Assert.That(result.Chords.Single().Intervals, Does.Contain(anInterval));
    }

    [Test]
    public void ChordTones_ImpossibleExtension_IsRefused()
    {
        var result = GroundingMcpTools.ChordTones("C13b19");

        Assert.That(result.Error, Is.Not.Null);
    }

    [TestCase("Cxyz")]
    [TestCase("C/E")]
    [TestCase("Q7")]
    [TestCase("")]
    public void ChordTones_UnreadableChord_ReturnsAnErrorInsteadOfAMajorTriad(string symbol)
    {
        var result = GroundingMcpTools.ChordTones(symbol);

        Assert.That(result.Error, Is.Not.Null, symbol);
        Assert.That(result.Chords, Is.Empty);
    }

    [Test]
    public void ShapeNotes_OpenDsus4_HasNoC()
    {
        var result = GroundingMcpTools.ShapeNotes("x-x-0-2-3-3");

        Assert.That(result.Error, Is.Null);
        Assert.That(result.Strings.Select(s => s.Note), Is.EqualTo(new string?[] { null, null, "D", "A", "D", "G" }));
        Assert.That(result.Strings.Select(s => s.StringNumber), Is.EqualTo(new[] { 6, 5, 4, 3, 2, 1 }));
        Assert.That(result.Strings[5].OpenString, Is.EqualTo("high E"));
        Assert.That(result.Notes, Is.EqualTo(new[] { "D", "A", "G" }));
    }

    [Test]
    public void ShapeNotes_OpenC_PutsTheEOnTheFourthString()
    {
        var result = GroundingMcpTools.ShapeNotes("x32010");

        Assert.That(result.Strings.Select(s => s.Note), Is.EqualTo(new string?[] { null, "C", "E", "G", "C", "E" }));
        Assert.That(result.Strings[2], Is.EqualTo(new ShapeString(4, "D", 2, "E")));
    }

    [Test]
    public void ShapeNotes_Accidental_NamesBothSpellings()
    {
        var result = GroundingMcpTools.ShapeNotes("x-x-1-x-x-x");

        Assert.That(result.Strings[2].Note, Is.EqualTo("D#/Eb"));
    }

    [TestCase("hello")]
    [TestCase("")]
    public void ShapeNotes_NoDiagram_ReturnsAnError(string diagram)
    {
        var result = GroundingMcpTools.ShapeNotes(diagram);

        Assert.That(result.Error, Is.Not.Null);
        Assert.That(result.Strings, Is.Empty);
    }
}
