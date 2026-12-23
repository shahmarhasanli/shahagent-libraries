using System.Security.Cryptography;
using System.Text;

using ShahAgent.Rag;

/// <summary>Stands in for an embedding model with --offline: texts with the same words get similar vectors. It knows no meaning.</summary>
internal sealed class WordEmbedder : IRagEmbedder
{
    public bool IsEnabled => true;

    public string ModelId => "offline-words";

    public Task<float[]?> GenerateAsync(string text, CancellationToken cancellationToken = default)
    {
        var vector = new float[512];
        foreach (var word in text.ToLowerInvariant().Split(' ', '\n', '.', ',', '?', ':', '|'))
        {
            if (word.Length > 3)
            {
                vector[BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(word))) % vector.Length]++;
            }
        }

        return Task.FromResult<float[]?>(vector);
    }

    public async Task<float[]?[]> GenerateBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
        => await Task.WhenAll(texts.Select(text => GenerateAsync(text, cancellationToken)));
}

/// <summary>No model with --offline: search then skips the steps that need one.</summary>
internal sealed class NoModelClient : IRagModelClient
{
    public Task<string?> CompleteJsonAsync(RagModelCall call, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
