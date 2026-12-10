namespace GA.Business.ML.Agents.Skills;

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using GA.Core.Functional;
using GA.Domain.Core.Theory.Harmony;
using GA.Domain.Services.Chords.Parsing;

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

/// <summary>
/// What a capo change holds fixed. A capo raises every string, so the two intents differ:
/// <see cref="KeepShapes"/> keeps the fingered shapes (the sounding harmony transposes up),
/// <see cref="KeepSounding"/> keeps the sounding chords (the shapes are recomputed, sounding − capo).
/// </summary>
public enum CapoIntent { KeepShapes, KeepSounding }

/// <summary>Why a session action was refused. Refused actions never change the state.</summary>
public sealed record SessionError(string Code, string Message);

/// <summary>
/// A chord of the session: the English symbol and the canonical <see cref="Chord"/> that
/// <see cref="ChordSymbolParser"/> read from it. Pitch classes always come from the domain chord.
/// </summary>
public sealed record SessionChord(string Symbol, Chord Chord)
{
    public int RootPc => Chord.Root.PitchClass.Value;

    public ImmutableArray<int> PitchClasses => [.. Chord.Notes.Select(n => n.PitchClass.Value).Distinct().Order()];

    /// <summary>Moves the chord by <paramref name="semitones"/> (negative = down), re-read by the canonical parser. Null if it cannot be re-read.</summary>
    public SessionChord? Transpose(int semitones)
    {
        var up = ((semitones % 12) + 12) % 12;
        var flats = Symbol.Length > 1 && Symbol[1] == 'b';
        return SessionChordReader.Read(CapoSkill.TransposeChord(Symbol, up, flats));
    }
}

/// <summary>
/// Reads a chord name into a <see cref="SessionChord"/>. English symbols go straight to the canonical
/// <see cref="ChordSymbolParser"/> (case of <c>M</c> vs <c>m</c> is theirs to decide). French solfège
/// names ("sol", "mi mineur", "si bémol", "ré dièse") are only respelled to English first — this
/// class holds no quality table and no theory.
/// </summary>
public static class SessionChordReader
{
    private static readonly ChordSymbolParser Parser = new();

    private static readonly (string Name, string English)[] Solfege =
        [("sol", "G"), ("do", "C"), ("ré", "D"), ("re", "D"), ("mi", "E"), ("fa", "F"), ("la", "A"), ("si", "B")];

    private static readonly Regex Minor = new(@"\bmineur\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Major = new(@"\bmajeur\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The chord, or null when the canonical parser rejects it (the caller records an Unknown fact).</summary>
    public static SessionChord? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var english = ToEnglish(text.Trim().Replace('♯', '#').Replace('♭', 'b'));
        return Parser.TryParse(english, out var chord) && chord is not null ? new(english, chord) : null;
    }

    private static string ToEnglish(string text)
    {
        var lower = text.ToLowerInvariant();
        var match = Solfege.FirstOrDefault(s => lower.StartsWith(s.Name, StringComparison.Ordinal));
        if (match.Name is null) return text;

        var rest = text[match.Name.Length..].TrimStart();
        var accidental = "";
        while (rest.Length > 0)
        {
            if (rest.StartsWith("dièse", StringComparison.OrdinalIgnoreCase)) { accidental += "#"; rest = rest[5..]; }
            else if (rest.StartsWith("diese", StringComparison.OrdinalIgnoreCase)) { accidental += "#"; rest = rest[5..]; }
            else if (rest.StartsWith("bémol", StringComparison.OrdinalIgnoreCase)) { accidental += "b"; rest = rest[5..]; }
            else if (rest.StartsWith("bemol", StringComparison.OrdinalIgnoreCase)) { accidental += "b"; rest = rest[5..]; }
            else if (rest[0] == '#') { accidental += "#"; rest = rest[1..]; }
            else if (rest[0] == 'b' && accidental.Length == 0) { accidental += "b"; rest = rest[1..]; }
            else break;
            rest = rest.TrimStart();
        }

        rest = Major.Replace(Minor.Replace(rest, "m"), "maj");
        return match.English + accidental + rest;
    }
}

/// <summary>Guitar tuning as concrete open-string MIDI notes, low to high. Standard: E2 A2 D3 G3 B3 E4.</summary>
public sealed record MsInstrument(string Id, ImmutableArray<int> OpenStringMidi)
{
    public static MsInstrument StandardGuitar { get; } = new("guitar-standard-v1", [40, 45, 50, 55, 59, 64]);
}

/// <summary>
/// An open chord SHAPE from the existing open-chord catalogue (<see cref="BeginnerChordsSkill"/>):
/// frets relative to the nut/capo (null = muted). Sounded notes are shape + capo, never conflated.
/// </summary>
public sealed record OpenShape(string Symbol, ImmutableArray<int?> Frets)
{
    /// <summary>The catalogue's shapes, read from its "x-3-2-0-1-0" diagrams (strings low E to high e).</summary>
    public static IReadOnlyList<OpenShape> Catalog { get; } =
    [
        .. BeginnerChordsSkill.OpenChordCatalog.Select(c => new OpenShape(
            c.Name[0] + (c.Name.EndsWith("minor", StringComparison.Ordinal) ? "m" : ""),
            [.. c.Diagram.Split('-').Select(f => f == "x" ? (int?)null : int.Parse(f))])),
    ];

    /// <summary>The catalogued shape whose chord has this root and pitch-class set, or null.</summary>
    public static OpenShape? Find(SessionChord chord) =>
        Catalog.FirstOrDefault(s => SessionChordReader.Read(s.Symbol) is { } c
                                    && c.RootPc == chord.RootPc && c.PitchClasses.SequenceEqual(chord.PitchClasses));

    /// <summary>Actual sounded MIDI notes: open string + capo + shape-relative fret.</summary>
    public ImmutableArray<int> SoundedMidi(MsInstrument inst, int capo) =>
        [.. Frets.Select((f, i) => (f, i)).Where(t => t.f is not null).Select(t => inst.OpenStringMidi[t.i] + capo + t.f!.Value)];
}

public sealed record ChordCorrection(int Index, SessionChord Before, SessionChord After, string Source);

/// <summary>One capo action. <see cref="IsCorrection"/> marks a user correction of the previous capo action.</summary>
public sealed record CapoChange(int From, int To, CapoIntent Intent, bool IsCorrection, string Source);

/// <summary>
/// Typed state for a progression → transpose → capo → correction → improvisation session.
/// Immutable; every action returns a new state or a <see cref="SessionError"/> — a refused
/// action never silently succeeds. <see cref="Progression"/> holds the SOUNDING chords; shapes are
/// derived as sounding − capo.
/// </summary>
public sealed record MusicalSessionState
{
    private sealed record CapoSnapshot(ImmutableArray<TypedFact<SessionChord>> Progression, TypedFact<int> Capo);

    private CapoSnapshot? BeforeLastCapo { get; init; }

    /// <summary>Transposes and chord corrections since the last capo action. Non-zero makes a capo correction ambiguous.</summary>
    private int EditsSinceCapo { get; init; }

    public MsInstrument Instrument { get; init; } = MsInstrument.StandardGuitar;
    public ImmutableArray<TypedFact<SessionChord>> Progression { get; init; } = [];
    public TypedFact<int> CapoFact { get; init; } = TypedFact<int>.Of(0, FactStatus.Observed, "session start: no capo");
    public int Capo => CapoFact.Value;
    public ImmutableArray<CapoChange> CapoHistory { get; init; } = [];
    public ImmutableArray<ChordCorrection> Corrections { get; init; } = [];

    public static MusicalSessionState Start(IEnumerable<string> chordNames, string source = "user")
    {
        var facts = chordNames.Select(n => SessionChordReader.Read(n) is { } c
            ? TypedFact<SessionChord>.Of(c, FactStatus.Observed, source)
            : TypedFact<SessionChord>.Unknown($"unparseable chord '{n}'"));
        return new() { Progression = [.. facts] };
    }

    public Result<MusicalSessionState, SessionError> Transpose(int semitones) =>
        Progression.IsEmpty
            ? Refuse("empty-progression", "There is no progression to transpose.")
            : Result<MusicalSessionState, SessionError>.Success(this with
            {
                Progression = Shift(Progression, semitones, $"transpose {semitones:+#;-#;0}"),
                EditsSinceCapo = EditsSinceCapo + 1,
            });

    /// <summary>
    /// A capo at <paramref name="fret"/>. <see cref="CapoIntent.KeepShapes"/>: the stated chords are the
    /// shapes in hand, so the sounding harmony moves up by the capo change. <see cref="CapoIntent.KeepSounding"/>:
    /// the sounding chords stay and the shapes are recomputed.
    /// </summary>
    public Result<MusicalSessionState, SessionError> ApplyCapo(int fret, CapoIntent intent) =>
        ApplyCapo(fret, intent, isCorrection: false);

    /// <summary>
    /// The user corrects the previous capo action: it is undone, then the corrected one (fret and intent) is applied
    /// to the state it started from. Refused when there is no capo action to correct, or when a transpose or chord
    /// correction came after it (undoing would discard that change; the state is left untouched).
    /// </summary>
    public Result<MusicalSessionState, SessionError> CorrectCapo(int fret, CapoIntent intent)
    {
        if (BeforeLastCapo is not { } before)
            return Refuse("no-capo-action", "There is no capo action to correct.");
        if (EditsSinceCapo > 0)
            return Refuse("ambiguous-capo-correction",
                "The progression was transposed or corrected after the capo, so undoing the capo would discard that change. State a new capo instead.");
        var undone = this with { Progression = before.Progression, CapoFact = before.Capo };
        return undone.ApplyCapo(fret, intent, isCorrection: true);
    }

    private Result<MusicalSessionState, SessionError> ApplyCapo(int fret, CapoIntent intent, bool isCorrection)
    {
        if (fret is < 0 or > 12)
            return Refuse("invalid-capo-fret", $"A capo fret of {fret} is not valid; use 0 (none) to 12.");
        if (!Enum.IsDefined(intent))
            return Refuse("unknown-capo-intent", $"Unknown capo intent {(int)intent}; expected KeepShapes or KeepSounding.");
        if (Progression.IsEmpty)
            return Refuse("empty-progression", "There is no progression to put a capo under.");

        var delta = fret - Capo;
        var action = isCorrection ? "capo correction" : "capo";
        var source = $"{action} {Capo}→{fret} ({intent})";
        return Result<MusicalSessionState, SessionError>.Success(this with
        {
            BeforeLastCapo = new(Progression, CapoFact),
            EditsSinceCapo = 0,
            // Keep shapes: the fingered shapes stay, so sounding = shape + capo moves by the change.
            Progression = intent == CapoIntent.KeepShapes ? Shift(Progression, delta, $"{source}: sounding = shape + {fret}") : Progression,
            CapoFact = TypedFact<int>.Of(fret, isCorrection ? FactStatus.UserCorrected : FactStatus.Observed,
                isCorrection ? $"user correction: {source}" : $"user: {source}"),
            CapoHistory = CapoHistory.Add(new(Capo, fret, intent, isCorrection, source)),
        });
    }

    /// <summary>User correction of the chord at <paramref name="index"/>; supersedes and is logged. Refused on a bad index or unreadable chord.</summary>
    public Result<MusicalSessionState, SessionError> CorrectChord(int index, string chordName)
    {
        if (index < 0 || index >= Progression.Length)
            return Refuse("invalid-index", $"There is no chord {index} in a progression of {Progression.Length}.");
        if (SessionChordReader.Read(chordName) is not { } after)
            return Refuse("unparseable-chord", $"'{chordName}' is not a chord name I can read.");

        var before = Progression[index].Value;
        return Result<MusicalSessionState, SessionError>.Success(this with
        {
            Progression = Progression.SetItem(index, TypedFact<SessionChord>.Of(after, FactStatus.UserCorrected, "user correction")),
            Corrections = before is null ? Corrections : Corrections.Add(new(index, before, after, "user")),
            EditsSinceCapo = EditsSinceCapo + 1,
        });
    }

    /// <summary>The open shape to play for sounding chord <paramref name="index"/> under the current capo; Unknown if none is catalogued.</summary>
    public TypedFact<OpenShape> ShapeFor(int index)
    {
        if (index < 0 || index >= Progression.Length || !Progression[index].IsKnown)
            return TypedFact<OpenShape>.Unknown("chord unknown");
        if (Progression[index].Value!.Transpose(-Capo) is not { } shapeChord)
            return TypedFact<OpenShape>.Unknown("shape chord unreadable");
        return OpenShape.Find(shapeChord) is { } s
            ? TypedFact<OpenShape>.Of(s, FactStatus.Derived, $"sounding − capo {Capo}")
            : TypedFact<OpenShape>.Unknown($"no catalogued open shape for {shapeChord.Symbol}");
    }

    /// <summary>Checks sounded pitch classes of the shape equal the chord's pitch classes. Unknown when no shape/chord.</summary>
    public Verdict CheckSounded(int index)
    {
        var shape = ShapeFor(index);
        if (!shape.IsKnown) return Verdict.Unknown;
        var sounded = shape.Value!.SoundedMidi(Instrument, Capo).Select(m => m % 12).Distinct().Order();
        return sounded.SequenceEqual(Progression[index].Value!.PitchClasses) ? Verdict.Pass : Verdict.Fail;
    }

    /// <summary>Pentatonic pitch classes for improvising over chord <paramref name="index"/>: minor pentatonic over a minor third, else major.</summary>
    public TypedFact<ImmutableArray<int>> Improvisation(int index)
    {
        if (index < 0 || index >= Progression.Length || !Progression[index].IsKnown)
            return TypedFact<ImmutableArray<int>>.Unknown("chord unknown");
        var c = Progression[index].Value!;
        var pcs = c.PitchClasses;
        var minor = pcs.Contains((c.RootPc + 3) % 12) && !pcs.Contains((c.RootPc + 4) % 12);
        int[] steps = minor ? [0, 3, 5, 7, 10] : [0, 2, 4, 7, 9];
        return TypedFact<ImmutableArray<int>>.Of([.. steps.Select(s => (c.RootPc + s) % 12).Order()], FactStatus.Derived,
            minor ? "minor pentatonic" : "major pentatonic");
    }

    private static ImmutableArray<TypedFact<SessionChord>> Shift(ImmutableArray<TypedFact<SessionChord>> facts, int semitones, string source) =>
        [.. facts.Select(f => !f.IsKnown ? f
            : f.Value!.Transpose(semitones) is { } moved
                ? TypedFact<SessionChord>.Of(moved, FactStatus.Derived, source)
                : TypedFact<SessionChord>.Unknown($"{f.Value.Symbol} could not be re-read after {source}"))];

    private static Result<MusicalSessionState, SessionError> Refuse(string code, string message) =>
        Result<MusicalSessionState, SessionError>.Failure(new(code, message));
}
