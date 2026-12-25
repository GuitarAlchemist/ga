namespace GA.Business.ML.Agents.Skills;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Returns a curated catalogue of open-position guitar chords for beginners —
/// zero LLM calls. Replies to "easy chords", "beginner chords", "first chords
/// to learn" etc. with the chord name, diagram, and a one-line note about
/// fingering or common usage.
/// </summary>
/// <remarks>
/// Chord diagrams use the standard 6-string format <c>E A D G B e</c>
/// (low-to-high), where each token is the fret to play (0 = open string,
/// x = muted). The eight chords here are the standard "first eight" most
/// guitar curricula start with.
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("BeginnerChords", "catalog")]
public sealed class BeginnerChordsSkill(ILogger<BeginnerChordsSkill> logger) : IOrchestratorSkill
{
    public string Name        => "BeginnerChords";
    public string Description =>
        "Returns a curated list of open-position guitar chords for beginners — " +
        "C, G, D, A, E, Am, Em, Dm — with diagrams and a one-line tip per chord. " +
        "Pure catalog lookup, no LLM call.";

    public IReadOnlyList<string> ExamplePrompts =>
    [
        "Show me some easy beginner chords",
        "What are the first chords I should learn?",
        "Give me some simple guitar chords for a beginner",
        "I'm just starting out — what chords should I practice?",
        "List basic open chords",
        "Easy chords for a new guitarist",
        "What are the most common beginner chords?",
        // One open chord: "open G chord" read as the Open G tuning (session eval 2026-12-01).
        "How do I play an open G chord?",
        // Not "chord shape": "And a C shape?" after a capo question is a capo follow-up.
        "Show me how to play the open C chord",
        "How do I finger an E minor chord in open position?",
    ];

    // "an open G chord", "the Am chord", "open E minor chord": one chord the catalogue holds.
    private static readonly Regex SingleChordRegex = new(
        @"(?<![\p{L}\p{N}#])(?<root>[A-G])(?<quality>m(?![\p{L}\p{N}])|\s+minor\b|\s+major\b)?\s+(?:open\s+)?(?i:chord)\b(?!s)",
        RegexOptions.Compiled);

    /// <summary>
    /// Frets are listed low-to-high (E A D G B e). 'x' = mute, '0' = open.
    /// </summary>
    private static readonly (string Name, string Diagram, string Note)[] _chords =
    [
        ("C major",  "x-3-2-0-1-0", "First-position major. Watch the muted low E."),
        ("G major",  "3-2-0-0-0-3", "Use ring/middle/pinky on E-A-e for cleaner switching to D."),
        ("D major",  "x-x-0-2-3-2", "Compact triad — handy for 'D shape' barre training later."),
        ("A major",  "x-0-2-2-2-0", "Index/middle/ring on D-G-B; or barre with one finger across the 2nd fret."),
        ("E major",  "0-2-2-1-0-0", "Strongest, fullest open chord — every string rings."),
        ("A minor",  "x-0-2-2-1-0", "Same shape as E, moved one string up; bedrock minor sound."),
        ("E minor",  "0-2-2-0-0-0", "Easiest chord on the guitar — two fingers, six strings ringing."),
        ("D minor",  "x-x-0-2-3-1", "Compact like D major; good for swapping with C and G in folk songs."),
    ];

    /// <summary>The open-position catalogue (name, E A D G B e diagram, note), read by the typed session state.</summary>
    internal static IReadOnlyList<(string Name, string Diagram, string Note)> OpenChordCatalog => _chords;

    public bool CanHandle(string message) => false; // semantic-routing only — see ExamplePrompts

    /// <summary>
    /// The catalogue answers a request that opens a topic. On a follow-up turn ("Show me an easy
    /// way to play it" after a D7 question) the message is about something earlier in the
    /// conversation, which the catalogue cannot see; it declines so an agent with the history
    /// answers. A follow-up that names one catalogue chord ("And an open C chord?") is answered:
    /// the chord is in the message.
    /// </summary>
    public Task<AgentResponse> ExecuteAsync(
        string message,
        IReadOnlyList<ChatHistoryTurn> history,
        CancellationToken cancellationToken = default) =>
        history.Count > 0 && SingleChord(message) is null
            ? Task.FromResult(new AgentResponse
            {
                Declined   = true,
                AgentId    = AgentIds.Theory,
                Result     = "Ask for beginner chords to get the open-chord catalogue.",
                Confidence = 0.1f,
                Evidence   = ["BeginnerChordsSkill: follow-up turn, declined to the agent path"],
            })
            : ExecuteAsync(message, cancellationToken);

    public Task<AgentResponse> ExecuteAsync(string message, CancellationToken cancellationToken = default)
    {
        // The catalog answers a request for chords to learn. A message that does not ask about
        // chords ("Show me an easy way to play it on guitar." after a D7 question) is about
        // something named earlier: decline so an agent with the conversation answers it.
        if (message?.Contains("chord", StringComparison.OrdinalIgnoreCase) != true)
            return Task.FromResult(NotAChordListRequest());

        if (SingleChord(message) is { } one)
            return Task.FromResult(OneChord(one));

        var sb = new StringBuilder();
        sb.AppendLine("Here are eight open-position chords every beginner should learn first. Diagrams are low-to-high (E A D G B e); `0` = open string, `x` = mute.");
        sb.AppendLine();

        for (var i = 0; i < _chords.Length; i++)
        {
            var (name, diagram, note) = _chords[i];
            sb.AppendLine($"{i + 1}. **{name}** — `{diagram}` — {note}");
        }

        sb.AppendLine();
        sb.Append("Practice tip: drill C ↔ G ↔ D ↔ Am ↔ Em as a smooth loop. Those five cover most folk, pop, and country songs in major keys. Add A, E, and Dm next.");

        var evidence = _chords.Select(c => $"{c.Name}: {c.Diagram}").ToList();
        evidence.Add($"Catalog size: {_chords.Length} chords");

        logger.LogDebug("BeginnerChordsSkill: returned {Count} catalog entries", _chords.Length);

        return Task.FromResult(new AgentResponse
        {
            AgentId     = AgentIds.Theory,
            Result      = sb.ToString(),
            Confidence  = 1.0f,
            Evidence    = evidence,
            Assumptions = ["Standard tuning EADGBe, open position"],
        });
    }

    /// <summary>The catalogue chord the message names alone, or null (none, several, or not in the catalogue).</summary>
    private static (string Name, string Diagram, string Note)? SingleChord(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        var names = SingleChordRegex.Matches(message)
            .Where(m => !OpensSentenceAsArticle(message, m))
            .Select(m => m.Groups["root"].Value + (m.Groups["quality"].Value.Trim() is "m" or "minor" ? " minor" : " major"))
            .Distinct()
            .ToList();
        return names.Count == 1 && _chords.FirstOrDefault(c => c.Name == names[0]) is { Name: not null } chord
            ? chord
            : null;
    }

    // "A chord for a sad song?": the article, not an A chord.
    private static bool OpensSentenceAsArticle(string message, Match m)
    {
        if (m.Groups["root"].Value != "A" || m.Groups["quality"].Success) return false;
        var before = message[..m.Index].TrimEnd();
        return before.Length == 0 || before[^1] is '.' or '!' or '?';
    }

    private AgentResponse OneChord((string Name, string Diagram, string Note) chord)
    {
        logger.LogDebug("BeginnerChordsSkill: one chord, {Chord}", chord.Name);
        return new AgentResponse
        {
            AgentId     = AgentIds.Theory,
            Result      =
                $"Open **{chord.Name}**: `{chord.Diagram}`\n\n" +
                $"The diagram reads low to high (E A D G B e): each number is the fret to press, `0` an open string, `x` a string you don't play.\n\n" +
                $"Tip: {chord.Note}",
            Confidence  = 1.0f,
            Evidence    = [$"{chord.Name}: {chord.Diagram}"],
            Assumptions = ["Standard tuning EADGBe, open position"],
        };
    }

    private static AgentResponse NotAChordListRequest() => new()
    {
        Declined   = true,
        AgentId    = AgentIds.Theory,
        Result     = "Ask for chords to learn (\"Show me some easy beginner chords\").",
        Confidence = 0.1f,
        Evidence   = ["BeginnerChordsSkill: the message does not ask about chords"],
    };
}
