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
/// caller). Deterministic: unreachable Ollama, fixed chat client, constant embeddings, recording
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
    [Test]
    public async Task CapoCorrection_OnTurnTwo_RetainsChordsFromTurnOne_SameSession()
    {
        using var factory = CreateFactory();
        const string session = "capo-correction-a";

        var turn1 = await AnswerAsync(factory, new ChatRequest(
            "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?", SessionId: session));
        var turn2 = await AnswerAsync(factory, new ChatRequest(
            "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?", SessionId: session));

        TestContext.Out.WriteLine($"turn1 [{turn1.Routing?.RoutingMethod}]: {turn1.NaturalLanguageAnswer}");
        TestContext.Out.WriteLine($"turn2 [{turn2.Routing?.RoutingMethod}]: {turn2.NaturalLanguageAnswer}");

        // Sounding = shape + 3: G->Bb (A#), Em->Gm, C->Eb (D#), D->F. Accept either spelling.
        var answer = turn2.NaturalLanguageAnswer;
        Assert.Multiple(() =>
        {
            Assert.That(answer, Does.Contain("Gm"), "Em + 3 semitones = Gm; turn 1 chords must be retained");
            Assert.That(answer, Does.Contain("Bb").Or.Contain("A#"), "G + 3 semitones = Bb/A#");
            Assert.That(answer, Does.Contain("Eb").Or.Contain("D#"), "C + 3 semitones = Eb/D#");
            Assert.That(answer, Does.Contain("F"), "D + 3 semitones = F");
        });
    }

    [Test]
    public async Task CapoCorrection_DoesNotLeakAcrossSessions()
    {
        using var factory = CreateFactory();

        await AnswerAsync(factory, new ChatRequest(
            "I play the shapes G Em C D with a capo on fret 2. What chords actually sound?", SessionId: "capo-correction-b1"));
        var other = await AnswerAsync(factory, new ChatRequest(
            "Correction: the capo is on fret 3, not 2. Same shapes. What sounds now?", SessionId: "capo-correction-b2"));

        // A fresh conversation has no chords to transpose: it must not invent them from another session.
        Assert.That(other.NaturalLanguageAnswer, Does.Not.Contain("Gm").And.Not.Contain("Eb"),
            "session b2 never stated any chords");
    }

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
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f, 0f }))));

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
