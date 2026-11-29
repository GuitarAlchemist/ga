namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Rag.Models;
using GA.Business.ML.Search;

[TestFixture]
public class VoicingPlayabilityRankingTests
{
    // Bm7 = B D F# A. Diagrams are high string first, as in the OPTK index.
    private static readonly int[] Bm7 = [11, 2, 6, 9];
    private static readonly int[] CMajor = [0, 4, 7];

    [Test]
    public void Rank_PutsTheRootInTheBassFirst_AmongEqualScores()
    {
        var aInTheBass = Result("x-0-x-0-0-x", [59, 50, 45], 0.41);
        var rootInTheBass = Result("7-x-x-7-5-7", [71, 57, 50, 47], 0.41);

        var ranked = VoicingPlayabilityRanking.Rank([aInTheBass, rootInTheBass], Bm7).ToList();

        Assert.That(ranked.Select(r => r.Document.Diagram), Is.EqualTo(new[] { "7-x-x-7-5-7", "x-0-x-0-0-x" }));
    }

    [Test]
    public void Rank_NeverMovesAVoicingAboveAHigherScore()
    {
        var higherButWorse = Result("x-0-x-0-0-x", [59, 50, 45], 0.50);
        var lowerButBetter = Result("7-x-x-7-5-7", [71, 57, 50, 47], 0.40);

        var ranked = VoicingPlayabilityRanking.Rank([higherButWorse, lowerButBetter], Bm7).ToList();

        Assert.That(ranked.Select(r => r.Score), Is.EqualTo(new[] { 0.50, 0.40 }));
    }

    [Test]
    public void Rank_KeepsTheOrder_WithoutChordTones()
    {
        var first = Result("x-0-x-0-0-x", [59, 50, 45], 0.41);
        var second = Result("7-x-x-7-5-7", [71, 57, 50, 47], 0.41);

        var ranked = VoicingPlayabilityRanking.Rank([first, second], null).ToList();

        Assert.That(ranked, Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void Rank_PrefersTheLowerPosition_WhenTheNotesAreAsGood()
    {
        var eighthFret = Result("8-8-5-5-7-8", [72, 67, 60, 55, 52, 48], 0.43);
        var openPosition = Result("x-1-0-2-3-x", [60, 55, 52, 48], 0.43);

        var ranked = VoicingPlayabilityRanking.Rank([eighthFret, openPosition], CMajor).ToList();

        Assert.That(ranked[0].Document.Diagram, Is.EqualTo("x-1-0-2-3-x"));
    }

    [Test]
    public void Cost_OrdersRootThenThirdThenTonesThenPositionThenSpan()
    {
        var cost = VoicingPlayabilityRanking.Cost("x-1-0-2-3-x", [60, 55, 52, 48], CMajor);

        Assert.That(cost, Is.EqualTo((0, 0, 0, 3, 2)));
    }

    private static VoicingSearchResult Result(string diagram, int[] midiNotes, double score) =>
        new(new ChordVoicingRagDocument
        {
            Id = diagram,
            Diagram = diagram,
            ChordName = "test",
            PitchClasses = [.. midiNotes.Select(n => n % 12).Distinct()],
            IntervalClassVector = "000000",
            Consonance = 0.5,
            Brightness = 0.5,
            VoicingType = "guitar",
            PossibleKeys = [],
            SemanticTags = [],
            Jobs = [],
            AnalysisEngine = "Test",
            AnalysisVersion = "1.0",
            SearchableText = "",
            YamlAnalysis = "",
            TuningId = "Standard",
            PitchClassSetId = "",
            PitchClassSet = "",
            MidiNotes = midiNotes,
            MinFret = 0,
            MaxFret = 0,
        }, score, "query");
}
