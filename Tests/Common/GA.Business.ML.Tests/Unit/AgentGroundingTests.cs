namespace GA.Business.ML.Tests.Unit;

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Agents;
using GA.Business.ML.Providers;
using GA.Providers.Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Pins that every agent call, buffered or streamed, offers the grounding tools and the instruction to use
/// them, and that a tool call actually runs the domain code. Clients that cannot run tool calls get
/// neither: the call would come back as an empty answer.
/// </summary>
[TestFixture]
public class AgentGroundingTests
{
    private static readonly string[] ToolNames = ["ga_chord_tones", "ga_shape_notes", "ga_interval_compute"];

    [Test]
    public async Task BufferedCall_RunsTheChordToolAndAnswersFromItsResult()
    {
        var inner = new ToolCallingClient();
        using var agent = new ProbeAgent(inner.AsBuilder().UseFunctionInvocation().Build());

        var answer = await agent.AskAsync("How does Dmaj7 differ from Dm7?");

        Assert.Multiple(() =>
        {
            Assert.That(inner.Requests[0].Options?.Tools?.Select(t => t.Name), Is.SupersetOf(ToolNames));
            Assert.That(inner.Requests[0].SystemPrompt, Does.Contain("call ga_chord_tones"));
            Assert.That(inner.ToolResult, Does.Contain("F#").And.Contain("C#"), "the tool must run the domain spelling");
            Assert.That(answer, Is.EqualTo("grounded answer"));
        });
    }

    [Test]
    public async Task StreamedCall_OffersTheSameTools()
    {
        var inner = new ToolCallingClient();
        using var agent = new ProbeAgent(inner.AsBuilder().UseFunctionInvocation().Build());

        var text = string.Concat(await agent.ProcessStreamingAsync("How does Dmaj7 differ from Dm7?").ToListAsync());

        Assert.Multiple(() =>
        {
            Assert.That(inner.Requests[0].Options?.Tools?.Select(t => t.Name), Is.SupersetOf(ToolNames));
            Assert.That(inner.Requests[0].SystemPrompt, Does.Contain("call ga_shape_notes"));
            Assert.That(inner.ToolResult, Does.Contain("F#"));
            Assert.That(text, Is.EqualTo("grounded answer"));
        });
    }

    [Test]
    public async Task ClientWithoutFunctionInvocation_GetsNoToolsAndNoInstruction()
    {
        var inner = new ToolCallingClient { CallTools = false };
        using var agent = new ProbeAgent(inner);

        await agent.AskAsync("How does Dmaj7 differ from Dm7?");

        Assert.That(inner.Requests[0].Options?.Tools, Is.Null.Or.Empty);
        Assert.That(inner.Requests[0].SystemPrompt, Does.Not.Contain("ga_chord_tones"));
    }

    [Test]
    public async Task ProductionClientChain_SendsTheToolsAndReturnsTheDomainResultToTheModel()
    {
        // The GaApi chain: health wrapper → cascade → Anthropic client with its own function-invocation loop.
        // The agent must find that loop through both wrappers, and the loop must run the domain tool.
        // The tool_use block carries "caller", as the live API sends it (measured 2026-11-28): without it,
        // Anthropic SDK 12.8.0 parses the block as a bare AIContent and the loop never sees a call.
        var handler = new ScriptedAnthropicHandler(
            """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5",
             "content":[{"type":"tool_use","id":"toolu_1","name":"ga_chord_tones","input":{"first":"Dm7","second":"Dmaj7"},"caller":{"type":"direct"}}],
             "stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
            """,
            """
            {"id":"msg_2","type":"message","role":"assistant","model":"claude-haiku-5-5",
             "content":[{"type":"text","text":"Dmaj7 raises the third and the seventh: F# and C#."}],
             "stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":30,"output_tokens":12}}
            """);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key", ["Anthropic:Model"] = "claude-haiku-5-5" })
            .Build();
        var anthropic = AnthropicProvider.CreateChatClientFromConfig(config, handler);
        var chain = new GenerationHealthChatClient(
            new CascadingChatClient(anthropic, new ToolCallingClient { CallTools = false }),
            new ChatGenerationHealth());
        using var agent = new ProbeAgent(chain);

        var answer = await agent.AskAsync("How does Dmaj7 differ from Dm7?");

        Assert.Multiple(() =>
        {
            Assert.That(handler.Bodies, Has.Count.EqualTo(2));
            Assert.That(handler.Bodies[0].RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()),
                Is.SupersetOf(ToolNames));
            Assert.That(handler.Bodies[0].RootElement.GetProperty("system").GetRawText(), Does.Contain("call ga_chord_tones"));
            Assert.That(handler.Bodies[1].RootElement.GetProperty("messages").GetRawText(),
                Does.Contain("tool_result").And.Contain("F#").And.Contain("C#"));
            Assert.That(answer, Is.EqualTo("Dmaj7 raises the third and the seventh: F# and C#."));
        });
    }

    private sealed class ScriptedAnthropicHandler(params string[] responses) : HttpMessageHandler
    {
        private int _next;
        public List<JsonDocument> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[Math.Min(_next++, responses.Length - 1)], Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class ProbeAgent(IChatClient client) : GuitarAlchemistAgentBase(client, NullLogger.Instance)
    {
        public override string AgentId => "probe";
        public override string Name => "Probe";
        public override string Description => "Test agent";
        public override IReadOnlyList<string> Capabilities => ["theory"];

        public Task<string> AskAsync(string query) => ChatAsync(query);

        public override Task<AgentResponse> ProcessAsync(AgentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>First request: asks for ga_chord_tones(Dm7, Dmaj7). Next request: answers, keeping the tool result.</summary>
    private sealed class ToolCallingClient : IChatClient
    {
        public bool CallTools { get; init; } = true;
        public List<(ChatOptions? Options, string SystemPrompt)> Requests { get; } = [];
        public string? ToolResult { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(Next([.. messages], options)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var message = Next([.. messages], options);
            yield return new ChatResponseUpdate(message.Role, message.Contents);
        }

        private ChatMessage Next(List<ChatMessage> messages, ChatOptions? options)
        {
            Requests.Add((options, messages.First(m => m.Role == ChatRole.System).Text));
            var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault();
            if (result is not null)
            {
                ToolResult = result.Result is JsonElement json ? json.GetRawText() : JsonSerializer.Serialize(result.Result);
                return new ChatMessage(ChatRole.Assistant, "grounded answer");
            }

            return CallTools
                ? new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "ga_chord_tones", new Dictionary<string, object?> { ["first"] = "Dm7", ["second"] = "Dmaj7" })])
                : new ChatMessage(ChatRole.Assistant, "plain answer");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
