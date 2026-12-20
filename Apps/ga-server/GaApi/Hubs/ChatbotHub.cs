namespace GaApi.Hubs;

using System.Collections.Concurrent;
using GA.Business.Core.Orchestration.Abstractions;
using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Trace;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Services;

/// <summary>
///     SignalR hub for real-time chatbot interactions with shared orchestration pipeline.
///     Anonymous: this hub backs the public demo at demos.guitaralchemist.com/chatbot/,
///     so it accepts unauthenticated WebSocket negotiations. Per-conversation state
///     is keyed by Context.ConnectionId, not by an authenticated user identity.
///     Depends on the host-neutral <see cref="IChatApplicationService"/> rather
///     than ProductionOrchestrator directly so all GaApi chat surfaces share
///     one composition root for orchestration features (codex CLI 2026-05-07).
/// </summary>
[AllowAnonymous]
public sealed class ChatbotHub(
    ILogger<ChatbotHub> logger,
    IChatIntake chatIntake,
    IAgenticTraceCapture traceCapture,
    ChatbotSessionOrchestrator sessionOrchestrator,
    ISemanticKnowledgeSource semanticKnowledge,
    IOptions<ChatbotHubOptions> hubOptions)
    : Hub
{
    private static readonly ConcurrentDictionary<string, List<ChatMessage>> _conversations = new();
    private const int MaxStoredMessages = 50;

    // Per-connection rate limit. The HTTP PartitionedRateLimiter only fires
    // on the WebSocket upgrade — once a connection is established, every
    // SendMessage invocation is in-band and bypasses the limiter. Without
    // this gate, a single anonymous client can call SendMessage in a tight
    // loop and burn the deployment's ANTHROPIC_API_KEY (each call hits
    // Anthropic Haiku 4.5). See PR #151 review (security sec-2,
    // reliability rel-002). Token bucket: 1 message/sec sustained, 5 burst.
    private const int    RateLimitMaxBurst    = 5;
    private static readonly TimeSpan RateLimitRefillInterval = TimeSpan.FromSeconds(1);
    private const int    MaxMessageLength     = 4_000;
    private static readonly ConcurrentDictionary<string, RateLimitBucket> _rateLimits = new();

    private sealed class RateLimitBucket
    {
        public int Tokens;
        public DateTime LastRefill;
    }

    private static bool TryConsumeRateLimitToken(string connectionId)
    {
        var bucket = _rateLimits.GetOrAdd(connectionId, _ => new RateLimitBucket
        {
            Tokens     = RateLimitMaxBurst,
            LastRefill = DateTime.UtcNow,
        });
        lock (bucket)
        {
            var now     = DateTime.UtcNow;
            var elapsed = now - bucket.LastRefill;
            var refill  = (int)(elapsed.TotalSeconds / RateLimitRefillInterval.TotalSeconds);
            if (refill > 0)
            {
                bucket.Tokens     = Math.Min(RateLimitMaxBurst, bucket.Tokens + refill);
                bucket.LastRefill = now;
            }
            if (bucket.Tokens <= 0) return false;
            bucket.Tokens--;
            return true;
        }
    }

    public async Task SendMessage(string message, bool useSemanticSearch = true)
    {
        var connectionId = Context.ConnectionId;
        var trimmedMessage = message?.Trim();

        if (string.IsNullOrWhiteSpace(trimmedMessage))
        {
            await Clients.Caller.SendAsync("Error", "Message cannot be empty.");
            return;
        }

        if (trimmedMessage.Length > MaxMessageLength)
        {
            await Clients.Caller.SendAsync("Error",
                $"Message exceeds {MaxMessageLength} characters. Please shorten and retry.");
            return;
        }

        if (!TryConsumeRateLimitToken(connectionId))
        {
            logger.LogInformation(
                "ChatbotHub: rate limit hit for connection {ConnectionId} — anonymous flooding suspected",
                connectionId);
            await Clients.Caller.SendAsync("Error",
                "You're sending messages too quickly. Please wait a moment.");
            return;
        }

        var history = _conversations.GetOrAdd(connectionId, _ => []);
        var connectionAborted = Context.ConnectionAborted;

        // The stall budget bounds the wait for the first text and then between two pieces
        // of it, not the whole answer: a long answer that keeps streaming is never cut off.
        var stallTimeout = hubOptions.Value.StallTimeout;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(connectionAborted);
        stall.CancelAfter(stallTimeout);
        var cancellationToken = stall.Token;

        try
        {
            // Cross the chat intake seam (#1): it owns validation + gating + dispatch, and
            // this hub only maps the run's events to SignalR messages.
            // SessionId = Context.ConnectionId — SignalR's server-issued ConnectionId is a
            // 128-bit cryptographically-random per-tab handle (default
            // IConnectionIdGenerator), exactly what MemoryHook needs to scope retrieval per
            // conversation rather than across every anonymous tab (PR #157 Phase A). The
            // seam takes it as an opaque id. Rate-limit + length cap stay here above
            // (SignalR-specific: the HTTP limiter only fires on the WS upgrade).
            // Forward the stored per-connection turns like the REST and AG-UI transports do.
            await foreach (var chatEvent in chatIntake.RunAsync(
                               new ChatIntakeRequest(trimmedMessage, connectionId, ToConversationTurns(history)),
                               cancellationToken))
            {
                switch (chatEvent)
                {
                    case ChatEvent.Routing routing:
                        // Grounding is included when the intent that handled the request was
                        // deterministic-compute-backed (e.g. ix-algebra) so the SPA can surface
                        // "this came from a verifiable source vs an LLM guess", the same field
                        // ChatbotController returns.
                        await Clients.Caller.SendAsync("MessageRoutingMetadata", new
                        {
                            agentId = routing.AgentId,
                            confidence = routing.Confidence,
                            routingMethod = routing.Method,
                            grounding = routing.Grounding is null
                                ? null
                                : new
                                {
                                    source = routing.Grounding.Source,
                                    revision = routing.Grounding.Revision,
                                    queryType = routing.Grounding.QueryType
                                },
                            trace = traceCapture.Build()
                        }, cancellationToken);
                        break;
                    case ChatEvent.TextDelta delta:
                        await Clients.Caller.SendAsync("ReceiveMessageChunk", delta.Text, cancellationToken);
                        stall.CancelAfter(stallTimeout);
                        break;
                    case ChatEvent.Completed completed:
                        var answer = completed.Response.NaturalLanguageAnswer ?? string.Empty;
                        RecordTurn(connectionId, history, trimmedMessage, answer);
                        await Clients.Caller.SendAsync("MessageComplete", answer, CancellationToken.None);
                        return;
                    case ChatEvent.Failed failed:
                        var errorMessage = failed.Rejection switch
                        {
                            ChatIntakeError.Busy => "Service is busy. Please try again in a few seconds.",
                            ChatIntakeError.Validation v => v.Reason,
                            _ => "Failed to process message. Please try again."
                        };
                        if (failed.Rejection is null)
                            logger.LogError("Chat run {RunId} failed for {ConnectionId}: {Error}",
                                failed.RunId, connectionId, failed.Message);
                        await Clients.Caller.SendAsync("Error", errorMessage, CancellationToken.None);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (!connectionAborted.IsCancellationRequested)
        {
            // The stall budget ran out, not the connection: the caller is still there to tell.
            logger.LogWarning(
                "Chat run for {ConnectionId} stalled for {StallTimeout}; reporting an error",
                connectionId, stallTimeout);
            await Clients.Caller.SendAsync("Error",
                "The answer is taking too long. Please try again.", CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Streaming cancelled for {ConnectionId}", connectionId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing message from {ConnectionId}", connectionId);
            await Clients.Caller.SendAsync("Error", "Failed to process message. Please try again.");
        }
    }

    public Task ClearHistory()
    {
        var connectionId = Context.ConnectionId;
        _conversations.TryRemove(connectionId, out _);
        logger.LogInformation("Cleared conversation history for {ConnectionId}", connectionId);
        return Task.CompletedTask;
    }

    public Task<List<ChatMessage>> GetHistory()
    {
        var connectionId = Context.ConnectionId;
        return _conversations.TryGetValue(connectionId, out var history)
            ? Task.FromResult(history.ToList())
            : Task.FromResult<List<ChatMessage>>([]);
    }

    public async Task<List<SemanticSearchResult>> SearchKnowledge(string query, int limit = 10)
    {
        try
        {
            var cancellationToken = Context.ConnectionAborted;
            var results = await semanticKnowledge.SearchAsync(query, Math.Clamp(limit, 1, 50), cancellationToken);

            return
            [
                .. results.Select((r, i) => new SemanticSearchResult
                {
                    Id = $"voicing-{i}",
                    Content = r.Content,
                    Category = "Voicings",
                    Score = r.Score,
                    Reason = "Semantic match"
                })
            ];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error searching knowledge for query: {Query}",
                query.Length > 100 ? query[..100] + "…" : query);
            throw;
        }
    }

    public override async Task OnConnectedAsync()
    {
        logger.LogInformation("Client {ConnectionId} connected to chatbot hub", Context.ConnectionId);
        await Clients.Caller.SendAsync("Connected", "Welcome to Guitar Alchemist Chatbot!");
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var connectionId = Context.ConnectionId;
        logger.LogInformation("Client {ConnectionId} disconnected from chatbot hub", connectionId);
        _conversations.TryRemove(connectionId, out _);
        _rateLimits.TryRemove(connectionId, out _);
        await base.OnDisconnectedAsync(exception);
    }

    // Snapshot the stored turns (already normalized on write). Never null: null would make the
    // orchestrator fall back to its own session store, which still holds cleared turns (#1007).
    private static List<ConversationTurn> ToConversationTurns(List<ChatMessage> history) =>
        [.. history.Select(message => new ConversationTurn(message.Role, message.Content, DateTimeOffset.UtcNow))];

    // Normalise and store history; cap at MaxStoredMessages to bound per-session memory.
    private void RecordTurn(string connectionId, List<ChatMessage> history, string message, string answer)
    {
        var updatedHistory = sessionOrchestrator.NormalizeHistory(
            history.Concat([
                new ChatMessage { Role = "user", Content = message },
                new ChatMessage { Role = "assistant", Content = answer }
            ]));
        _conversations[connectionId] = updatedHistory.Count > MaxStoredMessages
            ? [.. updatedHistory.TakeLast(MaxStoredMessages)]
            : updatedHistory;
    }
}
