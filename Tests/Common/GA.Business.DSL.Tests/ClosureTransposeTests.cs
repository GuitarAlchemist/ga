namespace GA.Business.DSL.Tests;

using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Control;
using Microsoft.FSharp.Core;
using static GA.Business.DSL.Closures.GaClosureRegistry.GaClosureRegistry;

/// <summary>
///     domain.transposeChord has no key to spell in, so it names the new root the way its own
///     key is conventionally written (fewest accidentals: Db, not C#, for a major chord; C#m, not
///     Dbm, for a minor one), and moves a slash bass with the chord, on the letter the interval gives.
/// </summary>
[TestFixture]
public class ClosureTransposeTests
{
    [OneTimeSetUp]
    public void EnsureClosuresRegistered() =>
        GaClosureBootstrap.init();

    private static async Task<string> Transpose(string symbol, int semitones)
    {
        var map = MapModule.OfSeq(new[] { Tuple.Create("symbol", (object)symbol), Tuple.Create("semitones", (object)semitones) });
        var result = await FSharpAsync.StartAsTask(
            Global.Invoke("domain.transposeChord", map),
            FSharpOption<TaskCreationOptions>.None,
            FSharpOption<CancellationToken>.None);
        return result.IsOk ? result.ResultValue?.ToString() ?? "" : $"Error: {result.ErrorValue}";
    }

    [TestCase("C", 1, "Db")]
    [TestCase("A", 1, "Bb")]
    [TestCase("E", 6, "Bb")]
    [TestCase("G7", 1, "Ab7")]
    [TestCase("D", 4, "F#")]
    [TestCase("Bb", 2, "C")]
    [TestCase("F", 1, "F#")]
    public async Task AMajorOrDominantChord_TakesTheConventionalMajorKeyName(string symbol, int semitones, string expected) =>
        Assert.That(await Transpose(symbol, semitones), Is.EqualTo(expected));

    [TestCase("Cm", 1, "C#m")]
    [TestCase("Gm", 1, "G#m")]
    [TestCase("Am", 1, "Bbm")]
    [TestCase("Em", -1, "Ebm")]
    [TestCase("Bdim", 2, "C#dim")]
    public async Task AMinorOrDiminishedChord_TakesTheConventionalMinorKeyName(string symbol, int semitones, string expected) =>
        Assert.That(await Transpose(symbol, semitones), Is.EqualTo(expected));

    [TestCase("C/E", 2, "D/F#")]
    [TestCase("Am/G", 2, "Bm/A")]
    [TestCase("C/G", 1, "Db/Ab")]
    [TestCase("G/B", 5, "C/E")]
    [TestCase("C/e", 2, "D/F#")]
    [TestCase("G/b", 5, "C/E")]
    public async Task ASlashBass_MovesWithTheChord(string symbol, int semitones, string expected) =>
        Assert.That(await Transpose(symbol, semitones), Is.EqualTo(expected));

    [TestCase("Cmaj7", 12)]
    [TestCase("F#m7b5", 0)]
    [TestCase("Bb/D", -12)]
    [TestCase("Gbmaj7", 12)]
    [TestCase("D#m/C#", 24)]
    public async Task AWholeOctave_ReturnsTheSameSymbol(string symbol, int semitones) =>
        Assert.That(await Transpose(symbol, semitones), Is.EqualTo(symbol));
}
