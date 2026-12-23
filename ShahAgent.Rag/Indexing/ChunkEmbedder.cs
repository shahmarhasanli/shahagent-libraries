namespace ShahAgent.Rag;

/// <summary>Embeds many texts in batches and retries a failed batch with growing delays.</summary>
public sealed class ChunkEmbedder(ILogger logger)
{
    public const int BatchSize = 64;
    public const int MaxAttempts = 3;

    /// <summary>Waits after the given failed attempt; 1 s, then 2 s. Tests replace it to avoid waiting.</summary>
    public Func<int, CancellationToken, Task> RetryDelay { get; set; } =
        (attempt, cancellationToken) => Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken);

    /// <summary>One vector per text, in the same order; null where the model returned none.</summary>
    public async Task<float[]?[]> EmbedAsync(IRagEmbedder embedder, IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        var result = new float[]?[texts.Count];
        for (var offset = 0; offset < texts.Count; offset += BatchSize)
        {
            var batch = texts.Skip(offset).Take(BatchSize).ToList();
            var vectors = await EmbedWithRetryAsync(embedder, batch, cancellationToken);
            for (var i = 0; i < batch.Count && i < vectors.Length; i++)
            {
                result[offset + i] = vectors[i];
            }
        }

        return result;
    }

    /// <summary>Text the keyword vector is built from: heading path plus chunk text (the title is left to the dense vector).</summary>
    public static string BuildKeywordText(StructuredChunk chunk)
        => chunk.HeadingPath is null ? chunk.Text : chunk.HeadingPath + "\n" + chunk.Text;

    private async Task<float[]?[]> EmbedWithRetryAsync(IRagEmbedder embedder, IReadOnlyList<string> batch, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await embedder.GenerateBatchAsync(batch, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < MaxAttempts)
            {
                logger.LogWarning(ex, "Embedding batch of {Count} failed (attempt {Attempt}/{Max}); retrying.", batch.Count, attempt, MaxAttempts);
                await RetryDelay(attempt, cancellationToken);
            }
        }
    }
}
