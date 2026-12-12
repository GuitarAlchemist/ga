namespace GA.Business.ML.Retrieval;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Domain.Core.Primitives.Notes;
using Domain.Services.Fretboard.Analysis;
using Embeddings;
using GA.Domain.Core.Instruments;
using GA.Domain.Core.Instruments.Primitives;

/// <summary>
/// Suggests "where to go next" based on harmonic smoothness and physical playability.
/// Implements Phase Sphere Neighbor navigation.
/// </summary>
public class NextChordSuggestionService(
    SpectralRetrievalService retrieval,
    PhysicalCostService costService)
{
    private readonly FretboardPositionMapper _mapper = new(Tuning.Default);

    public record SuggestionResult(ChordVoicingRagDocument Doc, double HarmonicScore, double PhysicalCost, double TotalScore);

    /// <summary>
    /// Suggests next voicings based on a current voicing.
    /// </summary>
    public Task<List<SuggestionResult>> SuggestNextAsync(
        ChordVoicingRagDocument currentDoc,
        int topK = 5)
    {
        // 1. Find Harmonic Neighbors (Phase Sphere)
        var neighbors = retrieval.FindSpectralNeighbors(currentDoc.Embedding, topK: 50).ToList();

        // 2. Rank by Physical Smoothness
        var currentShape = MapToPositions(currentDoc);
        var ranked = new List<SuggestionResult>();

        foreach (var (neighbor, harmScore) in neighbors)
        {
            if (neighbor.Id == currentDoc.Id) continue;

            var neighborShape = MapToPositions(neighbor);
            var physicalCost = costService.CalculateTransitionCost(currentShape, neighborShape);
            var totalScore = (harmScore * 10.0) - physicalCost;

            ranked.Add(new SuggestionResult(neighbor, harmScore, physicalCost, totalScore));
        }

        return Task.FromResult<List<SuggestionResult>>([.. ranked
            .OrderByDescending(x => x.TotalScore)
            .Take(topK)]);
    }

    private List<FretboardPosition> MapToPositions(ChordVoicingRagDocument doc)
    {
        // The document's Diagram is the authoritative realization; only re-derive from MIDI when it
        // cannot be validated (empty/unparseable, or a tuning other than the default one).
        if (TryReadDiagram(doc, out var authoritative))
        {
            return authoritative;
        }

        var pitches = doc.MidiNotes.Select(m => MidiNote.FromValue(m).ToSharpPitch()).ToList();
        var realizations = _mapper.MapChord(pitches).ToList();
        return realizations.Count > 0 ? realizations.First() : [];
    }

    /// <summary>
    ///     Reads <c>Diagram</c> (low string first, <c>x</c> = muted, dash-delimited) for a standard-tuning
    ///     document. Accepted only if its sounding MIDI values equal <c>MidiNotes</c> as a multiset,
    ///     regardless of the order <c>MidiNotes</c> was written in.
    /// </summary>
    private static bool TryReadDiagram(ChordVoicingRagDocument doc, out List<FretboardPosition> positions)
    {
        positions = [];
        var tuning = Tuning.Default;
        var tokens = doc.Diagram.Split('-');
        if (!string.Equals(doc.TuningId, "Standard", StringComparison.OrdinalIgnoreCase) ||
            tokens.Length != tuning.StringCount)
        {
            return false;
        }

        var parsed = new List<FretboardPosition>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].Trim();
            if (token is "x" or "X")
            {
                continue;
            }

            if (!int.TryParse(token, out var fret) || fret is < 0 or > 24)
            {
                return false;
            }

            var str = Str.FromValue(tokens.Length - i);
            var midi = tuning[str].MidiNote.Value + fret;
            parsed.Add(new(str, fret, MidiNote.FromValue(midi).ToSharpPitch()));
        }

        var sounding = parsed.Select(p => p.Pitch.MidiNote.Value).Order();
        if (!sounding.SequenceEqual(doc.MidiNotes.Order()))
        {
            return false;
        }

        positions = parsed;
        return true;
    }
}
