namespace GA.Business.ML.Tests;

using GA.Business.ML.Tabs;
using GA.Business.ML.Tabs.Models;

/// <summary>
///     Ambiguity is a property of ONE block, not of the whole text. A block whose row boundary cannot be established
///     is flagged (<see cref="TabBlock.AmbiguousBoundary" />) and contributes no analysable rows, while every other block
///     survives unchanged, in either order. Public analyze/optimize still abstain globally (pinned in the aggregate
///     filter's other fixtures); direct Tokenize callers can see the flag instead of consuming partial input as complete.
///     Oracles are hand-authored literals: standard tuning, rows listed high to low.
///     Aggregate filter for this issue: see AggregateFilter in the comment on #623.
/// </summary>
[TestFixture]
public class TabBlockIsolationTests
{
    internal const string Four = "|---------| |---------| |---------| |---------|";

    // Block A: six valid rows then a same-width unclosed row-like token -> refused seventh row.
    internal const string BlockA = $"{Four} |0---5----| |0---5----| |--------- end";

    // Block S: true same-line ambiguity ("|0---|5--- |0---|5---|" is two rows OR one row with a space between
    // measures); the two readings give different strings, so the block is incomplete.
    internal const string BlockS = "|0---|5--- |0---|5---|";

    // Block B: valid, [[42,47],[47,52]].
    internal const string BlockB = $"{Four} |2---7----| |2---7----|";

    // Block B2: valid with a genuine internal measure: 42,47 | 47,52.
    private const string BlockBMeasure =
        "|----|----| |----|----| |----|----| |----|----| |2---|7---| |2---|7---|";

    private static int[][] Notes(TabBlock b) =>
    [
        .. b.Slices.Where(s => !s.IsBarLine && s.Notes.Count > 0)
            .Select(s => TabToPitchConverter.GetSoundingMidiNotes(s).OrderBy(m => m).ToArray())
    ];

    private static string Signature(TabBlock b) =>
        string.Join(",", b.Slices.Select(s => s.IsBarLine
            ? "|"
            : string.Join("+", s.Notes.OrderBy(n => n.StringIndex).Select(n => $"{n.StringIndex}:{n.Fret}"))));

    [TestCase("AB")]
    [TestCase("BA")]
    public void Tokenize_AmbiguousSeventhRowBlockAdjacentToValidBlock_ValidBlockSurvivesInEitherOrder(string order)
    {
        var text = order == "AB" ? BlockA + "\n\n" + BlockB : BlockB + "\n\n" + BlockA;
        var tokenizer = new TabTokenizer();
        var blocks = tokenizer.Tokenize(text);

        var valid = blocks.Where(b => !b.AmbiguousBoundary).ToList();
        var flagged = blocks.Where(b => b.AmbiguousBoundary).ToList();
        Assert.That(valid, Has.Count.EqualTo(1), order);
        Assert.That(flagged, Has.Count.EqualTo(1), order);
        Assert.That(valid[0].StringCount, Is.EqualTo(6));
        Assert.That(Signature(valid[0]), Is.EqualTo("0:2+1:2,0:7+1:7,|"));
        Assert.That(Notes(valid[0]), Is.EqualTo(new[] { new[] { 42, 47 }, new[] { 47, 52 } }));
        Assert.That(flagged[0].StringCount, Is.EqualTo(6)); // the refused 7th row never joins the block
        Assert.That(blocks.IndexOf(flagged[0]), Is.EqualTo(order == "AB" ? 0 : 1));
        Assert.That(tokenizer.HasAmbiguousRowBoundary(text), Is.True);
    }

    [Test]
    public void Tokenize_ValidBlockWithInternalMeasureAfterAmbiguousBlock_ValidBlockSurvives()
    {
        var blocks = new TabTokenizer().Tokenize(BlockA + "\n\n" + BlockBMeasure);
        var valid = blocks.Single(b => !b.AmbiguousBoundary);
        Assert.That(Signature(valid), Is.EqualTo("0:2+1:2,|,0:7+1:7,|"));
        Assert.That(Notes(valid), Is.EqualTo(new[] { new[] { 42, 47 }, new[] { 47, 52 } }));
    }

    [Test]
    public void Tokenize_TwoValidBlocks_BothSurviveNothingFlagged()
    {
        var tokenizer = new TabTokenizer();
        var text = BlockB + "\n\n" + BlockBMeasure;
        var blocks = tokenizer.Tokenize(text);
        Assert.That(blocks, Has.Count.EqualTo(2));
        Assert.That(blocks.Any(b => b.AmbiguousBoundary), Is.False);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(text), Is.False);
    }

    [Test]
    public void Tokenize_AmbiguityWithinOneBlock_FlaggedAndRefusedRowAddsNoNotes()
    {
        var tokenizer = new TabTokenizer();
        var block = tokenizer.Tokenize(BlockA).Single();
        Assert.That(block.AmbiguousBoundary, Is.True);
        Assert.That(block.StringCount, Is.EqualTo(6));
        Assert.That(Notes(block), Is.EqualTo(new[] { new[] { 40, 45 }, new[] { 45, 50 } }),
            "the six accepted rows keep their own identity; the refused token shifts nothing");
        Assert.That(tokenizer.HasAmbiguousRowBoundary(BlockA), Is.True);
    }

    [TestCase("SB")]
    [TestCase("BS")]
    public void Tokenize_SameLineAmbiguousBlockAdjacentToValidBlock_FlagsOnlyItsOwnBlock(string order)
    {
        var text = order == "SB" ? BlockS + "\n\n" + BlockB : BlockB + "\n\n" + BlockS;
        var tokenizer = new TabTokenizer();
        var blocks = tokenizer.Tokenize(text);

        Assert.That(blocks, Has.Count.EqualTo(2), order);
        var flagged = blocks.Single(b => b.AmbiguousBoundary);
        var valid = blocks.Single(b => !b.AmbiguousBoundary);
        Assert.That(blocks.IndexOf(flagged), Is.EqualTo(order == "SB" ? 0 : 1));
        Assert.That(Signature(valid), Is.EqualTo("0:2+1:2,0:7+1:7,|"));
        Assert.That(Notes(valid), Is.EqualTo(new[] { new[] { 42, 47 }, new[] { 47, 52 } }));
        Assert.That(tokenizer.HasAmbiguousRowBoundary(text), Is.True, "global answer is derived from the block flags");
    }

    [Test]
    public void Tokenize_SameLineAmbiguousBlockAlone_IsFlaggedNotSilentlyPartial()
    {
        var tokenizer = new TabTokenizer();
        var blocks = tokenizer.Tokenize(BlockS);
        Assert.That(blocks, Has.Count.EqualTo(1));
        Assert.That(blocks[0].AmbiguousBoundary, Is.True);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(BlockS), Is.True);
    }

    [TestCase("|0---|5---|\n|0---|5---|", TestName = "Tokenize_MultilineInternalBars_NotRefused")]
    [TestCase("|0---|5---| |0---|5---|", TestName = "Tokenize_InlineClosedRows_NotRefused")]
    public void Tokenize_LegitimateInternalBarLayouts_AreNotFlagged(string text)
    {
        var tokenizer = new TabTokenizer();
        Assert.That(tokenizer.Tokenize(text).Any(b => b.AmbiguousBoundary), Is.False);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(text), Is.False);
    }

    [Test]
    public async Task AnalyzeAndOptimize_SameLineAmbiguousBlockNextToValidBlock_RefuseBeforeMidi()
    {
        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var text in new[] { BlockS + "\n\n" + BlockB, BlockB + "\n\n" + BlockS })
        {
            Assert.That((await o.AnalyzeTabAsync(text)).NaturalLanguageAnswer,
                Does.Contain("Ambiguous tab layout").And.Not.Contain("harmonic events"));
            Assert.That((await o.OptimizePathAsync(text)).NaturalLanguageAnswer,
                Does.Contain("Ambiguous tab layout").And.Not.Contain("Optimized Tab"));
        }
    }

    [Test]
    public async Task AnalyzeAndOptimize_AmbiguousBlockInEitherOrder_AbstainGlobally()
    {
        var o = UnsupportedTuningAbstentionTests.CreateOrchestration();
        foreach (var text in new[] { BlockA + "\n\n" + BlockB, BlockB + "\n\n" + BlockA })
        {
            Assert.That((await o.AnalyzeTabAsync(text)).NaturalLanguageAnswer,
                Does.Contain("Ambiguous tab layout").And.Not.Contain("harmonic events"));
            Assert.That((await o.OptimizePathAsync(text)).NaturalLanguageAnswer,
                Does.Contain("Ambiguous tab layout").And.Not.Contain("Optimized Tab"));
        }
    }
}

