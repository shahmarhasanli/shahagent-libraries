using System.Collections.Concurrent;

using Qdrant.Client;

namespace ShahAgent.Rag;

/// <param name="createClient">Builds the client for a server; the default connects over gRPC. Replaceable for tests.</param>
public sealed class QdrantClientPool(Func<string, string?, QdrantClient>? createClient = null)
{
    private readonly ConcurrentDictionary<string, QdrantClient> _clients = new(StringComparer.Ordinal);

    /// <summary>
    /// Collections (keyed by server + name) already confirmed to exist with their payload indexes in place. Lets
    /// hot paths skip the exists/index round-trips that would otherwise precede every search.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _readyCollections = new(StringComparer.Ordinal);

    public QdrantClient GetClient(string url, string? apiKey)
    {
        var normalizedUrl = url.Trim();
        var normalizedApiKey = apiKey?.Trim() ?? string.Empty;
        var cacheKey = $"{normalizedUrl}|{normalizedApiKey}";

        return _clients.GetOrAdd(cacheKey, _ => (createClient ?? CreateClient)(normalizedUrl, normalizedApiKey));
    }

    public bool IsCollectionReady(string url, string collectionName)
        => _readyCollections.ContainsKey(ReadyKey(url, collectionName));

    public void MarkCollectionReady(string url, string collectionName)
        => _readyCollections[ReadyKey(url, collectionName)] = DateTime.UtcNow;

    public void ForgetCollection(string url, string collectionName)
        => _readyCollections.TryRemove(ReadyKey(url, collectionName), out _);

    private static string ReadyKey(string url, string collectionName) => $"{url.Trim()}|{collectionName}";

    internal static QdrantClient CreateClient(string url, string? apiKey)
    {
        var uri = new Uri(url);
        var port = uri.IsDefaultPort ? (uri.Scheme == "https" ? 443 : 6334) : uri.Port;
        var useTls = uri.Scheme == "https";

        return string.IsNullOrWhiteSpace(apiKey)
            ? new QdrantClient(uri.Host, port, useTls)
            : new QdrantClient(uri.Host, port, useTls, apiKey);
    }
}
