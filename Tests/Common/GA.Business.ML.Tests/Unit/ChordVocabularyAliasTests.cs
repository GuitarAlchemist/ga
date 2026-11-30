namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Mcp;

/// <summary>
///     Every quality alias <see cref="ChordVocabulary.NormalizeQuality"/> accepts, and the spelling of
///     every formula <see cref="ChordVocabulary.GetFormula"/> holds.
/// </summary>
/// <remarks>
///     Mutation testing (Stryker.NET, 2026-11-29) found that no test read the aliases "no3", "maj6", "alt" or
///     "altered": removing one from the table left every test green.
/// </remarks>
[TestFixture]
public class ChordVocabularyAliasTests
{
    [TestCase("", "major")]
    [TestCase("maj", "major")]
    [TestCase("major", "major")]
    [TestCase("M", "major")]
    [TestCase("min", "minor")]
    [TestCase("minor", "minor")]
    [TestCase("-", "minor")]
    [TestCase("diminished", "diminished")]
    [TestCase("°", "diminished")]
    [TestCase("augmented", "augmented")]
    [TestCase("+", "augmented")]
    [TestCase("5", "power")]
    [TestCase("no3", "power")]
    [TestCase("power", "power")]
    [TestCase("sus", "sus4")]
    [TestCase("6", "major 6")]
    [TestCase("maj6", "major 6")]
    [TestCase("major 6", "major 6")]
    [TestCase("min6", "minor 6")]
    [TestCase("minor 6", "minor 6")]
    [TestCase("dominant", "dominant 7")]
    [TestCase("dom7", "dominant 7")]
    [TestCase("DOM7", "dominant 7")]
    [TestCase("major 7", "major 7")]
    [TestCase("ma7", "major 7")]
    [TestCase("Δ", "major 7")]
    [TestCase("min7", "minor 7")]
    [TestCase("-7", "minor 7")]
    [TestCase("diminished 7", "diminished 7")]
    [TestCase("diminished7", "diminished 7")]
    [TestCase("DIM7", "diminished 7")]
    [TestCase("°7", "diminished 7")]
    [TestCase("min7b5", "half-diminished")]
    [TestCase("ø", "half-diminished")]
    [TestCase("ø7", "half-diminished")]
    [TestCase("half diminished", "half-diminished")]
    [TestCase("minor 7 flat 5", "half-diminished")]
    [TestCase("dominant 7 flat 5", "dominant 7 flat 5")]
    [TestCase("7+5", "dominant 7 sharp 5")]
    [TestCase("dominant 7 sharp 9", "dominant 7 sharp 9")]
    [TestCase("7alt", "altered dominant")]
    [TestCase("alt", "altered dominant")]
    [TestCase("altered", "altered dominant")]
    [TestCase("altered dominant", "altered dominant")]
    [TestCase("dominant 9", "dominant 9")]
    [TestCase("min9", "minor 9")]
    [TestCase("major 11", "major 11")]
    [TestCase("min11", "minor 11")]
    [TestCase("dominant 13", "dominant 13")]
    [TestCase("min13", "minor 13")]
    [TestCase(" maj7 ", "major 7")]
    public void NormalizeQuality_Alias_ReadsAsItsCanonicalQuality(string alias, string canonical) =>
        Assert.That(ChordVocabulary.NormalizeQuality(alias), Is.EqualTo(canonical));

    [TestCase("Cno3", new[] { 0, 7 })]
    [TestCase("Cmaj6", new[] { 0, 4, 7, 9 })]
    [TestCase("Calt", new[] { 0, 4, 6, 8, 10, 1, 3 })]
    [TestCase("Caltered", new[] { 0, 4, 6, 8, 10, 1, 3 })]
    public void TryGetPitchClasses_AliasSymbol_ReadsTheChord(string symbol, int[] expected)
    {
        Assert.That(ChordVocabulary.TryGetPitchClassesStrict(symbol, out var pcs), Is.True, symbol);
        Assert.That(pcs, Is.EquivalentTo(expected), symbol);
    }

    // Each formula's interval name must match the letter it is spelled with: a "fifth" is a G over C.
    [TestCase("major", "C E G")]
    [TestCase("power", "C G")]
    [TestCase("sus2", "C D G")]
    [TestCase("add9", "C E G D")]
    [TestCase("diminished 7", "C Eb Gb Bbb")]
    [TestCase("dominant 7 flat 5", "C E Gb Bb")]
    [TestCase("dominant 7 sharp 5", "C E G# Bb")]
    [TestCase("dominant 7 flat 9", "C E G Bb Db")]
    [TestCase("dominant 7 sharp 9", "C E G Bb D#")]
    [TestCase("altered dominant", "C E Gb G# Bb Db D#")]
    [TestCase("dominant 13", "C E G Bb D F A")]
    public void GetFormula_SpelledOverC_UsesTheLetterItsIntervalNames(string quality, string expected)
    {
        var formula = ChordVocabulary.GetFormula(quality);

        var notes = formula.Intervals.Zip(formula.LetterSteps, (i, steps) => ChordSpelling.Spell("C", i, steps));

        Assert.That(string.Join(" ", notes), Is.EqualTo(expected), quality);
    }

    [Test]
    public void GetFormula_EveryQuality_NamesEachIntervalByItsLetterStep()
    {
        // A step-N interval is named after degree N+1: step 4 is a fifth, step 8 a ninth.
        string[] degreeWords = ["root", "second", "third", "fourth", "fifth", "sixth", "seventh", "octave", "ninth", "tenth", "eleventh", "twelfth", "thirteenth"];

        foreach (var quality in ChordVocabulary.ParserSuffixes.Keys)
        {
            var formula = ChordVocabulary.GetFormula(quality);
            for (var i = 0; i < formula.Intervals.Count; i++)
            {
                Assert.That(formula.IntervalNames[i], Does.EndWith(degreeWords[formula.LetterSteps[i]]),
                    $"{quality}: interval {i} is named '{formula.IntervalNames[i]}' but spelled at letter step {formula.LetterSteps[i]}");
            }
        }
    }
}
