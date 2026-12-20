namespace GaApi.Tests.Hubs;

using GA.Business.Core.Orchestration.Abstractions;
using GA.Business.Core.Orchestration.Services;
using GA.Business.Core.Orchestration.Trace;
using GA.Business.ML.Agents.Intents;
using GA.Business.ML.Agents.Memory;
using GA.Business.ML.Extensions;
using GaApi.Hubs;
using GaApi.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;

/// <summary>
///     Runs the hub against the production-wired intake and orchestrator: turns removed by
///     <see cref="ChatbotHub.ClearHistory" /> must reach neither the agent prompt nor the
///     intent-routing query. The orchestrator keeps its own per-session store, so clearing
///     only the hub's copy is not enough. Model and embedder are fakes; no network is used.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ChatbotHubClearHistoryTests
{
    private const string FirstTurn = "My favorite guitarist is Django Reinhardt.";

    // Deictic, so RoutingContextEnricher prepends the prior user turn when it finds one.
    private const string FollowUp = "Tell me more";

    private static readonly string[] TelemetryOptOuts =
        ["GA_ROUTING_NO_TELEMETRY", "GA_QUERY_EMBEDDING_NO_LOG"];

    private readonly Dictionary<string, string?> _priorEnvironment = [];
    private RecordingChatClient _chat = null!;
    private RecordingEmbeddingGenerator _embeddings = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private IServiceScope _scope = null!;
    private string _storeDirectory = null!;

    [SetUp]
    public void SetUp()
    {
        foreach (var name in TelemetryOptOuts)
        {
            _priorEnvironment[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, "1");
        }

        _storeDirectory = Directory.CreateTempSubdirectory("ga-clear-history-").FullName;
        _chat = new RecordingChatClient();
        _embeddings = new RecordingEmbeddingGenerator();
        _factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            // Unreachable Ollama: a call the fakes miss fails instead of reaching a local model.
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatReadinessProbe>();
                services.AddSingleton<IChatReadinessProbe, PermissiveChatReadinessProbe>();
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent, DecliningIntent>();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new FixedEmbeddingGeneratorFactory(_embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(_chat);

                // Filter extraction posts to Ollama directly; answer at once, without its retries.
                services.AddHttpClient("ollama").ConfigurePrimaryHttpMessageHandler(() => new EmptyFiltersHandler());

                // The hooks persist turns; keep them out of the developer's ~/.ga files.
                services.RemoveAll<MemoryStore>();
                services.AddSingleton(new MemoryStore(Path.Combine(_storeDirectory, "memory.json")));
                services.RemoveAll<ChatTranscriptStore>();
                services.AddSingleton(new ChatTranscriptStore(Path.Combine(_storeDirectory, "transcripts.json")));
            });
        });
        _scope = _factory.Services.CreateScope();
    }

    [TearDown]
    public void TearDown()
    {
        _scope.Dispose();
        _factory.Dispose();
        _chat.Dispose();
        _embeddings.Dispose();
        Directory.Delete(_storeDirectory, recursive: true);
        foreach (var (name, value) in _priorEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    /// <summary>Control: without a clear, both channels carry the prior turn, so the tests below can fail.</summary>
    [Test]
    public async Task FollowUp_WithoutClear_CarriesThePriorTurn()
    {
        var (prompts, routingQueries) = await RunFollowUpAsync(clear: false);

        Assert.Multiple(() =>
        {
            Assert.That(prompts, Has.Some.Contains(FirstTurn).IgnoreCase);
            Assert.That(routingQueries, Has.Some.Contains(FirstTurn).IgnoreCase);
        });
    }

    [Test]
    public async Task FollowUp_AfterClear_DoesNotSendClearedTurnsToTheAgent()
    {
        var (prompts, _) = await RunFollowUpAsync(clear: true);

        Assert.That(prompts, Is.Not.Empty, "the follow-up must reach the agent");
        Assert.That(prompts, Has.None.Contains(FirstTurn).IgnoreCase);
    }

    [Test]
    public async Task FollowUp_AfterClear_DoesNotRouteOnClearedTurns()
    {
        var (_, routingQueries) = await RunFollowUpAsync(clear: true);

        Assert.That(routingQueries, Is.Not.Empty, "the follow-up must reach the intent router");
        Assert.That(routingQueries, Has.None.Contains(FirstTurn).IgnoreCase);
    }

    /// <summary>Sends two messages and returns what the model and the embedder saw for the second.</summary>
    private async Task<(string[] Prompts, string[] RoutingQueries)> RunFollowUpAsync(bool clear)
    {
        var hub = CreateHub($"hub-clear-{Guid.NewGuid():N}");
        await hub.SendMessage(FirstTurn);
        if (clear)
        {
            await hub.ClearHistory();
        }

        var promptCount = _chat.Prompts.Length;
        var embeddedCount = _embeddings.Texts.Length;
        await hub.SendMessage(FollowUp);

        return (_chat.Prompts[promptCount..], _embeddings.Texts[embeddedCount..]);
    }

    private ChatbotHub CreateHub(string connectionId)
    {
        var context = new Mock<HubCallerContext>();
        context.Setup(x => x.ConnectionId).Returns(connectionId);
        context.Setup(x => x.ConnectionAborted).Returns(CancellationToken.None);

        var clients = new Mock<IHubCallerClients>();
        clients.Setup(x => x.Caller).Returns(Mock.Of<ISingleClientProxy>());

        var services = _scope.ServiceProvider;
        return new ChatbotHub(
            NullLogger<ChatbotHub>.Instance,
            services.GetRequiredService<IChatIntake>(),
            services.GetRequiredService<IAgenticTraceCapture>(),
            services.GetRequiredService<ChatbotSessionOrchestrator>(),
            Mock.Of<ISemanticKnowledgeSource>(),
            Options.Create(new ChatbotHubOptions()))
        {
            Context = context.Object,
            Clients = clients.Object
        };
    }

    /// <summary>Makes the router embed every query, then lets the message fall through to the agent.</summary>
    private sealed class DecliningIntent : IIntent
    {
        public string Id => "skill.declining";
        public string Description => "Declining test intent";
        public IReadOnlyList<string> ExamplePrompts => ["Example prompt"];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntentResult("declined", Confidence: 0.1f, Declined: true));
    }

    private sealed class EmptyFiltersHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"response":"{}"}""")
            });
    }

    private sealed class FixedEmbeddingGeneratorFactory(RecordingEmbeddingGenerator embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    private sealed class RecordingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _texts = [];

        public string[] Texts
        {
            get { lock (_gate) return [.. _texts]; }
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var texts = values.ToList();
            lock (_gate) _texts.AddRange(texts);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                texts.Select(_ => new Embedding<float>(new[] { 1f, 0f, 0f }))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private const string Answer = "Gypsy jazz with fast runs.";
        private readonly Lock _gate = new();
        private readonly List<string> _prompts = [];

        public string[] Prompts
        {
            get { lock (_gate) return [.. _prompts]; }
        }

        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Record(messages);
            return Task.FromResult(new AiChatResponse(new AiChatMessage(ChatRole.Assistant, Answer)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Record(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, Answer);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private void Record(IEnumerable<AiChatMessage> messages)
        {
            var prompt = string.Join("\n", messages.Select(message => message.Text));
            lock (_gate) _prompts.Add(prompt);
        }
    }
}
