namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Row identity is decided on evidence, not on length. (1) An explicit string label is never erased because its
///     row is shorter than its neighbour. (2) After six valid rows, a row-like trailing token never shifts or creates
///     notes: the boundary is refused explicitly. Oracles are hand-authored literals; events are asserted at
///     TabAnalysisService (the shared handoff used by AnalyzeTabAsync and OptimizePathAsync) and on both public paths.
/// </summary>
[TestFixture]
public class TabRowIdentityEvidenceTests
{
    private static readonly string[] Four = ["|---------|", "|---------|", "|---------|", "|---------|"];
    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    private static string Show(string s) => s.Replace("\n", "\\n").Replace("\t", "\\t");

    private static IEnumerable<TestCaseData> ShortLabelledCases()
    {
        foreach (var (dn, d) in new[] { ("space", " "), ("tab", "\t"), ("newline", "\n") })
        foreach (var suffix in new[] { "", " slowly" })
        foreach (var label in new[] { "D", "E" })
        {
            if (dn == "newline" && suffix.Length > 0) continue;
            var tab = string.Join(d, Four.Append("|0---5----|").Append(label + "|0---5---")) + suffix;
            yield return new TestCaseData(tab, label).SetName($"{dn}, {label}|0---5--- (one cell short), suffix '{suffix.Trim()}'");
        }
    }

    [TestCaseSource(nameof(ShortLabelledCases))]
    public async Task ExplicitLabel_IsNeverErasedByRowLength(string tab, string label)
    {
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
        Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, label }), Show(tab));

        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        if (label == "D")
        {
            Assert.That(result.Events, Is.Empty, Show(tab));
            Assert.That(result.UnsupportedTuning, Is.Not.Null, Show(tab));
            UnsupportedTuningAbstentionTests.AssertAbstained(await o.AnalyzeTabAsync(tab));
            UnsupportedTuningAbstentionTests.AssertAbstained(await o.OptimizePathAsync(tab));
        }
        else
        {
            Assert.That(Groups(result), Is.EqualTo(StandardGroups), Show(tab));
            Assert.That((await o.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"), Show(tab));
            Assert.That((await o.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"), Show(tab));
        }
    }

    [TestCase(" |--------- end")]
    [TestCase("\t|--------- end")]
    public async Task RowLikeTrailingToken_AfterSixRows_NeverShiftsOrCreatesNotes(string suffix)
    {
        var tab = string.Join(" ", Four.Append("|0---5----|").Append("|0---5----|")) + suffix;
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);

        Assert.That(Groups(result), Is.Empty, Show(tab)); // refusal before conversion: no events at all
        Assert.That(result.AmbiguousBoundary, Is.Not.Null, Show(tab));
        Assert.That(result.UnsupportedTuning, Is.Null, Show(tab));

        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        Assert.That((await o.AnalyzeTabAsync(tab)).NaturalLanguageAnswer,
            Does.Contain("Ambiguous tab layout").And.Not.Contain("harmonic events"), Show(tab));
        Assert.That((await o.OptimizePathAsync(tab)).NaturalLanguageAnswer,
            Does.Contain("Ambiguous tab layout").And.Not.Contain("Optimized Tab"), Show(tab));
    }
}
