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
    private const string Four = "|---------| |---------| |---------| |---------|";

    // Block A: six valid rows then a same-width unclosed row-like token -> refused seventh row.
    private const string BlockA = $"{Four} |0---5----| |0---5----| |--------- end";

    // Block B: valid, [[42,47],[47,52]].
    private const string BlockB = $"{Four} |2---7----| |2---7----|";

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
    public void AmbiguousBlock_DoesNotEraseValidBlock_InEitherOrder(string order)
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
    public void ValidBlockWithInternalMeasure_AfterAmbiguousBlock_Survives()
    {
        var blocks = new TabTokenizer().Tokenize(BlockA + "\n\n" + BlockBMeasure);
        var valid = blocks.Single(b => !b.AmbiguousBoundary);
        Assert.That(Signature(valid), Is.EqualTo("0:2+1:2,|,0:7+1:7,|"));
        Assert.That(Notes(valid), Is.EqualTo(new[] { new[] { 42, 47 }, new[] { 47, 52 } }));
    }

    [Test]
    public void TwoValidBlocks_BothSurvive_NothingFlagged()
    {
        var tokenizer = new TabTokenizer();
        var text = BlockB + "\n\n" + BlockBMeasure;
        var blocks = tokenizer.Tokenize(text);
        Assert.That(blocks, Has.Count.EqualTo(2));
        Assert.That(blocks.Any(b => b.AmbiguousBoundary), Is.False);
        Assert.That(tokenizer.HasAmbiguousRowBoundary(text), Is.False);
    }

    [Test]
    public void AmbiguityWithinOneBlock_IsFlagged_AndNoNotesFromTheRefusedRow()
    {
        var tokenizer = new TabTokenizer();
        var block = tokenizer.Tokenize(BlockA).Single();
        Assert.That(block.AmbiguousBoundary, Is.True);
        Assert.That(block.StringCount, Is.EqualTo(6));
        Assert.That(Notes(block), Is.EqualTo(new[] { new[] { 40, 45 }, new[] { 45, 50 } }),
            "the six accepted rows keep their own identity; the refused token shifts nothing");
        Assert.That(tokenizer.HasAmbiguousRowBoundary(BlockA), Is.True);
    }

    [Test]
    public async Task PublicPaths_StillAbstainGlobally_InBothOrders()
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

/// <summary>
///     Naturalness corpus disposition on ambiguous input: a flagged block yields no training rows; valid blocks of the
///     same text are still used. The dataset format and models are untouched.
/// </summary>
[TestFixture]
public class NaturalnessAmbiguousBlockDispositionTests
{
    private const string Four = "|---------| |---------| |---------| |---------|";
    private const string A = $"{Four} |0---5----| |0---5----| |--------- end";
    private const string B = $"{Four} |2---7----| |2---7----|";

    private static async Task<int> DataRows(string tab)
    {
        var csv = await new GA.Business.ML.Naturalness.NaturalnessTrainingDataGenerator(new Repo(tab)).GenerateCsvAsync();
        return csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - 1;
    }

    [Test]
    public async Task AmbiguousBlock_ContributesNoRows_ValidBlockStillDoes()
    {
        var onlyB = await DataRows(B);
        Assert.That(onlyB, Is.GreaterThan(0));
        Assert.That(await DataRows(A), Is.EqualTo(0));
        Assert.That(await DataRows(A + "\n\n" + B), Is.EqualTo(onlyB));
        Assert.That(await DataRows(B + "\n\n" + A), Is.EqualTo(onlyB));
    }

    private sealed class Repo(string content) : GA.Domain.Repositories.ITabCorpusRepository
    {
        private readonly GA.Domain.Core.Theory.Tabs.TabCorpusItem _item = new()
        {
            Id = "t", SourceId = "t", ExternalId = "t", Content = content, Format = "ASCII"
        };

        public Task SaveAsync(GA.Domain.Core.Theory.Tabs.TabCorpusItem item) => Task.CompletedTask;
        public Task<GA.Domain.Core.Theory.Tabs.TabCorpusItem?> GetByIdAsync(string id) =>
            Task.FromResult<GA.Domain.Core.Theory.Tabs.TabCorpusItem?>(_item);
        public Task<IEnumerable<GA.Domain.Core.Theory.Tabs.TabCorpusItem>> GetAllAsync() =>
            Task.FromResult<IEnumerable<GA.Domain.Core.Theory.Tabs.TabCorpusItem>>([_item]);
        public Task<bool> ExistsAsync(string id) => Task.FromResult(true);
        public Task<long> CountAsync() => Task.FromResult(1L);
    }
}
