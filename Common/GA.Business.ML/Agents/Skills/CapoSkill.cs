namespace GA.Business.ML.Agents.Skills;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Domain-backed capo skill. A capo raises every string by N semitones, so the
/// guitarist plays SHAPE = SOUNDING - N (transposed down N semitones) and the
/// listener hears SOUNDING = SHAPE + N (transposed up N semitones).
/// Three surface forms:
/// <list type="bullet">
/// <item><b>"Song is in E, what shape do I play with capo 4"</b> → C shape (E − 4st = C)</item>
/// <item><b>"I play a C shape with capo 3, what does it sound like"</b> → Eb (C + 3st)</item>
/// <item><b>"Capo on 5, song in A"</b> → E shape (A − 5st = E)</item>
/// </list>
/// Zero LLM calls — pure pitch-class arithmetic. Confidence = 1.0.
/// </summary>
/// <remarks>
/// Built 2026-05-14 to close BACKLOG dealbreaker #3 (capo). Tier-1 deterministic
/// per <c>docs/plans/2026-05-13-skills-domain-backed-refactor-plan.md</c>.
/// Spelling preference: pick the enharmonic that matches the user's input
/// side (sharps stay sharp, flats stay flat) — see <see cref="SpellPc"/>.
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("Capo", "fretboard")]
public sealed class CapoSkill(ILogger<CapoSkill> logger) : IOrchestratorSkill
{
    public string Name => "Capo";
    public string Description =>
        "Answers capo questions: given a sounding key and capo fret, what shape " +
        "does the guitarist play? Given a played shape and capo fret, what does " +
        "it sound like? Pure semitone arithmetic — no LLM call.";

    public IReadOnlyList<string> ExamplePrompts =>
    [
        "What shape do I play in E with capo 4",
        "Song is in E, what chord shape with capo on 4",
        "Capo on 3, song in G, what shape",
        "I play a C shape with capo 3 — what does it sound like",
        "What does a G shape sound like with capo 2",
        "Capo on 5, song in A",
        "If I capo on 2 and play an Em shape, what's the sounding chord",
        "What's the sounding key if I play in G with capo on 5",
        "Capo 7, D shape — sounding chord",
        "What chord shape for B major with capo 4",
        // The capo instead of a transposition (2026-12-01 session: routed to voicing or to an LLM agent).
        "Could I keep the same chord shapes with a capo instead? Which fret?",
        "Which fret should the capo go on so I can keep my open shapes?",
    ];

    public bool CanHandle(string message) => false;  // semantic-routing only

    /// <summary>"And a C shape?" after a capo question is answered from the history.</summary>
    public bool ResolvesFollowUps => true;

    // Pattern A: "<sounding>, capo <N>" or "capo <N>, <sounding>" → what SHAPE
    // The "shape" keyword (or sounding-key + capo without a shape token) implies
    // the user wants the played-side answer.
    private static readonly Regex SoundingToShape =
        new(@"(?:song\s+(?:is\s+)?in\s+|key\s+(?:is\s+|of\s+)?|in\s+)(?<key>[A-Ga-g][b#♭♯]?)(?:\s+(?<qual>major|minor|maj|min))?\b[^.?!]*?" + CapoFret("n") +
            @"|" +
            CapoFret("n2") + @"[^.?!]*?(?:song\s+(?:is\s+)?in\s+|key\s+(?:is\s+|of\s+)?|in\s+)(?<key2>[A-Ga-g][b#♭♯]?)(?:\s+(?<qual2>major|minor|maj|min))?\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Pattern B: "<shape> shape with capo <N>" → SOUNDING
    // Shape-side anchor: "<note> shape" or "play a <note> shape" or "<note>m shape"
    private static readonly Regex ShapeToSounding =
        new(@"\b(?:play(?:ing)?\s+(?:a\s+|an\s+)?)?(?<shape>[A-Ga-g][b#♭♯]?m?)\s+shape\b[^.?!]*?" + CapoFret("n") +
            @"|" +
            CapoFret("n2") + @"[^.?!]*?\b(?:play(?:ing)?\s+(?:a\s+|an\s+)?)?(?<shape2>[A-Ga-g][b#♭♯]?m?)\s+shape\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The capo fret as people write it: "capo 3", "capo on 3", "capo on fret 3", "capo at fret 5",
    // "capo on the 2nd fret" (issue #888: "capo on fret 3" used to read as no fret at all).
    private static string CapoFret(string group) =>
        @"\bcapo\s+(?:(?:on|at)\s+)?(?:the\s+)?(?:fret\s+)?(?<" + group + @">\d{1,2})(?:st|nd|rd|th)?\b";

    /// <summary>Which enharmonic spelling the user's own note names ask for, if any.</summary>
    private enum Spelling { KeySignature, Sharps, Flats }

    // A key named without an accidental preference gets the spelling of its key signature, the way
    // a chart names it: Bb major (2 flats) rather than A# major (10 sharps). F# keeps sharps (6 vs 6),
    // and the minor keys follow their own signatures (C#m, G#m, but Ebm and Bbm).
    private static readonly string[] MajorKeyNames =
        ["C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B"];

    private static readonly string[] MinorKeyNames =
        ["C", "C#", "D", "Eb", "E", "F", "F#", "G", "G#", "A", "Bb", "B"];

    private static readonly string[] SharpNames =
        ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    private static readonly string[] FlatNames =
        ["C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B"];

    public Task<AgentResponse> ExecuteAsync(string message, CancellationToken cancellationToken = default) =>
        Task.FromResult(Answer(message));

    /// <summary>
    /// Answers an elliptical follow-up ("And a C shape?", "What about capo 4?") by taking the
    /// argument it leaves out from the previous capo question in <paramref name="history"/>.
    /// A follow-up about a progression stated earlier is transposed (<see cref="AnswerProgressionFollowUp"/>).
    /// A message that is none of these still declines.
    /// </summary>
    public Task<AgentResponse> ExecuteAsync(
        string message,
        IReadOnlyList<ChatHistoryTurn> history,
        CancellationToken cancellationToken = default)
    {
        var direct = Answer(message);
        if (!direct.Declined) return Task.FromResult(direct);

        if (LastCapoQuestion(history) is { } previous && Complete(message ?? string.Empty, previous) is { } completed)
            return Task.FromResult(Answer(completed));

        var text = message ?? string.Empty;
        return Task.FromResult(
            AnswerCapoCorrection(text, history)
            ?? AnswerReplacement(text, history)
            ?? AnswerWhichFret(text, history)
            ?? AnswerProgressionFollowUp(text, history)
            ?? AskCapoIntent(text)
            ?? direct);
    }

    // ── Typed capo continuation (#993) ──────────────────────────────────────────────────────────
    // A capo statement ("I play the shapes G Em C D with a capo on fret 2") is replayed from the
    // conversation's own history into a MusicalSessionState, so a later correction ("the capo is on
    // fret 3, not 2") applies to the chords stated earlier. No store of its own: the history is the state.

    private static readonly Regex CapoCorrectionMarker =
        new(@"\bcorrection\b|\bI\s+meant\b|\bnot\s+(?:on\s+)?(?:fret\s+)?\d{1,2}\b|\bpas\s+(?:(?:en|sur|à)\s+)?(?:la\s+)?(?:(?:case|frette)\s+)?\d{1,2}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StatedCapoFret =
        new(@"\bcapo\s+(?:(?:is|should\s+be|goes)\s+)?(?:(?:on|at)\s+)?(?:the\s+)?(?:fret\s+)?(?<n>\d{1,2})(?:st|nd|rd|th)?\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NamesShapes =
        new(@"\bshapes?\b|\bI\s+play\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "Replace the shapes with G Am C D", "Remplace les formes par G Am C D": a stated progression that
    // takes the place of the earlier one, with no capo fret of its own.
    private static readonly Regex ReplacementMarker =
        new(@"\b(?:replace|swap|change|switch)\b|\b(?:remplace|remplacer|change|changer|échange|echange)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A sentence that asks, supposes or negates is read-only: it never updates the session state (#995).
    private static readonly Regex SentenceBreak = new(@"(?<=[.!?;])\s+", RegexOptions.Compiled);

    private const string InterrogativeWords = @"what|how|which|why|can|could|would|should|does|do|is|are|will|quel\w*|comment|pourquoi|est-ce|peux|pourrais|que|qu['’]est-ce";

    private static readonly Regex InterrogativeStart =
        new(@"^\W*(?:" + InterrogativeWords + @")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "I play G Em C D with a capo on fret 2, what chords sound?": the comma that opens a question ends the statement.
    private static readonly Regex QuestionClauseBreak =
        new(@",\s+(?=(?:" + InterrogativeWords + @")\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Hypothetical =
        new(@"\b(?:if|suppose|supposing|imagine|assuming|hypothetically)\b|\bet\s+si\b|\bsi\s+(?:je|on|tu|nous|vous|il|elle|j['’])|\b(?:supposons|imaginons)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NegatedUpdate =
        new(@"\b(?:don['’]?t|do\s+not|doesn['’]?t|didn['’]?t|never|not|won['’]?t|shouldn['’]?t|no\s+need\s+to)(?:\s+\w+){0,3}?\s+(?:replac|swap|chang|switch)\w*" +
            @"|\b(?:ne|n['’])\s*(?:\w+\s+){0,2}?(?:remplace|chang|[ée]chang)\w*\s+pas\b|\bne\s+pas\s+(?:remplacer|changer|[ée]changer)\b" +
            @"|\b(?:remplace|remplacer|change|changer|[ée]change|[ée]changer)\s+pas\b", // spoken French drops "ne"
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The sentences of <paramref name="text"/> that affirm something: not a question, not a supposition, not a
    /// negated instruction. Only these may update the musical state, live or in replay, so the two cannot diverge.
    /// "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?" affirms its first sentence.
    /// </summary>
    private static string Affirmed(string text) =>
        string.Join(' ', SentenceBreak.Split(text ?? string.Empty).SelectMany(s => QuestionClauseBreak.Split(s)).Where(sentence =>
            !sentence.TrimEnd().EndsWith('?') && !InterrogativeStart.IsMatch(sentence)
            && !Hypothetical.IsMatch(sentence) && !NegatedUpdate.IsMatch(sentence)));

    // French frets are read by the same FrenchFret parser the other capo answers use (#992).
    private static int? StatedFret(string text) =>
        StatedCapoFret.Match(FrenchForms(text)) is { Success: true } m ? ParseFret(m.Groups["n"].Value) : null;

    // What the stated chords are: the shapes in hand, or the chords to hear. Null when the text says neither.
    private static CapoIntent? IntentOf(string text) =>
        KeepsTheKey.IsMatch(FrenchForms(text)) ? CapoIntent.KeepSounding
        : NamesShapes.IsMatch(FrenchForms(text)) ? CapoIntent.KeepShapes
        : null;

    private static IReadOnlyList<string> StatedProgression(string text) =>
        KeyIdentificationSkill.LongestChordRun(text) is { Count: >= 2 } run ? run : [];

    /// <summary>
    /// "Correction: the capo is on fret 3, not 2" applies to the progression and capo stated earlier in the
    /// conversation. Without them, or when the earlier statement never said whether its chords were shapes
    /// or sounding chords, it asks instead of guessing. Null when the message is not a capo correction.
    /// </summary>
    private AgentResponse? AnswerCapoCorrection(string message, IReadOnlyList<ChatHistoryTurn> history)
    {
        message = Affirmed(message);
        if (!CapoCorrectionMarker.IsMatch(message) || StatedFret(message) is not { } fret) return null;

        // The correction names its own chords ("... The shapes are G Am C D."): they are a fresh statement under the corrected
        // fret, read exactly as the replay reads it. Without a word on their role it asks; it never inherits one.
        if (StatedProgression(message) is { Count: > 0 } named)
        {
            if (IntentOf(message) is not { } namedIntent)
                return Clarify($"Are {string.Join(" ", named)} the shapes you finger with the capo on fret {fret}, or the chords you want to hear? I get opposite answers from the two, so I won't guess.");
            return MusicalSessionState.Start(named).ApplyCapo(fret, namedIntent).Match(
                s => AnswerFromState(s, $"Capo corrected to fret {fret} with the chords you named."),
                e => Clarify($"I can't apply that correction: {e.Message}"));
        }

        var (state, intent) = ReplayCapoState(history);

        if (state is null)
            return Clarify($"I don't have the chords the capo applies to. Which chords are you playing, and are they the shapes you finger or the chords you want to hear? Then I can put the capo on fret {fret}.");

        var corrected = state.CorrectCapo(fret, IntentOf(message) ?? intent!.Value);
        return corrected.Match(
            s => AnswerFromState(s, $"Capo corrected from fret {state.Capo} to fret {fret}."),
            e => Clarify($"I can't apply that correction: {e.Message}"));
    }

    /// <summary>
    /// A progression stated with no capo statement of its own ("Replace the shapes with G Am C D") that has
    /// a capo already in force in the conversation: accepted under that capo and answered. Null when the
    /// message is not such a replacement, or there is no earlier capo progression to replace, so a standalone
    /// chord list or an unrelated question is never taken.
    /// </summary>
    private AgentResponse? AnswerReplacement(string message, IReadOnlyList<ChatHistoryTurn> history)
    {
        if (ReplacementOf(message) is not { Count: > 0 } chords) return null;
        if (ReplayCapoState(history).State is not { } earlier) return null;

        if (IntentOf(Affirmed(message)) is not { } intent)
            return Clarify($"Are {string.Join(" ", chords)} the shapes you finger under the capo on fret {earlier.Capo}, or the chords you want to hear? I get opposite answers from the two, so I won't guess.");

        return MusicalSessionState.Start(chords).ApplyCapo(earlier.Capo, intent).Match(
            s => AnswerFromState(s, $"Chords replaced; the capo stays on fret {earlier.Capo}."),
            e => Clarify($"I can't apply that replacement: {e.Message}"));
    }

    // The one acceptance rule for a replacement, shared by the live turn and the history replay so they cannot
    // diverge: a replacement verb, a chord run, and no capo fret of its own. A question that merely mentions
    // chords ("What are the voicing shapes for G Am C D?") is not a replacement and never updates the state.
    private static IReadOnlyList<string>? ReplacementOf(string text) =>
        Affirmed(text) is var affirmed && ReplacementMarker.IsMatch(affirmed) && StatedFret(affirmed) is null
        && StatedProgression(affirmed) is { Count: > 0 } run ? run : null;

    // Replays the user's earlier capo statements, corrections and replacements into a MusicalSessionState.
    private static (MusicalSessionState? State, CapoIntent? Intent) ReplayCapoState(IReadOnlyList<ChatHistoryTurn> history)
    {
        MusicalSessionState? state = null;
        var intent = (CapoIntent?)null;
        foreach (var turn in history.Where(t => t.Role.Equals("user", StringComparison.OrdinalIgnoreCase)))
        {
            var content = Affirmed(turn.Content); // questions, suppositions and negations never update the state
            var statedFret = StatedFret(content);
            if (StatedProgression(content) is { Count: > 0 } chords)
            {
                // A progression without a fret replaces the chords under the capo already in force; without a
                // capo to anchor it, it says nothing about one. If its intent is unclear the state is dropped, so
                // the correction asks instead of resurrecting the earlier chords.
                if (statedFret is null && (state is null || ReplacementOf(content) is null)) continue;
                var stated = statedFret ?? state!.Capo;
                intent = IntentOf(content);
                state = intent is { } i
                    ? MusicalSessionState.Start(chords).ApplyCapo(stated, i).Match<MusicalSessionState?>(s => s, _ => null)
                    : null;
            }
            else if (statedFret is { } correctedFret && state is not null && CapoCorrectionMarker.IsMatch(content))
            {
                var applied = IntentOf(content) ?? intent!.Value;
                var corrected = state.CorrectCapo(correctedFret, applied);
                if (corrected.IsSuccess)
                {
                    state = corrected.GetValueOrDefault();
                    intent = applied; // a successfully applied correction's intent is the one in force for the next
                }
            }
        }

        return (state, intent);
    }

    /// <summary>
    /// A progression and a capo fret with no word on whether the chords are shapes or sounding chords:
    /// the two intents give opposite answers, so ask. Null when the message is not such a statement.
    /// </summary>
    private AgentResponse? AskCapoIntent(string message)
    {
        if (StatedFret(message) is not { } fret || StatedProgression(message) is not { Count: > 0 } chords || IntentOf(message) is not null)
            return null;

        return Clarify($"Are {string.Join(" ", chords)} the shapes you finger with the capo on fret {fret}, or the chords you want to hear? I get opposite answers from the two, so I won't guess.");
    }

    private AgentResponse AnswerFromState(MusicalSessionState state, string note)
    {
        var sounding = Respell([.. state.Progression.Select(f => f.Value?.Symbol ?? "?")]);
        var shapes = Respell([.. state.Progression.Select(f => f.Value?.Transpose(-state.Capo)?.Symbol ?? "?")]);
        var soundingList = string.Join(" – ", sounding);
        var shapeList = string.Join(" – ", shapes);
        var fret = state.Capo;
        var text = $"With a capo on fret **{fret}**, the shapes **{shapeList}** sound as **{soundingList}**. {note}";
        var response = Result(text, $"capo(fret {fret}: shapes {shapeList} → {soundingList})");
        return response with { Assumptions = [$"Progression and capo taken from the conversation; {note}"] };
    }

    // Flats when the key of the chords calls for them (the same rule the other capo answers use).
    private static IReadOnlyList<string> Respell(IReadOnlyList<string> chords)
    {
        var key = GA.Domain.Services.Tonal.KeyIdentificationService.Identify(chords).FirstOrDefault();
        var minorKey = key?.Key.EndsWith("minor", StringComparison.OrdinalIgnoreCase) == true;
        var useFlats = key is not null && TryParseRoot(key.Key.Split(' ')[0], out var pc, out _)
                       && (minorKey ? pc is 2 or 7 or 0 or 5 or 10 or 3 : pc is 5 or 10 or 3 or 8 or 1);
        return [.. chords.Select(c => TransposeChord(c, 0, useFlats) ?? c)];
    }

    private AgentResponse Clarify(string text) => new()
    {
        AgentId    = AgentIds.Theory,
        Result     = text,
        Confidence = 1.0f,
        Evidence   = ["Source: CapoSkill (asked instead of guessing)"],
    };

    // "Which fret?", "what fret should the capo go on", "where do I put the capo".
    private static readonly Regex AsksWhichFret =
        new(@"\b(?:which|what)\s+fret\b|\bwhere\s+(?:do|should)\s+I\s+(?:put|place)\s+(?:the\s+|a\s+|my\s+)?capo\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // An upward transposition: "up a whole step", "up 3 semitones", "up a fourth", "up a minor third".
    private static readonly Regex UpBy =
        new(@"\bup\s+(?:by\s+)?(?:a\s+|an\s+|one\s+)?(?:(?<n>\d{1,2})\s+(?:semitones?|half[-\s]?steps?|frets?)" +
            @"|(?<step>whole[-\s]?step|whole[-\s]?tone|tone|half[-\s]?step|semitone)" +
            @"|(?:(?<qual>minor|major|perfect)\s+)?(?<degree>second|third|fourth|fifth|sixth|seventh))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A downward transposition: "down a whole step", "down 3 semitones", "down a fourth".
    private static readonly Regex DownBy =
        new(@"\bdown\s+(?:by\s+)?(?:a\s+|an\s+|one\s+)?(?:\d{1,2}\s+(?:semitones?|half[-\s]?steps?|frets?)" +
            @"|whole[-\s]?step|whole[-\s]?tone|tone|half[-\s]?step|semitone|octave" +
            @"|(?:(?:minor|major|perfect)\s+)?(?:second|third|fourth|fifth|sixth|seventh))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A transposition to a key: "to Bb", "into the key of A".
    private static readonly Regex ToKey =
        new(@"\b(?:to|into)\s+(?:the\s+key\s+of\s+)?(?<root>[A-G][#b♯♭]?)(?![\p{L}\p{N}#♯♭])", RegexOptions.Compiled);

    private static readonly Regex ChordListAnd = new(@"\s+(?:and|&)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// "Could I keep the G, C and D shapes with a capo instead? Which fret?" after a transposition
    /// up ("Transpose G C D up a whole step", "... to Bb"): the capo fret is the transposition's
    /// interval, and the shapes sound as the transposed chords. Null when the question names a
    /// fret, asks no fret, or the latest transposition of the conversation is not upward: a capo
    /// only raises, so a request corrected downward ("... down a whole step", "... down a whole
    /// step to F") has no capo answer, whatever an earlier request asked.
    /// </summary>
    private AgentResponse? AnswerWhichFret(string message, IReadOnlyList<ChatHistoryTurn> history)
    {
        if (FretIn(message) is not null || !AsksWhichFret.IsMatch(message)) return null;

        var current = ChordsIn(message);
        IReadOnlyList<string> turns = [message, .. history
            .Where(t => t.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Content)
            .Reverse()];
        foreach (var text in turns)
        {
            var shapes = current.Count >= 2 ? current : ChordsIn(text);
            if (shapes.Count < 2) continue;
            if (DownBy.IsMatch(text)) return null;
            if (SemitonesUp(text, shapes) is not { } n) continue;
            return CapoForTransposition(shapes, n);
        }
        return null;
    }

    private static IReadOnlyList<string> ChordsIn(string text) =>
        KeyIdentificationSkill.LongestChordRun(ChordListAnd.Replace(text, " "));

    private static int? SemitonesUp(string text, IReadOnlyList<string> shapes)
    {
        if (UpBy.Match(text) is { Success: true } up)
        {
            if (up.Groups["n"].Success) return int.Parse(up.Groups["n"].Value) is var n and >= 1 and <= 11 ? n : null;
            if (up.Groups["step"].Success) return up.Groups["step"].Value.StartsWith("whole", StringComparison.OrdinalIgnoreCase)
                                                  || up.Groups["step"].Value.Equals("tone", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            var minor = up.Groups["qual"].Value.Equals("minor", StringComparison.OrdinalIgnoreCase);
            return up.Groups["degree"].Value.ToLowerInvariant() switch
            {
                "second" => minor ? 1 : 2,
                "third" => minor ? 3 : 4,
                "fourth" => 5,
                "fifth" => 7,
                "sixth" => minor ? 8 : 9,
                "seventh" => minor ? 10 : 11,
                _ => null,
            };
        }

        if (ToKey.Match(text) is not { Success: true } to || !TryParseRoot(to.Groups["root"].Value, out var target, out _)) return null;
        // "to Bb" names the key the shapes' key moves to.
        var key = GA.Domain.Services.Tonal.KeyIdentificationService.Identify(shapes).FirstOrDefault();
        if (key is null || !TryParseRoot(key.Key.Split(' ')[0], out var from, out _)) return null;
        var semitones = ((target - from) % 12 + 12) % 12;
        return semitones == 0 ? null : semitones;
    }

    private AgentResponse? CapoForTransposition(IReadOnlyList<string> shapes, int n)
    {
        var key = GA.Domain.Services.Tonal.KeyIdentificationService.Identify(shapes).FirstOrDefault();
        var minorKey = key?.Key.EndsWith("minor", StringComparison.OrdinalIgnoreCase) == true;
        int? keyPc = key is not null && TryParseRoot(key.Key.Split(' ')[0], out var kpc, out _) ? (kpc + n) % 12 : null;
        var useFlats = keyPc is { } pc && (minorKey ? pc is 2 or 7 or 0 or 5 or 10 or 3 : pc is 5 or 10 or 3 or 8 or 1);
        var sounding = shapes.Select(s => TransposeChord(s, n, useFlats)).ToList();
        if (sounding.Any(s => s is null)) return null;

        var shapeList = string.Join(" – ", shapes);
        var soundingList = string.Join(" – ", sounding);
        var sb = new StringBuilder();
        sb.AppendLine($"Yes: put the capo on fret **{n}** and keep the **{shapeList}** shapes. They sound as **{soundingList}**, the transposed chords.");
        sb.AppendLine();
        sb.Append($"The capo raises every string by {n} semitone{(n == 1 ? "" : "s")}, the same interval as the transposition.");
        if (n > 7) sb.Append(" That is high on the neck, where the shapes get cramped; most players stop around fret 7.");
        sb.AppendLine();
        var response = Result(sb.ToString(), $"capo(fret {n}: shapes {shapeList} → {soundingList})");
        return response with { Assumptions = [$"Transposition taken from the conversation: {shapeList} up {n} semitone{(n == 1 ? "" : "s")}."] };
    }

    // The latest complete capo question of the conversation. Earlier follow-ups are resolved in
    // order, so "What about capo 4?" then "And a C shape?" asks about a C shape on fret 4.
    private string? LastCapoQuestion(IReadOnlyList<ChatHistoryTurn> history)
    {
        string? question = null;
        foreach (var turn in history)
        {
            if (!string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Answer(turn.Content).Declined) question = turn.Content;
            else if (question is not null && Complete(turn.Content, question) is { } completed) question = completed;
        }

        return question;
    }

    // Rewrites a follow-up that names only a shape or only a capo fret as a complete question,
    // taking the other argument from the previous question. Null when it names neither or both,
    // or when it is a question of its own rather than a fragment.
    private static string? Complete(string followUp, string previous)
    {
        followUp = FrenchForms(followUp);
        previous = FrenchForms(previous);
        var fret = FretOnly.Match(followUp);
        var shape = ShapeOnly.Match(followUp);
        if (shape.Success == fret.Success) return null;
        if (!IsFragment(followUp, shape.Success ? shape : fret)) return null;

        if (shape.Success)
        {
            var previousFret = FretOnly.Match(previous);
            return previousFret.Success
                ? $"{shape.Groups["shape"].Value} shape with capo {previousFret.Groups["n"].Value}"
                : null;
        }

        return FretOnly.Replace(previous, $"capo {fret.Groups["n"].Value}", 1);
    }

    // An elliptical follow-up is the changed argument plus a few linking words ("And a C shape?",
    // "What about capo 4?"). With the argument removed, a question of its own still carries its
    // own predicate ("Can I use ... on a 12-string?", "How do I finger a ...?"), so it keeps more
    // words than a fragment does.
    private const int MaxFragmentWords = 4;

    private static bool IsFragment(string followUp, Match argument)
    {
        var rest = followUp.Remove(argument.Index, argument.Length);
        var words = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Count(word => word.Any(char.IsLetterOrDigit));
        return words <= MaxFragmentWords;
    }

    private static readonly Regex FretOnly = new(CapoFret("n"), RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShapeOnly =
        new(@"\b(?<shape>[A-Ga-g][b#♭♯]?m?)\s+shape\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // French shapes: "forme de mi mineur", "forme d'accord de sol ouvert", "forme de si bémol".
    private static readonly Regex FrenchShape =
        new(@"\bforme\s+(?:d['’]accord\s+)?de\s+(?<note>do|ré|re|mi|fa|sol|la|si)(?:\s+(?<acc>dièse|diese|bémol|bemol)|(?<acc>[#♯b♭]))?(?:\s+(?<min>mineur|majeur))?(?:\s+ouverte?)?(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // French frets: "capodastre en case 3", "capo sur la 2e case", "un capo en frette 1".
    private static readonly Regex FrenchFret =
        new(@"\bcapo(?:dastre)?\s+(?:(?:est|soit)\s+)?(?:(?:en|sur|à)\s+)?(?:la\s+)?(?:(?:case|frette)\s+(?<n>\d{1,2})|(?<n>\d{1,2})(?:e|ème|eme|re|ère)?(?:\s+(?:case|frette))?)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "formes" (plural only: the singular "forme de mi" is FrenchShape's), "je joue", "même tonalité", "sonne(nt)".
    private static readonly Regex FrenchIntentWords =
        new(@"\bm[êe]mes?\s+formes\b|\bformes\b|\bje\s+joue\b|\bm[êe]me\s+tonalit[ée]\b|\bsonn\w*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Rewrites French shapes and capo frets in the English forms the patterns read.</summary>
    private static string FrenchForms(string message)
    {
        var text = FrenchFret.Replace(message, m => $"capo {m.Groups["n"].Value}");
        // Intent words: "les formes G Em C D" / "je joue" / "même tonalité" read as their English counterparts.
        text = FrenchIntentWords.Replace(text, m => m.Value.ToLowerInvariant() switch
        {
            var v when v.StartsWith("je") => "I play",
            var v when v.StartsWith("son") => "sound",
            var v when v.Contains("tonalit") => "same key",
            var v when v.StartsWith("m") => "same shapes",
            _ => "shapes",
        });
        return FrenchShape.Replace(text, m =>
        {
            var letter = m.Groups["note"].Value.ToLowerInvariant() switch
            {
                "do" => "C", "ré" or "re" => "D", "mi" => "E", "fa" => "F", "sol" => "G", "la" => "A", _ => "B",
            };
            var acc = m.Groups["acc"].Value.ToLowerInvariant() switch
            {
                "" => "", "dièse" or "diese" or "#" or "♯" => "#", _ => "b",
            };
            var minor = m.Groups["min"].Value.Equals("mineur", StringComparison.OrdinalIgnoreCase) ? "m" : "";
            return $"{letter}{acc}{minor} shape";
        });
    }

    private AgentResponse Answer(string? message)
    {
        var msg = FrenchForms(message ?? string.Empty);

        // Shape→sounding first: more specific (contains "shape" keyword)
        if (ShapeToSounding.Match(msg) is { Success: true } mShape)
        {
            var shapeRaw = (mShape.Groups["shape"].Success ? mShape.Groups["shape"].Value : mShape.Groups["shape2"].Value).Trim();
            var nRaw = mShape.Groups["n"].Success ? mShape.Groups["n"].Value : mShape.Groups["n2"].Value;
            return AnswerShapeToSounding(shapeRaw, ParseFret(nRaw), ShapeSpelling(shapeRaw, msg));
        }
        if (SoundingToShape.Match(msg) is { Success: true } mSound)
        {
            var keyRaw = (mSound.Groups["key"].Success ? mSound.Groups["key"].Value : mSound.Groups["key2"].Value).Trim();
            var nRaw = mSound.Groups["n"].Success ? mSound.Groups["n"].Value : mSound.Groups["n2"].Value;
            var qualRaw = mSound.Groups["qual"].Success ? mSound.Groups["qual"].Value
                        : mSound.Groups["qual2"].Success ? mSound.Groups["qual2"].Value
                        : string.Empty;
            var isMinor = qualRaw.StartsWith("min", StringComparison.OrdinalIgnoreCase);
            return AnswerSoundingToShape(NormalizeKey(keyRaw), ParseFret(nRaw), isMinor, KeySpelling(keyRaw));
        }

        return CannotHandle();
    }

    private static readonly Regex AnyCapoFret = new(CapoFret("n"), RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A follow-up about a progression stated earlier ("I'm working on a song that uses G D Em C."
    /// then "If I put a capo on the 2nd fret and keep the same shapes, what key does it sound in?")
    /// transposes that progression. The fret comes from this message or, failing that, from the
    /// latest user turn that names one ("What chord names would I play without a capo?").
    /// Null when the conversation names no progression or fret, or the question gives no direction.
    /// </summary>
    private AgentResponse? AnswerProgressionFollowUp(string message, IReadOnlyList<ChatHistoryTurn> history)
    {
        // The accepted state is read from the ORIGINAL turns: "Si je joue…" must be classified as a supposition
        // before FrenchForms rewrites "je joue" to "I play". Only the raw-history fallback below reads rewritten text.
        var accepted = ReplayCapoState(history).State;
        message = FrenchForms(message);
        history = [.. history.Select(t => t with { Content = FrenchForms(t.Content) })];
        var fret = FretIn(message);
        // Chords named in this question win over the earlier ones.
        IReadOnlyList<string> shapes = KeyIdentificationSkill.LongestChordRun(message) is { Count: >= 2 } current ? current : [];

        // The accepted capo state (never a question, supposition or negation, #995) answers what this question
        // leaves out. Without one, the earlier turns are scanned as before.
        if (accepted is not null && accepted.Progression.Any(f => f.Value is null)) accepted = null;
        if (accepted is not null)
        {
            fret ??= accepted.Capo;
            if (shapes.Count == 0)
                shapes = KeepsTheKey.IsMatch(message)
                    ? [.. accepted.Progression.Select(f => f.Value!.Symbol)]                       // sounding chords stay
                    : Respell([.. accepted.Progression.Select(f => f.Value!.Transpose(-accepted.Capo)?.Symbol ?? "?")]); // shapes in hand
        }
        else
        {
            for (var i = history.Count - 1; i >= 0; i--)
            {
                if (!history[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase)) continue;
                fret ??= FretIn(history[i].Content);
                if (shapes.Count == 0 && KeyIdentificationSkill.LongestChordRun(history[i].Content) is { Count: >= 2 } run)
                    shapes = run;
            }
        }
        if (fret is not { } n || n is < 1 or > 12 || shapes.Count == 0 || shapes.Contains("?")) return null;

        // Which way the question goes: the shapes that keep the song's key (down), or what the
        // shapes sound like (up). With neither, the skill does not guess.
        if (KeepsTheKey.IsMatch(message)) return AnswerShapesKeepingTheKey(shapes, n);
        if (!AsksTheSound.IsMatch(message)) return null;

        var key = GA.Domain.Services.Tonal.KeyIdentificationService.Identify(shapes).FirstOrDefault();
        var minorKey = key?.Key.EndsWith("minor", StringComparison.OrdinalIgnoreCase) == true;
        int? keyPc = key is not null && TryParseRoot(key.Key.Split(' ')[0], out var kpc, out _) ? (kpc + n) % 12 : null;
        var useFlats = keyPc is { } pc && (minorKey ? pc is 2 or 7 or 0 or 5 or 10 or 3 : pc is 5 or 10 or 3 or 8 or 1);
        var sounding = shapes.Select(s => TransposeChord(s, n, useFlats)).ToList();
        if (sounding.Any(s => s is null)) return null;

        var shapeList = string.Join(" – ", shapes);
        var soundingList = string.Join(" – ", sounding);
        var sb = new StringBuilder();
        sb.Append($"With a capo on fret **{n}**, the shapes **{shapeList}** sound as **{soundingList}**");
        if (keyPc is { } soundingKeyPc)
        {
            var keyName = (minorKey ? MinorKeyNames : MajorKeyNames)[soundingKeyPc];
            sb.Append($", so the song sounds in **{keyName} {(minorKey ? "minor" : "major")}**");
        }
        sb.AppendLine(".");
        sb.AppendLine();
        sb.AppendLine($"Without a capo, play **{soundingList}** to sound the same. The capo raises every string by {n} semitone{(n == 1 ? "" : "s")}, so each chord moves up by the same amount.");
        var response = Result(sb.ToString(), $"capo(fret {n}: {shapeList} → {soundingList})");
        return response with { Assumptions = [$"Progression taken from an earlier turn: {string.Join(" ", shapes)}."] };
    }

    // "to keep it in the same key", "stay in the original key": the earlier chords are what the
    // song sounds like, and the answer is the shapes to play under the capo.
    private static readonly Regex KeepsTheKey =
        new(@"\b(?:same|original)\s+key\b|\b(?:keep|stay)\s+(?:it\s+|the\s+song\s+)?in\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "what does it sound like", "the same shapes", "without a capo": the earlier chords are the
    // shapes, and the answer is how they sound.
    private static readonly Regex AsksTheSound =
        new(@"\bsound|\bsame\s+shapes?\b|\bwithout\s+(?:a\s+|the\s+)?capo\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private AgentResponse? AnswerShapesKeepingTheKey(IReadOnlyList<string> sounding, int n)
    {
        var key = GA.Domain.Services.Tonal.KeyIdentificationService.Identify(sounding).FirstOrDefault();
        var minorKey = key?.Key.EndsWith("minor", StringComparison.OrdinalIgnoreCase) == true;
        int? shapeKeyPc = key is not null && TryParseRoot(key.Key.Split(' ')[0], out var kpc, out _) ? ((kpc - n) % 12 + 12) % 12 : null;
        var useFlats = shapeKeyPc is { } pc && (minorKey ? pc is 2 or 7 or 0 or 5 or 10 or 3 : pc is 5 or 10 or 3 or 8 or 1);
        var shapes = sounding.Select(s => TransposeChord(s, 12 - n, useFlats)).ToList();
        if (shapes.Any(s => s is null)) return null;

        var soundingList = string.Join(" – ", sounding);
        var shapeList = string.Join(" – ", shapes);
        var keyPart = key is null ? $"**{soundingList}**" : $"**{key.Key}**";
        var sb = new StringBuilder();
        sb.AppendLine($"To keep the song in {keyPart} with a capo on fret **{n}**, play the shapes **{shapeList}**.");
        sb.AppendLine();
        sb.AppendLine($"The capo raises every string by {n} semitone{(n == 1 ? "" : "s")}, so each shape sits {n} semitone{(n == 1 ? "" : "s")} below the chord you hear: {sounding[0]} − {n} = {shapes[0]}.");
        var response = Result(sb.ToString(), $"capo(fret {n}: sounding {soundingList} → shapes {shapeList})");
        return response with { Assumptions = [$"Sounding progression taken from the conversation: {string.Join(" ", sounding)}."] };
    }

    private static int? FretIn(string text) =>
        AnyCapoFret.Match(text ?? string.Empty) is { Success: true } m ? ParseFret(m.Groups["n"].Value) : null;

    /// <summary>Moves a chord symbol's root (and slash bass) up <paramref name="semitones"/>; the suffix is kept.</summary>
    internal static string? TransposeChord(string chord, int semitones, bool flats)
    {
        // A slash is a bass separator only when what follows is exactly a note name ("C/E"); in "C6/9" it is part of the quality.
        var slash = chord.LastIndexOf('/');
        if (slash >= 0 && !IsNoteName(chord[(slash + 1)..])) slash = -1;
        var main = slash < 0 ? chord : chord[..slash];
        var moved = MoveRoot(main, semitones, flats);
        if (moved is null || slash < 0) return moved;
        var bass = MoveRoot(chord[(slash + 1)..], semitones, flats);
        return bass is null ? null : $"{moved}/{bass}";
    }

    private static bool IsNoteName(string text) =>
        text.Length is 1 or 2 && text[0] is >= 'A' and <= 'G' && (text.Length == 1 || text[1] is '#' or 'b' or '♯' or '♭') && TryParseRoot(text, out _, out _);

    private static string? MoveRoot(string symbol, int semitones, bool flats)
    {
        if (symbol.Length == 0) return null;
        var rootLength = symbol.Length > 1 && symbol[1] is '#' or 'b' or '♯' or '♭' ? 2 : 1;
        if (!TryParseRoot(symbol[..rootLength], out var pc, out _)) return null;
        var names = flats ? FlatNames : SharpNames;
        return names[(pc + semitones) % 12] + symbol[rootLength..];
    }

    private AgentResponse AnswerSoundingToShape(string soundingKey, int capoFret, bool isMinor, Spelling spelling)
    {
        if (!TryParseRoot(soundingKey, out var soundingPc, out _))
            return CannotParse(soundingKey);
        if (capoFret is < 0 or > 12)
            return CannotParseFret(capoFret);

        var shapePc = ((soundingPc - capoFret) % 12 + 12) % 12;
        var shape = SpellPc(shapePc, spelling, isMinor);
        // Match the shape's quality to the sounding-key's quality: if the
        // user said "B minor", the shape that produces B-minor at capo N is
        // the (B−N)-minor shape — e.g. capo 4 in B minor = G-minor shape, not
        // G-major shape. Caught by the 2026-05-14 correctness review.
        var qualityWord = isMinor ? "minor" : "major";
        var shapeLabel = isMinor ? shape + "m" : shape;
        var sb = new StringBuilder();
        sb.AppendLine($"With a capo on fret **{capoFret}**, play a **{shapeLabel} shape** to sound in **{soundingKey} {qualityWord}**.");
        sb.AppendLine();
        // Educational example: how does an Am shape (PC=9) sound at this capo?
        var amSoundingPc = (9 + capoFret) % 12;
        sb.AppendLine($"The capo raises every string by {capoFret} semitone{(capoFret == 1 ? "" : "s")}, so the shape you finger ({shapeLabel}) sounds {capoFret} fret{(capoFret == 1 ? "" : "s")} higher (= {soundingKey} {qualityWord}). All chord shapes shift the same way: an Am shape at capo {capoFret} would sound as {SpellPc(amSoundingPc, spelling, minor: true)}m.");
        return Result(sb.ToString(), $"capo({soundingKey} {qualityWord} sounding, fret {capoFret} → {shapeLabel} shape)");
    }

    private AgentResponse AnswerShapeToSounding(string shapeRaw, int capoFret, Spelling spelling)
    {
        var minorShape = shapeRaw.EndsWith("m", StringComparison.OrdinalIgnoreCase)
                         && shapeRaw.Length > 1
                         && !shapeRaw.EndsWith("aj", StringComparison.OrdinalIgnoreCase);
        var rootToken = minorShape ? shapeRaw[..^1] : shapeRaw;
        if (!TryParseRoot(rootToken, out var shapePc, out _))
            return CannotParse(shapeRaw);
        if (capoFret is < 0 or > 12)
            return CannotParseFret(capoFret);

        var soundingPc = (shapePc + capoFret) % 12;
        var soundingRoot = SpellPc(soundingPc, spelling, minorShape);
        var soundingChord = minorShape ? soundingRoot + "m" : soundingRoot;
        var qualityWord = minorShape ? "minor" : "major";

        var sb = new StringBuilder();
        sb.AppendLine($"A **{shapeRaw} shape** with a capo on fret **{capoFret}** sounds as **{soundingChord}** ({soundingRoot} {qualityWord}).");
        sb.AppendLine();
        sb.AppendLine($"The capo raises every fingered note by {capoFret} semitone{(capoFret == 1 ? "" : "s")}: {NormalizeKey(rootToken)} + {capoFret} = {soundingRoot}. Same operation applies to every chord in the song you're playing.");
        return Result(sb.ToString(), $"capo({shapeRaw} shape, fret {capoFret} → {soundingChord} sounding)");
    }

    private static int ParseFret(string raw) =>
        int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1;

    private static bool TryParseRoot(string raw, out int pc, out string normalized)
    {
        // Shared root table: the edge spellings (B#, Cb, E#, Fb) read too — a capo is pure pitch-class arithmetic.
        normalized = NormalizeKey(raw);
        return ChordVocabulary.TryGetPitchClass(normalized, out pc);
    }

    private static string NormalizeKey(string raw)
    {
        var ascii = (raw ?? string.Empty).Replace("♯", "#").Replace("♭", "b");
        return ascii switch
        {
            { Length: 1 } single => single.ToUpperInvariant(),
            { Length: 2 } pair  => char.ToUpperInvariant(pair[0]) + pair[1].ToString().ToLowerInvariant(),
            { Length: 3 } triple when (triple[2] == 'm' || triple[2] == 'M') =>
                char.ToUpperInvariant(triple[0]) + triple[1].ToString().ToLowerInvariant() + "m",
            var other => other,
        };
    }

    /// <summary>
    /// Pick the enharmonic spelling that matches the user's preferred side.
    /// If the user said "Eb major" → flats. If "F# major" → sharps.
    /// No preference: the key-signature spelling (Bb, not A#).
    /// </summary>
    private static string SpellPc(int pc, Spelling spelling, bool minor)
    {
        var index = ((pc % 12) + 12) % 12;
        return spelling switch
        {
            Spelling.Flats  => FlatNames[index],
            Spelling.Sharps => SharpNames[index],
            _               => minor ? MinorKeyNames[index] : MajorKeyNames[index],
        };
    }

    // The accidental follows the letter, so a lowercase "b" root ("b shape") is the note B, not a flat.
    private static Spelling KeySpelling(string keyRaw) =>
        keyRaw.Length < 2 ? Spelling.KeySignature
        : keyRaw[1..].IndexOfAny(['b', '♭']) >= 0 ? Spelling.Flats
        : keyRaw[1..].IndexOfAny(['#', '♯']) >= 0 ? Spelling.Sharps
        : Spelling.KeySignature;

    private static Spelling ShapeSpelling(string shapeRaw, string fullMessage) =>
        KeySpelling(shapeRaw) is var fromShape && fromShape != Spelling.KeySignature ? fromShape
        : fullMessage.Contains("flat", StringComparison.OrdinalIgnoreCase) ? Spelling.Flats
        : fullMessage.Contains("sharp", StringComparison.OrdinalIgnoreCase) ? Spelling.Sharps
        : Spelling.KeySignature;

    private AgentResponse Result(string text, string evidence)
    {
        logger.LogDebug("CapoSkill: {Evidence}", evidence);
        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = text,
            Confidence = 1.0f,
            Evidence   = ["Source: CapoSkill (pure semitone arithmetic)", evidence],
        };
    }

    private static AgentResponse CannotParse(string key) => new()
    {
        AgentId    = AgentIds.Theory,
        Result     = $"I couldn't identify '{key}' as a key or chord shape. Try a single pitch letter optionally followed by # or b (e.g. C, G, F#, Bb) — and `m` for minor shapes (e.g. Em).",
        Confidence = 0.3f,
        Evidence   = [$"CapoSkill: unparseable root token '{key}'"],
    };

    private static AgentResponse CannotParseFret(int fret) => new()
    {
        AgentId    = AgentIds.Theory,
        Result     = $"A capo fret of {fret} isn't valid — try a fret number between 0 (open) and 12 (octave).",
        Confidence = 0.3f,
        Evidence   = [$"CapoSkill: out-of-range fret {fret}"],
    };

    private static AgentResponse CannotHandle() => new()
    {
        Declined   = true,
        AgentId    = AgentIds.Theory,
        Result     = "Ask about a capo + sounding key (\"what shape do I play in E with capo 4\") or a capo + played shape (\"I play a C shape with capo 3, what does it sound like\").",
        Confidence = 0.1f,
        Evidence   = ["CapoSkill: no recognised capo pattern in query"],
    };
}
