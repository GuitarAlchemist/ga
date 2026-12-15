namespace GA.Business.ML.Tests;

using GA.Business.ML.Naturalness;
using GA.Business.ML.Tabs;
using GA.Domain.Core.Theory.Tabs;
using GA.Domain.Repositories;
using Moq;

/// <summary>
///     A rejected span for which the parser emits NO musical block (first line "e|0 |---5---|", or a fragment alone)
///     must still separate the notes before it from the notes after it in the Naturalness corpus. Driven through
///     <see cref="NaturalnessTrainingDataGenerator.GenerateCsvAsync" />; oracles are hand-authored literals.
/// </summary>
[TestFixture]
public class NaturalnessRejectedSpanBarrierTests
{
    private const string Header = "Label,DeltaAvgFret,MaxFingerDisp,StringCrossingCount,HandStretchDelta,CommonStrings";

    private static string Block(string fretRow) =>
        string.Join("\n", "|---------|", "|---------|", "|---------|", "|---------|", fretRow, "|---------|");

    private static readonly string Fret7 = Block("|7--------|");
    private static readonly string Fret4 = Block("|4--------|");
    private static readonly string Frets2Then7 = Block("|2---7----|");

    // Ambiguous first line; the grammar emits no row for the fragment "e|0", the following rows are its incomplete reading.
    private static readonly string NoBlockSpan = string.Join("\n",
        "e|0 |---5---|", "B|-|-------|", "G|-|-------|", "D|-|-------|", "A|0|---5---|", "E|-|-------|");

    private const string FragmentAlone = "D|0 |---5---|";

    private static string Join(params string[] blocks) => string.Join("\n\n", blocks);

    private static async Task<string> Csv(string tab)
    {
        var repository = new Mock<ITabCorpusRepository>();
        repository.Setup(r => r.GetAllAsync()).ReturnsAsync([
            new TabCorpusItem { Id = "t", SourceId = "t", ExternalId = "t", Content = tab, Format = "ASCII" }
        ]);
        return (await new NaturalnessTrainingDataGenerator(repository.Object).GenerateCsvAsync()).ReplaceLineEndings("\n");
    }

    private static string[] DataRows(string csv) => [.. csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)];

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenerateCsvAsync_Fret7NoBlockSpanFret4_NoTransitionAcrossTheGap(bool fragmentAlone)
    {
        var csv = await Csv(Join(Fret7, fragmentAlone ? FragmentAlone : NoBlockSpan, Fret4));
        Assert.That(csv, Is.EqualTo(Header + "\n"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenerateCsvAsync_TwoEventsNoBlockSpanOneEvent_EqualsFirstBlockAlone(bool fragmentAlone)
    {
        var alone = await Csv(Frets2Then7);
        var gap = await Csv(Join(Frets2Then7, fragmentAlone ? FragmentAlone : NoBlockSpan, Fret4));

        Assert.That(DataRows(alone), Is.EqualTo(new[] { "1,5.00,5.00,0,0,1", "0,10.00,10.00,0,0,1" }));
        Assert.That(gap, Is.EqualTo(alone));
    }

    [Test]
    public async Task GenerateCsvAsync_NoBlockSpanFirstOrLast_NeighbouringValidBlockStillUsed()
    {
        var alone = await Csv(Frets2Then7);
        Assert.That(await Csv(Join(NoBlockSpan, Frets2Then7)), Is.EqualTo(alone));
        Assert.That(await Csv(Join(Frets2Then7, NoBlockSpan)), Is.EqualTo(alone));
    }

    [Test]
    public async Task GenerateCsvAsync_AdjacentValidBlocksAndMeasures_KeepContinuity()
    {
        Assert.That(DataRows(await Csv(Join(Fret7, Fret4))), Is.EqualTo(new[] { "1,3.00,3.00,0,0,1", "0,2.00,2.00,0,0,1" }));
        Assert.That(DataRows(await Csv(Block("|2---|7---|"))), Is.EqualTo(new[] { "1,5.00,5.00,0,0,1", "0,10.00,10.00,0,0,1" }));
    }

    [Test]
    public void Tokenize_NoBlockSpanBetweenValidBlocks_EmitsNoFabricatedBlock_AndPublicPathsStillRefuse()
    {
        var tokenizer = new TabTokenizer();
        var tab = Join(Fret7, NoBlockSpan, Fret4);

        var blocks = tokenizer.Tokenize(tab);
        Assert.That(blocks, Has.Count.EqualTo(2), "no empty or playable block is invented for the rejected span");
        Assert.That(blocks.All(b => !b.AmbiguousBoundary && b.Slices.Any(s => s.Notes.Count > 0)));
        Assert.That(tokenizer.HasAmbiguousRowBoundary(tab), Is.True);
        Assert.That(tokenizer.Read(tab).Select(i => i.Block is null), Is.EqualTo(new[] { false, true, false }));
    }
}
