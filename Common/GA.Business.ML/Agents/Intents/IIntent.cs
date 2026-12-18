namespace GA.Business.ML.Agents.Intents;

/// <summary>
/// Single semantic surface for chatbot dispatch — replaces ad-hoc string-matching
/// classifiers (<c>KeywordAlgebraPromptClassifier</c>, <c>IsAskingForOptimization</c>,
/// per-skill <c>CanHandle</c> regexes). Each intent carries its routing metadata
/// (<see cref="Description"/> + <see cref="ExamplePrompts"/>) AND its execution path.
/// </summary>
/// <remarks>
/// <para>The router (<see cref="SemanticIntentRouter"/>) embeds every intent's
/// description and example prompts at startup, then per-query computes cosine
/// similarity and picks the top match above a confidence threshold. No LLM
/// call is on the routing path — this is the "function over agent" pattern
/// the migration recommendation doc requires.</para>
/// <para>Intent <see cref="Id"/> values follow the convention
/// <c>{category}.{name}</c> (e.g. <c>skill.modes</c>, <c>algebra</c>,
/// <c>tab.optimize</c>). They surface in <c>AgentRoutingMetadata.AgentId</c>
/// so traces tell you exactly which intent ran.</para>
/// </remarks>
public interface IIntent
{
    /// <summary>Stable identifier surfaced as the agent id in trace metadata.</summary>
    string Id { get; }

    /// <summary>One-paragraph description of what this intent answers. Embedded by
    /// <see cref="SemanticIntentRouter"/> alongside the example prompts.</summary>
    string Description { get; }

    /// <summary>Canonical phrasings that should route to this intent. Three to six
    /// representative examples is the sweet spot; the router takes the max
    /// cosine similarity across all of them.</summary>
    IReadOnlyList<string> ExamplePrompts { get; }

    /// <summary>High-precision keyword predicate that <see cref="SemanticIntentRouter"/>
    /// consults only when the embedding backend cannot score the query (e.g. Ollama
    /// unreachable), so deterministic intents still answer offline. Never used while
    /// embeddings work. Default: <c>false</c> (the intent is embedding-routed only).</summary>
    bool MatchesWithoutEmbeddings(string query) => false;

    /// <summary>True when the intent reads an elliptical follow-up ("And a C shape?") against
    /// the history passed to <see cref="ExecuteAsync(string, IReadOnlyList{ChatHistoryTurn}, CancellationToken)"/>,
    /// and declines one it cannot resolve. Only such intents may be picked by routing a message
    /// together with the previous user turn. Default: <c>false</c>.</summary>
    bool ResolvesFollowUps => false;

    /// <summary>Asked before the intent gets a message read with the previous user turn: an
    /// intent that resolves follow-ups but cannot decline one takes only those it answers.
    /// Default: <see cref="ResolvesFollowUps"/>.</summary>
    bool AcceptsFollowUp(string message) => ResolvesFollowUps;

    /// <summary>A deterministic command with unambiguous prior context may precede embeddings.
    /// A handler must opt in explicitly and decline requests it cannot resolve.</summary>
    bool ClaimsExplicitFollowUp(string message, IReadOnlyList<ChatHistoryTurn> history) => false;

    /// <summary>Run the intent against the user query. Implementations should
    /// return a zero-confidence result rather than throwing for recoverable
    /// errors (e.g. unparseable input) so the chatbot pipeline can degrade
    /// gracefully.</summary>
    Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>Run the intent with the conversation turns that precede
    /// <paramref name="query"/>, oldest first, so a follow-up such as "Now transpose it
    /// to F." can resolve what "it" refers to. Default: ignore the history.</summary>
    Task<IntentResult> ExecuteAsync(
        string query,
        IReadOnlyList<ChatHistoryTurn> history,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(query, cancellationToken);
}

/// <summary>
/// Neutral, ML-layer-owned grounding record carried by
/// <see cref="IntentResult"/>. The Orchestration layer reconstructs its
/// typed <c>GroundingMetadata</c> from this — the split exists so the
/// ML-layer <see cref="IIntent"/> contract doesn't reach across into
/// <c>GA.Business.Core.Orchestration</c> for a record type.
/// </summary>
/// <param name="Source">Origin of the deterministic computation that
/// produced this answer, e.g. <c>"ix"</c>, <c>"ix-compatible"</c>,
/// <c>"ga.dsl"</c>.</param>
/// <param name="Revision">Source revision (commit / version /
/// fingerprint) so the response is reproducible. Use the literal
/// <c>"registered"</c> when the closure registry doesn't expose a
/// version of its own.</param>
/// <param name="QueryType">Optional query-shape tag, e.g.
/// <c>"z-relation"</c>, <c>"prime-form"</c>, or the closure name for
/// Path B intents.</param>
/// <param name="Facts">Optional key/value facts the deterministic
/// service exposes for downstream display or audit.</param>
public sealed record IntentGroundingEvidence(
    string Source,
    string Revision,
    string? QueryType = null,
    IReadOnlyDictionary<string, string>? Facts = null);

/// <summary>Result returned from <see cref="IIntent.ExecuteAsync(string, CancellationToken)"/>.</summary>
/// <param name="Answer">Natural-language answer.</param>
/// <param name="Confidence">0.0 to 1.0. The router's match score is combined
/// with this via <c>min</c> when surfacing the final routing confidence.</param>
/// <param name="Evidence">Optional structured evidence items the chatbot may
/// expose in traces.</param>
/// <param name="RoutingMethodOverride">Optional override for the
/// <c>routing.method</c> trace tag. Defaults to <c>"semantic-intent"</c> at the
/// router level; intents that want their own brand (e.g. <c>"ix-algebra"</c>)
/// can override here.</param>
/// <param name="Grounding">Optional grounding evidence. <c>null</c> when the
/// intent didn't produce a deterministic-compute result; the orchestrator
/// maps this to <c>GroundingMetadata</c> at its layer boundary.</param>
/// <param name="Data">Optional structured payload propagated from the wrapped
/// skill's <c>AgentResponse.Data</c> so <c>OnResponseSent</c> hooks can
/// pattern-match (e.g. a <c>MemoryWriteRequest</c>); <c>null</c> by default.</param>
/// <param name="Declined">True when the query does not have the input shape this intent
/// handles; the orchestrator then continues to the next dispatch path instead of returning
/// <paramref name="Answer"/>.</param>
public sealed record IntentResult(
    string Answer,
    float Confidence = 1.0f,
    IReadOnlyList<string>? Evidence = null,
    string? RoutingMethodOverride = null,
    IntentGroundingEvidence? Grounding = null,
    // PR #185 (2026-05-12): structured payload propagated from the wrapped
    // skill's AgentResponse.Data so OnResponseSent hooks can pattern-match.
    // Discovered as a production bug: RememberThisSkill emits a
    // MemoryWriteRequest on AgentResponse.Data, but OrchestratorSkillIntent
    // previously dropped it during the AgentResponse → IntentResult map,
    // and ProductionOrchestrator's skillRespForHooks reconstruction had
    // Data=null. MemoryWriteHook's `is MemoryWriteRequest` guard then
    // never matched and durable-memory writes silently failed.
    object? Data = null,
    bool Declined = false);
