namespace GA.Domain.Services.Tonal;

using System.Collections.Frozen;
using System.Text.RegularExpressions;
using GA.Domain.Core.Theory.Tonal;
using GA.Domain.Services.Chords.Parsing;

/// <summary>
/// Identifies the most likely key(s) for a chord progression by scoring each
/// candidate key using pitch-class arithmetic from the GA domain model.
/// </summary>
/// <remarks>
/// Algorithm: for each of the 30 major/minor keys in <see cref="Key.Items"/>, count how many
/// input chords are fully diatonic (root pitch class in the key AND triad quality matches the
/// expected scale-degree quality). Keys are returned sorted by descending score.
/// Ties (relative key pairs always share the same score) are preserved together.
/// </remarks>
public static partial class KeyIdentificationService
{
    /// <summary>Result for one candidate key.</summary>
    /// <remarks>
    ///     <see cref="Identify"/> orders candidates by <see cref="Score"/>, the diatonic count plus
    ///     <see cref="CadenceWeight"/>. A caller that groups tied keys groups on the score: on the
    ///     count alone a minor ii–V–i ties with its relative major, which it resolves away from (#771).
    /// </remarks>
    public record KeyCandidate(
        string Key,
        string RelativeKey,
        int MatchCount,
        int TotalChords,
        string[] DiatonicSet)
    {
        /// <summary>2 when the progression ends on this key's V then I (an authentic cadence), else 0.</summary>
        public int CadenceWeight { get; init; }

        /// <summary>The ranking score <see cref="Identify"/> orders by.</summary>
        public int Score => MatchCount + CadenceWeight;
    }

    // ── Internal chord quality model ──────────────────────────────────────────

    private enum ChordQuality { Major, Minor, Diminished, Dominant }

    // Natural major: I M, II m, III m, IV M, V M, VI m, VII dim
    private static readonly ChordQuality[] MajorPattern =
    [
        ChordQuality.Major, ChordQuality.Minor, ChordQuality.Minor,
        ChordQuality.Major, ChordQuality.Major, ChordQuality.Minor,
        ChordQuality.Diminished
    ];

    // Natural minor: I m, II dim, III M, IV m, V m, VI M, VII M
    private static readonly ChordQuality[] MinorPattern =
    [
        ChordQuality.Minor, ChordQuality.Diminished, ChordQuality.Major,
        ChordQuality.Minor, ChordQuality.Minor, ChordQuality.Major,
        ChordQuality.Major
    ];

    // ── Domain-derived key data (built once at startup from Key.Items) ─────────

    private sealed record DomainKeyData(
        string Name,                                      // "C major" / "A minor"
        string RelativeName,                              // "A minor" / "C major"
        string[] DiatonicSymbols,                         // ["C", "Dm", "Em", "F", "G", "Am", "Bdim"]
        FrozenSet<int> KeyPitchClasses,                   // 7 PCs for fast root containment check
        (int RootPc, ChordQuality Quality)[] DiatonicTriads); // for exact quality matching

    private static readonly IReadOnlyList<DomainKeyData> AllKeys = BuildAllKeys();

    private static List<DomainKeyData> BuildAllKeys()
    {
        static string FormatKeyName(Key key) =>
            $"{key.Root} {(key.KeyMode == KeyMode.Major ? "major" : "minor")}";

        static string ChordSymbol(string noteStr, ChordQuality quality) => quality switch
        {
            ChordQuality.Minor       => $"{noteStr}m",
            ChordQuality.Diminished  => $"{noteStr}dim",
            _                        => noteStr
        };

        // First pass: build data for all 30 keys
        var items = Key.Items.Select(key =>
        {
            var notes    = key.Notes.ToList();
            var pattern  = key.KeyMode == KeyMode.Major ? MajorPattern : MinorPattern;
            var triads   = notes.Select((n, i) => (n.PitchClass.Value, pattern[i])).ToArray();
            var symbols  = notes.Select((n, i) => ChordSymbol(n.ToString(), pattern[i])).ToArray();
            var pcs      = notes.Select(n => n.PitchClass.Value).ToFrozenSet();
            var name     = FormatKeyName(key);
            return (key, name, pcs, triads, symbols);
        }).ToList();

        // Build pitch-class mask → key names for relative-key lookup
        // (Two keys with identical pitch-class sets are relative major/minor)
        var byMask = new Dictionary<int, List<(string Name, KeyMode Mode)>>();
        foreach (var (key, name, pcs, _, _) in items)
        {
            var mask = pcs.Aggregate(0, (acc, pc) => acc | (1 << pc));
            if (!byMask.TryGetValue(mask, out var list))
                byMask[mask] = list = [];
            list.Add((name, key.KeyMode));
        }

        // Second pass: fill relative names using the mask map
        return [.. items.Select(item =>
        {
            var (key, name, pcs, triads, symbols) = item;
            var mask     = pcs.Aggregate(0, (acc, pc) => acc | (1 << pc));
            var sibling  = byMask.GetValueOrDefault(mask)
                               ?.FirstOrDefault(x => x.Mode != key.KeyMode);
            return new DomainKeyData(name, sibling?.Name ?? string.Empty, symbols, pcs, triads);
        })];
    }

    // ── Chord root → pitch class (all enharmonic spellings) ──────────────────

    private static readonly Dictionary<string, int> RootPcMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["C"] = 0,   ["B#"] = 0,
        ["C#"] = 1,  ["Db"] = 1,
        ["D"] = 2,
        ["D#"] = 3,  ["Eb"] = 3,
        ["E"] = 4,   ["Fb"] = 4,
        ["F"] = 5,   ["E#"] = 5,
        ["F#"] = 6,  ["Gb"] = 6,
        ["G"] = 7,
        ["G#"] = 8,  ["Ab"] = 8,
        ["A"] = 9,
        ["A#"] = 10, ["Bb"] = 10,
        ["B"] = 11,  ["Cb"] = 11
    };

    /// <summary>
    /// Parses a chord symbol (after extension stripping) into its root pitch class and triad quality.
    /// Returns <c>null</c> for unrecognised chord symbols.
    /// </summary>
    private static (int RootPc, ChordQuality Quality)? ParseChordRootAndQuality(string chord)
    {
        var s = NormalizeChord(chord);
        if (string.IsNullOrEmpty(s)) return null;

        // Extract root: 1 letter + optional accidental (#/b)
        var rootStr = s.Length >= 2 && s[1] is '#' or 'b' ? s[..2] : s[..1];
        if (!RootPcMap.TryGetValue(rootStr, out var rootPc)) return null;

        var normalizedQuality = s[rootStr.Length..].ToLowerInvariant();
        var isDominant = chord.Contains('7') &&
                         string.IsNullOrEmpty(normalizedQuality) &&
                         !chord.Contains("maj", StringComparison.OrdinalIgnoreCase) &&
                         !chord.Contains('Δ');

        if (isDominant)
        {
            return (rootPc, ChordQuality.Dominant);
        }

        var quality = normalizedQuality switch
        {
            "m"   => ChordQuality.Minor,
            "dim" => ChordQuality.Diminished,
            _     => ChordQuality.Major   // covers empty, "maj", "aug", etc.
        };

        return (rootPc, quality);
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Scores all 30 major/minor keys using pitch-class arithmetic and returns candidates
    /// with at least one diatonic match, sorted by descending match count plus cadence weight.
    /// Ties go to the key whose tonic triad opens the progression, then to the major key, then
    /// to the key name.
    /// </summary>
    /// <remarks>
    ///     Pitch content alone cannot separate a key from its relative when a secondary dominant is
    ///     present: in <c>C E7 Am F G7 C</c>, E7 (V7/vi) fits A harmonic minor but not C major, so A
    ///     minor matches more chords. The ending decides it: a progression that closes on the key's
    ///     dominant then tonic (an authentic cadence) adds two. A progression that merely stops on a
    ///     chord adds nothing, so relative keys stay tied and a half cadence does not promote the key
    ///     of its last chord.
    ///     A tie is common: a key and its relative share every diatonic triad. It goes to the key
    ///     whose tonic triad is the first chord (<c>Am F C G</c> is A minor, <c>C G Am F</c> C major),
    ///     then to the major key. Callers take this order as it is, so every tool names the same key.
    ///     <see cref="KeyCandidate.MatchCount" /> stays the plain diatonic count.
    /// </remarks>
    public static IReadOnlyList<KeyCandidate> Identify(IEnumerable<string> chordSymbols)
    {
        var ordered = chordSymbols
            .Select(ParseChordRootAndQuality)
            .Where(p => p.HasValue)
            .Select(p => p!.Value)
            .ToList();
        var parsed = ordered.Distinct().ToList();

        if (parsed.Count == 0)
            return [];

        return [.. AllKeys
            .Select(kd =>
            {
                var matchCount = parsed.Count(chord =>
                    Enumerable.Range(0, kd.DiatonicTriads.Length).Any(degree => MatchesTriadAt(kd, degree, chord)));

                return (Candidate: new KeyCandidate(
                    Key: kd.Name,
                    RelativeKey: kd.RelativeName,
                    MatchCount: matchCount,
                    TotalChords: parsed.Count,
                    DiatonicSet: kd.DiatonicSymbols) { CadenceWeight = CadenceWeight(kd, ordered) },
                    OpensOnTonic: ordered[0].RootPc == kd.DiatonicTriads[0].RootPc
                                  && ordered[0].Quality == kd.DiatonicTriads[0].Quality);
            })
            .Where(s => s.Candidate.MatchCount > 0)
            .OrderByDescending(s => s.Candidate.Score)
            .ThenByDescending(s => s.OpensOnTonic)
            .ThenByDescending(s => s.Candidate.Key.EndsWith("major", StringComparison.OrdinalIgnoreCase))
            .ThenBy(s => s.Candidate.Key)
            .Select(s => s.Candidate)];
    }

    // Whether the chord is the key's diatonic triad on the 0-based degree, as Identify counts it.
    private static bool MatchesTriadAt(DomainKeyData kd, int degree, (int RootPc, ChordQuality Quality) chord)
    {
        var t = kd.DiatonicTriads[degree];
        if (t.RootPc != chord.RootPc) return false;
        if (chord.Quality != ChordQuality.Dominant) return t.Quality == chord.Quality;

        // A dominant seventh is diatonic on V of a major key. In a minor key only VII7 is: its four
        // notes are all in the natural minor scale. The harmonic-minor V7 is not, so it is recognised
        // by CadenceWeight when it resolves to i, instead of making every V7/vi in a major key pull
        // toward the relative minor.
        var isMajorKey = kd.Name.Contains("major", StringComparison.OrdinalIgnoreCase);
        return degree == (isMajorKey ? 4 : 6) && t.Quality == ChordQuality.Major;
    }

    /// <summary>
    /// The 0-based scale degree of <paramref name="chordSymbol"/> in <paramref name="keyName"/>
    /// ("C major", "A minor") when the chord is diatonic as <see cref="Identify"/> counts it, else null.
    /// </summary>
    public static int? DiatonicDegree(string keyName, string chordSymbol)
    {
        var keyData = AllKeys.FirstOrDefault(k => k.Name.Equals(keyName, StringComparison.OrdinalIgnoreCase));
        if (keyData is null || ParseChordRootAndQuality(chordSymbol) is not { } chord) return null;

        var degree = Array.FindIndex(keyData.DiatonicTriads, t => t.RootPc == chord.RootPc);
        return degree >= 0 && MatchesTriadAt(keyData, degree, chord) ? degree : null;
    }

    // 2 when the progression ends on the key's dominant (major triad or dominant seventh on
    // degree 5, so V7 of harmonic minor counts) followed by its tonic triad; otherwise 0.
    private static int CadenceWeight(DomainKeyData kd, IReadOnlyList<(int RootPc, ChordQuality Quality)> ordered)
    {
        if (ordered.Count == 0) return 0;

        var tonic = kd.DiatonicTriads[0];
        var last = ordered[^1];
        if (ordered.Count < 2 || last.RootPc != tonic.RootPc || last.Quality != tonic.Quality) return 0;

        var before = ordered[^2];
        var dominantRoot = kd.DiatonicTriads[4].RootPc;
        var isDominant = before.RootPc == dominantRoot
                         && before.Quality is ChordQuality.Major or ChordQuality.Dominant;
        return isDominant ? 2 : 0;
    }

    /// <summary>
    /// Checks if a chord symbol is diatonic to a key.
    /// </summary>
    public static bool IsChordDiatonic(string keyName, string chordSymbol)
    {
        var keyData = AllKeys.FirstOrDefault(k => k.Name.Equals(keyName, StringComparison.OrdinalIgnoreCase));
        if (keyData == null) return false;

        var parsed = ParseChordRootAndQuality(chordSymbol);
        if (!parsed.HasValue) return false;

        var (rootPc, quality) = parsed.Value;

        // In a minor key the dominant is conventionally major (harmonic minor): E and E7 belong to
        // A minor when a progression is labelled. Identify does not count them, so that a V7/vi in
        // a major key does not pull toward the relative minor; see CadenceWeight.
        var isMinorKey = keyData.Name.Contains("minor", StringComparison.OrdinalIgnoreCase);
        if (isMinorKey && rootPc == keyData.DiatonicTriads[4].RootPc
                       && quality is ChordQuality.Major or ChordQuality.Dominant)
            return true;

        return keyData.DiatonicTriads.Any(t =>
        {
            if (t.RootPc != rootPc) return false;
            if (quality == ChordQuality.Dominant)
            {
                var isMajorKey = keyData.Name.Contains("major", StringComparison.OrdinalIgnoreCase);
                var idx = Array.FindIndex(keyData.DiatonicTriads, x => x.RootPc == t.RootPc);
                if (isMajorKey)
                {
                    return idx == 4 && t.Quality == ChordQuality.Major;
                }
                else
                {
                    // VII7 only: its four notes are all in the natural minor scale. The harmonic-minor
                    // V7 is not, so it is recognised by CadenceWeight when it resolves to i,
                    // instead of making every V7/vi in a major key pull toward the relative minor.
                    return idx == 6 && t.Quality == ChordQuality.Major;
                }
            }
            return t.Quality == quality;
        });
    }

    /// <summary>
    /// Extracts chord symbols from free-form text, in order and with repeats.
    /// Handles "Am F C G", "Am, F, C, G", "I play Am then F..." etc.; ♭ and ♯ are read as b and #.
    /// </summary>
    /// <remarks>
    /// The repeats stay: <see cref="Identify"/> counts distinct chords, but its cadence weight reads
    /// the last two as written, and "C D G C" deduplicated to "C D G" ends on V–I of G major (#771).
    /// </remarks>
    public static IReadOnlyList<string> ExtractChords(string query)
    {
        var matches = ChordPattern().Matches(query.Replace('♭', 'b').Replace('♯', '#'));
        return [.. matches.Select(m => m.Value)];
    }

    /// <summary>Detects whether a query is asking to identify the key.</summary>
    public static bool IsKeyIdentificationQuery(string query)
    {
        var q = query.ToLowerInvariant();
        return (q.Contains("what key") || q.Contains("which key") ||
                q.Contains("what scale") || q.Contains("identify the key") ||
                q.Contains("key am i") || q.Contains("key is this") ||
                q.Contains("key do these") || q.Contains("key are these") ||
                q.Contains("find the key") || q.Contains("determine the key"))
               && ExtractChords(query).Distinct(StringComparer.Ordinal).Count() >= 2;
    }

    // Reduces a chord symbol to its triad and normalises enharmonics, e.g. "G7" → "G",
    // "Cmaj7" → "C", "CΔ7" → "C", "Am7" → "Am", "Bdim7" → "Bdim", "B°" → "Bdim", "A#m" → "Bbm".
    // A half-diminished chord ("Bm7b5", "Bø7") has a diminished triad, so it becomes "Bdim"
    // before the extension is cut; cutting from the first digit left "Bm" (#771). A slash
    // chord keeps its upper chord: the bass note doesn't change the triad.
    private static string NormalizeChord(string chord)
    {
        var s = chord.Trim();
        var slash = s.IndexOf('/');
        if (slash > 0) s = s[..slash];
        s = Regex.Replace(s, "min", "m", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?:m7b5|ø|°).*$", "dim");
        s = Regex.Replace(s, @"Δ.*$", "");
        s = Regex.Replace(s, @"(maj|aug|sus|add)?\d+.*$", "", RegexOptions.IgnoreCase);
        return s.Replace("A#", "Bb").Replace("D#", "Eb").Replace("G#", "Ab");
    }

    // The root is case-sensitive: with IgnoreCase, prose such as "I am composing" yielded the chord
    // "am", so a message with no chords got a key analysis instead of a decline.
    // It ends with a lookahead, not \b: there is no word boundary between "#" and a space, so
    // "F# B" gave the sharp back and matched "F" (#771). ø and Δ are letters, so \b also skipped
    // Cø7 and CΔ7, and read C° as C. The boundaries are ChordMentionBoundary's, not \w-based, so a
    // chord that touches Chinese text ("和弦C、Am") is read too.
    // @ai:contract finds "F#", "B" in "F# B"; finds "C/E", "Am" in "C/E Am"; rejects "I am composing" [T:test conf:1.0 src:examples]
    // @ai:smell finds "A", "Am" in "A friend plays Am"; finds "C" in "C+"; rejects "CM7" [T:test conf:1.0 src:examples]
    [GeneratedRegex(ChordMentionBoundary.Start + @"[A-G][b#]?(?:maj|Maj|min|m|dim|aug|sus|add|ø|Δ|°)?\d*(?:b5|#5|b9|#9|#11|b13)?(?:/[A-G][b#]?)?" + ChordMentionBoundary.End, RegexOptions.None)]
    private static partial Regex ChordPattern();
}
