namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Invariant: when each row is within the supported tab grammar, joining the rows into one line preserves row
///     identity/order, tuning classification, simultaneous MIDI groups and genuine measure bars. Oracles are
///     hand-authored literals.
/// </summary>
[TestFixture]
public class TabInlineRowGrammarTests
{
    private const string Silent = "---------|";
    private const string Bass = "--0---5--|";

    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    // ---- Astra counterexample 1: Drop D, bar-less labelled rows after the first ---------------------------

    private const string DropDOneLine = "e |--0---5--| B---------| G---------| D---------| A--0---5--| D--0---5--|";

    [Test]
    public void DropD_OneLine_AllSixLabelsReachClassification()
    {
        var blocks = new TabTokenizer().Tokenize(DropDOneLine);

        Assert.That(blocks, Has.Count.EqualTo(1));
        Assert.That(blocks[0].StringLabels, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "D" }));
    }

    [Test]
    public async Task DropD_OneLine_BothPublicPaths_Abstain_LikeMultiline()
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        var multiline = string.Join("\n", "e |--0---5--|", "B---------|", "G---------|", "D---------|", "A--0---5--|", "D--0---5--|");

        foreach (var tab in new[] { DropDOneLine, multiline })
        {
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));

            var optimized = await orchestration.OptimizePathAsync(tab);
            UnsupportedTuningAbstentionTests.AssertAbstained(optimized);
            Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
            Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Alternative Styles"));
        }
    }

    // ---- Astra counterexample 2: Standard, last row bar-less ------------------------------------------------

    private const string StandardOneLine =
        "e |---------| B |---------| G |---------| D |---------| A |--0---5--| E--0---5--|";

    [Test]
    public async Task Standard_OneLine_KeepsLastRow_AndOrderedGroups_OnAllEntryPoints()
    {
        var blocks = new TabTokenizer().Tokenize(StandardOneLine);
        Assert.That(blocks.Single().StringLabels, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "E" }));

        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(StandardOneLine)), Is.EqualTo(StandardGroups));

        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        Assert.That((await orchestration.AnalyzeTabAsync(StandardOneLine)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"));
        Assert.That((await orchestration.OptimizePathAsync(StandardOneLine)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
    }

    [Test]
    public async Task Standard_OneLine_NegativeControl_DroppingLastRow_IsObservablyDifferent()
    {
        // Without the low E row the fixture has 5 rows; the groups must visibly change, proving the 6-row
        // result above is not a silent fallback that ignores the last row.
        var fiveRows = "e |---------| B |---------| G |---------| D |---------| A |--0---5--|";

        var blocks = new TabTokenizer().Tokenize(fiveRows);
        Assert.That(blocks.Single().StringLabels, Has.Count.EqualTo(5));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(fiveRows)), Is.Not.EqualTo(StandardGroups));
    }

    // ---- layout equivalence: bare/mixed opening pipes, whitespace, two-digit frets, interior bars ----------

    private static IEnumerable<TestCaseData> Layouts()
    {
        yield return new TestCaseData(new[] { "e|", "B|", "G|", "D|", "A|", "E|" }, Silent, Bass, StandardGroups)
            .SetName("all label+pipe");
        yield return new TestCaseData(new[] { "e", "B", "G", "D", "A", "E" }, Silent, Bass, StandardGroups)
            .SetName("all bar-less");
        yield return new TestCaseData(new[] { "e |", "B", "G |", "D", "A", "E" }, Silent, Bass, StandardGroups)
            .SetName("mixed bar-less and spaced pipes");
        yield return new TestCaseData(new[] { "e\t|", "B", "G  |", "D", "A |", "E" }, Silent, Bass, StandardGroups)
            .SetName("tab and double-space before the opening bar");
        yield return new TestCaseData(new[] { "e |", "B", "G", "D", "A", "E" }, Silent, "--0--12--|", new[] { new[] { 40, 45 }, new[] { 52, 57 } })
            .SetName("two-digit fret (12): E2+A2 then E3+A3");
    }

    // Non-silent rows are the two lowest strings (A, E); the rest are silent.
    private static (string[] multiline, string inline) Build(string[] prefixes, string silent, string bass)
    {
        var rows = prefixes.Select((p, i) => p + (i >= 4 ? bass : silent)).ToArray();
        return (rows, string.Join(" ", rows));
    }

    [TestCaseSource(nameof(Layouts))]
    public async Task OneLine_EqualsMultiline_GroupsAndLabels(string[] prefixes, string silent, string bass, int[][] expected)
    {
        var (rows, inline) = Build(prefixes, silent, bass);
        var service = TestServices.CreateTabAnalysisService();

        var multilineBlock = new TabTokenizer().Tokenize(string.Join("\n", rows)).Single();
        var inlineBlock = new TabTokenizer().Tokenize(inline).Single();
        Assert.That(inlineBlock.StringLabels, Is.EqualTo(multilineBlock.StringLabels));
        Assert.That(inlineBlock.Slices.Count, Is.EqualTo(multilineBlock.Slices.Count));

        Assert.That(Groups(await service.AnalyzeAsync(string.Join("\n", rows))), Is.EqualTo(expected));
        Assert.That(Groups(await service.AnalyzeAsync(inline)), Is.EqualTo(expected));
    }

    [Test]
    public void OneLine_InteriorBars_SurviveExactlyOnce_AndDoNotShift()
    {
        const string silent = "-------|-------|";
        const string bass = "--0----|--5----|";
        var inline = $"e |{silent} B{silent} G |{silent} D{silent} A{bass} E{bass}";

        var block = new TabTokenizer().Tokenize(inline).Single();

        var signature = block.Slices.Select(s => s.IsBarLine ? "|" : string.Join("+", s.Notes.Select(n => $"{n.StringIndex}:{n.Fret}").OrderBy(x => x)));
        Assert.That(signature, Is.EqualTo(new[] { "0:0+1:0", "|", "0:5+1:5", "|" }));
    }

    // ---- negative controls: prose must not become a row ----------------------------------------------------

    [TestCase("Compare chords | B-flat major | and E-minor | for the bridge")]
    [TestCase("Try | A-minor | then | e-major | maybe")]
    [TestCase("frets | 3-5-7 | then | 0-2-3 | repeat")]
    [TestCase("Use | Bb-7 | or | D-12-bar | blues")]
    public void Prose_DoesNotBecomeAdditionalRows(string prose)
    {
        Assert.That(new TabTokenizer().Tokenize(prose), Is.Empty);
    }

    [Test]
    public void BarlessLabelledRow_InsideOtherwiseNormalTab_RequiresClosingPipe()
    {
        // "B-----" has no closing pipe before the next space, so it is not a row.
        var blocks = new TabTokenizer().Tokenize("e |---0---| B ---0--- G---");

        Assert.That(blocks.SelectMany(b => b.StringLabels), Is.EqualTo(new[] { "e" }));
    }
}
