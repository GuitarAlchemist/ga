namespace GA.Domain.Core.Tests.Theory.Atonal;

using GA.Domain.Core.Theory.Atonal;

/// <summary>
///     <see cref="PitchClassSetId.Transpose" /> against its musical definition, { (pc + s) mod 12 }. The
///     canonicalization tests build their expected values with Transpose itself, so one that moves the wrong
///     way, or loses the sign of the semitones, passes them. Here nothing is computed with Transpose.
/// </summary>
[TestFixture]
public class PitchClassSetIdTransposeTests
{
    private static readonly int[] Semitones =
    [
        .. Enumerable.Range(-25, 51),
        int.MinValue, int.MinValue + 1, -1000000007, 1000000007, int.MaxValue - 1, int.MaxValue
    ];

    [Test]
    public void Transpose_MovesEveryPitchClass_ForAllSetsAndSignedSemitones()
    {
        var mismatches = 0;
        var first = string.Empty;

        foreach (var id in PitchClassSetId.Items)
        {
            foreach (var semitones in Semitones)
            {
                var expected = MoveEachPitchClass(id.Value, semitones);
                var actual = id.Transpose(semitones).Value;
                if (actual != expected && mismatches++ == 0)
                {
                    first = $"id {id.Value}, {semitones} semitones: expected {expected}, got {actual}";
                }
            }
        }

        Assert.That(mismatches, Is.Zero, first);
    }

    [TestCase(2, new[] { 2, 6, 9 }, TestName = "Transpose_CMajorUpTwo_IsDMajor")]
    [TestCase(-1, new[] { 11, 3, 6 }, TestName = "Transpose_CMajorDownOne_IsBMajor")]
    public void Transpose_CMajor(int semitones, int[] expectedPitchClasses)
    {
        var cMajor = PitchClassSetId.FromValue((1 << 0) | (1 << 4) | (1 << 7));

        Assert.That(cMajor.Transpose(semitones).Value, Is.EqualTo(expectedPitchClasses.Sum(pc => 1 << pc)));
    }

    private static int MoveEachPitchClass(int mask, int semitones)
    {
        var moved = 0;
        for (var pc = 0; pc < 12; pc++)
        {
            if ((mask & (1 << pc)) != 0)
            {
                moved |= 1 << (int)((((long)pc + semitones) % 12 + 12) % 12);
            }
        }

        return moved;
    }
}
