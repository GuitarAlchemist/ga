namespace GA.Business.ML.Tests;

using Domain.Services.Fretboard.Analysis;
using Embeddings;
using Rag.Models;
using Retrieval;

/// <summary>
///     Regression: <see cref="NextChordSuggestionService" /> must score transitions on the string/fret realization
///     carried by the retrieved document (<c>Diagram</c>), not on a placement re-derived from MIDI values.
///     Diagram convention: low string first, one token per string, <c>x</c> = muted (see VoicingDocumentFactory).
///     Hand-derived physical cost (PhysicalCostService.CalculateTransitionCost): sum of |fret delta| on strings
///     played in both shapes, no shift discount when deltas are mixed in sign/zero.
/// </summary>
[TestFixture]
public class NextChordSuggestionRealizationTests
{
    // F#4 C#4 B3 G3 A2 (high to low). Played as x-0-5-4-2-2:
    // Str5 A2 open=45, Str4 D3+5=55, Str3 G3+4=59, Str2 B3+2=61, Str1 E4+2=66.
    private const string CurrentDiagram = "x-0-5-4-2-2";
    private static readonly int[] CurrentMidiHighToLow = [66, 61, 59, 55, 45];

    [Test]
    public async Task SuggestNext_ScoresPhysicalCostOnDocumentDiagram_NotOnReMappedMidi()
    {
        // Mixed source ordering, as in the tab flow: the current doc comes from a tab slice (MIDI low-to-high)
        // while neighbours come from the index (MIDI high-to-low). Same physical geometry either way.
        // Only Str1 moves 2 -> 3 (cost 1.0). The other candidate only moves Str1 2 -> 0 (cost 2.0).
        var (suggestions, _) = await Suggest(
            Doc("cur", CurrentDiagram, [45, 55, 59, 61, 66]),
            Doc("up1", "x-0-5-4-2-3", [67, 61, 59, 55, 45]),
            Doc("down2", "x-0-5-4-2-0", [64, 61, 59, 55, 45]));

        Assert.That(CostOf(suggestions, "up1"), Is.EqualTo(1.0).Within(1e-9));
        Assert.That(CostOf(suggestions, "down2"), Is.EqualTo(2.0).Within(1e-9));
    }

    [Test]
    public async Task SuggestNext_SourceMidiOrderingOnlyChange_DoesNotChangeScores()
    {
        var (original, _) = await Suggest(
            Doc("cur", CurrentDiagram, CurrentMidiHighToLow),
            Doc("up1", "x-0-5-4-2-3", [67, 61, 59, 55, 45]),
            Doc("down2", "x-0-5-4-2-0", [64, 61, 59, 55, 45]));

        var (reordered, _) = await Suggest(
            Doc("cur", CurrentDiagram, [45, 55, 59, 61, 66]),
            Doc("up1", "x-0-5-4-2-3", [45, 55, 59, 61, 67]),
            Doc("down2", "x-0-5-4-2-0", [45, 55, 59, 61, 64]));

        foreach (var id in new[] { "up1", "down2" })
        {
            Assert.That(CostOf(reordered, id), Is.EqualTo(CostOf(original, id)).Within(1e-9), id);
            Assert.That(reordered.Single(s => s.Doc.Id == id).TotalScore,
                Is.EqualTo(original.Single(s => s.Doc.Id == id).TotalScore).Within(1e-9), id);
        }
    }

    [Test]
    public async Task SuggestNext_DiagramInconsistentWithMidi_FallsBackToMidiMapping()
    {
        // Drop-D style document: tuning id is not resolvable to a known tuning, so the diagram cannot be
        // validated against MidiNotes. Existing MIDI mapping is kept (no throw, candidate still returned).
        var (suggestions, _) = await Suggest(
            Doc("cur", "0-0-5-4-2-2", [66, 61, 59, 55, 45, 38], "DropD"),
            Doc("other", "0-0-5-4-2-3", [67, 61, 59, 55, 45, 38], "DropD"));

        Assert.That(suggestions.Select(s => s.Doc.Id), Does.Contain("other"));
    }

    private static double CostOf(List<NextChordSuggestionService.SuggestionResult> s, string id) =>
        s.Single(x => x.Doc.Id == id).PhysicalCost;

    private static async Task<(List<NextChordSuggestionService.SuggestionResult>, InMemoryIndex)> Suggest(
        ChordVoicingRagDocument current, params ChordVoicingRagDocument[] candidates)
    {
        var index = new InMemoryIndex([current, .. candidates]);
        var service = new NextChordSuggestionService(new SpectralRetrievalService(index), new PhysicalCostService());
        return (await service.SuggestNextAsync(current, topK: 10), index);
    }

    private static ChordVoicingRagDocument Doc(string id, string diagram, int[] midi, string tuningId = "Standard") =>
        new()
        {
            Id = id,
            ChordName = id,
            MidiNotes = midi,
            PitchClasses = [.. midi.Select(m => m % 12).Distinct()],
            SearchableText = id,
            SemanticTags = [],
            PossibleKeys = [],
            YamlAnalysis = "{}",
            PitchClassSet = "",
            IntervalClassVector = "000000",
            AnalysisEngine = "Test",
            AnalysisVersion = "1.0",
            Jobs = [],
            TuningId = tuningId,
            PitchClassSetId = "0",
            Diagram = diagram,
            // Identical embeddings => identical (frozen) harmonic scores for every candidate.
            Embedding = Enumerable.Repeat(1f, EmbeddingSchema.TotalDimension).ToArray()
        };

    private sealed class InMemoryIndex(IReadOnlyList<ChordVoicingRagDocument> docs) : IVectorIndex
    {
        public IReadOnlyList<ChordVoicingRagDocument> Documents => docs;
        public IEnumerable<(ChordVoicingRagDocument Doc, double Score)> Search(float[] queryVector, int topK = 10) =>
            docs.Select(d => (d, 1.0)).Take(topK);
        public ChordVoicingRagDocument? FindByIdentity(string identity) => docs.FirstOrDefault(d => d.Id == identity);
        public Task<bool> IsStaleAsync(string currentSchemaVersion) => Task.FromResult(false);
        public Task IndexAsync(IEnumerable<ChordVoicingRagDocument> d) => Task.CompletedTask;
    }
}
