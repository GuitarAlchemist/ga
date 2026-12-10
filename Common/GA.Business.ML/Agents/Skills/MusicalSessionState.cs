namespace GA.Business.ML.Agents.Skills;

using System.Collections.Immutable;

/// <summary>Where a value came from. <see cref="Unknown"/> is an explicit state, never a default.</summary>
public enum FactStatus { Observed, Derived, Inferred, Predicted, UserCorrected, Unknown }

/// <summary>A value with provenance. Unknown facts carry a reason instead of a value.</summary>
public sealed record TypedFact<T>(T? Value, FactStatus Status, string Source)
{
    public bool IsKnown => Status != FactStatus.Unknown;
    public static TypedFact<T> Of(T value, FactStatus status, string source) => new(value, status, source);
    public static TypedFact<T> Unknown(string reason) => new(default, FactStatus.Unknown, reason);
}

/// <summary>Result of an invariant check. <see cref="Fail"/> (wrong) is distinct from <see cref="Unknown"/> (not checkable).</summary>
public enum Verdict { Pass, Fail, Unknown }

public enum MsQuality { Major, Minor, Dominant7, Major7, Minor7 }

/// <summary>A chord: root pitch class 0-11 (C=0), quality. Pitch classes are symbolically authoritative.</summary>
public sealed record MsChord(int Root, MsQuality Quality)
{
    public ImmutableArray<int> PitchClasses => [.. Intervals(Quality).Select(i => (Root + i) % 12).Order()];
    public MsChord Transpose(int semitones) => this with { Root = Mod12(Root + semitones) };

    internal static int Mod12(int n) => ((n % 12) + 12) % 12;

    private static int[] Intervals(MsQuality q) => q switch
    {
        MsQuality.Major => [0, 4, 7],
        MsQuality.Minor => [0, 3, 7],
        MsQuality.Dominant7 => [0, 4, 7, 10],
        MsQuality.Major7 => [0, 4, 7, 11],
        _ => [0, 3, 7, 10],
    };
}

/// <summary>Bilingual (EN/FR) chord-name parser. Returns null when unparseable (caller records Unknown).</summary>
public static class MsChordParser
{
    private static readonly (string Name, int Pc)[] FrRoots =
        [("do", 0), ("ré", 2), ("re", 2), ("mi", 4), ("fa", 5), ("sol", 7), ("la", 9), ("si", 11)];

    private static readonly Dictionary<char, int> EnRoots =
        new() { ['C'] = 0, ['D'] = 2, ['E'] = 4, ['F'] = 5, ['G'] = 7, ['A'] = 9, ['B'] = 11 };

    public static MsChord? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().ToLowerInvariant();

        int? root = null;
        var rest = s;
        foreach (var (name, pc) in FrRoots.OrderByDescending(r => r.Name.Length))
        {
            if (!s.StartsWith(name, StringComparison.Ordinal)) continue;
            // "la" must not swallow nothing; "sol"/"si" etc. need a non-letter, accidental or quality suffix next.
            root = pc;
            rest = s[name.Length..];
            break;
        }
        // English letter names are only used when no French solfège name matched
        // (an "a"/"b"-initial token such as "am" never begins with a French name except "la"/"si"/"fa"/"mi"/"do"/"re").
        if (root is null && EnRoots.TryGetValue(char.ToUpperInvariant(s[0]), out var en))
        {
            root = en;
            rest = s[1..];
        }
        if (root is null) return null;

        rest = rest.TrimStart();
        var pcRoot = root.Value;
        while (rest.Length > 0)
        {
            if (rest[0] is '#' or '♯') { pcRoot++; rest = rest[1..]; }
            else if (rest.StartsWith("dièse", StringComparison.Ordinal)) { pcRoot++; rest = rest["dièse".Length..]; }
            else if (rest.StartsWith("diese", StringComparison.Ordinal)) { pcRoot++; rest = rest["diese".Length..]; }
            else if (rest.StartsWith("bémol", StringComparison.Ordinal)) { pcRoot--; rest = rest["bémol".Length..]; }
            else if (rest.StartsWith("bemol", StringComparison.Ordinal)) { pcRoot--; rest = rest["bemol".Length..]; }
            else if (rest[0] is 'b' or '♭') { pcRoot--; rest = rest[1..]; }
            else break;
            rest = rest.TrimStart();
        }

        var quality = rest.Trim() switch
        {
            "" or "maj" or "major" or "majeur" => (MsQuality?)MsQuality.Major,
            "m" or "min" or "minor" or "mineur" => MsQuality.Minor,
            "7" => MsQuality.Dominant7,
            "maj7" or "m7maj" => MsQuality.Major7,
            "m7" or "min7" => MsQuality.Minor7,
            _ => null,
        };
        return quality is null ? null : new MsChord(MsChord.Mod12(pcRoot), quality.Value);
    }
}

/// <summary>Guitar tuning as concrete open-string MIDI notes, low to high. Standard: E2 A2 D3 G3 B3 E4.</summary>
public sealed record MsInstrument(string Id, ImmutableArray<int> OpenStringMidi)
{
    public static MsInstrument StandardGuitar { get; } = new("guitar-standard-v1", [40, 45, 50, 55, 59, 64]);
}

/// <summary>
/// A chord SHAPE: frets relative to the nut/capo (null = muted). The shape is what the hand plays;
/// the sounded notes are shape + capo, so the two are never conflated.
/// </summary>
public sealed record MsShape(string Name, MsChord ShapeChord, ImmutableArray<int?> Frets)
{
    /// <summary>Open-position shapes, shape-relative frets (strings low E to high E).</summary>
    public static IReadOnlyList<MsShape> OpenShapes { get; } =
    [
        new("C", new(0, MsQuality.Major), [null, 3, 2, 0, 1, 0]),
        new("A", new(9, MsQuality.Major), [null, 0, 2, 2, 2, 0]),
        new("G", new(7, MsQuality.Major), [3, 2, 0, 0, 0, 3]),
        new("E", new(4, MsQuality.Major), [0, 2, 2, 1, 0, 0]),
        new("D", new(2, MsQuality.Major), [null, null, 0, 2, 3, 2]),
        new("Am", new(9, MsQuality.Minor), [null, 0, 2, 2, 1, 0]),
        new("Em", new(4, MsQuality.Minor), [0, 2, 2, 0, 0, 0]),
        new("Dm", new(2, MsQuality.Minor), [null, null, 0, 2, 3, 1]),
    ];

    public static MsShape? Find(MsChord c) => OpenShapes.FirstOrDefault(s => s.ShapeChord == c);

    /// <summary>Actual sounded MIDI notes: open string + capo + shape-relative fret.</summary>
    public ImmutableArray<int> SoundedMidi(MsInstrument inst, int capo) =>
        [.. Frets.Select((f, i) => (f, i)).Where(t => t.f is not null).Select(t => inst.OpenStringMidi[t.i] + capo + t.f!.Value)];
}

public sealed record MsCorrection(int Index, MsChord Before, MsChord After, string Source);

/// <summary>
/// Minimal typed state for a progression → transpose → capo → correction → improvisation session.
/// Immutable; every action returns a new state. SOUNDING chords are authoritative; shapes are derived.
/// </summary>
public sealed record MusicalSessionState
{
    public MsInstrument Instrument { get; init; } = MsInstrument.StandardGuitar;
    public ImmutableArray<TypedFact<MsChord>> Progression { get; init; } = [];
    public int Capo { get; init; }
    public ImmutableArray<MsCorrection> Corrections { get; init; } = [];

    public static MusicalSessionState Start(IEnumerable<string> chordNames, string source = "user")
    {
        var facts = chordNames.Select(n => MsChordParser.Parse(n) is { } c
            ? TypedFact<MsChord>.Of(c, FactStatus.Observed, source)
            : TypedFact<MsChord>.Unknown($"unparseable chord '{n}'"));
        return new() { Progression = [.. facts] };
    }

    public MusicalSessionState Transpose(int semitones) => this with
    {
        Progression = [.. Progression.Select(f => f.IsKnown
            ? TypedFact<MsChord>.Of(f.Value!.Transpose(semitones), FactStatus.Derived, $"transpose {semitones:+#;-#;0}")
            : f)],
    };

    public MusicalSessionState WithCapo(int fret) =>
        fret is < 0 or > 12 ? throw new ArgumentOutOfRangeException(nameof(fret)) : this with { Capo = fret };

    /// <summary>User correction of chord at <paramref name="index"/>; supersedes and is logged.</summary>
    public MusicalSessionState Correct(int index, string chordName)
    {
        var after = MsChordParser.Parse(chordName);
        if (after is null || index < 0 || index >= Progression.Length) return this;
        var before = Progression[index].Value;
        var prog = Progression.SetItem(index, TypedFact<MsChord>.Of(after, FactStatus.UserCorrected, "user correction"));
        return this with
        {
            Progression = prog,
            Corrections = before is null ? Corrections : Corrections.Add(new(index, before, after, "user")),
        };
    }

    /// <summary>The open shape to play for sounding chord <paramref name="index"/> under the current capo; Unknown if none is catalogued.</summary>
    public TypedFact<MsShape> ShapeFor(int index)
    {
        if (index < 0 || index >= Progression.Length || !Progression[index].IsKnown)
            return TypedFact<MsShape>.Unknown("chord unknown");
        var shapeChord = Progression[index].Value!.Transpose(-Capo);
        return MsShape.Find(shapeChord) is { } s
            ? TypedFact<MsShape>.Of(s, FactStatus.Derived, $"sounding − capo {Capo}")
            : TypedFact<MsShape>.Unknown($"no catalogued open shape for pc {shapeChord.Root}/{shapeChord.Quality}");
    }

    /// <summary>Checks sounded pitch classes of the shape equal the chord's pitch classes. Unknown when no shape/chord.</summary>
    public Verdict CheckSounded(int index)
    {
        var shape = ShapeFor(index);
        if (!shape.IsKnown) return Verdict.Unknown;
        var sounded = shape.Value!.SoundedMidi(Instrument, Capo).Select(m => m % 12).Distinct().Order();
        return sounded.SequenceEqual(Progression[index].Value!.PitchClasses) ? Verdict.Pass : Verdict.Fail;
    }

    /// <summary>Pentatonic pitch classes for improvising over chord <paramref name="index"/> (minor pent for minor-family, else major pent).</summary>
    public TypedFact<ImmutableArray<int>> Improvisation(int index)
    {
        if (index < 0 || index >= Progression.Length || !Progression[index].IsKnown)
            return TypedFact<ImmutableArray<int>>.Unknown("chord unknown");
        var c = Progression[index].Value!;
        int[] steps = c.Quality is MsQuality.Minor or MsQuality.Minor7 ? [0, 3, 5, 7, 10] : [0, 2, 4, 7, 9];
        return TypedFact<ImmutableArray<int>>.Of([.. steps.Select(s => (c.Root + s) % 12).Order()], FactStatus.Derived,
            c.Quality is MsQuality.Minor or MsQuality.Minor7 ? "minor pentatonic" : "major pentatonic");
    }
}
