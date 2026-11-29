namespace GA.Business.ML.Search;

using GA.Business.ML.Agents;

/// <summary>
///     Voicing filters read from a row's MIDI notes and diagram, the two fields every OPTK row carries
///     (ADR-0002), so <see cref="OptickSearchStrategy"/> honors them without a reindex: notes outside the
///     requested chord, and the <c>shell</c> and <c>drop-2</c> tags.
/// </summary>
/// <remarks>
///     A row with no MIDI notes passes, as the comfort filter lets an unreadable diagram pass: an empty
///     field means "not indexed", not "fails".
/// </remarks>
internal static class VoicingShapeFilter
{
    /// <summary>True for a tag this filter checks (<c>shell</c>, <c>drop-2</c> / <c>drop2</c>).</summary>
    public static bool Supports(string tag) => Normalize(tag) is "shell" or "drop2";

    /// <summary>
    ///     Pitch classes of <paramref name="chordSymbol"/> in formula order (root, third, fifth, seventh…),
    ///     or null when there is no symbol or its quality cannot be read. A slash bass is ignored.
    /// </summary>
    public static IReadOnlyList<int>? ChordTones(string? chordSymbol)
    {
        if (string.IsNullOrWhiteSpace(chordSymbol)) return null;
        var slash = chordSymbol.IndexOf('/');
        var symbol = slash > 0 ? chordSymbol[..slash] : chordSymbol;
        return ChordVocabulary.TryGetPitchClassesStrict(symbol, out var tones) ? tones : null;
    }

    public static bool Matches(string diagram, int[] midiNotes, IReadOnlyList<int>? chordTones, IReadOnlyList<string>? tags)
    {
        if (midiNotes.Length == 0) return true;

        var pitchClasses = midiNotes.Select(n => ((n % 12) + 12) % 12).ToHashSet();
        if (chordTones is not null && !pitchClasses.IsSubsetOf(chordTones)) return false;

        foreach (var tag in tags ?? [])
        {
            switch (Normalize(tag))
            {
                case "drop2" when !IsDrop2(diagram, midiNotes, pitchClasses):
                    return false;
                // A shell is three notes, root, third and seventh (or sixth), none doubled: only defined for a
                // named chord of four tones or more.
                case "shell" when chordTones is { Count: >= 4 }
                                  && (midiNotes.Length != 3
                                      || !pitchClasses.SetEquals([chordTones[0], chordTones[1], chordTones[3]])):
                    return false;
            }
        }

        return true;
    }

    // Four different notes on four adjacent strings; raising the bass an octave closes them within an octave.
    private static bool IsDrop2(string diagram, int[] midiNotes, HashSet<int> pitchClasses)
    {
        if (midiNotes.Length != 4 || pitchClasses.Count != 4) return false;

        var played = diagram.Split('-')
            .Select((fret, index) => (fret, index))
            .Where(s => !s.fret.Equals("x", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.index)
            .ToArray();
        if (played.Length != 4 || played[^1] - played[0] != 3) return false;

        var sorted = midiNotes.Order().ToArray();
        int[] closed = [.. sorted[1..], sorted[0] + 12];
        return closed.Max() - closed.Min() < 12;
    }

    private static string Normalize(string tag) => tag.Replace("-", "").Replace(" ", "").ToLowerInvariant();
}
