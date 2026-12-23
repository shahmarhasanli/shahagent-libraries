using Microsoft.Extensions.DependencyInjection;

namespace ShahAgent.Rag;

public static class RagServiceCollectionExtensions
{
    /// <summary>
    /// Registers the BM25 encoder, the query rewriter and the reranker. The app must also register an
    /// <see cref="IRagModelClient"/>, for example <see cref="ChatClientRagModelClient"/>.
    /// </summary>
    public static IServiceCollection AddRagRanking(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<Bm25SparseEncoder>();
        services.AddScoped<IKnowledgeQueryRewriter, KnowledgeQueryRewriter>();
        services.AddScoped<IKnowledgeReranker, KnowledgeReranker>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="RagRetriever"/> and <see cref="RagIndexer"/> with the ranking services. The app must also register
    /// an <see cref="IRagModelClient"/>, an <see cref="IRagEmbedder"/>, an <see cref="IVectorIndex"/> and document parsing
    /// (<see cref="DocumentsServiceCollectionExtensions.AddDocumentParsing"/>).
    /// </summary>
    public static IServiceCollection AddRagPipeline(this IServiceCollection services)
    {
        services.AddRagRanking();
        services.AddScoped(provider => new RagRetriever(
            provider.GetRequiredService<IKnowledgeQueryRewriter>(),
            provider.GetRequiredService<IKnowledgeReranker>(),
            provider.GetRequiredService<ILogger<RagRetriever>>()));
        services.AddSingleton(provider => new ChunkEmbedder(provider.GetRequiredService<ILogger<ChunkEmbedder>>()));
        services.AddScoped<RagIndexer>();
        return services;
    }

    /// <summary>Registers <see cref="IVectorIndex"/> on one Qdrant server.</summary>
    public static IServiceCollection AddQdrantVectorIndex(this IServiceCollection services, QdrantVectorIndexOptions options)
    {
        services.AddSingleton<QdrantClientPool>();
        services.AddSingleton<IVectorIndex>(provider => new QdrantVectorIndex(provider.GetRequiredService<QdrantClientPool>(), options));
        return services;
    }
}
