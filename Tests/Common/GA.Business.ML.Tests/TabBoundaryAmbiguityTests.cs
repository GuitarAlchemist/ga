namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Invariant: changing only the separator between rows (newline vs space/tab) must not change row identity,
///     tuning, ordered MIDI groups or interior measure bars. Where a row boundary cannot be established the
///     submission is declined as ambiguous rather than guessed. Oracles are hand-authored literals.
/// </summary>
[TestFixture]
public class TabBoundaryAmbiguityTests
{
    private static readonly int[][] StandardGroups = [[40, 45], [45, 50]];

    private static string[] Rows(string fifth, string last) =>
        ["|----|----|", "|----|----|", "|----|----|", "|----|----|", fifth, last];

    private static IEnumerable<string> Layouts(string[] rows)
    {
        yield return string.Join("\n", rows);
        yield return string.Join(" ", rows);
        yield return string.Join("\t", rows);
    }

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    private static string Show(string s) => s.Replace("\n", "\\n").Replace("\t", "\\t");

    [Test]
    public async Task DropD_FifthRowWithoutClosingBar_AbstainsAsUnsupportedTuning_InEveryLayout()
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var tab in Layouts(Rows("|0---|5---", "D|0---|5---|")))
        {
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
            Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, "D" }), Show(tab));
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.OptimizePathAsync(tab));
        }
    }

    [Test]
    public async Task Standard_FifthRowWithoutClosingBar_KeepsSixRows_ExactGroups_AndOneMeasureBar_InEveryLayout()
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var tab in Layouts(Rows("|0---|5---", "E|0---|5---|")))
        {
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
            Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, "E" }), Show(tab));
            Assert.That(block.Slices.Select(s => s.IsBarLine ? "|" : string.Join("+", s.Notes.OrderBy(n => n.StringIndex).Select(n => $"{n.StringIndex}:{n.Fret}"))),
                Is.EqualTo(new[] { "0:0+1:0", "|", "0:5+1:5" }), Show(tab));
            Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups), Show(tab));
            Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"), Show(tab));
            Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"), Show(tab));
        }
    }

    // ---- bounded table: the closing bar omitted on each of the five predecessor rows --------------------------
    // Every row keeps a valid opening bar. The successor (row k+1) is either explicitly labelled (the label is the
    // evidence that makes the boundary unambiguous, inline) or anonymous (ambiguous inline: two rows, or one row
    // with a space between measures). Newline layout is always unambiguous. Expected outcomes are literals of the
    // notation rules: rows high-to-low e B G D A E; A row sounds 45 then 50, low E row 40 then 45.

    private static readonly string[] StandardLabels = ["e", "B", "G", "D", "A", "E"];

    private static string[] MatrixRows(int omitClosingOn, bool successorLabelled, bool interiorBar)
    {
        var rows = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var open = i == omitClosingOn + 1 && successorLabelled ? StandardLabels[i] + "|" : "|";
            var body = i < 4
                ? interiorBar ? "----|----" : "---------"
                : interiorBar ? "0---|5---" : "0---5----";
            rows[i] = open + body + (i == omitClosingOn ? "" : "|");
        }

        return rows;
    }

    private static string[] ExpectedSlices(bool interiorBar) =>
        interiorBar ? ["0:0+1:0", "|", "0:5+1:5"] : ["0:0+1:0", "0:5+1:5"];

    private static IEnumerable<TestCaseData> MatrixCases()
    {
        for (var k = 0; k <= 4; k++)
        foreach (var labelled in new[] { true, false })
        foreach (var interior in new[] { true, false })
            yield return new TestCaseData(k, labelled, interior)
                .SetName($"omit closing bar on row {k}, successor {(labelled ? "labelled" : "anonymous")}, {(interior ? "with" : "without")} interior bar");
    }

    [TestCaseSource(nameof(MatrixCases))]
    public async Task Matrix_Newline_AlwaysKeepsSixRows_ExactGroups(int k, bool labelled, bool interior)
    {
        var tab = string.Join("\n", MatrixRows(k, labelled, interior));
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(6));
        Assert.That(block.Slices.Select(Describe), Is.EqualTo(ExpectedSlices(interior)));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups));
    }

    [TestCaseSource(nameof(MatrixCases))]
    public async Task Matrix_Inline_LabelledSuccessorIsParity_AnonymousSuccessorDeclinesAsAmbiguous(int k, bool labelled, bool interior)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        var rows = MatrixRows(k, labelled, interior);
        foreach (var tab in new[] { string.Join(" ", rows), string.Join("\t", rows) })
        {
            var analysis = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
            if (labelled)
            {
                var block = new TabTokenizer().Tokenize(tab).Single();
                Assert.That(block.StringCount, Is.EqualTo(6), Show(tab));
                Assert.That(block.Slices.Select(Describe), Is.EqualTo(ExpectedSlices(interior)), Show(tab));
                Assert.That(Groups(analysis), Is.EqualTo(StandardGroups), Show(tab));
                Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"), Show(tab));
            }
            else
            {
                // Declined: no events, preserved input, guidance, and no notes/chords/optimised tab on either path.
                Assert.That(analysis.AmbiguousBoundary, Is.Not.Null, Show(tab));
                Assert.That(analysis.Events, Is.Empty, Show(tab));
                Assert.That(analysis.UnsupportedTuning, Is.Null, Show(tab));
                foreach (var response in new[] { await orchestration.AnalyzeTabAsync(tab), await orchestration.OptimizePathAsync(tab) })
                {
                    Assert.That(response.NaturalLanguageAnswer, Does.Contain("Ambiguous tab layout"), Show(tab));
                    Assert.That(response.NaturalLanguageAnswer, Does.Contain(rows[0]), "submission preserved");
                    Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
                    Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Unsupported tuning"));
                    Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("harmonic events"));
                }
            }
        }
    }

    private static string Describe(TabSlice s) =>
        s.IsBarLine ? "|" : string.Join("+", s.Notes.OrderBy(n => n.StringIndex).Select(n => $"{n.StringIndex}:{n.Fret}"));

    // ---- controls ---------------------------------------------------------------------------------------------

    [Test]
    public async Task Control_FinalBarRestored_InlineEqualsMultiline()
    {
        var rows = Rows("|0---|5---|", "E|0---|5---|");
        foreach (var tab in Layouts(rows))
        {
            Assert.That(new TabTokenizer().HasAmbiguousRowBoundary(tab), Is.False, Show(tab));
            Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups), Show(tab));
        }
    }

    [Test]
    public async Task Control_SurroundingProseAfterTab_DoesNotChangeRowsOrGroups()
    {
        var tab = string.Join(" ", Rows("|0---|5---", "E|0---|5---|")) + " thanks, what chord is this?";
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(6));
        Assert.That(Groups(await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab)), Is.EqualTo(StandardGroups));
    }

    [TestCase("| 3-5-7 | and | B-flat major |")]
    [TestCase("0---5--- 0---5---")]
    [TestCase("see bar |5| then |7| later")]
    [TestCase("0146 and 0137 z-related?")]
    public void Control_ProseAndBarlessTokens_AreNeitherRowsNorAmbiguous(string text)
    {
        Assert.That(new TabTokenizer().HasAmbiguousRowBoundary(text), Is.False);
        Assert.That(new TabTokenizer().Tokenize(text), Is.Empty);
    }

    [Test]
    public async Task Control_ValidSingleRow_StillAnalyses()
    {
        var tab = "e|--0---5--|";
        Assert.That(new TabTokenizer().HasAmbiguousRowBoundary(tab), Is.False);
        Assert.That(new TabTokenizer().Tokenize(tab).Single().StringCount, Is.EqualTo(1));
    }
}
