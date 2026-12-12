namespace GA.Domain.Core.Tests.Theory.Atonal;

using System.Linq;
using GA.Domain.Core.Theory.Atonal;
using NUnit.Framework;

/// <summary>
///     Independent oracle for the interval-class vector. For every one of the 4,096 pitch-class masks the
///     expected counts are derived here, from the raw mask bits, as: for each unordered pair of set bits
///     (i &lt; j), the interval class is the circular distance min(j - i, 12 - (j - i)); count pairs per class 1..6.
///     Nothing in this file calls <c>ComputeIntervalClassVector</c>, <c>IntervalClassVectorId</c> encoding or any
///     other production path that <see cref="IntervalClassVectorCacheTests" /> compares against itself.
/// </summary>
[TestFixture]
public class IntervalClassVectorOracleTests
{
    private static int[] OracleCounts(int mask, bool linearDistanceBug = false)
    {
        var counts = new int[7]; // index 1..6
        for (var i = 0; i < 12; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            for (var j = i + 1; j < 12; j++)
            {
                if ((mask & (1 << j)) == 0) continue;
                var d = j - i;
                var ic = linearDistanceBug ? Math.Min(d, 6) : Math.Min(d, 12 - d);
                counts[ic]++;
            }
        }

        return counts;
    }

    private static int[] Actual(IntervalClassVector icv) =>
        [0, .. Enumerable.Range(1, 6).Select(k => icv[IntervalClass.FromValue(k)])];

    private static PitchClassSet Set(int mask) => PitchClassSet.FromId(PitchClassSetId.FromValue(mask));

    private static int CountMismatches(Func<int, IntervalClassVector> actual, bool bugOracle = false) =>
        Enumerable.Range(0, 4096).Count(mask => !OracleCounts(mask, bugOracle).SequenceEqual(Actual(actual(mask))));

    [Test]
    public void PitchClassSetIntervalClassVector_MatchesOracle_ForAll4096Masks() =>
        Assert.That(CountMismatches(mask => Set(mask).IntervalClassVector), Is.Zero);

    [Test]
    public void GeneralPath_MatchesOracle_ForAll4096Masks() =>
        Assert.That(CountMismatches(mask => Set(mask).ToList().ToIntervalClassVector()), Is.Zero);

    [Test]
    public void Oracle_SelfCheck_MajorScaleIs_2_5_4_3_6_1() =>
        Assert.That(OracleCounts(0b1010_1011_0101).Skip(1), Is.EqualTo(new[] { 2, 5, 4, 3, 6, 1 }));

    [Test]
    public void NegativeControl_LinearDistanceOracle_IsDetected() =>
        Assert.That(CountMismatches(mask => Set(mask).IntervalClassVector, bugOracle: true), Is.GreaterThan(0));

    [Test]
    public void NullItems_Throw() =>
        Assert.That(
            Assert.Throws<ArgumentNullException>(() => ((IEnumerable<PitchClass>)null!).ToIntervalClassVector())!.ParamName,
            Is.EqualTo("items"));
}
