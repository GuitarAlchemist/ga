namespace GA.Business.ML.Agents.Skills;

using System.Text.RegularExpressions;
using GA.Business.ML.Agents.Mcp;

/// <summary>
/// The 12-bar blues in a key: the key a message names ("a 12-bar blues in A", "an E blues")
/// and its three dominant-seventh chords, spelled from the key's letters (IV of F is Bb, V of B
/// is F#). Shared by <see cref="GenreEssentialsSkill"/>, which answers the chords, and
/// <see cref="ImprovisationSkill"/>, which answers the scales over them.
/// </summary>
internal static partial class BluesForm
{
    /// <summary>The I7, IV7 and V7 chords of a blues in <c>Key</c>.</summary>
    public readonly record struct Chords(string Key, string I, string IV, string V);

    /// <summary>
    /// The chords of a blues whose key <paramref name="text"/> names, or null. A minor blues
    /// ("in A minor", "an Am blues", "a minor blues in C") is null: its chords are minor, not
    /// the dominant sevenths of this form.
    /// </summary>
    public static Chords? Find(string text) =>
        KeyMatch(text) is { } m && !m.Groups["minor"].Success && !MinorBluesRegex().IsMatch(text)
            ? In(m.Groups["root"].Value + Accidental(m.Groups["acc"].Value))
            : null;

    /// <summary>Whether <paramref name="text"/> names a blues in a key, major or minor.</summary>
    public static bool NamesKey(string text) => KeyMatch(text) is not null;

    private static Match? KeyMatch(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !BluesRegex().IsMatch(text)) return null;
        var m = KeyAfterInRegex().Match(text);
        if (!m.Success) m = KeyBeforeBluesRegex().Match(text);
        return m.Success ? m : null;
    }

    /// <summary>The chords of a blues in <paramref name="key"/> ("A", "Bb", "F#").</summary>
    public static Chords In(string key)
    {
        var root = (ChordSpelling.NaturalPitchClasses[key[0]] + key[1..].Sum(c => c == '#' ? 1 : -1) + 12) % 12;
        return new Chords(
            key,
            $"{key}7",
            $"{ChordSpelling.Spell(key, root + 5, 3)}7",
            $"{ChordSpelling.Spell(key, root + 7, 4)}7");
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
