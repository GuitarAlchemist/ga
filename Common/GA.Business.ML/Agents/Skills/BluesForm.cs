namespace GA.Business.ML.Agents.Skills;

using System.Text.RegularExpressions;
using GA.Business.ML.Agents.Mcp;

/// <summary>
/// The 12-bar blues in a key: the key a message names ("a 12-bar blues in A", "an E blues",
/// "a blues in A minor") and its three chords, spelled from the key's letters (IV of F is Bb,
/// iv of F minor is Bbm7, V of B is F#). Shared by <see cref="GenreEssentialsSkill"/>, which
/// answers the chords, and <see cref="ImprovisationSkill"/>, which answers the scales over them.
/// </summary>
internal static partial class BluesForm
{
    /// <summary>
    /// The three chords of a blues in <c>Key</c> (the tonic, "A", "Bb"): I7 IV7 V7 for a major
    /// blues, i m7 iv m7 V7 for a <c>Minor</c> one. <c>LeadingTone</c> is the third of V7,
    /// spelled by letter (G# in A, A in Bb minor).
    /// </summary>
    public readonly record struct Chords(string Key, bool Minor, string I, string IV, string V, string LeadingTone)
    {
        /// <summary>"A" or "A minor".</summary>
        public string Name => Minor ? $"{Key} minor" : Key;
    }

    /// <summary>
    /// The chords of a blues whose key <paramref name="text"/> names, or null. "In A minor",
    /// "an Am blues" and "a minor blues in C" name a minor blues; any other key a major one.
    /// </summary>
    public static Chords? Find(string text) =>
        KeyMatch(text) is { } m
            ? In(m.Groups["root"].Value + Accidental(m.Groups["acc"].Value),
                 m.Groups["minor"].Success || MinorBluesRegex().IsMatch(text))
            : null;

    /// <summary><paramref name="text"/> without the blues key it names, so "in Am" is not read as a chord.</summary>
    public static string WithoutKey(string text) =>
        KeyMatch(text) is { } m ? text.Remove(m.Index, m.Length).Insert(m.Index, " ") : text;

    private static Match? KeyMatch(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !BluesRegex().IsMatch(text)) return null;
        var m = KeyAfterInRegex().Match(text);
        if (!m.Success) m = KeyBeforeBluesRegex().Match(text);
        return m.Success ? m : null;
    }

    /// <summary>The chords of a blues in <paramref name="key"/> ("A", "Bb", "F#"), major or minor.</summary>
    public static Chords In(string key, bool minor = false)
    {
        var root = (ChordSpelling.NaturalPitchClasses[key[0]] + key[1..].Sum(c => c == '#' ? 1 : -1) + 12) % 12;
        var quality = minor ? "m7" : "7";
        return new Chords(
            key,
            minor,
            $"{key}{quality}",
            $"{ChordSpelling.Spell(key, root + 5, 3)}{quality}",
            $"{ChordSpelling.Spell(key, root + 7, 4)}7",
            ChordSpelling.Spell(key, root + 11, 6));
    }

    /// <summary>The 12 bars, one chord per bar.</summary>
    public static IReadOnlyList<string> Bars(Chords c) =>
        [c.I, c.I, c.I, c.I, c.IV, c.IV, c.I, c.I, c.V, c.IV, c.I, c.V];

    private static string Accidental(string acc) => acc switch
    {
        "♯" => "#",
        "♭" => "b",
        _ => acc,
    };

    [GeneratedRegex(@"\bblues\b|\b(?:12|twelve)[-\s]?bar\b", RegexOptions.IgnoreCase)]
    private static partial Regex BluesRegex();

    // "in A", "in the key of Bb", "in Am", "in A minor": an uppercase root, so the article in
    // "in a 12-bar" is not a key.
    [GeneratedRegex(@"\bin\s+(?:the\s+key\s+of\s+)?(?<root>[A-G])(?<acc>[#b♯♭])?(?<minor>m|\s+(?i:minor|min))?(?![\p{L}\p{N}#♯♭])")]
    private static partial Regex KeyAfterInRegex();

    // "an E blues", "a Bb 12-bar", "an Am blues", "an A minor blues".
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<root>[A-G])(?<acc>[#b♯♭])?(?<minor>m|\s+(?i:minor|min))?\s+(?i:blues|12[-\s]?bar|twelve[-\s]?bar)\b")]
    private static partial Regex KeyBeforeBluesRegex();

    // "a minor blues", "a minor 12-bar blues".
    [GeneratedRegex(@"\bminor\s+(?:(?:12|twelve)[-\s]?bar\s+)?blues\b", RegexOptions.IgnoreCase)]
    private static partial Regex MinorBluesRegex();
}
