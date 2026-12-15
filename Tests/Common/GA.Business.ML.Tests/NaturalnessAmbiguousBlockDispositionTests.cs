namespace GA.Business.ML.Tests;

using GA.Business.ML.Naturalness;
using GA.Domain.Core.Theory.Tabs;
using GA.Domain.Repositories;
using Moq;

/// <summary>
///     Naturalness corpus disposition on ambiguous input, through <see cref="NaturalnessTrainingDataGenerator.GenerateCsvAsync" />:
///     a rejected block yields no rows AND pairing restarts there, so notes before and after it are never joined into
///     a transition that nothing in the submitted tab supports. Valid blocks are still used, adjacent valid blocks and
///     ordinary measures keep their continuity. No training is run and no CSV is published; the dataset format is
///     unchanged. Fret oracles are hand-authored: each valid block below holds the stated events and nothing else.
/// </summary>
[TestFixture]
public class NaturalnessAmbiguousBlockDispositionTests
{
    private const string Header = "Label,DeltaAvgFret,MaxFingerDisp,StringCrossingCount,HandStretchDelta,CommonStrings";

    // One string row carries the frets; the other five are silent. Blocks are newline-separated rows.
    private static string Block(string fretRow) =>
        string.Join("\n", "|---------|", "|---------|", "|---------|", "|---------|", fretRow, "|---------|");

    private static readonly string Fret7 = Block("|7--------|");
    private static readonly string Fret4 = Block("|4--------|");
    private static readonly string Frets2Then7 = Block("|2---7----|");
    private static readonly string Rejected = TabBlockIsolationTests.BlockA;
    private static readonly string RejectedSameLine = TabBlockIsolationTests.BlockS;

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
    public async Task GenerateCsvAsync_ValidFret7RejectedBlockValidFret4_NoTransitionAcrossTheGap(bool sameLineFamily)
    {
        var csv = await Csv(Join(Fret7, sameLineFamily ? RejectedSameLine : Rejected, Fret4));
        Assert.That(csv, Is.EqualTo(Header + "\n"), "each valid block has one event; nothing may be paired across the rejected block");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenerateCsvAsync_TwoEventsThenRejectedBlockThenOneEvent_EqualsFirstBlockAlone(bool sameLineFamily)
    {
        var alone = await Csv(Frets2Then7);
        var gap = await Csv(Join(Frets2Then7, sameLineFamily ? RejectedSameLine : Rejected, Fret4));

        // 2 -> 7 is one real transition: one positive and one negative row, with exact literal values.
        Assert.That(DataRows(alone), Is.EqualTo(new[] { "1,5.00,5.00,0,0,1", "0,10.00,10.00,0,0,1" }));
        Assert.That(gap, Is.EqualTo(alone));
    }

    [Test]
    public async Task GenerateCsvAsync_RejectedBlockFirstOrLast_ValidBlockStillUsed()
    {
        var alone = await Csv(Frets2Then7);
        Assert.That(await Csv(Join(Rejected, Frets2Then7)), Is.EqualTo(alone));
        Assert.That(await Csv(Join(Frets2Then7, Rejected)), Is.EqualTo(alone));
    }

    [Test]
    public async Task GenerateCsvAsync_TwoAdjacentValidBlocks_KeepContinuityAcrossTheBlockBoundary()
    {
        var csv = await Csv(Join(Fret7, Fret4));
        Assert.That(DataRows(csv), Is.EqualTo(new[] { "1,3.00,3.00,0,0,1", "0,2.00,2.00,0,0,1" }));
    }

    [Test]
    public async Task GenerateCsvAsync_OrdinaryMeasureBar_KeepsContinuity()
    {
        var csv = await Csv(Block("|2---|7---|"));
        Assert.That(DataRows(csv), Is.EqualTo(new[] { "1,5.00,5.00,0,0,1", "0,10.00,10.00,0,0,1" }));
    }
}
