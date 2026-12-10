namespace GaApi.Tests.Services;

using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Agents.Hooks;
using GA.Business.ML.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;
using ChatResponse = GA.Business.Core.Orchestration.Models.ChatResponse;

/// <summary>
/// DRAFT EVIDENCE for #993 / PR #995 — not merge-ready while it fails.
/// Two-turn capo correction through the real backend entry point
/// (<see cref="ProductionOrchestrator.AnswerAsync"/>, same session id, no History supplied by the
/// caller). Deterministic: unreachable Ollama, fixed chat client, capo-keyword embeddings (not constant: constant ones tie every intent at 1.0 and the +0.06 routing hint is clamped away), recording
/// hook only. Reuses the harness shape of <see cref="OrchestratorCascadeParityTests"/>.
/// </summary>
/// <remarks>
/// Turn 1 states shapes G Em C D with capo 2. Turn 2 corrects only the capo ("not 2, it's 3") and
/// restates no chord. If the backend retained the musical context of turn 1, turn 2's answer would
/// be derived from G Em C D + capo 3 (sounding Bb Gm Eb F). The orchestrator currently keeps no
/// per-session musical state (MusicalSessionState is not wired in), so the correction has nothing
/// to apply to. Expected today: RED.
/// </remarks>
[TestFixture]
public class CapoCorrectionBackendEntryTests
{
    private const string Turn1 = "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?";
    private const string Turn2 = "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?";

    [Test]
    public async Task CapoCorrection_OnTurnTwo_RetainsChordsFromTurnOne_SameSession()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-a";

        var turn1 = await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        TestContext.Out.WriteLine($"turn1 [{turn1.Routing?.RoutingMethod}]: {turn1.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"turn2 [{turn2.Routing?.RoutingMethod}]: {turn2.NaturalLanguageAnswer}");

        // Capo 2 on the shapes G Em C D sounds A F#m D E; corrected to 3 it sounds Bb Gm Eb F, in that order.
        Assert.Multiple(() =>
        {
            Assert.That(SoundingChords(turn1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
            Assert.That(SoundingChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }));
            Assert.That(ShapeChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Em", "C", "D" }), "same shapes, only the capo moved");
        });
    }

    [Test]
    public async Task CapoCorrection_UsesCallerSuppliedHistory_WhenTheSessionHasNone()
    {
        using var factory = CreateFactory();
        var history = new[]
        {
            new ConversationTurn("user", Turn1, DateTimeOffset.UtcNow),
            new ConversationTurn("assistant", "They sound as A - F#m - D - E.", DateTimeOffset.UtcNow),
        };

        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-correction-history", History: history));

        Assert.That(SoundingChords(turn2.NaturalLanguageAnswer), Is.EqualTo(new[] { "Bb", "Gm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Gm", "D#", "F" }));
    }

    [Test]
    public async Task CapoCorrection_InFreshSession_AsksForTheChords_AndDoesNotLeakAcrossSessions()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: "capo-correction-b1"));
        var other = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-correction-b2"));

        Assert.Multiple(() =>
        {
            Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing"), "a fresh session must be asked, not guessed for");
            Assert.That(other.NaturalLanguageAnswer, Does.Not.Contain("Gm").And.Not.Contain("Eb"), "session b2 never stated any chords");
        });
    }

    [Test]
    public async Task CapoCorrection_WhenFirstTurnDoesNotSayShapesOrSounding_AsksAndDoesNotGuess()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-unclear";

        var turn1 = await AnswerAsync(factory, new ChatRequest("G Em C D with a capo on fret 2.", SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        Assert.Multiple(() =>
        {
            Assert.That(turn1.NaturalLanguageAnswer, Does.Contain("the shapes you finger").And.Contain("the chords you want to hear"));
            Assert.That(turn2.NaturalLanguageAnswer, Does.Contain("Which chords are you playing"));
            Assert.That(turn2.NaturalLanguageAnswer, Does.Not.Contain("Gm"));
        });
    }

    // A shape replacement without a capo fret (turn 2) must not be skipped by the replay: turn 3 would
    // otherwise resurrect the stale G Em C D from turn 1.
    [Test]
    public async Task CapoCorrection_AfterShapesAreReplaced_UsesTheReplacementNotTheStaleShapes()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-replaced";

        var turn1 = await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest("Replace the shapes with G Am C D.", SessionId: session));
        var turn3 = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: session));

        TestContext.Out.WriteLine($"turn2: {turn2.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"turn3: {turn3.NaturalLanguageAnswer}");

        Assert.That(SoundingChords(turn1.NaturalLanguageAnswer), Is.EqualTo(new[] { "A", "F#m", "D", "E" }));
        Assert.That(turn3.NaturalLanguageAnswer, Does.Not.Contain("Gm"), "stale G Em C D resurrected");
        if (SoundingChords(turn3.NaturalLanguageAnswer) is { Length: > 0 } sounding)
        {
            Assert.Multiple(() =>
            {
                Assert.That(sounding, Is.EqualTo(new[] { "Bb", "Cm", "Eb", "F" }).Or.EqualTo(new[] { "A#", "Cm", "D#", "F" }));
                Assert.That(ShapeChords(turn3.NaturalLanguageAnswer), Is.EqualTo(new[] { "G", "Am", "C", "D" }));
            });
        }
        else
        {
            Assert.That(turn3.NaturalLanguageAnswer, Does.Contain("Which chords are you playing").Or.Contain("shapes you finger"));
        }
    }

    [Test]
    public async Task CapoCorrection_AfterShapesAreReplaced_DoesNotLeakIntoAnotherSession()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(Turn1, SessionId: "capo-replaced-a"));
        await AnswerAsync(factory, new ChatRequest("Replace the shapes with G Am C D.", SessionId: "capo-replaced-a"));
        var other = await AnswerAsync(factory, new ChatRequest(Turn2, SessionId: "capo-replaced-b"));

        Assert.That(other.NaturalLanguageAnswer, Does.Contain("Which chords are you playing").And.Not.Contain("Cm").And.Not.Contain("Gm"));
    }

    // French equivalent. The capo path is English-only, so the acceptable outcomes are a correct answer or
    // an explicit clarification; never the stale G Em C D. Keyword-stub embeddings do not prove real routing.
    [Test]
    public async Task CapoCorrection_French_AfterShapesAreReplaced_NeverResurrectsStaleShapes()
    {
        using var factory = CreateFactory();
        const string session = "capo-replaced-fr";

        await AnswerAsync(factory, new ChatRequest("Je joue les formes G Em C D avec un capo à la case 2. Quels accords sonnent ?", SessionId: session));
        await AnswerAsync(factory, new ChatRequest("Remplace les formes par G Am C D.", SessionId: session));
        var turn3 = await AnswerAsync(factory, new ChatRequest("Correction : le capo est à la case 3, pas 2. Mêmes formes.", SessionId: session));

        TestContext.Out.WriteLine($"fr turn3 [{turn3.Routing?.RoutingMethod}]: {turn3.NaturalLanguageAnswer}");
        Assert.That(turn3.NaturalLanguageAnswer, Does.Not.Contain("Gm"));
    }

    // The shapes the answer says to finger.
    private static string[] ShapeChords(string answer) =>
        System.Text.RegularExpressions.Regex.Match(answer, @"the shapes \*\*(?<list>[^*]+)\*\*") is { Success: true } m
            ? m.Groups["list"].Value.Split(" – ")
            : [];

    // The first bold list after "sound as": the chords in the order the answer gives them.
    private static string[] SoundingChords(string answer) =>
        System.Text.RegularExpressions.Regex.Match(answer, @"sound as \*\*(?<list>[^*]+)\*\*") is { Success: true } m
            ? m.Groups["list"].Value.Split(" – ")
            : [];

    private static async Task<ChatResponse> AnswerAsync(WebApplicationFactory<Program> factory, ChatRequest request)
    {
        using var scope = factory.Services.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ProductionOrchestrator>();
        return await orchestrator.AnswerAsync(request);
    }

    private static WebApplicationFactory<Program> CreateFactory() =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ollama:Endpoint", "http://127.0.0.1:9");
            builder.UseSetting("Ollama:BaseUrl", "http://127.0.0.1:9");
            builder.UseSetting("IX:External:Enabled", "false");
            builder.ConfigureTestServices(services =>
            {
                var embeddings = new ConstantEmbeddingGenerator();
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);
                services.RemoveAll<IEmbeddingGeneratorFactory>();
                services.AddSingleton<IEmbeddingGeneratorFactory>(new ConstantEmbeddingGeneratorFactory(embeddings));
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(new FixedChatClient());
                // No production hooks: they would persist the answers.
                services.RemoveAll<IChatHook>();
            });
        });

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
                values.Select(v => new Embedding<float>(
                    v.Contains("capo", StringComparison.OrdinalIgnoreCase) ? new float[] { 1f, 0.5f } : new float[] { 0f, 1f }))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    // Generic reply that never contains chord names, so any chord in an answer came from the backend.
    private sealed class FixedChatClient : IChatClient
    {
        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiChatResponse(new ChatMessage(ChatRole.Assistant, "Please tell me which chords you play.")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Please tell me which chords you play.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
