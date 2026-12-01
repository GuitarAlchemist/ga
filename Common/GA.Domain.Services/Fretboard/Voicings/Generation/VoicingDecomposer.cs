namespace GA.Domain.Services.Fretboard.Voicings.Generation;

using Domain.Core.Instruments.Positions;
using Domain.Core.Instruments.Primitives;
using GA.Core.Combinatorics;

/// <summary>
///     Decomposes voicings into relative fret vectors for pattern analysis
/// </summary>
public static class VoicingDecomposer
{
    /// <summary>
    ///     Decomposes a list of voicings into relative fret vectors
    /// </summary>
    /// <param name="voicings">The voicings to decompose</param>
    /// <param name="vectorCollection">The collection of relative fret vectors to match against</param>
    /// <returns>List of decomposed voicings with their relative fret vectors</returns>
    public static List<DecomposedVoicing> DecomposeVoicings(
        List<Voicing> voicings,
        RelativeFretVectorCollection vectorCollection)
    {
        // Convert vectorCollection to array for O(1) access
        var vectorArray = vectorCollection.ToArray();

        // Access the internal variations for O(1) index lookup
        // Default parameters: fretExtent=5 (Range 0-4), stringCount=6
        var variations = new VariationsWithRepetitions<RelativeFret>(
            RelativeFret.Range(0, 5),
            6);

        var results = new List<DecomposedVoicing>(voicings.Count);

        foreach (var voicing in voicings)
        {
            // Extract relative fret numbers from positions
            var relativeFrets = GetRelativeFrets(voicing.Positions);
            if (relativeFrets == null)
            {
                continue; // Skip invalid voicings
            }

            // O(1) lookup: Get the index of this variation, then lookup the vector from array
            var index = variations.GetIndex(relativeFrets);
            var matchingVector = vectorArray[(int)index];

            results.Add(new(
                voicing,
                matchingVector,
                matchingVector as RelativeFretVector.PrimeForm,
                matchingVector as RelativeFretVector.Translation));
        }

        return results;
    }

    /// <summary>
    ///     A key for a voicing's fret shape: muted strings are "x", open strings "o", and fretted
    ///     strings their distance from the lowest fretted fret, high string first. Two voicings share
    ///     it only when one is the other moved up or down the neck. Works for any string count.
    /// </summary>
    /// <remarks>
    ///     Use this, not <see cref="GetRelativeFrets"/>, to tell shapes apart: a relative fret vector
    ///     has no muted value, so a muted string, an open string and the lowest fretted fret all come
    ///     out as <see cref="RelativeFret"/> 0 (x-5-4-5-3-x and 3-5-4-5-3-3 get the same vector).
    /// </remarks>
    public static string GetShapeSignature(Position[] positions)
    {
        var minFretted = int.MaxValue;
        foreach (var p in positions)
        {
            if (p is Position.Played { Location.Fret.Value: > 0 and var fret } && fret < minFretted)
            {
                minFretted = fret;
            }
        }

        return string.Join('-', positions.Select(p => p switch
        {
            Position.Played { Location.Fret.Value: > 0 and var fret } => (fret - minFretted).ToString(),
            Position.Played => "o",
            _ => "x"
        }));
    }

    /// <summary>
    ///     Extracts relative fret numbers from positions, normalizing to the minimum fret
    /// </summary>
    /// <remarks>
    ///     Muted strings, open strings and the lowest fretted fret all map to <see cref="RelativeFret"/>
    ///     0: the result indexes the 5^n <see cref="RelativeFretVector"/> variations, which have no
    ///     muted value. To key or compare voicing shapes, use <see cref="GetShapeSignature"/>.
    /// </remarks>
    /// <param name="positions">The positions to extract relative frets from</param>
    /// <returns>Array of relative frets, or null if invalid</returns>
    public static RelativeFret[]? GetRelativeFrets(Position[] positions)
    {
        // Get fret numbers for all strings (use -1 for muted)
        var frets = new int[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            frets[i] = positions[i] switch
            {
                Position.Muted => -1,
                Position.Played played => played.Location.Fret.Value,
                _ => -1
            };
        }

        // Find minimum non-open, non-muted fret (for normalization)
        // Open strings (fret 0) are treated separately and not used for normalization
        var playedFrets = frets.Where(f => f > 0).ToList();
        if (!playedFrets.Any())
        {
            // All strings are either muted or open - use 0 as minimum
            var relativeFrets = new RelativeFret[positions.Length];
            for (var i = 0; i < positions.Length; i++)
            {
                if (frets[i] < 0)
                {
                    relativeFrets[i] = RelativeFret.Min; // Muted
                }
                else
                {
                    // Open string - always maps to relative fret 0
                    relativeFrets[i] = RelativeFret.FromValue(0);
                }
            }

            return relativeFrets;
        }

        // Normalize to minimum fret (excluding open strings)
        var minPlayedFret = playedFrets.Min();
        var normalizedFrets = new RelativeFret[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            normalizedFrets[i] = frets[i] switch
            {
                < 0 => RelativeFret.Min,
                0 => RelativeFret.FromValue(0),
                _ => RelativeFret.FromValue(frets[i] - minPlayedFret)
            };
        }

        return normalizedFrets;
    }
}

/// <summary>
///     Represents a voicing decomposed into its relative fret vector
/// </summary>
/// <param name="Voicing">The original voicing</param>
/// <param name="Vector">The relative fret vector</param>
/// <param name="PrimeForm">The prime form if this is a prime form, null otherwise</param>
/// <param name="Translation">The translation if this is a translation, null otherwise</param>
public record DecomposedVoicing(
    Voicing Voicing,
    RelativeFretVector Vector,
    RelativeFretVector.PrimeForm? PrimeForm,
    RelativeFretVector.Translation? Translation);
