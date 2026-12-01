namespace GaApi.Tests.Services;

using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Agents.Hooks;
using GA.Business.ML.Agents.Intents;
using GA.Business.ML.Agents.Language;
using GA.Business.ML.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// A message in another language reaches the deterministic skills in English, and their English
/// answer goes back in the user's language, on both entry points. The history keeps the message
/// as the user wrote it.
/// </summary>
[TestFixture]
public class TranslatedSkillAnswerTests
{
    private const string French = "Dans quelle tonalité est la grille Am F C G ?";
    private const string English = "What key is the progression Am F C G in?";

    [TestCase(false)]
    [TestCase(true)]
    public async Task FrenchQuestion_IsAnsweredByTheSkill_InFrench(bool streaming)
    {
        var intent = new RecordingIntent();
        using var factory = CreateFactory(intent);
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var history = factory.Services.GetRequiredService<ConversationHistoryStore>();
        var sessionId = $"translate-{streaming}";
        var request = new ChatRequest(French, SessionId: sessionId);

        var streamed = new List<string>();
        var response = streaming
            ? await orchestrator.AnswerStreamingAsync(request, token => { streamed.Add(token); return Task.CompletedTask; })
            : await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(intent.Queries, Is.EqualTo(new[] { English }));
            Assert.That(response.NaturalLanguageAnswer, Is.EqualTo("[French] The progression is in A minor."));
            Assert.That(history.GetHistory(sessionId).Select(t => t.Content),
                Is.EqualTo(new[] { French, "[French] The progression is in A minor." }));
        });
        if (streaming)
            Assert.That(string.Concat(streamed).TrimEnd(), Is.EqualTo(response.NaturalLanguageAnswer));
    }

    private static WebApplicationFactory<Program> CreateFactory(RecordingIntent intent, IChatClient? chat = null) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                if (chat is not null)
                {
                    services.RemoveAll<IChatClient>();
                    services.AddSingleton(chat);
                }
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(intent);
                var embeddings = new ConstantEmbeddingGenerator();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatHook>();
                services.RemoveAll<IChatTranslator>();
                services.AddSingleton<IChatTranslator>(new FakeTranslator());
            });
        });

    // The skill declines, so the LLM agent path answers: it is routed on the English text and
    // answers the message as the user wrote it, in the user's language.
    [Test]
    public async Task FrenchQuestion_ReachesTheLlmAgentAsWritten()
    {
        var chat = new RecordingChatClient();
        using var factory = CreateFactory(new RecordingIntent(declines: true), chat);
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();

        var response = await orchestrator.AnswerAsync(new ChatRequest(French, SessionId: "translate-agent"));

        Assert.Multiple(() =>
        {
            // The filter extractor and the agent router read the English text; only the agent's
            // own call carries the message as written.
            Assert.That(chat.UserMessages, Has.Some.Contains(French));
            Assert.That(response.NaturalLanguageAnswer, Does.Not.StartWith("[French]"),
                "an answer in the user's language is not translated again");
        });
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Lock _gate = new();
        private readonly List<string> _userMessages = [];

        public IReadOnlyList<string> UserMessages
        {
            get { lock (_gate) return [.. _userMessages]; }
        }

        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            lock (_gate) _userMessages.AddRange(messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            return Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(
                new ChatMessage(ChatRole.Assistant, "La grille est en la mineur.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (_gate) _userMessages.AddRange(messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "La grille est en la mineur.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class FakeTranslator : IChatTranslator
    {
        public Task<TranslatedMessage?> ToEnglishAsync(string message, CancellationToken cancellationToken = default) =>
            Task.FromResult(message == French ? new TranslatedMessage("French", English) : null);

        // Like LlmChatTranslator, an answer that is not English stays as it is.
        public Task<string> FromEnglishAsync(string answer, string language, CancellationToken cancellationToken = default) =>
            Task.FromResult(QueryLanguage.LooksEnglish(answer) ? $"[{language}] {answer}" : answer);
    }

    private sealed class RecordingIntent(bool declines = false) : IIntent
    {
        private readonly Lock _gate = new();
        private readonly List<string> _queries = [];

        public IReadOnlyList<string> Queries
        {
            get { lock (_gate) return [.. _queries]; }
        }

        public string Id => "skill.keyidentification";
        public string Description => "Identifies the key of a progression";
        public IReadOnlyList<string> ExamplePrompts => ["What key is C Am F G in?"];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default)
        {
            lock (_gate) _queries.Add(query);
            return Task.FromResult(declines
                ? new IntentResult("declined", Confidence: 0.1f, Declined: true)
                : new IntentResult("The progression is in A minor.", Confidence: 0.9f));
        }
    }

    private sealed class ConstantEmbeddingGeneratorFactory(ConstantEmbeddingGenerator embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    private sealed class ConstantEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
