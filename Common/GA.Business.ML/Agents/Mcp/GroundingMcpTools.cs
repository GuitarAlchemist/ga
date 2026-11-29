namespace GA.Business.ML.Agents.Mcp;

using System.ComponentModel;
using ModelContextProtocol.Server;

/// <summary>
/// Deterministic facts the LLM agents fetch instead of recalling them: the spelled notes of one or two
/// chords with their common tones, and the note each string sounds in a fret diagram.
/// </summary>
/// <remarks>
/// The judged 2026-11-28 run found ten free-generation answers with wrong music facts, all of the same
/// two kinds: chord spellings and common tones (Dmaj7 written as DmMaj7, Cmaj7→Am7, Dm→G7), and the note
/// on a given string and fret (open Dsus4, open C). <see cref="GuitarAlchemistAgentBase"/> hands these
/// tools to every agent call. Unlike <see cref="ChordMcpTools.GetChordInfo"/>, whose scope follows the
/// chordinfo SKILL.md, <see cref="ChordTones"/> reads every quality <see cref="ChordVocabulary"/> spells and
/// any suffix its compositional parser reads (13b9, 7#11, 7sus4), and refuses one it cannot read rather than
/// answering with a major triad.
/// </remarks>
[McpServerToolType]
public sealed class GroundingMcpTools
{
    private const int MaxSymbolLength = 16;
    private const int MaxDiagramLength = 40;

    // Standard tuning, string 6 (low E) to string 1 (high E).
    private static readonly (int Number, string Name, int PitchClass)[] StandardTuning =
        [(6, "low E", 4), (5, "A", 9), (4, "D", 2), (3, "G", 7), (2, "B", 11), (1, "high E", 4)];

    private static readonly string[] PitchNames =
        ["C", "C#/Db", "D", "D#/Eb", "E", "F", "F#/Gb", "G", "G#/Ab", "A", "A#/Bb", "B"];

    [McpServerTool(Name = "ga_chord_tones"), Description(
        "Spell the notes of a chord symbol, or of two chords and compare them. With two chords it also returns " +
        "the common tones and the notes found only in each chord (compared by pitch, so B and Cb are common). " +
        "Examples: 'Dsus4' returns D G A; 'Cmaj7' and 'Am7' share C E G, B only in Cmaj7, A only in Am7. " +
        "Reads triads, sus2/sus4, 6, 7, maj7, m7, dim7, m7b5, 9, 11 and 13 chords, and altered or added " +
        "tones such as 13b9, 7#11, 7b13, maj7#5, 7sus4 and add11. An error means the symbol is not a chord.")]
    public static ChordTonesResult ChordTones(
        [Description("A chord symbol: root plus quality, e.g. 'Dm7', 'Dsus4', 'G7', 'Bbmaj7'.")]
        string first,
        [Description("Optional second chord symbol to compare with the first.")]
        string? second = null)
    {
        if (!TrySpell(first, out var a, out var error)) return ChordTonesResult.Failure(error);
        if (string.IsNullOrWhiteSpace(second)) return new ChordTonesResult { Chords = [a] };
        if (!TrySpell(second, out var b, out error)) return ChordTonesResult.Failure(error);

        var bByPitch = b.Notes.Zip(b.PitchClasses).GroupBy(p => p.Second).ToDictionary(g => g.Key, g => g.First().First);
        var aPitches = a.PitchClasses.ToHashSet();

        string[] common = [.. a.Notes.Zip(a.PitchClasses)
            .Where(p => bByPitch.ContainsKey(p.Second))
            .Select(p => bByPitch[p.Second] == p.First ? p.First : $"{p.First} = {bByPitch[p.Second]}")
            .Distinct()];
        string[] onlyFirst = [.. a.Notes.Zip(a.PitchClasses).Where(p => !bByPitch.ContainsKey(p.Second)).Select(p => p.First).Distinct()];
        string[] onlySecond = [.. b.Notes.Zip(b.PitchClasses).Where(p => !aPitches.Contains(p.Second)).Select(p => p.First).Distinct()];

        return new ChordTonesResult { Chords = [a, b], CommonTones = common, OnlyInFirst = onlyFirst, OnlyInSecond = onlySecond };
    }

    [McpServerTool(Name = "ga_shape_notes"), Description(
        "Return the note each string sounds in a 6-string fret diagram, in standard tuning (E A D G B E). " +
        "The diagram lists frets from string 6 (low E) to string 1 (high E): 'x32010' or 'x-x-0-2-3-3'; " +
        "x = muted, 0 = open. Use it before naming which note sits on which string or fret.")]
    public static ShapeNotesResult ShapeNotes(
        [Description("Fret diagram from low E to high E, e.g. 'x32010', '133211' or 'x-x-0-2-3-3'.")]
        string diagram)
    {
        if (string.IsNullOrWhiteSpace(diagram) || diagram.Length > MaxDiagramLength)
            return ShapeNotesResult.Failure("Give a 6-string fret diagram such as 'x32010' or 'x-x-0-2-3-3'.");

        var frets = FretDiagram.TryParseFrets(diagram);
        if (frets is null)
            return ShapeNotesResult.Failure(
                $"Could not read '{McpEchoSanitizer.SanitizeEcho(diagram)}' as a 6-string fret diagram. Try 'x32010' or 'x-x-0-2-3-3'.");

        ShapeString[] strings = [.. StandardTuning.Zip(frets, (s, fret) => fret < 0
            ? new ShapeString(s.Number, s.Name, null, null)
            : new ShapeString(s.Number, s.Name, fret, PitchNames[(s.PitchClass + fret) % 12]))];

        return new ShapeNotesResult
        {
            Diagram = diagram.Trim(),
            Strings = strings,
            Notes = [.. strings.Where(s => s.Note is not null).Select(s => s.Note!).Distinct()],
        };
    }

    private static bool TrySpell(string? symbol, out SpelledChord chord, out string error)
    {
        chord = null!;
        var t = (symbol ?? string.Empty).Replace("♯", "#").Replace("♭", "b").Trim();
        error = $"Could not read '{McpEchoSanitizer.SanitizeEcho(t)}' as a chord symbol. Try Dm7, Dsus4, G7, Bbmaj7.";
        if (t.Length is 0 or > MaxSymbolLength) return false;

        var rootLength = t.Length >= 2 && t[1] is '#' or 'b' ? 2 : 1;
        var root = ChordVocabulary.NormalizeRoot(t[..rootLength]);
        if (!ChordVocabulary.TryGetPitchClass(root, out var rootPc)) return false;

        // A quality with a named formula keeps its formula (GetFormula would turn anything else into a
        // major triad). Any other suffix ("13b9", "7#11", "7sus4") is read by the compositional parser,
        // which refuses what it cannot read ("13b19").
        var quality = ChordVocabulary.NormalizeQuality(t[rootLength..]);
        if (ChordVocabulary.ParserSuffixes.ContainsKey(quality))
        {
            var formula = ChordVocabulary.GetFormula(quality);
            chord = new SpelledChord(
                t,
                root,
                formula.Quality,
                [.. formula.Intervals.Zip(formula.LetterSteps, (i, steps) => ChordSpelling.Spell(root, rootPc + i, steps))],
                [.. formula.IntervalNames],
                [.. formula.Intervals.Select(i => (rootPc + i) % 12)]);
            return true;
        }

        if (!ChordVocabulary.TryGetPitchClassesStrict(t, out var pitchClasses)) return false;

        var tones = Degrees([.. pitchClasses.Select(pc => ((pc - rootPc) % 12 + 12) % 12)]);
        chord = new SpelledChord(
            t,
            root,
            t[rootLength..],
            [.. tones.Select(tone => ChordSpelling.Spell(root, rootPc + tone.Semitones, tone.LetterSteps))],
            [.. tones.Select(tone => tone.Name)],
            [.. pitchClasses]);
        return true;
    }

    // The parser lists tones root first, then third, fifth, sixth, seventh, then extensions: a tone whose
    // interval above the root is smaller than the previous one's has wrapped past the octave.
    private static (int Semitones, int LetterSteps, string Name)[] Degrees(int[] intervals)
    {
        var extension = false;
        var result = new (int, int, string)[intervals.Length];
        for (var i = 0; i < intervals.Length; i++)
        {
            extension |= i > 0 && intervals[i] < intervals[i - 1];
            result[i] = extension && ExtensionDegrees.TryGetValue(intervals[i], out var ext)
                ? (intervals[i], ext.LetterSteps, ext.Name)
                : (intervals[i], ChordDegrees[intervals[i]].LetterSteps, ChordDegrees[intervals[i]].Name);
        }

        return result;
    }

    private static readonly (int LetterSteps, string Name)[] ChordDegrees =
    [
        (0, "root"), (1, "minor second"), (1, "major second"), (2, "minor third"), (2, "major third"),
        (3, "perfect fourth"), (4, "diminished fifth"), (4, "perfect fifth"), (4, "augmented fifth"),
        (5, "major sixth"), (6, "minor seventh"), (6, "major seventh"),
    ];

    private static readonly Dictionary<int, (int LetterSteps, string Name)> ExtensionDegrees = new()
    {
        [1] = (1, "flat ninth"), [2] = (1, "ninth"), [3] = (1, "sharp ninth"),
        [5] = (3, "eleventh"), [6] = (3, "sharp eleventh"),
        [8] = (5, "flat thirteenth"), [9] = (5, "thirteenth"),
    };
}

/// <summary>One chord spelled by <see cref="GroundingMcpTools.ChordTones"/>.</summary>
public sealed record SpelledChord(
    string Symbol,
    string Root,
    string Quality,
    string[] Notes,
    string[] Intervals,
    [property: System.Text.Json.Serialization.JsonIgnore] int[] PitchClasses);

/// <summary>Result of <see cref="GroundingMcpTools.ChordTones"/>. Branch on <see cref="Error"/> first.</summary>
public sealed record ChordTonesResult
{
    public SpelledChord[] Chords { get; init; } = [];

    /// <summary>Notes both chords contain, spelled as in the first; <c>"B = Cb"</c> when the second spells it differently.</summary>
    public string[] CommonTones { get; init; } = [];

    public string[] OnlyInFirst { get; init; } = [];
    public string[] OnlyInSecond { get; init; } = [];
    public string? Error { get; init; }

    public static ChordTonesResult Failure(string message) => new() { Error = message };
}

/// <summary>One string of a fret diagram: <see cref="Fret"/> and <see cref="Note"/> are null when it is muted.</summary>
public sealed record ShapeString(int StringNumber, string OpenString, int? Fret, string? Note);

/// <summary>Result of <see cref="GroundingMcpTools.ShapeNotes"/>. Branch on <see cref="Error"/> first.</summary>
public sealed record ShapeNotesResult
{
    public string Diagram { get; init; } = string.Empty;

    /// <summary>Strings 6 (low E) to 1 (high E).</summary>
    public ShapeString[] Strings { get; init; } = [];

    /// <summary>Distinct sounding notes, low string first.</summary>
    public string[] Notes { get; init; } = [];

    public string? Error { get; init; }

    public static ShapeNotesResult Failure(string message) => new() { Error = message };
}
