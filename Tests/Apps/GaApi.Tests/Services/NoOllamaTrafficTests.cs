namespace GaApi.Tests.Services;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using GA.Business.ML.Embeddings.Services;
using GA.Business.ML.Extensions;
using GA.Business.ML.Search;
using GA.Data.SemanticKernel.Embeddings;
using GA.Domain.Services.Fretboard.Voicings.Core;
using GaApi.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

/// <summary>
///     With no <c>AI:*</c> setting at all, GaApi runs on its defaults (<c>claude</c> + <c>onnx</c>) and
///     sends nothing to Ollama: not at startup, not from <c>/api/chatbot/status</c>, and not from the
///     services that used to call it directly. The chat client and embedders are fakes. Ollama's base URL points at a local listener that counts connections, so a
///     request made with a hand-built <see cref="HttpClient" /> is caught too; every
///     <see cref="IHttpClientFactory" /> request is recorded and answered 400 without leaving the process.
/// </summary>
[TestFixture]
[NonParallelizable]
public class NoOllamaTrafficTests
{
    private const string OllamaDefaultPort = ":11434";

    [Test]
    public async Task Defaults_ExerciseEveryMigratedPath_NoRequestReachesOllama()
    {
        using var sentinel = new ConnectionCountingListener();
        var factoryRequests = new ConcurrentQueue<Uri>();
        var chat = new CountingChatClient();
        var embeddings = new CountingEmbeddingGenerator();

        using var factory = new TestWebApplicationFactory(pinProviders: false).WithWebHostBuilder(builder =>
        {
            // Not an AI:* setting: the claude default builds its client eagerly and needs a key.
            // The fake below replaces the client, so nothing is ever sent with it.
            builder.UseSetting("Anthropic:ApiKey", "test-key-never-sent");
            builder.UseSetting("Ollama:Endpoint", sentinel.BaseUrl);
            builder.UseSetting("Ollama:BaseUrl", sentinel.BaseUrl);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chat);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new FixedEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<EnhancedVoicingSearchService>();
                services.AddSingleton(TextEmbeddingVoicingSearch());
                services.ConfigureHttpClientDefaults(http =>
                    http.AddHttpMessageHandler(() => new RecordingHandler(factoryRequests)));
            });
        });

        // Every path runs even when an earlier one fails, so one run reports all of them.
        var failures = new List<string>();

        async Task Exercise(string path, Func<Task> call)
        {
            try
            {
                await call();
            }
            catch (Exception ex)
            {
                failures.Add($"{path}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Startup, including the hosted services and the ONNX startup check (satisfied by the fakes).
        _ = factory.Server;
        using var client = factory.CreateClient();
        // Outside Development, /api/chatbot/* asks for an X-Api-Key header.
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-key-never-checked");
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        var aiSettings = services.GetRequiredService<IConfiguration>()
            .GetSection("AI").AsEnumerable().Where(pair => pair.Value is not null).Select(pair => pair.Key).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(aiSettings, Is.Empty, "the host must run with no AI:* setting at all");
            Assert.That(services.GetRequiredService<ChatProviderSelection>().Provider, Is.EqualTo("claude"));
            Assert.That(services.GetServices<IHostedService>().OfType<OnnxEmbeddingStartupCheck>(),
                Is.Not.Empty, "the onnx default is selected and checked at startup");
        });

        var statusCode = HttpStatusCode.InternalServerError;
        await Exercise("status", async () => statusCode = (await client.GetAsync("/api/chatbot/status")).StatusCode);

        // Voicing search on the text-embedding path (no OPTIC-K index).
        var embeddedBefore = embeddings.Calls;
        await Exercise("knowledge source", () =>
            services.GetRequiredService<ISemanticKnowledgeSource>().SearchAsync("jazzy Cmaj7", 3, CancellationToken.None));
        var knowledgeEmbedded = embeddings.Calls > embeddedBefore;

        // The startup indexer's batch embedder.
        embeddedBefore = embeddings.Calls;
        var vectorCount = 0;
        await Exercise("batch embedder", async () => vectorCount = (await services.GetRequiredService<IBatchEmbeddingService>()
            .GenerateBatchEmbeddingsAsync(["C major triad", "G7 shell"], CancellationToken.None)).Length);
        var batchEmbedded = embeddings.Calls > embeddedBefore;

        // Harmonic Nebula sidekick, both modes, default provider.
        var nebula = services.GetRequiredService<NebulaSidekickService>();
        var chattedBefore = chat.Calls;
        NebulaChatReply? fast = null;
        NebulaChatReply? scholar = null;
        await Exercise("nebula fast", async () => fast = await nebula.ChatAsync(
            new NebulaChatRequest("What is a drop 2 voicing?", null, null), CancellationToken.None));
        await Exercise("nebula scholar", async () => scholar = await nebula.ChatAsync(
            new NebulaChatRequest("Explain voice leading", [new NebulaChatTurn("user", "hi")], null, "scholar"),
            CancellationToken.None));
        var nebulaChats = chat.Calls - chattedBefore;

        // Visual critic: the Claude call is answered 400 by the recording handler.
        await Exercise("visual critic", () =>
            services.GetRequiredService<VisualCriticService>().AnalyzeScreenshotAsync("iVBORw0KGgo="));

        // Pipeline stages without a Claude Code CLI.
        chattedBefore = chat.Calls;
        await Exercise("pipeline", () => services.GetRequiredService<PipelineExecutionService>()
            .GenerateWithoutCliAsync("Plan the next step", CancellationToken.None));
        var pipelineChatted = chat.Calls > chattedBefore;

        var ollamaRequests = factoryRequests
            .Where(uri => uri.Authority == sentinel.Authority || uri.Authority.EndsWith(OllamaDefaultPort, StringComparison.Ordinal))
            .Select(uri => uri.ToString())
            .ToList();
        Assert.Multiple(() =>
        {
            Assert.That(ollamaRequests, Is.Empty, "IHttpClientFactory requests to Ollama");
            Assert.That(sentinel.Connections, Is.Zero, "connections to the Ollama base URL");
            Assert.That(failures, Is.Empty, "paths that threw");
            Assert.That(statusCode, Is.EqualTo(HttpStatusCode.OK), "status endpoint");
            Assert.That(knowledgeEmbedded, Is.True, "the knowledge source embeds through the configured generator");
            Assert.That(vectorCount, Is.EqualTo(2), "batch embedder vectors");
            Assert.That(batchEmbedded, Is.True, "the batch embedder uses the configured generator");
            Assert.That(fast?.Error, Is.Null, "nebula fast mode error");
            Assert.That(scholar?.Error, Is.Null, "nebula scholar mode error");
            Assert.That(nebulaChats, Is.EqualTo(2), "both nebula modes answer through the chat client");
            Assert.That(pipelineChatted, Is.True, "the pipeline fallback generates through the chat client");
        });
    }

    /// <summary>A voicing search over a text-embedding strategy whose results are always empty.</summary>
    private static EnhancedVoicingSearchService TextEmbeddingVoicingSearch()
    {
        var strategy = new Mock<IVoicingSearchStrategy>();
        strategy.SetupGet(s => s.IsAvailable).Returns(true);
        strategy.SetupGet(s => s.Name).Returns("text-stub");
        strategy.SetupGet(s => s.QuerySpace).Returns(QueryVectorSpace.TextEmbedding);
        strategy.Setup(s => s.InitializeAsync(It.IsAny<IEnumerable<VoicingEmbedding>>())).Returns(Task.CompletedTask);
        strategy.Setup(s => s.SemanticSearchAsync(It.IsAny<double[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        strategy.Setup(s => s.HybridSearchAsync(It.IsAny<double[]>(), It.IsAny<VoicingSearchFilters>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        strategy.Setup(s => s.UnsupportedPopulatedFilters(It.IsAny<VoicingSearchFilters>())).Returns([]);

        var search = new EnhancedVoicingSearchService(new VoicingIndexingService(), strategy.Object);
        search.InitializeEmbeddingsAsync(_ => Task.FromResult(Array.Empty<double>())).GetAwaiter().GetResult();
        return search;
    }

    /// <summary>Accepts and immediately closes every connection, counting them.</summary>
    private sealed class ConnectionCountingListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _connections;

        public ConnectionCountingListener()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Authority => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public string BaseUrl => $"http://{Authority}";

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var socket = await _listener.AcceptSocketAsync(_stop.Token);
                    Interlocked.Increment(ref _connections);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }

    /// <summary>Records each request and answers 400, which the resilience handler does not retry, so no factory request leaves the process.</summary>
    private sealed class RecordingHandler(ConcurrentQueue<Uri> requests) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri)
            {
                requests.Enqueue(uri);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { RequestMessage = request });
        }
    }

    private sealed class FixedEmbeddingGeneratorFactory(IEmbeddingGenerator<string, Embedding<float>> embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    private sealed class CountingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f }))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class CountingChatClient : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new AiChatResponse(new ChatMessage(ChatRole.Assistant, "A drop 2 voicing lowers the second voice.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "A drop 2 voicing lowers the second voice.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
