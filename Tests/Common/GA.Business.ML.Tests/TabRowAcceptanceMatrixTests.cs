namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using TestInfrastructure;

/// <summary>
///     Bounded, table-driven differential matrix for the final (low) row of a six-row tab. Outcomes are authored by
///     hand from the notation rules, not computed by the tokenizer:
///     a row is supported iff it carries an opening bar OR a closing bar (the multiline predicate), and an inline
///     (space/tab joined) layout must give exactly the multiline result.
///     Axes: label E/D x opener none/adjacent/spaced x closer present/absent x first token dash/0/12/x x layout.
/// </summary>
[TestFixture]
public class TabRowAcceptanceMatrixTests
{
    private static readonly string[] Top = ["|---------|", "|---------|", "|---------|", "|---------|", "|---------|"];

    // body, expected sounding frets on the low string, in time order
    private static readonly (string Name, string Body, int[] Frets)[] Tokens =
    [
        ("dash", "--0---5--", [0, 5]),
        ("zero", "0---5----", [0, 5]),
        ("fret12", "12--5----", [12, 5]),
        ("muted-x", "x-0---5--", [0, 5]),
    ];

    private static readonly string[] Openers = ["none", "adjacent", "spaced"];

    private static string Low(string label, string opener, bool closer, string body) =>
        label + opener switch { "none" => "", "adjacent" => "|", _ => " |" } + body + (closer ? "|" : "");

    private static string Join(string[] rows, string layout) =>
        string.Join(layout switch { "newline" => "\n", "space" => " ", _ => "\t" }, rows);

    private static IEnumerable<TestCaseData> SupportedCells()
    {
        foreach (var label in new[] { "E", "D" })
        foreach (var opener in Openers)
        foreach (var closer in new[] { true, false })
        {
            if (opener == "none" && !closer) continue; // unsupported spelling, covered separately
            foreach (var (name, body, frets) in Tokens)
            foreach (var layout in new[] { "newline", "space", "tab" })
            {
                yield return new TestCaseData(label, opener, closer, body, frets, layout)
                    .SetName($"{label} opener={opener} closer={closer} token={name} layout={layout}");
            }
        }
    }

    [TestCaseSource(nameof(SupportedCells))]
    public void SupportedCell_KeepsSixRows_Label_AndFrets(string label, string opener, bool closer, string body, int[] frets, string layout)
    {
        var tab = Join([.. Top, Low(label, opener, closer, body)], layout);
        var blocks = new TabTokenizer().Tokenize(tab);

        Assert.That(blocks, Has.Count.EqualTo(1), tab);
        var block = blocks[0];
        Assert.That(block.StringCount, Is.EqualTo(6), "silent row loss/merge");
        Assert.That(block.StringLabels, Is.EqualTo(new string?[] { null, null, null, null, null, label }));
        // all sounding notes belong to the low string (index 0), in time order
        var notes = block.Slices.SelectMany(s => s.Notes).ToList();
        Assert.That(notes.Select(n => n.StringIndex).Distinct(), Is.EqualTo(new[] { 0 }), "string reassigned");
        Assert.That(notes.Select(n => n.Fret), Is.EqualTo(frets));
    }

    [TestCase("newline")]
    [TestCase("space")]
    [TestCase("tab")]
    public void UnsupportedSpelling_NoBarsAtAll_IsNotARow_InAnyLayout(string layout)
    {
        // "E--0---5--" carries no bar line: not a row in multiline either. Safe disposition: nothing is invented.
        var block = new TabTokenizer().Tokenize(Join([.. Top, "E--0---5--"], layout)).Single();
        Assert.That(block.StringCount, Is.EqualTo(5));
        Assert.That(block.StringLabels, Is.All.Null);
    }

    // ---- the held-out reproducer through the real public entry points ----------------------------------

    private static string[] Reproducer(string low) =>
        ["|---------|", "|---------|", "|---------|", "|---------|", "|0---5----|", low];

    [TestCase("E|0---5----", "adjacent opener, no closer")]
    [TestCase("E |0---5----", "spaced opener, no closer")]
    [TestCase("E|0---5----|", "adjacent opener, closer")]
    public async Task Standard_OpenerWithoutCloser_SixRows_ExactGroups_BothEntryPoints(string low, string _)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var layout in new[] { "newline", "space", "tab" })
        {
            var tab = Join(Reproducer(low), layout);
            Assert.That(new TabTokenizer().Tokenize(tab).Single().StringCount, Is.EqualTo(6), layout);

            var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
            Assert.That(result.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray()),
                Is.EqualTo(new[] { new[] { 40, 45 }, new[] { 45, 50 } }), layout);
            Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"));
            Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
        }
    }

    [TestCase("D|0---5----")]
    [TestCase("D |0---5----")]
    public async Task DropD_OpenerWithoutCloser_Abstains_BothEntryPoints_InEveryLayout(string low)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var layout in new[] { "newline", "space", "tab" })
        {
            var tab = Join(Reproducer(low), layout);
            var block = new TabTokenizer().Tokenize(tab).Single();
            Assert.That(block.StringCount, Is.EqualTo(6), layout);
            Assert.That(block.StringLabels![5], Is.EqualTo("D"));
            UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(tab));
            var optimized = await orchestration.OptimizePathAsync(tab);
            UnsupportedTuningAbstentionTests.AssertAbstained(optimized);
            Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
        }
    }

    // ---- negative controls ----------------------------------------------------------------------------

    [Test]
    public void Prose_AfterATab_AndBodyLookingTokenWithNoBars_NeverBecomeRows()
    {
        var tab = string.Join(" ", Top) + " | B|flat | 3-5-7 | E0---5---- thanks";
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.StringCount, Is.EqualTo(5));
    }
}
