namespace GaApi.Services;

using GA.Business.ML.Extensions;
using Microsoft.Extensions.AI;

/// <summary>
///     With <c>AI:EmbeddingProvider=onnx</c> (the default), builds the default embedder and every
///     purpose override at startup. A missing <c>AI:Embedding:Default:OnnxDir</c>, a missing
///     <c>AI:Embedding:Routing:OnnxDir</c> next to <c>Routing:Model</c>, or missing model files then
///     stop the host with the key to set, instead of failing on the first chat.
/// </summary>
public sealed class OnnxEmbeddingStartupCheck(IServiceProvider services, IConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var factory = services.GetRequiredService<IEmbeddingGeneratorFactory>();
            foreach (var purpose in Purposes())
            {
                factory.Create(purpose);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
        {
            var selected = configuration["AI:EmbeddingProvider"] is null ? "onnx (the default)" : "onnx";
            // Configuration boundary: stop the host rather than serve without embeddings.
            const string rollback = "AI:EmbeddingProvider=ollama";
            throw new InvalidOperationException(
                $"AI:EmbeddingProvider is {selected}: {ex.Message}" +
                (ex.Message.Contains(rollback, StringComparison.Ordinal) ? "" : $" Or set {rollback} to embed through Ollama."),
                ex);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Routing always (the semantic router asks for it), plus any configured purpose, lowercased
    // like the router's "routing" so the factory caches one instance. Default is the generator
    // resolved above; asking the factory for it would load a second copy.
    private IEnumerable<string> Purposes() =>
        configuration.GetSection("AI:Embedding").GetChildren()
            .Select(section => section.Key.ToLowerInvariant())
            .Append("routing")
            .Where(purpose => purpose != "default")
            .Distinct();
}
