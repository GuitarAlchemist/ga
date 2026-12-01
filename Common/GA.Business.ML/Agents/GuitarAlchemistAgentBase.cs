namespace GA.Business.ML.Agents;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

/// <summary>
/// Base class for all Guitar Alchemist specialized agents.
/// </summary>
/// <remarks>
/// <para>
/// Each agent specializes in a specific domain (tabs, theory, technique, composition, critique)
/// and produces structured responses with confidence scores and evidence.
/// </para>
/// <para>
/// Agents use the MEAI <see cref="IChatClient"/> for LLM interactions and can be orchestrated
/// by a <see cref="SemanticRouter"/> for intelligent request routing.
/// </para>
/// </remarks>
public abstract class GuitarAlchemistAgentBase(IChatClient chatClient, ILogger logger) : IDisposable
{
    protected readonly IChatClient ChatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    protected readonly ILogger Logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Gets the unique identifier for this agent type.
    /// </summary>
    public abstract string AgentId { get; }

    /// <summary>
    /// Gets a human-readable name for this agent.
    /// </summary>
    public abstract string Name { get; }

    /// <summary>
    /// Gets a description of what this agent does (used for semantic routing).
    /// </summary>
    public abstract string Description { get; }

    /// <summary>
    /// Gets the domains/topics this agent handles (used for semantic routing).
    /// </summary>
    public abstract IReadOnlyList<string> Capabilities { get; }

    /// <summary>
    /// Optional cross-agent delegation coordinator (property-injected to avoid circular DI).
    /// </summary>
    public IAgentCoordinator? Coordinator { get; set; }

    /// <summary>
    /// Processes a user request and returns a structured response.
    /// </summary>
    /// <param name="request">The agent request containing the user's query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A structured agent response with confidence and evidence.</returns>
    public abstract Task<AgentResponse> ProcessAsync(
        AgentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the agent's answer is the model's reply to its system prompt, so a streamed
    /// turn can stream <see cref="ProcessStreamingAsync"/> token by token. An agent whose
    /// <see cref="ProcessAsync"/> answers from something else (an index, a template) and may
    /// decline returns false: a streamed turn then runs <see cref="ProcessAsync"/> like a
    /// non-streamed one, instead of streaming a model answer that skips both.
    /// </summary>
    public virtual bool StreamsModelAnswer => true;

    /// <summary>
    /// Builds the system prompt for this agent.
    /// </summary>
    protected virtual string BuildSystemPrompt() => $"""
            You are {Name}, a specialized AI agent for Guitar Alchemist.

            Your role: {Description}

            Capabilities: {string.Join(", ", Capabilities)}

            Guidelines:
            - Provide accurate, evidence-based responses about guitar and music theory
            - When uncertain, express your confidence level honestly
            - Cite specific music theory concepts or techniques when applicable
            - If a request falls outside your expertise, indicate this clearly
            - {AssistantScopeRules.SpeakAsAssistant}
            - {AssistantScopeRules.DeclineOffTopic}
            """;

    /// <summary>
    /// Delegates a sub-query to another agent via the coordinator.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if no coordinator is wired.</exception>
    protected Task<AgentResponse> DelegateToAsync(string query, string? agentId = null, CancellationToken ct = default)
        => Coordinator?.DelegateAsync(query, agentId, ct)
           ?? throw new InvalidOperationException("No IAgentCoordinator wired — cannot delegate.");

    /// <summary>
    /// Sends a chat request to the LLM.
    /// </summary>
    protected Task<string> ChatAsync(
        string userMessage,
        string? systemPrompt = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatHistoryTurn>? conversationHistory = null) =>
        ChatPassAsync("single", userMessage, systemPrompt, cancellationToken, conversationHistory);

    /// <summary>Sends one chat request and reports it to <see cref="LlmCallTrace"/> as <paramref name="pass"/>.</summary>
    private async Task<string> ChatPassAsync(
        string pass,
        string userMessage,
        string? systemPrompt,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatHistoryTurn>? conversationHistory = null)
    {
        var (messages, options) = BuildRequest(userMessage, systemPrompt, conversationHistory);

        Logger.LogDebug("Agent {AgentId} processing request: {Message}", AgentId, userMessage[..Math.Min(100, userMessage.Length)]);

        using var chatActivity = ChatbotActivitySource.Source.StartActivity(ChatbotActivitySource.AgentChat);
        chatActivity?.SetTag(ChatbotActivitySource.TagAgentId, AgentId);
        chatActivity?.SetTag(ChatbotActivitySource.TagQueryLength, userMessage.Length);

        var sw = Stopwatch.StartNew();
        ChatResponse response;
        try
        {
            response = await ChatClient.GetResponseAsync(messages, options, cancellationToken);
        }
        catch
        {
            LlmCallTrace.Report(new LlmCall(AgentId, pass, null, sw.ElapsedMilliseconds, null, null, null, 0, 0, Succeeded: false));
            throw;
        }

        sw.Stop();

        var responseText = response.Messages.LastOrDefault()?.Text ?? "";
        LlmCallTrace.Report(new LlmCall(
            AgentId,
            pass,
            response.ModelId,
            sw.ElapsedMilliseconds,
            FirstTokenMs: null,
            response.Usage?.InputTokenCount,
            response.Usage?.OutputTokenCount,
            response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count(),
            responseText.Length,
            Succeeded: true));
        chatActivity?.SetTag("llm.response_ms", sw.ElapsedMilliseconds);
        chatActivity?.SetTag("llm.response_length", responseText.Length);

        Logger.LogDebug("Agent {AgentId} LLM call took {Ms}ms, response length {Len}", AgentId, sw.ElapsedMilliseconds, responseText.Length);
        Logger.LogDebug("Agent {AgentId} response: {Response}", AgentId, responseText[..Math.Min(100, responseText.Length)]);

        return responseText;
    }

    /// <summary>
    /// System prompt, prior turns, then the user message. When the client runs tool calls, the request
    /// also carries <see cref="AgentGrounding.Tools"/> and the system prompt ends with
    /// <see cref="AgentGrounding.Instruction"/>.
    /// </summary>
    private (List<ChatMessage> Messages, ChatOptions? Options) BuildRequest(
        string userMessage,
        string? systemPrompt,
        IReadOnlyList<ChatHistoryTurn>? conversationHistory)
    {
        var grounded = AgentGrounding.CanUseTools(ChatClient);
        var prompt = systemPrompt ?? BuildSystemPrompt();
        if (grounded)
        {
            prompt = $"{prompt}\n\n{AgentGrounding.Instruction}";
        }

        List<ChatMessage> messages = [new(ChatRole.System, prompt)];
        foreach (var turn in conversationHistory ?? [])
        {
            var role = turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase)
                ? ChatRole.Assistant
                : ChatRole.User;
            messages.Add(new ChatMessage(role, turn.Content));
        }

        messages.Add(new ChatMessage(ChatRole.User, userMessage));
        return (messages, grounded ? new ChatOptions { Tools = [.. AgentGrounding.Tools] } : null);
    }

    /// <summary>
    /// Sends a chat request through three passes: initial draft → self-critique → refined answer.
    /// Use for complex theory questions where accuracy matters more than latency.
    /// </summary>
    protected async Task<string> ChatWithCritiqueAsync(
        string userMessage,
        string? systemPrompt = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatHistoryTurn>? conversationHistory = null)
    {
        using var critiqueActivity = ChatbotActivitySource.Source.StartActivity(ChatbotActivitySource.AgentChatWithCritique);
        critiqueActivity?.SetTag(ChatbotActivitySource.TagAgentId, AgentId);

        // Every pass sees the prior turns: a critique without them reads a follow-up such as
        // "How many flats does it have?" as ambiguous, and the rewrite then hedges on a referent
        // the conversation already named.
        var draft = await ChatPassAsync("draft", userMessage, systemPrompt, cancellationToken, conversationHistory);

        var critiqueMessage = $"""
            I gave this answer to a music theory question. Identify any errors, missing context, or improvements. Be concise.

            QUESTION: {userMessage}
            ANSWER: {draft}
            """;
        var critique = await ChatPassAsync("critique", critiqueMessage, systemPrompt, cancellationToken, conversationHistory);

        var refineMessage = $"""
            Rewrite the answer incorporating the critique. Return valid JSON in the same format as before.

            QUESTION: {userMessage}
            ORIGINAL ANSWER: {draft}
            CRITIQUE: {critique}
            """;
        return await ChatPassAsync("rewrite", refineMessage, systemPrompt, cancellationToken, conversationHistory);
    }

    /// <summary>
    /// Streams a chat request to the LLM token-by-token using <see cref="IChatClient.GetStreamingResponseAsync"/>.
    /// </summary>
    /// <param name="userMessage">The user's message.</param>
    /// <param name="systemPrompt">Optional system prompt override; defaults to <see cref="BuildSystemPrompt"/>.</param>
    /// <param name="conversationHistory">Optional prior turns prepended to the request so the LLM has dialogue context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable that yields each text token as it arrives from the LLM.</returns>
    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string userMessage,
        string? systemPrompt = null,
        IReadOnlyList<ChatHistoryTurn>? conversationHistory = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (messages, options) = BuildRequest(userMessage, systemPrompt, conversationHistory);

        Logger.LogDebug("Agent {AgentId} streaming request: {Message}", AgentId, userMessage[..Math.Min(100, userMessage.Length)]);

        // Elapsed time includes the consumer's handling of each token between yields.
        var sw = Stopwatch.StartNew();
        long? firstTokenMs = null;
        string? model = null;
        long? inputTokens = null, outputTokens = null;
        int toolCalls = 0, length = 0;
        var succeeded = false;
        try
        {
            await foreach (var update in ChatClient.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                model ??= update.ModelId;
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case FunctionCallContent:
                            toolCalls++;
                            break;
                        case UsageContent usage:
                            inputTokens = (inputTokens ?? 0) + (usage.Details.InputTokenCount ?? 0);
                            outputTokens = (outputTokens ?? 0) + (usage.Details.OutputTokenCount ?? 0);
                            break;
                    }
                }

                var text = update.Text;
                if (!string.IsNullOrEmpty(text))
                {
                    firstTokenMs ??= sw.ElapsedMilliseconds;
                    length += text.Length;
                    yield return text;
                }
            }

            succeeded = true;
        }
        finally
        {
            LlmCallTrace.Report(new LlmCall(
                AgentId, "stream", model, sw.ElapsedMilliseconds, firstTokenMs,
                inputTokens, outputTokens, toolCalls, length, succeeded));
        }
    }

    /// <summary>
    /// User-facing answer when the model returned nothing usable. Shown to the
    /// user, so it must not read like an internal error marker.
    /// </summary>
    protected const string IncompleteAnswerFallback =
        "I couldn't finish that answer. Please try asking again, or rephrase the question.";

    /// <summary>
    /// Parses a JSON response from the LLM into a structured agent response.
    /// When the JSON cannot be parsed, the result is the <c>"result"</c> field of
    /// a cut-off object, else the prose around the JSON, else
    /// <paramref name="fallbackResult"/> — never the raw JSON.
    /// </summary>
    protected AgentResponse ParseStructuredResponse(string responseText, string fallbackResult)
    {
        try
        {
            var json = AgentResponseParser.ExtractJsonCandidate(responseText);

            var structured = JsonSerializer.Deserialize<StructuredAgentResponse>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (structured != null)
            {
                return new AgentResponse
                {
                    AgentId = AgentId,
                    Result = structured.Result,
                    Confidence = structured.Confidence,
                    Evidence = structured.Evidence,
                    Assumptions = structured.Assumptions,
                    Data = structured.Data
                };
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to parse structured JSON response from agent {AgentId}. Falling back to text.", AgentId);
        }

        // Never show raw JSON: prefer the "result" of a cut-off object, then the
        // prose around it, then the caller's user-facing fallback.
        var answer = AgentResponseParser.TryReadPartialResult(responseText);
        if (string.IsNullOrWhiteSpace(answer))
        {
            answer = AgentResponseParser.ProseOutsideJson(responseText);
        }

        return new AgentResponse
        {
            AgentId = AgentId,
            Result = string.IsNullOrWhiteSpace(answer) ? fallbackResult : answer,
            Confidence = 0.5f,
            Evidence = ["Fallback logic used due to parsing failure"],
            Assumptions = ["The agent response was not in the expected JSON format"]
        };
    }

    /// <inheritdoc />
    public virtual void Dispose()
    {
        // Subclasses may override to dispose resources
    }
}

/// <summary>
/// A single turn in a multi-turn conversation, used for history injection into agents.
/// </summary>
public sealed record ChatHistoryTurn(string Role, string Content);

/// <summary>
/// Represents a request to an agent.
/// </summary>
public record AgentRequest
{
    /// <summary>
    /// Gets or sets the user's query.
    /// </summary>
    public required string Query { get; init; }

    /// <summary>
    /// Gets or sets optional context about the current musical situation.
    /// </summary>
    public string? Context { get; init; }

    /// <summary>
    /// Gets or sets optional related voicing IDs for reference.
    /// </summary>
    public IReadOnlyList<string>? RelatedVoicingIds { get; init; }

    /// <summary>
    /// Gets or sets any key/value metadata.
    /// </summary>
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }

    /// <summary>
    /// Optional multi-turn conversation history for context-aware responses.
    /// </summary>
    public IReadOnlyList<ChatHistoryTurn>? ConversationHistory { get; init; }
}

/// <summary>
/// Internally used to parse structured the LLM JSON response.
/// </summary>
public record StructuredAgentResponse
{
    public required string Result { get; init; }
    public float Confidence { get; init; } = 0.85f;
    public List<string> Evidence { get; init; } = [];
    public List<string> Assumptions { get; init; } = [];
    public object? Data { get; init; }
}

/// <summary>
/// Represents a structured response from an agent.
/// </summary>
public record AgentResponse
{
    /// <summary>
    /// Gets or sets the main result/answer from the agent.
    /// </summary>
    public required string Result { get; init; }

    /// <summary>
    /// Gets or sets the confidence score (0.0 to 1.0).
    /// </summary>
    public required float Confidence { get; init; }

    /// <summary>
    /// Gets or sets evidence supporting the result.
    /// </summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    /// <summary>
    /// Gets or sets assumptions made by the agent.
    /// </summary>
    public IReadOnlyList<string> Assumptions { get; init; } = [];

    /// <summary>
    /// Gets or sets the agent that produced this response.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Gets or sets any structured data returned.
    /// </summary>
    public object? Data { get; init; }

    /// <summary>
    /// True when the request does not have the input shape this skill handles (for example no
    /// capo phrase for the capo skill), so a caller may route it to another handler. Distinct
    /// from a low-confidence answer to a request the skill recognized but could not resolve.
    /// </summary>
    public bool Declined { get; init; }

    /// <summary>
    /// Creates a low-confidence response indicating the agent cannot help.
    /// </summary>
    public static AgentResponse CannotHelp(string agentId, string reason) => new()
    {
        AgentId = agentId,
        Result = reason,
        Confidence = 0.0f,
        Evidence = [],
        Assumptions = ["Request falls outside agent's domain"]
    };

    /// <summary>
    /// Creates a <see cref="Declined"/> response for a request that lacks the argument the skill
    /// needs (no chord symbol, no key name), so the orchestrator continues to the next handler.
    /// <paramref name="reason"/> remains the result for callers that do not check
    /// <see cref="Declined"/>.
    /// </summary>
    public static AgentResponse Decline(string agentId, string reason) => new()
    {
        Declined = true,
        AgentId = agentId,
        Result = reason,
        Confidence = 0.0f,
        Evidence = [],
        Assumptions = ["Request lacks the input this skill handles"]
    };
}
