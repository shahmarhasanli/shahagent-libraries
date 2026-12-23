using Microsoft.Extensions.AI;

namespace ShahAgent.Rag;

/// <summary>Turns text into vectors. Questions and documents must be embedded with the same model.</summary>
public interface IRagEmbedder
{
    /// <summary>False when no embedding model is configured; search then uses keywords only.</summary>
    bool IsEnabled { get; }

    /// <summary>Identifier of the model or deployment, for logging and index compatibility checks.</summary>
    string? ModelId => null;

    Task<float[]?> GenerateAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>One vector per text, in the same order; null where the model returned none.</summary>
    Task<float[]?[]> GenerateBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default);
}

/// <summary><see cref="IRagEmbedder"/> over any Microsoft.Extensions.AI embedding generator.</summary>
public sealed class EmbeddingGeneratorRagEmbedder(IEmbeddingGenerator<string, Embedding<float>> generator) : IRagEmbedder
{
    public bool IsEnabled => true;

    public string? ModelId => (generator.GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata)?.DefaultModelId;

    public async Task<float[]?> GenerateAsync(string text, CancellationToken cancellationToken = default)
        => (await GenerateBatchAsync([text], cancellationToken))[0];

    public async Task<float[]?[]> GenerateBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        if (texts.Count == 0)
        {
            return [];
        }

        var embeddings = await generator.GenerateAsync(texts, cancellationToken: cancellationToken);
        return embeddings.Count == texts.Count
            ? embeddings.Select(embedding => (float[]?)embedding.Vector.ToArray()).ToArray()
            : throw new InvalidOperationException($"The embedding model returned {embeddings.Count} vectors for {texts.Count} texts.");
    }
}
