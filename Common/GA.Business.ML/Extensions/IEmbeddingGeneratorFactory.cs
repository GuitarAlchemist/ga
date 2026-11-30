namespace GA.Business.ML.Extensions;

using System.Collections.Concurrent;
using GA.Business.ML.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Returns an <see cref="IEmbeddingGenerator{String,Embedding}"/> for a named
/// purpose, so different consumers can use different embedding models without a
/// global swap. The text-embedding analogue of <see cref="IChatClientFactory"/>.
/// </summary>
/// <remarks>
/// <para>Motivation (plan <c>docs/plans/2026-06-16-ml-text-embedder-evaluation-plan.md</c>):
/// routing and the persisted memory store historically shared one global
/// <see cref="IEmbeddingGenerator{String,Embedding}"/> singleton. A bake-off found
/// a stronger routing embedder (<c>bge-large</c>), but a global swap would force
/// re-embedding the memory store + break dimension-coupled call sites. This factory
/// lets ROUTING use a different model while the store keeps its own — a routing-only,
/// reversible change.</para>
/// <para>Defined purposes: <c>routing</c> (semantic intent routing) and
/// <c>memory</c> / <c>default</c> (persisted retrieval). A purpose with no
/// configured override transparently uses the default generator, so behaviour is
/// UNCHANGED until <c>AI:Embedding:&lt;purpose&gt;:Model</c> is set.</para>
/// </remarks>
public interface IEmbeddingGeneratorFactory
{
    /// <summary>
    /// Returns the embedding generator for <paramref name="purpose"/>: an
    /// override built from <c>AI:Embedding:&lt;purpose&gt;:Model</c> if configured,
    /// otherwise the global default generator (which may be <see langword="null"/>
    /// when no embedder is registered — callers already treat embeddings as
    /// optional). Override instances are cached per purpose.
    /// </summary>
    IEmbeddingGenerator<string, Embedding<float>>? Create(string purpose);
}

/// <summary>
/// Config-driven <see cref="IEmbeddingGeneratorFactory"/>. An override with
/// <c>AI:Embedding:&lt;purpose&gt;:OnnxDir</c> is the in-process ONNX model. An override with only
/// <c>AI:Embedding:&lt;purpose&gt;:Model</c> is an Ollama embedding generator at <c>Ollama:BaseUrl</c>,
/// and only when <c>AI:EmbeddingProvider</c> says <c>ollama</c>; otherwise it fails naming the
/// missing <c>OnnxDir</c> (Ollama is being phased out). Absent an override the global default
/// generator is returned verbatim.
/// </summary>
public sealed class DefaultEmbeddingGeneratorFactory(
    IConfiguration configuration,
    IEmbeddingGenerator<string, Embedding<float>>? defaultGenerator,
    ILogger<DefaultEmbeddingGeneratorFactory>? logger = null) : IEmbeddingGeneratorFactory
{
    private readonly ILogger<DefaultEmbeddingGeneratorFactory> _logger =
        logger ?? NullLogger<DefaultEmbeddingGeneratorFactory>.Instance;

    // Only override generators are cached; the no-override path returns the shared
    // default singleton, so there is nothing to cache (and ConcurrentDictionary
    // cannot store the null-default case).
    private readonly ConcurrentDictionary<string, IEmbeddingGenerator<string, Embedding<float>>> _overrides = new();

    public IEmbeddingGenerator<string, Embedding<float>>? Create(string purpose)
    {
        // An in-process ONNX model needs no embedding server (AI:Embedding:<purpose>:OnnxDir).
        var section = $"AI:Embedding:{purpose}";
        if (Text.Onnx.OnnxEmbeddingConfig.IsConfigured(configuration, section))
        {
            return _overrides.GetOrAdd(purpose, _ =>
            {
                _logger.LogInformation("Embedding purpose '{Purpose}' uses the in-process ONNX model in {Dir}.",
                    purpose, configuration[$"{section}:OnnxDir"]);
                return Text.Onnx.OnnxEmbeddingConfig.Create(configuration, section);
            });
        }

        // Config keys are case-insensitive, so the lowercase purpose matches
        // "AI:Embedding:Routing:Model" as authored.
        var model = configuration.GetValue<string>($"AI:Embedding:{purpose}:Model");
        if (string.IsNullOrWhiteSpace(model))
        {
            return defaultGenerator; // exact current behaviour
        }

        var provider = configuration["AI:EmbeddingProvider"];
        if (!string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            // Name the section as configured ("Routing"), not as asked for ("routing").
            section = configuration.GetSection("AI:Embedding").GetChildren()
                .FirstOrDefault(child => string.Equals(child.Key, purpose, StringComparison.OrdinalIgnoreCase))?.Path
                ?? section;
            // Configuration boundary: never embed a purpose through Ollama unless asked to.
            throw new InvalidOperationException(
                $"{section}:Model is '{model}' but {section}:OnnxDir is not set, and AI:EmbeddingProvider is " +
                $"{(provider is null ? $"{AiServiceExtensions.DefaultEmbeddingProvider} (the default)" : $"'{provider}'")}, not ollama. " +
                $"Set {section}:OnnxDir to a directory holding onnx/model.onnx and vocab.txt, " +
                "or set AI:EmbeddingProvider=ollama to embed this purpose through Ollama.");
        }

        return _overrides.GetOrAdd(purpose, _ =>
        {
            var baseUrl = configuration.GetValue<string>("Ollama:BaseUrl") ?? OllamaProvider.DefaultBaseUrl;
            _logger.LogInformation(
                "Embedding purpose '{Purpose}' uses override model '{Model}' at {BaseUrl} (decoupled from the default embedder).",
                purpose, model, baseUrl);
            // Same Cloudflare Access client as the default embedder
            // (CreateEmbeddingGeneratorFromConfig): an HTTPS gated Ollama rejects a header-less override.
            return OllamaProvider.CreateEmbeddingGenerator(
                baseUrl, model, httpClient: OllamaProvider.BuildAccessHttpClient(configuration, baseUrl));
        });
    }
}
