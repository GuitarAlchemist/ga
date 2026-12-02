namespace GaApi.Tests.Services;

using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Intents;
using GA.Business.ML.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;

/// <summary>
/// A semantic intent that declines a message must not answer it: the production orchestrator
/// continues to the LLM agent path, which receives the conversation history. Runs without
/// Ollama by replacing the embedder, chat client, and intent registry with deterministic fakes.
/// </summary>
[TestFixture]
public class DeclinedIntentFallThroughTests
{
    private const string DeclineText = "not a message this intent handles";
    private const string PriorTurn = "My favorite guitarist is Django Reinhardt.";

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task DeclinedIntent_FallsThroughToAgentPathWithHistory(bool declined, bool streaming)
    {
        var chat = new RecordingChatClient();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            // Unreachable Ollama: any call the fakes miss fails fast instead of reaching a local model.
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(new FixedIntent(declined));
                var embeddings = new ConstantEmbeddingGenerator();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chat);
            });
        });
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            "Describe his playing style.",
            History: [new ConversationTurn("user", PriorTurn, DateTimeOffset.UnixEpoch)]);

        var response = streaming
            ? await orchestrator.AnswerStreamingAsync(request, _ => Task.CompletedTask)
            : await orchestrator.AnswerAsync(request);

        if (!declined)
        {
            Assert.That(response.NaturalLanguageAnswer, Is.EqualTo(DeclineText));
            Assert.That(chat.Prompts, Is.Empty, "an accepted intent answers without the LLM");
            return;
        }

        Assert.Multiple(() =>
        {
            Assert.That(response.NaturalLanguageAnswer, Is.Not.EqualTo(DeclineText));
            Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(FixedIntent.IntentId));
            Assert.That(chat.Prompts.Any(prompt => prompt.Contains(PriorTurn, StringComparison.Ordinal)), Is.True,
                "the fall-through agent call must carry the prior turn");
        });
    }

    // A dispatched intent gets the turns before the message, so a follow-up such as
    // "Now transpose it to F." can resolve "it".
    [TestCase(false)]
    [TestCase(true)]
    public async Task DispatchedIntent_ReceivesConversationHistory(bool streaming)
    {
        var intent = new HistoryRecordingIntent();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(intent);
                var embeddings = new ConstantEmbeddingGenerator();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(new RecordingChatClient());
            });
        });
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            "Describe his playing style.",
            History: [new ConversationTurn("user", PriorTurn, DateTimeOffset.UnixEpoch)]);

        if (streaming)
            await orchestrator.AnswerStreamingAsync(request, _ => Task.CompletedTask);
        else
            await orchestrator.AnswerAsync(request);

        Assert.That(intent.ReceivedHistory, Is.EqualTo(new[] { new ChatHistoryTurn("user", PriorTurn) }));
    }

    // "Why does a tritone substitution work over a dominant seventh chord?": the substitution
    // hint lifted chordsubstitution over functionalharmony, which had the higher cosine;
    // chordsubstitution declined (no chord symbol) and the LLM answered without the reference.
    // The semantic pick now gets the question. When the hint did not reorder the two, a
    // decline still falls through to the agent path.
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public async Task DeclinedIntent_LiftedByAHint_HandsTheQuestionToTheSemanticPick(bool liftedByHint, bool streaming)
    {
        const string query = "Why does a tritone substitution work over a dominant seventh chord?";
        var chat = new RecordingChatClient();
        // The decliner's cosine is 0.93 and the semantic pick's 0.98. A +0.10 hint lifts the
        // decliner to 1.00; with no hint it is second, and a +0.10 hint on the semantic pick
        // only widens its lead, so the decliner never runs.
        var vectors = new Dictionary<string, float[]>
        {
            [query] = [1f, 0f, 0f],
            [HintedDecliner.Example] = [1f, 0.4f, 0f],
            [SemanticPick.Example] = [1f, 0.2f, 0f],
        };
        var decliner = new HintedDecliner();
        var hinted = liftedByHint ? HintedDecliner.IntentId : SemanticPick.IntentId;
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(decliner);
                services.AddSingleton<IIntent>(new SemanticPick());
                services.RemoveAll<IRoutingHintProvider>();
                services.AddSingleton<IRoutingHintProvider>(new FixedHint(hinted));
                var embeddings = new KeyedEmbeddingGenerator(vectors);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new KeyedEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chat);
            });
        });
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(query);

        var response = streaming
            ? await orchestrator.AnswerStreamingAsync(request, _ => Task.CompletedTask)
            : await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.NaturalLanguageAnswer, Is.EqualTo(SemanticPick.Answer));
            Assert.That(response.Routing?.AgentId, Is.EqualTo(SemanticPick.IntentId));
            Assert.That(decliner.Calls, Is.EqualTo(liftedByHint ? 1 : 0));
            Assert.That(chat.Prompts, Is.Empty, "the semantic pick answers without the LLM");
        });
    }

    private sealed class HintedDecliner : IIntent
    {
        public const string IntentId = "skill.hinteddecliner";
        public const string Example = "Tritone substitution for G7";
        public int Calls { get; private set; }
        public string Id => IntentId;
        public string Description => "Needs a chord symbol";
        public IReadOnlyList<string> ExamplePrompts => [Example];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new IntentResult(DeclineText, Confidence: 0.1f, Declined: true));
        }
    }

    private sealed class SemanticPick : IIntent
    {
        public const string IntentId = "skill.semanticpick";
        public const string Example = "What does tritone substitution mean?";
        public const string Answer = "Both dominants share the same tritone.";
        public string Id => IntentId;
        public string Description => "Explains functional harmony";
        public IReadOnlyList<string> ExamplePrompts => [Example];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntentResult(Answer, Confidence: 0.9f));
    }

    private sealed class FixedHint(string intentId) : IRoutingHintProvider
    {
        public IReadOnlyDictionary<string, float> GetDeltas(string query) =>
            new Dictionary<string, float> { [intentId] = 0.1f };
    }

    private sealed class KeyedEmbeddingGeneratorFactory(KeyedEmbeddingGenerator embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    // Texts in the table embed to their vector (case-insensitive: the router lower-cases);
    // any other text, such as a description, embeds orthogonally to the query.
    private sealed class KeyedEmbeddingGenerator(Dictionary<string, float[]> vectors)
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly Dictionary<string, float[]> _vectors = new(vectors, StringComparer.OrdinalIgnoreCase);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(v => new Embedding<float>(
                    _vectors.TryGetValue(v.Trim(), out var vec) ? vec : new float[] { 0f, 0f, 1f }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    // An elliptical follow-up ("And a C shape?") carries too little meaning to route on its
    // own. When it claims no intent, the router reads it with the previous user turn, and the
    // intent that wins receives the raw message plus the history to resolve it.
    [TestCase(false)]
    [TestCase(true)]
    public async Task EllipticalFollowUp_BelowThreshold_RoutesWithThePreviousUserTurn(bool streaming)
    {
        const string capoQuestion = "With a capo on fret 2, what key does a G shape sound in?";
        var intent = new HistoryRecordingIntent(examplePrompt: capoQuestion, resolvesFollowUps: true);
        var chat = new RecordingChatClient();
        using var factory = CreateFactory(intent, chat, new TopicEmbeddingGenerator("capo"));
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            "And a C shape?",
            History:
            [
                new ConversationTurn("user", capoQuestion, DateTimeOffset.UnixEpoch),
                new ConversationTurn("assistant", "A G shape with a capo on fret 2 sounds as A.", DateTimeOffset.UnixEpoch),
            ]);

        var response = streaming
            ? await orchestrator.AnswerStreamingAsync(request, _ => Task.CompletedTask)
            : await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.Routing?.AgentId, Is.EqualTo(intent.Id));
            Assert.That(intent.ReceivedQuery, Is.EqualTo("And a C shape?"), "the intent parses the raw message");
            Assert.That(intent.ReceivedHistory?.Select(t => t.Content), Does.Contain(capoQuestion));
            Assert.That(chat.Prompts, Is.Empty, "the intent answers without the LLM agent path");
        });
    }

    // An intent that answers the same way whatever the message (a catalog page) cannot resolve
    // a follow-up: "Thanks" after a practice-routine question must not repeat the routine
    // (Codex review on #913).
    [Test]
    public async Task BelowThresholdMessage_ContextualMatchThatDoesNotResolveFollowUps_FallsThrough()
    {
        const string routineQuestion = "Give me a 30-minute practice routine.";
        var intent = new HistoryRecordingIntent(examplePrompt: routineQuestion, resolvesFollowUps: false);
        var chat = new RecordingChatClient();
        using var factory = CreateFactory(intent, chat, new TopicEmbeddingGenerator("routine"));
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            "Thanks",
            History: [new ConversationTurn("user", routineQuestion, DateTimeOffset.UnixEpoch)]);

        var response = await orchestrator.AnswerAsync(request);

        Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(intent.Id));
        Assert.That(intent.ReceivedQuery, Is.Null);
    }

    // Without a previous user turn there is nothing to read the message with: it falls through.
    [Test]
    public async Task BelowThresholdMessage_WithoutHistory_FallsThroughToAgentPath()
    {
        var intent = new HistoryRecordingIntent(
            examplePrompt: "With a capo on fret 2, what key does a G shape sound in?", resolvesFollowUps: true);
        var chat = new RecordingChatClient();
        using var factory = CreateFactory(intent, chat, new TopicEmbeddingGenerator("capo"));
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();

        var response = await orchestrator.AnswerAsync(new ChatRequest("And a C shape?"));

        Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(intent.Id));
        Assert.That(intent.ReceivedQuery, Is.Null);
    }

    // "And in its relative minor?" after "What are the diatonic chords in C major?" claims the
    // relative-key skill on its own words, which finds no key in it and declines. Read with the
    // previous user turn it is a diatonic-chords question, so the intent that resolves
    // follow-ups gets it before the agent path does (eval case conv-key-followup-minor).
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task DeclinedPick_RoutesWithThePreviousUserTurn(bool resolvesFollowUps, bool streaming)
    {
        const string previous = "What are the diatonic chords in C major?";
        const string followUp = "And in its relative minor?";
        var vectors = new Dictionary<string, float[]>
        {
            [followUp] = [1f, 0f, 0f],
            [HintedDecliner.Example] = [1f, 0f, 0f],
            [previous] = [0f, 1f, 0f],
            [$"{previous} {followUp}"] = [0f, 1f, 0f],
        };
        var decliner = new HintedDecliner();
        var resolver = new HistoryRecordingIntent(examplePrompt: previous, resolvesFollowUps: resolvesFollowUps);
        var chat = new RecordingChatClient();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(decliner);
                services.AddSingleton<IIntent>(resolver);
                var embeddings = new KeyedEmbeddingGenerator(vectors);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new KeyedEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chat);
            });
        });
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            followUp,
            History:
            [
                new ConversationTurn("user", previous, DateTimeOffset.UnixEpoch),
                new ConversationTurn("assistant", "C, Dm, Em, F, G, Am and B°.", DateTimeOffset.UnixEpoch),
            ]);

        var response = streaming
            ? await orchestrator.AnswerStreamingAsync(request, _ => Task.CompletedTask)
            : await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(decliner.Calls, Is.EqualTo(1));
            if (resolvesFollowUps)
            {
                Assert.That(response.Routing?.AgentId, Is.EqualTo(resolver.Id));
                Assert.That(resolver.ReceivedQuery, Is.EqualTo(followUp), "the intent parses the raw message");
                Assert.That(resolver.ReceivedHistory?.Select(t => t.Content), Does.Contain(previous));
                Assert.That(chat.Prompts, Is.Empty, "the intent answers without the LLM agent path");
            }
            else
            {
                Assert.That(resolver.ReceivedQuery, Is.Null, "an intent that does not resolve follow-ups is not given one");
                Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(resolver.Id));
            }
        });
    }

    // Read with the previous turn, "And in E minor?" can score a near tie between an intent that
    // answers from the message alone and one that resolves follow-ups (chordinfo 0.001 ahead of
    // diatonicchords in production). A lead below the router's MinMargin is specific to neither,
    // so the intent that resolves follow-ups takes the message; a clear lead does not hand it over.
    [TestCase(0.1f, true)]
    [TestCase(0.5f, false)]
    public async Task ContextualNearTie_GoesToTheIntentThatResolvesFollowUps(float resolverOffAxis, bool resolverAnswers)
    {
        const string previous = "What are the chords in G major?";
        const string followUp = "And in E minor?";
        const string resolverExample = "List the diatonic chords of a key";
        var vectors = new Dictionary<string, float[]>
        {
            [followUp] = [1f, 0f, 0f],
            [HintedDecliner.Example] = [1f, 0f, 0f],
            [$"{previous} {followUp}"] = [0f, 1f, 0f],
            [CatalogIntent.Example] = [0f, 1f, 0f],
            // Cosine with the contextual message: 0.995 (lead 0.005) or 0.894 (lead 0.106).
            [resolverExample] = [resolverOffAxis, 1f, 0f],
        };
        var decliner = new HintedDecliner();
        var catalog = new CatalogIntent();
        var resolver = new HistoryRecordingIntent(examplePrompt: resolverExample, resolvesFollowUps: true);
        var chat = new RecordingChatClient();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.UseSetting("AI:Routing:MinMargin", "0.03");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton<IIntent>(decliner);
                services.AddSingleton<IIntent>(catalog);
                services.AddSingleton<IIntent>(resolver);
                var embeddings = new KeyedEmbeddingGenerator(vectors);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new KeyedEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(chat);
            });
        });
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            followUp,
            History:
            [
                new ConversationTurn("user", previous, DateTimeOffset.UnixEpoch),
                new ConversationTurn("assistant", "G, Am, Bm, C, D, Em and F#°.", DateTimeOffset.UnixEpoch),
            ]);

        var response = await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(decliner.Calls, Is.EqualTo(1));
            Assert.That(catalog.Calls, Is.Zero, "an intent that does not resolve follow-ups is not given one");
            if (resolverAnswers)
            {
                Assert.That(response.Routing?.AgentId, Is.EqualTo(resolver.Id));
                Assert.That(resolver.ReceivedQuery, Is.EqualTo(followUp));
                Assert.That(chat.Prompts, Is.Empty, "the intent answers without the LLM agent path");
            }
            else
            {
                Assert.That(resolver.ReceivedQuery, Is.Null, "a clear lead is not a near tie");
                Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(resolver.Id));
            }
        });
    }

    private sealed class CatalogIntent : IIntent
    {
        public const string Example = "Tell me about the G major chord";
        public int Calls { get; private set; }
        public string Id => "skill.catalog";
        public string Description => "Describes one chord";
        public IReadOnlyList<string> ExamplePrompts => [Example];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new IntentResult("A chord page.", Confidence: 0.9f));
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(
        IIntent intent,
        IChatClient chat,
        IEmbeddingGenerator<string, Embedding<float>> embeddings) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IIntent>();
                services.AddSingleton(intent);
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton(chat);
            });
        });

    // An intent that resolves follow-ups but cannot decline one (an LLM-backed skill) is asked
    // first whether it takes the message; one it does not take falls through to the agent path.
    [Test]
    public async Task EllipticalFollowUp_TheIntentDoesNotAccept_FallsThrough()
    {
        const string capoQuestion = "With a capo on fret 2, what key does a G shape sound in?";
        var intent = new HistoryRecordingIntent(examplePrompt: capoQuestion, resolvesFollowUps: true, acceptsFollowUp: false);
        var chat = new RecordingChatClient();
        using var factory = CreateFactory(intent, chat, new TopicEmbeddingGenerator("capo"));
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        var request = new ChatRequest(
            "And a C shape?",
            History: [new ConversationTurn("user", capoQuestion, DateTimeOffset.UnixEpoch)]);

        var response = await orchestrator.AnswerAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(intent.ReceivedQuery, Is.Null);
            Assert.That(response.Routing?.AgentId, Is.Not.EqualTo(intent.Id));
        });
    }

    private sealed class HistoryRecordingIntent(
        string examplePrompt = "Describe his playing style.",
        bool resolvesFollowUps = false,
        bool acceptsFollowUp = true) : IIntent
    {
        public bool ResolvesFollowUps => resolvesFollowUps;
        public bool AcceptsFollowUp(string message) => resolvesFollowUps && acceptsFollowUp;
        public string? ReceivedQuery { get; private set; }
        public IReadOnlyList<ChatHistoryTurn>? ReceivedHistory { get; private set; }
        public string Id => "skill.recording";
        public string Description => examplePrompt;
        public IReadOnlyList<string> ExamplePrompts => [examplePrompt];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            ExecuteAsync(query, [], cancellationToken);

        public Task<IntentResult> ExecuteAsync(
            string query,
            IReadOnlyList<ChatHistoryTurn> history,
            CancellationToken cancellationToken = default)
        {
            ReceivedQuery = query;
            ReceivedHistory = history;
            return Task.FromResult(new IntentResult("ok"));
        }
    }

    private sealed class FixedIntent(bool declined) : IIntent
    {
        public const string IntentId = "skill.fixed";
        public string Id => IntentId;
        public string Description => "Fixed test intent";
        public IReadOnlyList<string> ExamplePrompts => ["Describe his playing style."];

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntentResult(DeclineText, Confidence: 0.1f, Declined: declined));
    }

    private sealed class ConstantEmbeddingGeneratorFactory(IEmbeddingGenerator<string, Embedding<float>> embeddings) : IEmbeddingGeneratorFactory
    {
        public IEmbeddingGenerator<string, Embedding<float>> Create(string purpose) => embeddings;
    }

    // Every text embeds to the same vector, so the only registered intent always scores 1.0.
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

    // A text that mentions the topic embeds on one axis, any other text on an orthogonal one,
    // so a message routes to the topic's intent only when it is read with a turn naming the topic.
    private sealed class TopicEmbeddingGenerator(string topic) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(value => new Embedding<float>(Axis(value)))));

        private float[] Axis(string value) =>
            value.Contains(topic, StringComparison.OrdinalIgnoreCase) ? [1f, 0f, 0f] : [0f, 1f, 0f];

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Lock _gate = new();
        private readonly List<string> _prompts = [];

        public IReadOnlyList<string> Prompts
        {
            get { lock (_gate) return [.. _prompts]; }
        }

        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Record(messages);
            return Task.FromResult(new AiChatResponse(new ChatMessage(ChatRole.Assistant, "Gypsy jazz with fast runs.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Record(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Gypsy jazz with fast runs.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private void Record(IEnumerable<ChatMessage> messages)
        {
            var prompt = string.Join("\n", messages.Select(message => message.Text));
            lock (_gate) _prompts.Add(prompt);
        }
    }
}
