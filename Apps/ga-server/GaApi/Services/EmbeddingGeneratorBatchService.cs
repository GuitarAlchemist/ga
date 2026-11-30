namespace GaApi.Services;

using GA.Data.SemanticKernel.Embeddings;
using Microsoft.Extensions.AI;

/// <summary>
///     <see cref="IBatchEmbeddingService" /> over the embedding generator selected by
///     <c>AI:EmbeddingProvider</c>, so the voicing indexer embeds documents with the same model
///     <see cref="SemanticKnowledgeSource" /> uses for queries, without naming the provider.
/// </summary>
public sealed class EmbeddingGeneratorBatchService(IEmbeddingGenerator<string, Embedding<float>> generator)
    : IBatchEmbeddingService
{
    public async Task<float[][]> GenerateBatchEmbeddingsAsync(string[] texts, CancellationToken cancellationToken = default)
    {
        if (texts.Length == 0)
        {
            return [];
        }

        var embeddings = await generator.GenerateAsync(texts, cancellationToken: cancellationToken);
        return [.. embeddings.Select(e => e.Vector.ToArray())];
    }

    public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default) =>
        (await generator.GenerateVectorAsync(text, cancellationToken: cancellationToken)).ToArray();
}
