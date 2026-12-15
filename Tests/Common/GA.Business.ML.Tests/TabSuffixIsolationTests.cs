namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Trailing prose after a one-line tab must not be admitted as an extra row ("|--- end", "|120 bpm") nor change
///     the recognized rows, groups or measure bars. Oracles are hand-authored literals.
/// </summary>
[TestFixture]
public class TabSuffixIsolationTests
{
    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];
    private static readonly string[] SixAnonymous =
        ["|---------|", "|---------|", "|---------|", "|---------|", "|0---5----|", "|0---5----|"];

    // 0---5----| : digits at column 0 and 4 on the two low strings, closing bar after them.
    private static readonly string[] ExpectedSlices = ["0:0+1:0", "0:5+1:5", "|"];

    private static IEnumerable<TestCaseData> Suffixes()
    {
        foreach (var (name, s) in new[]
                 {
                     ("none", ""), ("end", " |--- end"), ("bpm", " |120 bpm"), ("prose", " thanks!"),
                     ("trailing spaces", "   "), ("tab separator", "\t|--- end")
                 })
            yield return new TestCaseData(s).SetName($"suffix {name}");
    }

    private static string Describe(TabSlice s) =>
        s.IsBarLine ? "|" : string.Join("+", s.Notes.OrderBy(n => n.StringIndex).Select(n => $"{n.StringIndex}:{n.Fret}"));

    private static string Show(string s) => s.Replace("\n", "\\n").Replace("\t", "\\t");

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    [TestCaseSource(nameof(Suffixes))]
    public async Task SixAnonymousRows_WithSuffix_KeepSixRows_ExactGroups_NoPhantomMeasure(string suffix)
    {
        var tab = string.Join(" ", SixAnonymous) + suffix;
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
        Assert.That(block.Slices.Select(Describe), Is.EqualTo(ExpectedSlices), Show(tab));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups), Show(tab));

        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        var analyze = (await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer;
        Assert.That(analyze, Does.Contain("2 harmonic events").And.Not.Contain("Unsupported tuning"), Show(tab));
        Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"), Show(tab));
    }

    [TestCaseSource(nameof(Suffixes))]
    public async Task LabelledStandardAndDropD_WithSuffix_KeepSixRows(string suffix)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var (label, supported) in new[] { ("E", true), ("D", false) })
        {
            var rows = SixAnonymous.Take(5).Append(label + "|0---5----|");
            var tab = string.Join(" ", rows) + suffix;
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
            Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, label }), Show(tab));
            if (supported)
            {
                Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups), Show(tab));
                Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"), Show(tab));
            }
            else
            {
                UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));
                UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.OptimizePathAsync(tab));
            }
        }
    }

    [Test]
    public async Task GenuineTabAfterProse_WithSuffix_KeepsSixRows()
    {
        var tab = "Try this riff: " + string.Join(" ", SixAnonymous) + " |120 bpm";
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(6));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups));
    }

    [Test]
    public void LegitimateAnonymousRowWithoutClosingBar_StillSplits_WhenFollowedByARowOrLineEnd()
    {
        // last row has no closing bar and ends the input: still a row
        var atEnd = string.Join(" ", SixAnonymous.Take(5)) + " |0---5----";
        Assert.That(new TabTokenizer().Tokenize(atEnd).Single().StringCount, Is.EqualTo(6));
        // middle row has no closing bar and is followed by a labelled row
        var rows = new[] { "|---------|", "|---------|", "|---------|", "|---------|", "|0---5----", "E|0---5----|" };
        Assert.That(new TabTokenizer().Tokenize(string.Join(" ", rows)).Single().StringCount, Is.EqualTo(6));
    }

    [Test]
    public async Task GenuinelyAmbiguousAnonymousCase_StillDeclines_EvenWithSuffix()
    {
        var tab = "|0---|5--- |0---|5---| thanks";
        Assert.That(new TabTokenizer().HasAmbiguousRowBoundary(tab), Is.True);
        var response = await UnsupportedTuningAbstentionTests.CreateOrchestration().AnalyzeTabAsync(tab);
        Assert.That(response.NaturalLanguageAnswer, Does.Contain("Ambiguous tab layout"));
    }

    [Test]
    public async Task SparseSingleRow_Characterization()
    {
        // Report only: what a lone high-E row yields. Not a support claim.
        var tab = "e|--0---5--|";
        var block = new TabTokenizer().Tokenize(tab).Single();
        var groups = Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab));
        TestContext.Out.WriteLine($"rows={block.StringCount} groups={string.Join(",", groups.Select(g => "[" + string.Join(",", g) + "]"))}");
        Assert.That(block.StringCount, Is.EqualTo(1));
    }
}
