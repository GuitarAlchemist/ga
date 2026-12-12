namespace GA.Business.ML.Retrieval;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Business.Core.Analysis;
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
    /// <summary>
    ///     Finite physical cost reported when a shape's string/fret geometry cannot be established
    ///     (see <see cref="SuggestionResult.PhysicalGeometryKnown" />). Never a perfect score.
    /// </summary>
    public const double UnavailablePhysicalCost = 50.0;

    private const int StandardStringCount = 6;
    private const int MaxFret = 24;

    /// <param name="PhysicalGeometryKnown">
    ///     False when either shape's geometry could not be established; <c>PhysicalCost</c> is then
    ///     <see cref="UnavailablePhysicalCost" />, not a measured transition cost.
    /// </param>
    public record SuggestionResult(
        ChordVoicingRagDocument Doc,
        double HarmonicScore,
        double PhysicalCost,
        double TotalScore,
        bool PhysicalGeometryKnown = true);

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
        var currentShape = TryReadRealization(currentDoc);
        var ranked = new List<SuggestionResult>();

        foreach (var (neighbor, harmScore) in neighbors)
        {
            if (neighbor.Id == currentDoc.Id) continue;

            var neighborShape = TryReadRealization(neighbor);
            var geometryKnown = currentShape is not null && neighborShape is not null;
            var physicalCost = geometryKnown
                ? costService.CalculateTransitionCost(currentShape!, neighborShape!)
                : UnavailablePhysicalCost;
            var totalScore = (harmScore * 10.0) - physicalCost;

            ranked.Add(new SuggestionResult(neighbor, harmScore, physicalCost, totalScore, geometryKnown));
        }

        return Task.FromResult<List<SuggestionResult>>([.. ranked
            .OrderByDescending(x => x.TotalScore)
            .Take(topK)]);
    }

    /// <summary>
    ///     Reads the document's own string/fret realization. The string order of <c>Diagram</c> is known only from
    ///     the producer (<c>AnalysisEngine</c>): tab conversion writes the low string first, the voicing index writes
    ///     string 1 (high e) first. Any other producer, a non-standard tuning, or frets that do not sound
    ///     <c>MidiNotes</c> (as a multiset) leave the geometry unknown, so null is returned. Orientation is
    ///     never guessed from the MIDI values, which can match under both orders.
    /// </summary>
    private static List<FretboardPosition>? TryReadRealization(ChordVoicingRagDocument doc)
    {
        bool? lowStringFirst = doc.AnalysisEngine switch
        {
            AnalysisConstants.TabAnalysisEngine => true,
            AnalysisConstants.DomainAnalysisEngine => false,
            _ => null
        };
        if (lowStringFirst is null ||
            !string.Equals(doc.TuningId, AnalysisConstants.DefaultTuning, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tokens = doc.Diagram.Split('-');
        if (tokens.Length != StandardStringCount)
        {
            return null;
        }

        var shape = new List<FretboardPosition>();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "x")
            {
                continue;
            }

            if (!int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var fret) ||
                fret > MaxFret)
            {
                return null;
            }

            var str = Str.FromValue(lowStringFirst.Value ? StandardStringCount - i : i + 1);
            var midi = Tuning.Default[str].MidiNote.Value + fret;
            shape.Add(new(str, fret, MidiNote.FromValue(midi).ToSharpPitch()));
        }

        var sounded = shape.Select(p => p.Pitch.MidiNote.Value).Order();
        return shape.Count > 0 && sounded.SequenceEqual(doc.MidiNotes.Order()) ? shape : null;
    }
}
