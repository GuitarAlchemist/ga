namespace GA.Business.ML.Tests;

using GA.Business.ML.Naturalness;
using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;
using GA.Domain.Core.Theory.Tabs;
using GA.Domain.Repositories;
using Moq;
using TestInfrastructure;

/// <summary>
///     A raw-source ambiguity is recorded when the source line is read, not when a row is emitted. The last row
///     "D|0 |---5---|" is two tokens ("D|0" and "|---5---|") or one row with a space inside it; the grammar rejects the
///     fragment "D|0" as too short to be a row, but the ambiguity must survive that rejection: the block is flagged,
///     public analyze/optimize abstain before MIDI, and the flag never reaches an unrelated block.
///     Oracles are hand-authored literals (standard tuning, rows high to low).
/// </summary>
[TestFixture]
public class TabShortFragmentAmbiguityTests
{
    private const string Header = "Label,DeltaAvgFret,MaxFingerDisp,StringCrossingCount,HandStretchDelta,CommonStrings";
    private const string Top = "|-|-------|\n|-|-------|\n|-|-------|\n|-|-------|\n|0|---5---|\n";

    private static string Witness(string lastRow, string eol = "\n") => (Top + lastRow).Replace("\n", eol);

    private static int[][] Groups(TabAnalysisResult r) =>
        [.. r.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray())];

    private static int[][] Notes(TabBlock b) =>
    [
        .. b.Slices.Where(s => !s.IsBarLine && s.Notes.Count > 0)
            .Select(s => TabToPitchConverter.GetSoundingMidiNotes(s).OrderBy(m => m).ToArray())
    ];

    private static string Show(string s) => s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    [TestCase("D|0 |---5---|", "\n")]
    [TestCase("D|0 |---5---|", "\r\n")]
    [TestCase("D|0\t|---5---|", "\n")]
    [TestCase("D|0  |---5---|", "\n")]
    [TestCase("D |0 |---5---|", "\n")]
    [TestCase("|0 |---5---|", "\n")] // anonymous variant
    public async Task AnalyzeAsync_ShortFragmentSpaceBeforeSecondBar_AbstainsAsAmbiguousBeforeMidi(string lastRow, string eol)
    {
        var tab = Witness(lastRow, eol);
        var analysis = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(analysis.AmbiguousBoundary, Is.Not.Null, Show(tab));
        Assert.That(analysis.Events, Is.Empty, Show(tab));
        Assert.That(analysis.UnsupportedTuning, Is.Null, Show(tab));
        var orchestration = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var response in new[] { await orchestration.AnalyzeTabAsync(tab), await orchestration.OptimizePathAsync(tab) })
        {
            Assert.That(response.NaturalLanguageAnswer, Does.Contain("Ambiguous tab layout"), Show(tab));
            Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("harmonic events").And.Not.Contain("Optimized Tab"));
        }
    }

    [Test]
    public void Tokenize_ShortFragmentSpaceBeforeSecondBar_FlagsTheRetainedRowsAsIncomplete()
    {
        var tokenizer = new TabTokenizer();
        var tab = Witness("D|0 |---5---|");
        var blocks = tokenizer.Tokenize(tab);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That(blocks, Has.Count.EqualTo(1));
        Assert.That(blocks[0].AmbiguousBoundary, Is.True, "the five retained rows are an incomplete reading");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Tokenize_ValidBlockSeparatedByBlankLine_KeepsExactGroupsUnflaggedInEitherOrder(bool validFirst)
    {
        var fragmentBlock = Witness("D|0 |---5---|");
        var valid = TabBlockIsolationTests.BlockB;
        var tab = validFirst ? valid + "\n\n" + fragmentBlock : fragmentBlock + "\n\n" + valid;
        var tokenizer = new TabTokenizer();
        var blocks = tokenizer.Tokenize(tab);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        var ok = blocks.Single(b => !b.AmbiguousBoundary);
        Assert.That(Notes(ok), Is.EqualTo(new[] { new[] { 42, 47 }, new[] { 47, 52 } }));
        Assert.That(blocks.Single(b => b.AmbiguousBoundary).StringCount, Is.EqualTo(5));
    }

    [Test]
    public void Tokenize_FragmentAloneWithNoEmitWorthyRow_StillReportsGlobalAmbiguityAndInventsNoBlock()
    {
        var tokenizer = new TabTokenizer();
        const string tab = "D|0 |---5---|";
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That(tokenizer.Tokenize(tab).Any(b => b.Slices.Count > 0 && !b.AmbiguousBoundary), Is.False);
    }

    [Test]
    public void Tokenize_FragmentAfterBlankLineFollowedByLaterValidBlock_DoesNotFlagTheLaterBlock()
    {
        var tab = "D|0 |---5---|\n\n" + TabBlockIsolationTests.BlockB;
        var tokenizer = new TabTokenizer();
        var blocks = tokenizer.Tokenize(tab);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That(blocks.Single(b => b.StringCount == 6).AmbiguousBoundary, Is.False);
    }

    [Test]
    public void Tokenize_FragmentFirstThenAdjacentRows_AdjacentRowsAreNeverReadAsAShiftedCompleteBlock()
    {
        var tab = "D|0 |---5---|\n" + Top.TrimEnd('\n');
        var tokenizer = new TabTokenizer();
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That(tokenizer.Tokenize(tab).Any(b => !b.AmbiguousBoundary), Is.False);
    }

    [Test]
    public void Tokenize_TwoValidBlocksNoAmbiguity_NothingFlagged()
    {
        var blocks = new TabTokenizer().Tokenize(TabBlockIsolationTests.BlockB + "\n\n" + Witness("E|0|---5---|"));
        Assert.That(blocks, Has.Count.EqualTo(2));
        Assert.That(blocks.Any(b => b.AmbiguousBoundary), Is.False);
    }

    [Test]
    public async Task AnalyzeAsync_DropDWithoutSeparator_StillAbstainsAsUnsupportedTuning()
    {
        var tab = Witness("D|0|---5---|");
        var analysis = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(analysis.UnsupportedTuning, Is.Not.Null);
        Assert.That(analysis.AmbiguousBoundary, Is.Null);
        Assert.That(analysis.Events, Is.Empty);
    }

    [TestCase("E|0|---5---|")]
    [TestCase("E |0|---5---|")]
    public async Task AnalyzeAsync_EquivalentStandardRowWithoutSeparator_KeepsExactGroupsAndRealMeasure(string lastRow)
    {
        var tab = Witness(lastRow);
        var analysis = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(analysis.AmbiguousBoundary, Is.Null);
        Assert.That(Groups(analysis), Is.EqualTo(new[] { new[] { 40, 45 }, new[] { 45, 50 } }));
        var block = new TabTokenizer().Tokenize(tab).Single();
        Assert.That(block.AmbiguousBoundary, Is.False);
        Assert.That(block.Slices.Count(s => s.IsBarLine), Is.EqualTo(2)); // interior bar and closing bar
        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        Assert.That((await o.AnalyzeTabAsync(tab)).NaturalLanguageAnswer, Does.Contain("2 harmonic events"));
    }

    private static async Task<string> Csv(string tab)
    {
        var repository = new Mock<ITabCorpusRepository>();
        repository.Setup(r => r.GetAllAsync()).ReturnsAsync([
            new TabCorpusItem { Id = "t", SourceId = "t", ExternalId = "t", Content = tab, Format = "ASCII" }
        ]);
        return (await new NaturalnessTrainingDataGenerator(repository.Object).GenerateCsvAsync()).ReplaceLineEndings("\n");
    }

    private static string FretBlock(string fretRow) =>
        string.Join("\n", "|---------|", "|---------|", "|---------|", "|---------|", fretRow, "|---------|");

    [Test]
    public async Task GenerateCsvAsync_FragmentBlockBetweenValidBlocks_NoTrainingRowsAndNoBridge()
    {
        var tab = FretBlock("|7--------|") + "\n\n" + Witness("D|0 |---5---|") + "\n\n" + FretBlock("|4--------|");
        Assert.That((await Csv(tab)).Trim(), Is.EqualTo(Header));
    }

    [Test]
    public async Task GenerateCsvAsync_FragmentBlockAfterTwoEventBlock_EqualsFirstBlockAlone()
    {
        var first = FretBlock("|2---7----|");
        var alone = await Csv(first);
        Assert.That(alone, Does.Contain("1,5.00,5.00,0,0,1")); // nonempty positive control
        var withGap = await Csv(first + "\n\n" + Witness("D|0 |---5---|") + "\n\n" + FretBlock("|4--------|"));
        Assert.That(withGap, Is.EqualTo(alone));
    }
}
