namespace GA.Business.ML.Agents.Skills;

using System.Text;
using GA.Domain.Services.Tonal;
using Microsoft.Extensions.AI;

/// <summary>
/// Identifies the musical key of a chord progression using pitch-class arithmetic
/// (<see cref="KeyIdentificationService"/>), then explains the result via LLM.
/// </summary>
/// <remarks>
/// Registered at the <b>orchestrator level</b> — fires before routing so no routing LLM
/// call is needed. The LLM is used only to explain the pre-computed domain result in
/// guitarist-friendly language; it never influences the key calculation itself.
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("KeyIdentification", "key")]
public sealed class KeyIdentificationSkill(IChatClient chatClient, ILogger<KeyIdentificationSkill> logger)
    : AgentSkillBase(AgentIds.Theory, chatClient, logger), IOrchestratorSkill
{
    public override string Name        => "KeyIdentification";
    public override string Description =>
        "Identifies the musical key of a chord progression using pitch-class arithmetic. " +
        "Use when given a sequence of chords like 'C Am F G' or 'Dm G C' and asked what key it's in.";

    public override IReadOnlyList<string> ExamplePrompts =>
    [
        "What key is C Am F G in?",
        "Identify the key of Dm G C",
        "What key does Am F G E sound like?",
        "Tell me the key of these chords: G D Em C",
        // "Find/identify the TONIC of [progression]" pattern — was losing to
        // DiatonicChordsSkill because "tonic" didn't appear in any
        // KeyIdentification example. The synonym pair {key, tonic} for the
        // tonal-center concept must both be in the embedding surface.
        // Added 2026-05-12 to close ki-5 misroute.
        "Find the tonic of A E F#m D",
        "What's the tonic of these chords: C F G C",
        "Identify the tonic of this progression: D A Bm G",
    ];

    public override bool CanHandle(string message) =>
        KeyIdentificationService.IsKeyIdentificationQuery(message);

    public override Task<AgentResponse> ExecuteAsync(string message, CancellationToken cancellationToken = default) =>
        AnswerAsync(message, KeyIdentificationService.ExtractChords(message), fromHistory: false, cancellationToken);

    /// <summary>
    /// A follow-up that names no chord ("What key am I in?" after "I'm playing Am F C G over
    /// and over.") asks about the progression of the latest user turn that names two or more
    /// chords. Without one, the skill declines as it does without history.
    /// </summary>
    public Task<AgentResponse> ExecuteAsync(
        string message,
        IReadOnlyList<ChatHistoryTurn> history,
        CancellationToken cancellationToken = default)
    {
        var chords = KeyIdentificationService.ExtractChords(message);
        if (chords.Count > 0) return AnswerAsync(message, chords, fromHistory: false, cancellationToken);

        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (!history[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase)) continue;
            var earlier = LongestChordRun(history[i].Content);
            if (earlier.Count >= 2) return AnswerAsync(message, earlier, fromHistory: true, cancellationToken);
        }
        return AnswerAsync(message, chords, fromHistory: false, cancellationToken);
    }

    /// <summary>
    /// The longest run of consecutive words that are chords. A sentence that states a progression
    /// can hold other capital letters ("The A section goes Cm7 F7 ..."): the progression is the
    /// run, and a lone chord-like word in the prose is not part of it.
    /// </summary>
    internal static IReadOnlyList<string> LongestChordRun(string text)
    {
        List<string> best = [], current = [];
        foreach (var word in text.Split((char[])[' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var found = KeyIdentificationService.ExtractChords(word.Trim(',', '.', ';', ':', '!', '?', '(', ')', '"'));
            if (found.Count > 0)
            {
                current.AddRange(found);
                continue;
            }
            if (current.Count > best.Count) best = current;
            current = [];
        }
        return current.Count > best.Count ? current : best;
    }

    private async Task<AgentResponse> AnswerAsync(
        string message, IReadOnlyList<string> chords, bool fromHistory, CancellationToken cancellationToken)
    {
        var candidates = KeyIdentificationService.Identify(chords);

        Logger.LogDebug("KeyIdentificationSkill: chords={Chords}, candidates={Count}",
            string.Join(" ", chords), candidates.Count);

        if (candidates.Count == 0)
            return new AgentResponse
            {
                AgentId     = AgentId,
                Result      = "I couldn't find recognisable chord symbols in your question. " +
                              "Please write them as standard chord names, e.g. \"Am F C G\".",
                Confidence  = 0.3f,
                Evidence    = [],
                Assumptions = ["No parseable chord symbols found"],
                Declined    = chords.Count == 0
            };

        // Tied on Identify's score, as in KeyIdentificationMcpTools: the cadence weight can rank
        // first a key that matches fewer chords than the next one.
        var topScore      = candidates[0].Score;
        var topCandidates = candidates.TakeWhile(c => c.Score == topScore).ToList();

        var prompt       = BuildPrompt(message, chords, topCandidates, candidates);
        var responseText = await ChatAsync(message, prompt, cancellationToken).ConfigureAwait(false);
        var result       = ParseStructuredResponse(responseText, BuildFallback(chords, topCandidates));

        return result with
        {
            Assumptions = fromHistory
                ? [.. result.Assumptions, $"Progression taken from an earlier turn: {string.Join(" ", chords)}."]
                : result.Assumptions,
            Evidence =
            [
                .. result.Evidence,
                $"Chords analysed: {string.Join(", ", chords)}",
                .. topCandidates.Select(c =>
                    $"{c.Key} — {c.MatchCount}/{c.TotalChords} chords diatonic " +
                    $"(set: {string.Join(", ", c.DiatonicSet)})")
            ]
        };
    }

    // ── Prompt helpers ────────────────────────────────────────────────────────

    private static string BuildPrompt(
        string message,
        IReadOnlyList<string> chords,
        IReadOnlyList<KeyIdentificationService.KeyCandidate> top,
        IReadOnlyList<KeyIdentificationService.KeyCandidate> all)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"""
            You are the Guitar Alchemist assistant, a music theory expert.

            The guitarist asked: "{message}"

            I have already computed which keys fit the chord progression [{string.Join(", ", chords)}].
            Use ONLY the data below — do not guess or add your own analysis.
            """);

        sb.AppendLine("── TOP MATCHES (all tied at the highest score) ──");
        foreach (var c in top)
        {
            sb.AppendLine($"• {c.Key}  ({c.MatchCount}/{c.TotalChords} chords diatonic{(c.CadenceWeight > 0 ? ", ends on its V–I" : "")})");
            sb.AppendLine($"  Relative key : {c.RelativeKey}");
            sb.AppendLine($"  Diatonic set : {string.Join(", ", c.DiatonicSet)}");
        }

        if (all.Count > top.Count)
        {
            sb.AppendLine();
            sb.AppendLine("── PARTIAL MATCHES ──");
            foreach (var c in all.Skip(top.Count).Take(3))
                sb.AppendLine($"• {c.Key}  ({c.MatchCount}/{c.TotalChords} chords diatonic)");
        }

        sb.AppendLine("""

            Instructions:
            1. Explain which key (or keys) the progression is most likely in and WHY.
            2. If two keys tie (e.g. C major and A minor), explain how to distinguish them
               by listening for the tonic chord or melodic resolution.
            3. Give the Roman numeral function of each input chord in the most likely key.
            4. Mention the natural scale (e.g. "C major scale: C D E F G A B").
            5. Keep the answer guitarist-friendly — no jargon without explanation.

            IMPORTANT: respond as valid JSON:
            {
              "result": "Your full explanation here...",
              "confidence": 0.0–1.0,
              "evidence": ["fact 1", "fact 2"],
              "assumptions": ["assumption 1"],
              "data": null
            }
            """);

        return sb.ToString();
    }

    private static string BuildFallback(
        IReadOnlyList<string> chords,
        IReadOnlyList<KeyIdentificationService.KeyCandidate> top)
    {
        if (top.Count == 0)
            return $"Could not determine a key for: {string.Join(", ", chords)}";

        var keyList = string.Join(" / ", top.Select(c => c.Key));
        return $"The progression [{string.Join(", ", chords)}] fits: {keyList}. " +
               $"Diatonic set: {string.Join(", ", top[0].DiatonicSet)}.";
    }
}
