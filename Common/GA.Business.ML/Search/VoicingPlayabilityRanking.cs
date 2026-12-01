namespace GA.Business.ML.Search;

using GA.Domain.Core.Instruments.Primitives;

/// <summary>
///     Orders voicings that OPTIC-K scores the same. Every voicing of a chord's pitch-class set gets the
///     same score, so without this the order among them is the order of the index: on 2026-11-29 "What's
///     the best way to play Bm7 on guitar?" put x-0-x-0-0-x first, an A in the bass and no F#.
/// </summary>
/// <remarks>
///     The OPTIC-K score keeps the first say: only voicings whose scores are equal (to
///     <see cref="ScoreTolerance"/>) are reordered. Among them, a voicing comes first when it has, in
///     this order: the root in the bass, the third, more of the chord's tones, a lower position on the
///     neck, and a smaller fret span.
/// </remarks>
public static class VoicingPlayabilityRanking
{
    internal const double ScoreTolerance = 1e-4;

    /// <summary>
    ///     Returns <paramref name="results"/>, which must be ordered by score descending, with each run of
    ///     equal scores reordered by playability for the chord whose tones are <paramref name="chordTones"/>
    ///     (root first, then third). Without chord tones the order is unchanged.
    /// </summary>
    public static IEnumerable<VoicingSearchResult> Rank(
        IEnumerable<VoicingSearchResult> results,
        IReadOnlyList<int>? chordTones)
    {
        if (chordTones is not { Count: >= 2 })
        {
            foreach (var r in results) yield return r;
            yield break;
        }

        var run = new List<VoicingSearchResult>();
        foreach (var r in results)
        {
            if (run.Count > 0 && Math.Abs(run[0].Score - r.Score) > ScoreTolerance)
            {
                foreach (var ranked in Order(run, chordTones)) yield return ranked;
                run.Clear();
            }

            run.Add(r);
        }

        foreach (var ranked in Order(run, chordTones)) yield return ranked;
    }

    private static IEnumerable<VoicingSearchResult> Order(List<VoicingSearchResult> run, IReadOnlyList<int> chordTones) =>
        run.Count < 2 ? run : run.OrderBy(r => Cost(r.Document.Diagram, r.Document.MidiNotes, chordTones));

    /// <summary>Lower is more playable. Compared as a tuple, so each part only breaks the ties of the one before.</summary>
    internal static (int RootNotInBass, int NoThird, int MissingTones, int Position, int Span) Cost(
        string? diagram, int[] midiNotes, IReadOnlyList<int> chordTones)
    {
        if (midiNotes.Length == 0) return (1, 1, chordTones.Count, int.MaxValue, int.MaxValue);

        var pitchClasses = midiNotes.Select(n => ((n % 12) + 12) % 12).ToHashSet();
        var bass = ((midiNotes.Min() % 12) + 12) % 12;

        var frets = string.IsNullOrWhiteSpace(diagram)
            ? []
            : VoicingComfortFilter.ParseDiagramToPositions(diagram)
                .OfType<Position.Played>()
                .Select(p => p.Location.Fret.Value)
                .ToArray();
        var fretted = frets.Where(f => f > 0).ToArray();

        return (
            bass == chordTones[0] ? 0 : 1,
            pitchClasses.Contains(chordTones[1]) ? 0 : 1,
            chordTones.Count(t => !pitchClasses.Contains(t)),
            fretted.Length == 0 ? 0 : fretted.Max(),
            fretted.Length == 0 ? 0 : fretted.Max() - fretted.Min());
    }
}
