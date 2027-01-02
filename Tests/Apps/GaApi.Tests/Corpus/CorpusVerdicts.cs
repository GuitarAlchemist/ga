namespace GaApi.Tests.Corpus;

using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>What one corpus prompt told us about the chatbot.</summary>
/// <remarks>
///     The fourth state, <c>NOT_MEASURED</c>, is never written by the test: it is the absence of a
///     result line, or a wrong answer from a run whose environment was declared incomplete.
///     <c>Scripts/run-prompt-corpus.ps1</c> assigns it.
/// </remarks>
internal enum CorpusVerdict
{
    /// <summary>The answer satisfied every invariant.</summary>
    Pass,

    /// <summary>The chatbot answered, and the answer is wrong.</summary>
    Fail,

    /// <summary>The backend did not answer (outage). Says nothing about answer quality; run it again.</summary>
    Hold,
}

/// <summary>One result line of <c>GA_CORPUS_RESULTS</c>.</summary>
internal sealed record CorpusResult(string Prompt, string? Category, CorpusVerdict Verdict, string? Reason)
{
    public string ToJsonLine() => JsonSerializer.Serialize(new
    {
        prompt = Prompt,
        category = Category,
        verdict = Verdict.ToString().ToUpperInvariant(),
        reason = Reason,
    });
}

/// <summary>Tells an outage from a wrong answer, and a banned phrase from a look-alike.</summary>
internal static class CorpusVerdicts
{
    // The host states an outage in the routing metadata. Prefer that over the prose: the prose
    // changed when the corpus moved to GaApi (#916) and the markers below silently stopped matching.
    private static readonly HashSet<string> OutageRoutingMethods =
        new(StringComparer.OrdinalIgnoreCase) { "error-unavailable", "readiness-blocked", "fallback-timeout" };

    private static readonly string[] OutageAnswers =
    [
        "Our reasoning service is currently unavailable",   // FallbackChatApplicationService.UnavailableAnswer
        "The chatbot can't serve a request right now",      // ReadinessGatedChatApplicationService
        "right now. Please try again.",                     // SkillMdDrivenWrapperBase.DegradedResponseText
    ];

    // "E major", "C#m", "Dm", "A Aeolian": a phrase that opens with a note name.
    private static readonly Regex NoteLed = new(@"^[A-G][#b♯♭]?(?=m|\s|\d|$)", RegexOptions.Compiled);

    /// <summary>
    ///     Why the reply is an outage rather than an answer, or null when the chatbot answered. An
    ///     ambiguous error text is not an outage: it stays a wrong answer, so no failure is hidden.
    /// </summary>
    public static string? OutageReason(string? answer, string? routingMethod)
    {
        if (routingMethod is not null && OutageRoutingMethods.Contains(routingMethod))
            return $"routing method '{routingMethod}'";

        var marker = OutageAnswers.FirstOrDefault(m =>
            answer?.Contains(m, StringComparison.OrdinalIgnoreCase) == true);
        return marker is null ? null : $"outage answer \"{marker}\"";
    }

    /// <summary>
    ///     Whether <paramref name="answer"/> contains the banned <paramref name="phrase"/>. A phrase that
    ///     opens with a note name is matched case-sensitively from the start of a word; otherwise
    ///     "E major" is found in "the major scale" and "B major" in "Bb major", which failed four
    ///     correct answers in every run.
    /// </summary>
    public static bool ContainsBanned(string answer, string phrase) =>
        NoteLed.IsMatch(phrase)
            ? Regex.IsMatch(answer, $"(?<![A-Za-z]){Regex.Escape(phrase)}", RegexOptions.CultureInvariant)
            : answer.Contains(phrase, StringComparison.OrdinalIgnoreCase);
}
