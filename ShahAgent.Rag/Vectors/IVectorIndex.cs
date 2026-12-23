namespace ShahAgent.Rag;

/// <summary>Payload fields and vector names every collection of this library uses.</summary>
public static class VectorPayloadKeys
{
    public const string DocumentId = "documentId";
    public const string ChunkIndex = "chunkIndex";

    /// <summary>Set by <see cref="RagIndexer"/>: which run wrote the point, so a new version can replace the old one.</summary>
    public const string IndexRun = "indexRun";

    public const string DenseVectorName = "dense";
    public const string SparseVectorName = "bm25";

    public static string Format(Guid id) => id.ToString("D");
}

/// <summary>One chunk to store.</summary>
/// <param name="Sparse">Keyword vector from <see cref="Bm25SparseEncoder"/>; without it only dense search finds the chunk.</param>
/// <param name="Payload">
/// Your own fields, for filtering. Values may be a string, bool, integer, double, Guid, a list of strings, or null.
/// </param>
public sealed record VectorPoint(
    Guid ChunkId,
    Guid DocumentId,
    int ChunkIndex,
    float[] Dense,
    SparseVector? Sparse = null,
    IReadOnlyDictionary<string, object?>? Payload = null);

/// <param name="Dense">Embedding of the query, or null to search by keywords only.</param>
/// <param name="Sparse">Keyword vector of the query, or null to search by meaning only.</param>
/// <param name="Filter">
/// Applied before ranking. Null searches the whole collection, so pass the reader's access rules here.
/// </param>
/// <param name="IncludeStageRanks">Also return each hit's rank in the dense and the keyword list, for diagnostics.</param>
public sealed record VectorQuery(
    float[]? Dense,
    SparseVector? Sparse,
    VectorFilter? Filter,
    int Limit,
    bool IncludeStageRanks = false)
{
    public bool HasDense => Dense is { Length: > 0 };

    public bool HasSparse => Sparse is { IsEmpty: false };
}

/// <summary>New field values for one point; a null value clears the field.</summary>
public sealed record VectorPayloadUpdate(Guid ChunkId, IReadOnlyDictionary<string, object?> Payload);

/// <summary>New keyword vector for a point whose dense vector is reused across a re-index.</summary>
public sealed record VectorSparseUpdate(Guid ChunkId, SparseVector Sparse);

/// <summary>
/// Hybrid (dense and BM25) vector search over named collections. Collections are the isolation boundary: give each
/// customer its own and choose the name on the server, never from user input. Except for
/// <see cref="EnsureCollectionAsync"/> and <see cref="UpsertAsync"/>, a missing collection counts as empty.
/// </summary>
public interface IVectorIndex
{
    /// <summary>
    /// Creates the collection with <paramref name="vectorSize"/> dense dimensions if missing. Throws
    /// <see cref="KnowledgeIndexDimensionMismatchException"/> when it exists with another size.
    /// </summary>
    Task EnsureCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken = default);

    Task<bool> CollectionExistsAsync(string collection, CancellationToken cancellationToken = default);

    Task DeleteCollectionAsync(string collection, CancellationToken cancellationToken = default);

    Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default);

    /// <summary>Best hits first. With both vectors the two result lists are fused by rank on the server.</summary>
    Task<IReadOnlyList<HybridSearchResult>> SearchAsync(string collection, VectorQuery query, CancellationToken cancellationToken = default);

    /// <summary>Rewrites the given fields on every point that matches; other fields keep their value. The filter must not be empty.</summary>
    Task SetPayloadAsync(string collection, VectorFilter filter, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default);

    /// <summary>Rewrites the given fields on single points.</summary>
    Task UpdatePayloadAsync(string collection, IReadOnlyList<VectorPayloadUpdate> updates, CancellationToken cancellationToken = default);

    /// <summary>Replaces only the keyword vector of existing points. Used when the keyword scheme changes, so nothing is embedded again.</summary>
    Task UpdateSparseVectorsAsync(string collection, IReadOnlyList<VectorSparseUpdate> updates, CancellationToken cancellationToken = default);

    /// <summary>Deletes every point that matches. The filter must not be empty.</summary>
    Task DeleteAsync(string collection, VectorFilter filter, CancellationToken cancellationToken = default);

    Task DeletePointsAsync(string collection, IReadOnlyCollection<Guid> chunkIds, CancellationToken cancellationToken = default);
}

/// <summary>A collection exists with a different dense vector size than the embeddings being written to it.</summary>
public sealed class KnowledgeIndexDimensionMismatchException(string collection, ulong existingSize, int expectedSize)
    : InvalidOperationException(
        $"Knowledge vector collection '{collection}' holds {existingSize}-dimension vectors, but the embedding model produces {expectedSize}. "
        + "Changing the embedding model must build a new collection; re-run the knowledge re-index.")
{
    public string Collection { get; } = collection;
    public ulong ExistingSize { get; } = existingSize;
    public int ExpectedSize { get; } = expectedSize;
}
