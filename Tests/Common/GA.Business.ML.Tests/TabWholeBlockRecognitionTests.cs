namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     A whole six-string block is recognized before trailing words are classified: an unclosed last row followed by
///     arbitrary prose keeps six rows and the exact simultaneous MIDI groups, in every delimiter. Oracles are literals.
///     Exact ordered MIDI is asserted at TabAnalysisService (the shared seam both orchestration entry points call).
///     The public AnalyzeTabAsync/OptimizePathAsync checks are TEXT only ("2 harmonic events", "Optimized Tab"); they
///     do not prove the optimizer's own MIDI. Each matrix cell carries its expected disposition as fixture data,
///     decided from the notation rules below and never read from the production predicate:
///     an UNCLOSED last row followed on the same line by a bar-opened token ("|0---5---- |--- end") could be a
///     seventh string or prose, so it is refused; every other cell is accepted as six rows.
/// </summary>
[TestFixture]
public class TabWholeBlockRecognitionTests
{
    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];
    private static readonly string[] Four = ["|---------|", "|---------|", "|---------|", "|---------|"];

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    private static string Show(string s) => s.Replace("\n", "\\n").Replace("\t", "\\t");

    private static IEnumerable<TestCaseData> Matrix()
    {
        foreach (var (dn, d) in new[] { ("space", " "), ("tab", "\t"), ("newline", "\n") })
        foreach (var fifth in new[] { "|0---5----|", "A|0---5----|" })
        foreach (var closed in new[] { true, false })
        foreach (var suffix in new[] { "", " slowly", " |--- end", " |120 bpm", " 123456789" })
        {
            if (dn == "newline" && suffix.StartsWith(" |")) continue; // a prose line after a tab, not a same-line suffix
            var last = closed ? "|0---5----|" : "|0---5----";
            var tab = string.Join(d, Four.Append(fifth).Append(last)) + (dn == "newline" ? suffix.TrimStart() is { Length: > 0 } s ? "\n" + s : "" : suffix);
            var expectRefusal = !closed && dn != "newline" && suffix.StartsWith(" |");
            yield return new TestCaseData(tab, expectRefusal)
                .SetName($"{dn}, fifth {(fifth[0] == 'A' ? "A|" : "anon")}, last {(closed ? "closed" : "unclosed")}, suffix '{suffix.Trim()}'");
        }
    }

    [TestCaseSource(nameof(Matrix))]
    public async Task AnalyzeAsync_WholeSixStringBlockMatrixCell_AcceptsExactGroupsOrRefusesAsPredetermined(string tab, bool expectRefusal)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        if (expectRefusal)
        {
            // Documented ambiguity: an unclosed last row followed by a bar-opened token ("|0---5---- |--- end") could be
            // a seventh string or prose. Safe disposition: explicit refusal, no events, no optimized tab.
            Assert.That(new TabTokenizer().Tokenize(tab).Any(b => b.AmbiguousBoundary), Is.True, Show(tab));
            Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.Empty, Show(tab));
            Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("Ambiguous tab layout"), Show(tab));
            Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer,
                Does.Contain("Ambiguous tab layout").And.Not.Contain("Optimized Tab"), Show(tab));
            return;
        }

        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.AmbiguousBoundary, Is.False, Show(tab));
        Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups), Show(tab));
        var analyze = (await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer;
        Assert.That(analyze, Does.Contain("2 harmonic events").And.Not.Contain("Unsupported tuning"), Show(tab));
        Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"), Show(tab));
    }

    [Test]
    public async Task Reproducer_UnclosedLastRowWithProse_JoinedBySpace()
    {
        var tab = string.Join(" ", Four) + " |0---5----| |0---5---- slowly";
        Assert.That(new TabTokenizer().Tokenize(tab).Single().StringCount, Is.EqualTo(6));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups));
    }

    [Test]
    public async Task DropD_UnclosedLastRowWithProse_StillAbstains()
    {
        var tab = string.Join(" ", Four.Append("|0---5----|").Append("D|0---5---- slowly"));
        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        UnsupportedTuningAbstentionTests.AssertAbstained(await o.AnalyzeTabAsync(tab));
        UnsupportedTuningAbstentionTests.AssertAbstained(await o.OptimizePathAsync(tab));
    }

    [Test]
    public async Task TrulyAmbiguousBoundary_StillRefuses()
    {
        var tab = "|0---|5--- |0---|5---| slowly";
        Assert.That(new TabTokenizer().HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That((await UnsupportedTuningAbstentionTests.CreateOrchestration().OptimizePathAsync(tab)).NaturalLanguageAnswer,
            Does.Contain("Ambiguous tab layout"));
    }
}
