namespace GA.Business.Core.Tests.Atonal.Grothendieck;

using GA.Domain.Core.Theory.Atonal;
using GA.Domain.Services.Atonal.Grothendieck;

/// <summary>
///     Issue #776: <see cref="GrothendieckDelta.FromIcVs" /> must return the real signed difference of two
///     interval-class vectors, zero included. Expected values are derived here from raw pitch-class mask bits
///     (circular distance between every pair of set bits), not through any production ICV path.
///     Set identity is asserted separately from the delta: a zero delta means "same interval content",
///     never "same set" or "interchangeable chord".
/// </summary>
[TestFixture]
public class GrothendieckDeltaTests
{
    private static int[] OracleIcv(int mask)
    {
        var counts = new int[6]; // ic1..ic6
        for (var i = 0; i < 12; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            for (var j = i + 1; j < 12; j++)
            {
                if ((mask & (1 << j)) == 0) continue;
                var d = j - i;
                counts[Math.Min(d, 12 - d) - 1]++;
            }
        }

        return counts;
    }

    private static int[] Components(GrothendieckDelta d) => [d.Ic1, d.Ic2, d.Ic3, d.Ic4, d.Ic5, d.Ic6];

    private static int[] OracleDelta(int source, int target) =>
        [.. OracleIcv(target).Zip(OracleIcv(source), (t, s) => t - s)];

    private static PitchClassSet Set(int mask) => PitchClassSet.FromId(PitchClassSetId.FromValue(mask));

    private static int Rotate(int mask, int t) => ((mask << t) | (mask >> (12 - t))) & 0xFFF;

    private static GrothendieckDelta Delta(PitchClassSet a, PitchClassSet b) =>
        GrothendieckDelta.FromIcVs(a.IntervalClassVector, b.IntervalClassVector);

    private static int Mismatches(Func<int, int> partner) =>
        Enumerable.Range(0, 4096).Count(mask =>
            !Components(Delta(Set(mask), Set(partner(mask)))).SequenceEqual(OracleDelta(mask, partner(mask))));

    [Test]
    public void SelfDelta_IsZero_ForAll4096Masks() =>
        Assert.That(Mismatches(m => m), Is.Zero);

    [TestCase(1)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(11)]
    public void TranspositionDelta_IsZero_ForAll4096Masks(int t) =>
        Assert.That(Mismatches(m => Rotate(m, t)), Is.Zero);

    [Test]
    public void ComplementDelta_MatchesOracle_ForAll4096Masks() =>
        Assert.That(Mismatches(m => ~m & 0xFFF), Is.Zero);

    [Test]
    public void NeighbourMaskDelta_MatchesOracle_ForAll4096Masks() =>
        Assert.That(Mismatches(m => (m + 1) & 0xFFF), Is.Zero);

    [Test]
    public void IdenticalChord_C_And_C_HasZeroDelta()
    {
        var c = PitchClassSet.Parse("047");
        var delta = Delta(c, c);

        Assert.That(delta.L1Norm, Is.Zero);
        Assert.That(delta.IsZero, Is.True);
        Assert.That(delta.ToString(), Is.EqualTo("<0, 0, 0, 0, 0, 0>"));
        Assert.That(delta.Explain(), Is.EqualTo("No change"));
    }

    [Test]
    public void DistinctSets_C_And_Am_ShareVector_ZeroDelta_ButStayDistinct()
    {
        var c = PitchClassSet.Parse("047");
        var am = PitchClassSet.Parse("049");

        Assert.That(Delta(c, am).L1Norm, Is.Zero);
        Assert.That(c.PitchClassMask, Is.Not.EqualTo(am.PitchClassMask));
        Assert.That(c.Equals(am), Is.False);
    }

    [Test]
    public void ZRelated_0146_And_0137_ShareVector_ZeroDelta_ButStayDistinct()
    {
        var a = PitchClassSet.Parse("0146");
        var b = PitchClassSet.Parse("0137");

        Assert.That(OracleIcv(a.PitchClassMask), Is.EqualTo(new[] { 1, 1, 1, 1, 1, 1 }));
        Assert.That(OracleIcv(b.PitchClassMask), Is.EqualTo(new[] { 1, 1, 1, 1, 1, 1 }));
        Assert.That(Delta(a, b).L1Norm, Is.Zero);
        Assert.That(a.PrimeForm, Is.Not.EqualTo(b.PrimeForm), "Z-related sets have different prime forms");
        Assert.That(a.Equals(b), Is.False);
    }

    [Test]
    public void Directional_CMajorTriad_To_Cmaj7_IsExactAndAntisymmetric()
    {
        var triad = PitchClassSet.Parse("047");
        var maj7 = PitchClassSet.Parse("047E");

        var forward = Delta(triad, maj7);
        Assert.That(Components(forward), Is.EqualTo(new[] { 1, 0, 0, 1, 1, 0 }));
        Assert.That(Components(forward), Is.EqualTo(OracleDelta(triad.PitchClassMask, maj7.PitchClassMask)));
        Assert.That(Components(Delta(maj7, triad)), Is.EqualTo(new[] { -1, 0, 0, -1, -1, 0 }));
        Assert.That(forward.L1Norm, Is.EqualTo(3));
    }

    [Test]
    public void Composition_DeltaAB_Plus_DeltaBC_Equals_DeltaAC()
    {
        var a = PitchClassSet.Parse("047");
        var b = PitchClassSet.Parse("047E");
        var c = PitchClassSet.Parse("0247E");

        Assert.That(Components(Delta(a, b) + Delta(b, c)), Is.EqualTo(Components(Delta(a, c))));
        Assert.That(Components(Delta(a, b) - Delta(a, b)), Is.EqualTo(Components(GrothendieckDelta.Zero)));
    }

    [Test]
    public void ServiceFindNearby_ZeroDistance_ListsSameVectorSetsAtZeroCost_WithDistinctIdentity()
    {
        var c = PitchClassSet.Parse("047");
        var nearby = new GrothendieckService().FindNearby(c, 0).ToList();

        Assert.That(nearby[0].Set.PitchClassMask, Is.EqualTo(c.PitchClassMask), "source stays first");
        Assert.That(nearby.All(n => n.Cost == 0 && n.Delta.IsZero), Is.True);
        Assert.That(nearby.Select(n => n.Set.PitchClassMask).Distinct().Count(), Is.EqualTo(nearby.Count),
            "each set appears once; identity is preserved by the set, not by the delta");
        Assert.That(nearby.Count, Is.EqualTo(Enumerable.Range(0, 4096).Count(m => OracleIcv(m).SequenceEqual(OracleIcv(c.PitchClassMask)))));
        Assert.That(new GrothendieckService().ComputeHarmonicCost(Delta(c, PitchClassSet.Parse("049"))), Is.Zero);
    }
}
