namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using TestInfrastructure;

/// <summary>
///     Invariant: for a Standard six-string tab, changing only the allowed string-row NOTATION (whitespace around a
///     label, optional leading pipe, multiline vs inline layout) must not change the ordered simultaneous MIDI groups
///     or the bar events. Oracles are hand-authored literals, not computed with the parser under test.
///     Fixture, high to low: e/B/G/D silent, A and low E play open then fret 5 -> exactly [40,45] then [45,50].
/// </summary>
[TestFixture]
public class TabNotationInvarianceTests
{
    private static readonly int[][] ExpectedGroups = [[40, 45], [45, 50]];

    private const string Silent = "---------|";
    private const string Bass = "--0---5--|";

    private static string Rows(params string[] rows) => string.Join("\n", rows);

    // Each case: the six rows (high to low) as submitted. Bodies are never padded; only the prefix notation varies.
    private static IEnumerable<TestCaseData> NotationVariants()
    {
        string[] silentHigh = ["e|", "B|", "G|", "D|"];
        yield return new TestCaseData(Rows("e|" + Silent, "B|" + Silent, "G|" + Silent, "D|" + Silent, "A|" + Bass, "E|" + Bass))
            .SetName("homogeneous label+pipe");
        yield return new TestCaseData(Rows("e|" + Silent, "B|" + Silent, "G|" + Silent, "D|" + Silent, "A|" + Bass, "E" + Bass))
            .SetName("only bottom E has no opening bar (E--0---5--|)");
        yield return new TestCaseData(Rows("e|" + Silent, "B|" + Silent, "G|" + Silent, "D|" + Silent, "A|" + Bass, "E  |" + Bass))
            .SetName("only bottom E has double space before bar");
        yield return new TestCaseData(Rows("e |" + Silent, "B\t|" + Silent, "G  |" + Silent, "D |" + Silent, "A   |" + Bass, "E\t\t|" + Bass))
            .SetName("uneven spaces and tabs between label and bar");
        yield return new TestCaseData(Rows("e" + Silent, "B|" + Silent, "G" + Silent, "D|" + Silent, "A" + Bass, "E |" + Bass))
            .SetName("mixed missing opening bars");
        yield return new TestCaseData(Rows("|" + Silent, "|" + Silent, "|" + Silent, "|" + Silent, "|" + Bass, "E" + Bass))
            .SetName("unlabelled leading-pipe rows with one labelled bar-less row");
        yield return new TestCaseData(Rows(Silent, Silent, Silent, Silent, Bass, Bass))
            .SetName("homogeneous unlabelled, no opening bar");
        yield return new TestCaseData("e |" + Silent + " B |" + Silent + " G |" + Silent + " D |" + Silent + " A |" + Bass + " E |" + Bass)
            .SetName("inline layout, label space pipe");
        yield return new TestCaseData("e|" + Silent + " B|" + Silent + " G|" + Silent + " D|" + Silent + " A|" + Bass + " E|" + Bass)
            .SetName("inline layout, label pipe");
    }

    [TestCaseSource(nameof(NotationVariants))]
    public async Task StandardTab_NotationOnlyChange_PreservesSimultaneousGroups(string tab)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);

        Assert.That(result.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray()), Is.EqualTo(ExpectedGroups));
    }

    [TestCaseSource(nameof(NotationVariants))]
    public async Task StandardTab_NotationOnlyChange_PublicPaths_SeeTheSameTwoEvents(string tab)
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();

        var analyzed = await orchestration.AnalyzeTabAsync(tab);
        Assert.That(analyzed.NaturalLanguageAnswer, Does.Contain("2 harmonic events"));

        var optimized = await orchestration.OptimizePathAsync(tab);
        Assert.That(optimized.NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
    }

    // ---- measured fixture: an interior bar is music, not prefix --------------------------------------------

    // Two bars of 7 columns each; chord 1 in bar 1, chord 2 in bar 2. Hand-authored slice oracle (see Signature).
    private const string MeasSilent = "-------|-------|";
    private const string MeasBass = "--0----|--5----|";

    private static IEnumerable<TestCaseData> MeasuredVariants()
    {
        yield return new TestCaseData(Rows("e|" + MeasSilent, "B|" + MeasSilent, "G|" + MeasSilent, "D|" + MeasSilent, "A|" + MeasBass, "E|" + MeasBass))
            .SetName("measured homogeneous");
        yield return new TestCaseData(Rows("e|" + MeasSilent, "B|" + MeasSilent, "G|" + MeasSilent, "D|" + MeasSilent, "A|" + MeasBass, "E" + MeasBass))
            .SetName("measured, bottom E without opening bar");
        yield return new TestCaseData(Rows("e |" + MeasSilent, "B  |" + MeasSilent, "G\t|" + MeasSilent, "D |" + MeasSilent, "A |" + MeasBass, "E   |" + MeasBass))
            .SetName("measured, uneven spacing");
    }

    [TestCaseSource(nameof(MeasuredVariants))]
    public void MeasuredTab_StrippingOuterPrefix_DoesNotStripOrShiftInteriorBars(string tab)
    {
        var block = new TabTokenizer().Tokenize(tab).Single();

        // chord(40,45) , interior bar , chord(45,50) , closing bar. Interior bar must survive exactly once.
        var signature = block.Slices.Select(s => s.IsBarLine ? "|" : string.Join("+", s.Notes.Select(n => $"{n.StringIndex}:{n.Fret}").OrderBy(x => x)));
        Assert.That(signature, Is.EqualTo(new[] { "0:0+1:0", "|", "0:5+1:5", "|" }));
    }

    [TestCaseSource(nameof(MeasuredVariants))]
    public async Task MeasuredTab_PreservesGroupsThroughAnalysis(string tab)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);

        Assert.That(result.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray()), Is.EqualTo(ExpectedGroups));
    }

    // ---- second gate: inline split uses the same label grammar as multiline -----------------------------

    private static string Inline(string lowLabel, string high = Bass) =>
        $"e |{high} B |{Silent} G |{Silent} D |{Silent} A |{Bass} {lowLabel} |{Bass}";

    [Test]
    public void InlineLabelSpacePipe_AllSixLabelsSurvive()
    {
        var blocks = new TabTokenizer().Tokenize(Inline("D"));

        Assert.That(blocks, Has.Count.EqualTo(1));
        Assert.That(blocks[0].StringLabels, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "D" }));
        Assert.That(blocks[0].RawLines, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task InlineLabelSpacePipe_DropD_AbstainsOnBothPublicPaths()
    {
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();

        UnsupportedTuningAbstentionTests.AssertAbstained(await orchestration.AnalyzeTabAsync(Inline("D")));

        var optimized = await orchestration.OptimizePathAsync(Inline("D"));
        UnsupportedTuningAbstentionTests.AssertAbstained(optimized);
        Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
        Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("Alternative Styles"));
        Assert.That(optimized.NaturalLanguageAnswer, Does.Not.Contain("physical cost"));
    }

    [Test]
    public async Task InlineLabelSpacePipe_EndingInE_ParsesAllRows_AndKeepsOracle()
    {
        // Silent high e so the oracle is exactly [40,45] then [45,50].
        var tab = Inline("E", Silent);
        Assert.That(new TabTokenizer().Tokenize(tab).Single().StringLabels, Has.Count.EqualTo(6));

        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(result.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray()), Is.EqualTo(ExpectedGroups));

        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        Assert.That((await orchestration.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"));
        Assert.That((await orchestration.OptimizePathAsync(tab)).NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
    }

    [Test]
    public async Task Abstention_DoesNotPromiseTheWholeTabIsEchoed()
    {
        var response = await UnsupportedTuningAbstentionTests.CreateOrchestration().AnalyzeTabAsync(Inline("D"));

        Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Your tab, unchanged"));
    }
}
