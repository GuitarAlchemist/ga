namespace GA.Business.ML.Tests.Unit;

using System.Text.Json;
using System.Text.RegularExpressions;
using GA.Business.ML.Agents.Mcp;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Control;
using Microsoft.FSharp.Core;

/// <summary>
/// Metamorphic properties of the deterministic key closures, checked in every key with
/// at most seven accidentals. The chatbot's diatonic-chord and relative-key answers come
/// from these closures, so a property that fails in one key is a wrong answer in that key.
/// </summary>
/// <remarks>
/// Properties: the seven diatonic roots use seven consecutive letters starting at the
/// tonic letter, their pitch classes follow the scale's step pattern, and the triad
/// qualities follow the mode. The relative key sits a fixed number of letters and
/// semitones away, and going there and back returns the original key.
/// </remarks>
[TestFixture]
public class TheoryClosureMetamorphicTests
{
    private const string Letters = "CDEFGAB";
    private static readonly int[] LetterPcs = [0, 2, 4, 5, 7, 9, 11];

    private static readonly int[] MajorSteps = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] MinorSteps = [0, 2, 3, 5, 7, 8, 10];
    private static readonly string[] MajorQualities = ["", "m", "m", "", "", "m", "dim"];
    private static readonly string[] MinorQualities = ["m", "dim", "", "m", "m", "", ""];

    private static readonly string[] MajorTonics =
        ["C", "G", "D", "A", "E", "B", "F#", "C#", "F", "Bb", "Eb", "Ab", "Db", "Gb", "Cb"];

    private static readonly string[] MinorTonics =
        ["A", "E", "B", "F#", "C#", "G#", "D#", "A#", "D", "G", "C", "F", "Bb", "Eb", "Ab"];

    [OneTimeSetUp]
    public void OneTimeSetUp() => GA.Business.DSL.Closures.BuiltinClosures.DomainClosures.register();

    [TestCaseSource(nameof(MajorTonics))]
    public void DiatonicChords_Major_SpellsEveryDegreeOnItsOwnLetter(string tonic) =>
        AssertDiatonic(tonic, "major", MajorSteps, MajorQualities);

    [TestCaseSource(nameof(MinorTonics))]
    public void DiatonicChords_Minor_SpellsEveryDegreeOnItsOwnLetter(string tonic) =>
        AssertDiatonic(tonic, "minor", MinorSteps, MinorQualities);

    [TestCaseSource(nameof(MajorTonics))]
    public void RelativeKey_OfMajor_IsTheSixthDegreeAndRoundTrips(string tonic) =>
        AssertRelative(tonic, "major", "minor", letterSteps: 5, semitones: 9);

    [TestCaseSource(nameof(MinorTonics))]
    public void RelativeKey_OfMinor_IsTheThirdDegreeAndRoundTrips(string tonic) =>
        AssertRelative(tonic, "minor", "major", letterSteps: 2, semitones: 3);

    [TestCaseSource(nameof(MajorTonics))]
    public void QueryChords_Major_ListsTheSameSpellingAsDiatonicChords(string tonic) =>
        AssertQuery(tonic, "major", MajorRomans, Expected(tonic, MajorSteps, MajorQualities));

    [TestCaseSource(nameof(MinorTonics))]
    public void QueryChords_Minor_ListsTheSameSpellingAsDiatonicChords(string tonic) =>
        AssertQuery(tonic, "minor", MinorRomans, Expected(tonic, MinorSteps, MinorQualities));

    [TestCaseSource(nameof(MajorTonics))]
    public void ChordSubstitutions_Major_OffersTheRelativeMinorSpelledInKey(string tonic) =>
        AssertSubstitutionOffers(tonic, "major", Expected(tonic, MajorSteps, MajorQualities), relativeDegree: 5);

    [TestCaseSource(nameof(MinorTonics))]
    public void ChordSubstitutions_Minor_OffersTheRelativeMajorSpelledInKey(string tonic) =>
        AssertSubstitutionOffers(tonic, "minor", Expected(tonic, MinorSteps, MinorQualities), relativeDegree: 2);

    private static readonly string[] MajorRomans = ["I", "ii", "iii", "IV", "V", "vi", "vii°"];
    private static readonly string[] MinorRomans = ["i", "ii°", "III", "iv", "v", "VI", "VII"];

    private static void AssertDiatonic(string tonic, string scale, int[] steps, string[] qualities) =>
        Assert.That(DiatonicChords(tonic, scale), Is.EqualTo(Expected(tonic, steps, qualities)), $"{tonic} {scale}");

    /// <remarks>
    /// Calls the closure directly: the MCP bridge (contract v0.1) requires every declared
    /// argument, including the optional filters, and an empty filter matches nothing.
    /// </remarks>
    private static void AssertQuery(string tonic, string scale, string[] romans, IReadOnlyList<string> chords)
    {
        var args = MapModule.OfSeq<string, object>([Tuple.Create("key", (object)tonic), Tuple.Create("scale", (object)scale)]);
        var result = FSharpAsync.RunSynchronously(
            GA.Business.DSL.Closures.BuiltinClosures.DomainClosures.queryChords.Exec.Invoke(args),
            FSharpOption<int>.None, FSharpOption<CancellationToken>.None);
        Assert.That(result.IsOk, Is.True, result.IsError ? result.ErrorValue.ToString() : null);

        var expected = romans.Zip(chords, (roman, chord) => $"{roman}={chord}");
        Assert.That((string[])result.ResultValue, Is.EqualTo(expected), $"{tonic} {scale}");
    }

    /// <summary>
    /// The relative triad shares two tones with the tonic triad, so it is always a
    /// diatonic substitute for it, and it must be named as the key spells it.
    /// </summary>
    private static void AssertSubstitutionOffers(string tonic, string scale, IReadOnlyList<string> chords, int relativeDegree)
    {
        var result = DslEvalMcpTools.EvalClosure("domain.chordSubstitutions",
            new Dictionary<string, string> { ["symbol"] = chords[0], ["key"] = tonic, ["scale"] = scale });
        Assert.That(result.Error, Is.Null, result.Error?.Message);

        var relative = chords[relativeDegree];
        Assert.That(result.Result, Does.Match($@"(?<![A-G#b]){Regex.Escape(relative)}(?![#bm\w])"),
            $"{tonic} {scale}: expected {relative} among the substitutes");

        // Every shared tone is a tone of the tonic triad, named as the key spells it.
        var triadTones = new[] { 0, 2, 4 }.Select(d => Regex.Match(chords[d], "^[A-G][#b]*").Value).ToHashSet();
        var sharedNames = Regex.Matches(result.Result!, @"([A-G][#b]*)\((?:[mMPAd]\d+|\?)/").Select(m => m.Groups[1].Value).Distinct();
        Assert.That(sharedNames, Is.Not.Empty.And.SubsetOf(triadTones), $"{tonic} {scale}: {result.Result}");
    }

    private static List<string> Expected(string tonic, int[] steps, string[] qualities)
    {
        var (tonicLetter, tonicPc) = ParseNote(tonic);
        var expected = new List<string>();
        for (var degree = 0; degree < 7; degree++)
        {
            var letter = (tonicLetter + degree) % 7;
            var pc = (tonicPc + steps[degree]) % 12;
            expected.Add(Spell(letter, pc) + qualities[degree]);
        }

        return expected;
    }

    private static void AssertRelative(string tonic, string scale, string relativeScale, int letterSteps, int semitones)
    {
        var (tonicLetter, tonicPc) = ParseNote(tonic);
        var expected = $"{Spell((tonicLetter + letterSteps) % 7, (tonicPc + semitones) % 12)} {relativeScale}";

        var relative = RelativeKey(tonic, scale);
        Assert.That(relative, Is.EqualTo(expected), $"relative of {tonic} {scale}");

        var relativeTonic = relative.Split(' ')[0];
        Assert.That(RelativeKey(relativeTonic, relativeScale), Is.EqualTo($"{tonic} {scale}"),
            $"relative of {relative} must return {tonic} {scale}");
    }

    private static string[] DiatonicChords(string root, string scale)
    {
        var result = DslEvalMcpTools.EvalClosure("domain.diatonicChords",
            new Dictionary<string, string> { ["root"] = root, ["scale"] = scale });
        Assert.That(result.Error, Is.Null, result.Error?.Message);
        return JsonSerializer.Deserialize<string[]>(result.ResultJson!)!;
    }

    private static string RelativeKey(string root, string scale)
    {
        var result = DslEvalMcpTools.EvalClosure("domain.relativeKey",
            new Dictionary<string, string> { ["root"] = root, ["scale"] = scale });
        Assert.That(result.Error, Is.Null, result.Error?.Message);
        return result.Result!;
    }

    private static (int Letter, int Pc) ParseNote(string name)
    {
        var letter = Letters.IndexOf(name[0]);
        var alter = name[1..].Sum(c => c == '#' ? 1 : c == 'b' ? -1 : 0);
        return (letter, (LetterPcs[letter] + alter + 12) % 12);
    }

    /// <summary>Spells pitch class <paramref name="pc"/> on the given letter.</summary>
    private static string Spell(int letter, int pc)
    {
        var alter = ((pc - LetterPcs[letter] + 18) % 12) - 6;
        var accidental = alter >= 0 ? new string('#', alter) : new string('b', -alter);
        return Letters[letter] + accidental;
    }
}
