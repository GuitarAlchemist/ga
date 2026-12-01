namespace GA.Business.Core.Tests.Fretboard.Voicings.Generation;

using GA.Domain.Core.Instruments.Positions;
using GA.Domain.Core.Instruments.Primitives;
using GA.Domain.Core.Primitives.Notes;
using GA.Domain.Services.Fretboard.Voicings.Generation;

[TestFixture]
public class VoicingShapeSignatureTests
{
    // Diagrams are high string first, as the generator writes them.
    private static readonly int[] OpenStrings = [64, 59, 55, 50, 45, 40];

    [Test]
    public void ShapeSignature_TellsAMutedStringFromTheLowestFret()
    {
        // GetRelativeFrets gives both RelativeFret 0 on the string at fret 3 and on the muted ones,
        // so the export dedup kept 3-5-4-5-3-3 (Cmaj7/G) and dropped the drop-2 Cmaj7.
        var drop2 = VoicingDecomposer.GetShapeSignature(Positions("x-5-4-5-3-x"));
        var sixStrings = VoicingDecomposer.GetShapeSignature(Positions("3-5-4-5-3-3"));

        Assert.Multiple(() =>
        {
            Assert.That(drop2, Is.EqualTo("x-2-1-2-0-x"));
            Assert.That(sixStrings, Is.EqualTo("0-2-1-2-0-0"));
        });
    }

    [Test]
    public void ShapeSignature_TellsAnOpenStringFromTheLowestFret()
    {
        Assert.That(VoicingDecomposer.GetShapeSignature(Positions("0-1-0-2-3-x")), Is.EqualTo("o-0-o-1-2-x"));
    }

    [Test]
    public void ShapeSignature_IsTheSameForAShapeMovedUpTheNeck()
    {
        Assert.That(
            VoicingDecomposer.GetShapeSignature(Positions("x-17-16-17-15-x")),
            Is.EqualTo(VoicingDecomposer.GetShapeSignature(Positions("x-5-4-5-3-x"))));
    }

    private static Position[] Positions(string diagram) =>
        [.. diagram.Split('-').Select((part, i) => part == "x"
            ? (Position)new Position.Muted(new Str(i + 1))
            : new Position.Played(
                new PositionLocation(new Str(i + 1), new Fret(int.Parse(part))),
                new MidiNote(OpenStrings[i] + int.Parse(part))))];
}
