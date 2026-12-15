namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Invariant: equivalent supported rows are recognized and grouped identically whether joined by a newline,
///     one space, or a tab. Layout alone must not change string identity, timing or tuning. Oracles are literals.
/// </summary>
[TestFixture]
public class TabRowRecognitionParityTests
{
    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];

    // Six rows high-to-low: four silent rows, then A (|0---5----|) and the low string (X0---5----|).
    private static string[] Rows(string lowRow) =>
        ["|---------|", "|---------|", "|---------|", "|---------|", "|0---5----|", lowRow];

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    private static IEnumerable<string> Layouts(string[] rows)
    {
        yield return string.Join("\n", rows);
        yield return string.Join(" ", rows);
        yield return string.Join("\t", rows);
    }

    [Test]
    public async Task DropD_LowRowWithoutOpeningPipe_AbstainsIdentically_InEveryLayout()
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();

        foreach (var tab in Layouts(Rows("D0---5----|")))
        {
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6), $"rows lost in layout: {tab.Replace("\n", "\\n").Replace("\t", "\\t")}");
            Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, "D" }));

            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));
            var optimized = await orchestration.OptimizePathAsync(tab);
            UnsupportedTuningAbstentionTests.AssertAbstained(optimized);
            Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
            Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Alternative Styles"));
        }
    }

    // ---- positive controls: Standard (E) and Drop D with an opening pipe -------------------------------

    [TestCase("D|0---5----|")]
    [TestCase("D |0---5----|")]
    public async Task DropD_WithOpeningPipe_AbstainsInEveryLayout(string low)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var tab in Layouts(Rows(low)))
        {
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.OptimizePathAsync(tab));
        }
    }

    [TestCase("E0---5----|", TestName = "E without opening pipe")]
    [TestCase("E|0---5----|", TestName = "E with opening pipe")]
    [TestCase("E |0---5----|", TestName = "E, space, opening pipe")]
    public async Task Standard_LowE_AllRowsSurvive_ExactGroups_BothEntryPoints_InEveryLayout(string low)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var tab in Layouts(Rows(low)))
        {
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6));
            Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, "E" }));

            // A row (|0---5----|) is string index 1 -> A2=45 at fret 0, 50 at fret 5; low row E2=40 then 45.
            Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups));
            Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"));
            Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
        }
    }

    // ---- finite matrix: first body token x label x bar x layout ------------------------------------------
    // Rows (high-to-low) are five silent labelled rows plus a sounding low-E row. Expected: 6 rows, label E on the
    // last, and the sounding fret group exactly as authored.

    private static IEnumerable<TestCaseData> FirstTokenMatrix()
    {
        // (low row, expected frets of the single sounding column group on string 0)
        yield return new TestCaseData("E--0---5-|", new[] { 0, 5 }).SetName("first token dash, no opening bar");
        yield return new TestCaseData("E0---5---|", new[] { 0, 5 }).SetName("first token 0, no opening bar");
        yield return new TestCaseData("E12--5---|", new[] { 12, 5 }).SetName("first token multi-digit fret, no opening bar");
        yield return new TestCaseData("E|12--5---|", new[] { 12, 5 }).SetName("multi-digit fret, opening bar");
    }

    [TestCaseSource(nameof(FirstTokenMatrix))]
    public void FirstTokenMatrix_InlineEqualsMultiline_RowCountLabelsAndFrets(string low, int[] frets)
    {
        string[] rows = ["e|---------|", "B---------|", "G|---------|", "D---------|", "A|---------|", low];

        var multi = new TabTokenizer().Tokenize(string.Join("\n", rows)).Single();
        foreach (var tab in new[] { string.Join(" ", rows), string.Join("\t", rows) })
        {
            var inline = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(inline.StringCount, Is.EqualTo(6), tab);
            Assert.That(inline.StringLabels, Is.EqualTo(multi.StringLabels));
            Assert.That(inline.Slices.Select(Describe), Is.EqualTo(multi.Slices.Select(Describe)));
        }

        Assert.That(multi.StringCount, Is.EqualTo(6));
        Assert.That(multi.StringLabels, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "E" }));
        Assert.That(multi.Slices.Where(sl => !sl.IsBarLine).Select(sl => sl.Notes.Single().Fret), Is.EqualTo(frets));
    }

    private static string Describe(GA.Business.ML.Tabs.Models.TabSlice s) =>
        s.IsBarLine ? "|" : string.Join("+", s.Notes.Select(n => $"{n.StringIndex}:{n.Fret}").OrderBy(x => x));

    [Test]
    public void InteriorBars_SurviveExactlyOnce_WithBarlessLabelledRows()
    {
        string[] rows = ["e|-----|-----|", "B-----|-----|", "G-----|-----|", "D-----|-----|", "A-----|-----|", "E0----|5----|"];
        var multi = new TabTokenizer().Tokenize(string.Join("\n", rows)).Single();
        var inline = new TabTokenizer().Tokenize(string.Join(" ", rows)).Single();

        Assert.That(multi.Slices.Select(Describe), Is.EqualTo(new[] { "0:0", "|", "0:5", "|" }));
        Assert.That(inline.Slices.Select(Describe), Is.EqualTo(multi.Slices.Select(Describe)));
    }

    // ---- prose and incomplete rows ---------------------------------------------------------------------------

    [Test]
    public void ProseAttachedToValidTab_DoesNotBecomeRows_AndDoesNotShiftTheTab()
    {
        const string tab = "e|---0---| B|---0---| G|---0---| D|---0---| A|---0---| E|---0---|";
        var block = new TabTokenizer().Tokenize($"Try this riff in B-flat major: {tab} | 3-5-7 | thanks").Single();

        Assert.That(block.StringLabels, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "E" }));
        Assert.That(block.Slices.Select(Describe), Is.EqualTo(new[] { "0:0+1:0+2:0+3:0+4:0+5:0", "|" }));
    }

    [Test]
    public void BodyLookingStringWithoutClosingPipe_IsNotARow()
    {
        var blocks = new TabTokenizer().Tokenize("e|---0---| B|---0---| E0---5---- A0---5----");

        Assert.That(blocks.SelectMany(b => b.StringLabels), Is.EqualTo(new[] { "e", "B" }));
    }

    [Test]
    public void Documented_AnonymousBarlessRow_Inline_IsNotSplit_ButMultilineAccepts()
    {
        // Ambiguous inline: "0---5----|" after a bar cannot be told apart from prose-like fragments, so it is not
        // split off (safe disposition: it is never invented as a new string). Multiline still accepts it.
        var inline = new TabTokenizer().Tokenize("|---------| 0---5----|").Single();
        Assert.That(inline.StringCount, Is.EqualTo(1));

        var multi = new TabTokenizer().Tokenize("|---------|\n0---5----|").Single();
        Assert.That(multi.StringCount, Is.EqualTo(2));
    }

    [Test]
    public void Documented_LabelSpaceBody_IsNotARow_InAnyLayout()
    {
        // The unanchored line regex still finds an anonymous row "0---5----|"; the label is NOT attached to it.
        Assert.That(new TabTokenizer().Tokenize("E 0---5----|").Single().StringLabels, Is.EqualTo(new string?[] { null }));
        Assert.That(new TabTokenizer().Tokenize("|---------| E 0---5----|").Single().StringCount, Is.EqualTo(1));
        // (prose containing bars BEFORE a tab on the same line is a pre-existing limitation, unchanged here)
    }
}
