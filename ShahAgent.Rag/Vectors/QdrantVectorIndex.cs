using Grpc.Core;

using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace ShahAgent.Rag;

public enum VectorFieldType
{
    /// <summary>Text or a list of texts, matched exactly.</summary>
    Keyword,
    Bool,
}

/// <summary>A payload field that filters use. Qdrant needs an index on it to filter quickly.</summary>
public sealed record VectorField(string Name, VectorFieldType Type = VectorFieldType.Keyword);

/// <param name="Url">Server address with the gRPC port, for example <c>http://localhost:6334</c>.</param>
/// <param name="FilterFields">Your payload fields to index; <see cref="VectorPayloadKeys.DocumentId"/> is always indexed.</param>
public sealed record QdrantVectorIndexOptions(string Url, string? ApiKey = null, IReadOnlyList<VectorField>? FilterFields = null);

/// <summary><see cref="IVectorIndex"/> on Qdrant. Cheap to create; share the <see cref="QdrantClientPool"/>, which holds the connections.</summary>
public sealed class QdrantVectorIndex(QdrantClientPool clientPool, QdrantVectorIndexOptions options) : IVectorIndex
{
    private const int SparseUpdateBatchSize = 128;

    private QdrantClient Client => clientPool.GetClient(options.Url, options.ApiKey);

    public async Task EnsureCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);
        if (clientPool.IsCollectionReady(options.Url, collection))
        {
            return;
        }

        var client = Client;
        if (await client.CollectionExistsAsync(collection, cancellationToken))
        {
            // Checked once per process (the readiness cache skips it afterwards): writing vectors of another size into
            // a collection fails point by point, which would fail every document instead of saying why.
            var info = await client.GetCollectionInfoAsync(collection, cancellationToken);
            if (info.Config?.Params?.VectorsConfig?.ParamsMap?.Map is { } map
                && map.TryGetValue(VectorPayloadKeys.DenseVectorName, out var dense)
                && dense.Size != (ulong)vectorSize)
            {
                throw new KnowledgeIndexDimensionMismatchException(collection, dense.Size, vectorSize);
            }
        }
        else
        {
            await client.CreateCollectionAsync(
                collection,
                new VectorParamsMap
                {
                    Map =
                    {
                        [VectorPayloadKeys.DenseVectorName] = new VectorParams
                        {
                            Size = (ulong)vectorSize,
                            Distance = Distance.Cosine,
                        },
                    },
                },
                sparseVectorsConfig: new SparseVectorConfig
                {
                    Map =
                    {
                        [VectorPayloadKeys.SparseVectorName] = new SparseVectorParams
                        {
                            Modifier = Modifier.Idf,
                        },
                    },
                },
                cancellationToken: cancellationToken);
        }

        await EnsureFieldIndexesAsync(client, collection, cancellationToken);
        clientPool.MarkCollectionReady(options.Url, collection);
    }

    /// <summary>
    /// Also puts the field indexes in place, using the pool's readiness cache so the check costs no requests after the
    /// first call per process.
    /// </summary>
    public async Task<bool> CollectionExistsAsync(string collection, CancellationToken cancellationToken = default)
    {
        if (clientPool.IsCollectionReady(options.Url, collection))
        {
            return true;
        }

        var client = Client;
        if (!await client.CollectionExistsAsync(collection, cancellationToken))
        {
            return false;
        }

        await EnsureFieldIndexesAsync(client, collection, cancellationToken);
        clientPool.MarkCollectionReady(options.Url, collection);
        return true;
    }

    public async Task DeleteCollectionAsync(string collection, CancellationToken cancellationToken = default)
    {
        var client = Client;
        clientPool.ForgetCollection(options.Url, collection);
        if (await client.CollectionExistsAsync(collection, cancellationToken))
        {
            await client.DeleteCollectionAsync(collection, cancellationToken: cancellationToken);
        }
    }

    public async Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default)
    {
        if (points.Count == 0)
        {
            return;
        }

        await Client.UpsertAsync(collection, points.Select(ToPointStruct).ToList(), cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<HybridSearchResult>> SearchAsync(string collection, VectorQuery query, CancellationToken cancellationToken = default)
    {
        if (!query.HasDense && !query.HasSparse)
        {
            return [];
        }

        IReadOnlyList<HybridSearchResult> hits = [];
        await WhenCollectionExistsAsync(
            collection,
            async client => hits = query.HasDense && query.HasSparse
                ? await SearchFusedAsync(client, collection, query, cancellationToken)
                : await SearchSingleAsync(client, collection, query, cancellationToken),
            cancellationToken);
        return hits;
    }

    public Task SetPayloadAsync(string collection, VectorFilter filter, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default)
    {
        var target = RequireConditions(filter);
        var values = QdrantTranslation.ToQdrant(payload);
        return WhenCollectionExistsAsync(
            collection,
            client => client.SetPayloadAsync(collection, values, target, cancellationToken: cancellationToken),
            cancellationToken);
    }

    public async Task UpdatePayloadAsync(string collection, IReadOnlyList<VectorPayloadUpdate> updates, CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0)
        {
            return;
        }

        await WhenCollectionExistsAsync(
            collection,
            async client =>
            {
                foreach (var update in updates)
                {
                    await client.SetPayloadAsync(collection, QdrantTranslation.ToQdrant(update.Payload), update.ChunkId, cancellationToken: cancellationToken);
                }
            },
            cancellationToken);
    }

    public async Task UpdateSparseVectorsAsync(string collection, IReadOnlyList<VectorSparseUpdate> updates, CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0)
        {
            return;
        }

        await WhenCollectionExistsAsync(
            collection,
            async client =>
            {
                foreach (var batch in updates.Chunk(SparseUpdateBatchSize))
                {
                    var points = batch
                        .Where(update => !update.Sparse.IsEmpty)
                        .Select(update => new PointVectors
                        {
                            Id = new PointId { Uuid = update.ChunkId.ToString() },
                            Vectors = new Dictionary<string, Vector>
                            {
                                [VectorPayloadKeys.SparseVectorName] = (update.Sparse.Values, update.Sparse.Indices),
                            },
                        })
                        .ToList();

                    if (points.Count > 0)
                    {
                        await client.UpdateVectorsAsync(collection, points, cancellationToken: cancellationToken);
                    }
                }
            },
            cancellationToken);
    }

    public Task DeleteAsync(string collection, VectorFilter filter, CancellationToken cancellationToken = default)
    {
        var target = RequireConditions(filter);
        return WhenCollectionExistsAsync(
            collection,
            client => client.DeleteAsync(collection, target, cancellationToken: cancellationToken),
            cancellationToken);
    }

    public async Task DeletePointsAsync(string collection, IReadOnlyCollection<Guid> chunkIds, CancellationToken cancellationToken = default)
    {
        if (chunkIds.Count == 0)
        {
            return;
        }

        await WhenCollectionExistsAsync(
            collection,
            client => client.DeleteAsync(collection, chunkIds.ToList(), cancellationToken: cancellationToken),
            cancellationToken);
    }

    /// <summary>A write without conditions would hit the whole collection, so it is refused.</summary>
    private static Filter RequireConditions(VectorFilter filter)
        => QdrantTranslation.ToQdrant(filter)
            ?? throw new ArgumentException("A filter without conditions would match every point in the collection.", nameof(filter));

    /// <summary>Skips the work when the collection is missing, also when another process drops it in between.</summary>
    private async Task WhenCollectionExistsAsync(string collection, Func<QdrantClient, Task> work, CancellationToken cancellationToken)
    {
        if (!await CollectionExistsAsync(collection, cancellationToken))
        {
            return;
        }

        try
        {
            await work(Client);
        }
        catch (RpcException ex) when (
            ex.StatusCode == StatusCode.NotFound
            || ex.Status.Detail.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase))
        {
            clientPool.ForgetCollection(options.Url, collection);
        }
    }

    private async Task EnsureFieldIndexesAsync(QdrantClient client, string collection, CancellationToken cancellationToken)
    {
        foreach (var field in new[] { new VectorField(VectorPayloadKeys.DocumentId) }.Concat(options.FilterFields ?? []))
        {
            try
            {
                await client.CreatePayloadIndexAsync(
                    collection,
                    fieldName: field.Name,
                    schemaType: field.Type == VectorFieldType.Bool ? PayloadSchemaType.Bool : PayloadSchemaType.Keyword,
                    cancellationToken: cancellationToken);
            }
            catch (RpcException ex) when (
                ex.StatusCode == StatusCode.AlreadyExists
                || ex.Status.Detail.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
            }
        }
    }

    private static PointStruct ToPointStruct(VectorPoint point)
    {
        var vectors = new Dictionary<string, Vector> { [VectorPayloadKeys.DenseVectorName] = point.Dense };
        if (point.Sparse is { IsEmpty: false } sparse)
        {
            vectors[VectorPayloadKeys.SparseVectorName] = (sparse.Values, sparse.Indices);
        }

        var result = new PointStruct { Id = new PointId { Uuid = point.ChunkId.ToString() }, Vectors = vectors };
        foreach (var (key, value) in QdrantTranslation.ToQdrant(point.Payload ?? new Dictionary<string, object?>()))
        {
            result.Payload[key] = value;
        }

        // Last, so an app field of the same name cannot replace them.
        result.Payload[VectorPayloadKeys.DocumentId] = VectorPayloadKeys.Format(point.DocumentId);
        result.Payload[VectorPayloadKeys.ChunkIndex] = point.ChunkIndex;
        return result;
    }

    private static async Task<IReadOnlyList<HybridSearchResult>> SearchFusedAsync(
        QdrantClient client,
        string collection,
        VectorQuery query,
        CancellationToken cancellationToken)
    {
        var filter = QdrantTranslation.ToQdrant(query.Filter);
        var limit = (ulong)Math.Max(1, query.Limit);
        // Each leg fetches a bit more than the final limit so fusion has candidates that only one side found.
        var prefetchLimit = (ulong)Math.Max(1, query.Limit * 2);
        var dense = query.Dense!;
        var sparse = query.Sparse!;
        var prefetch = new List<PrefetchQuery>
        {
            new()
            {
                Query = dense,
                Using = VectorPayloadKeys.DenseVectorName,
                Limit = prefetchLimit,
                Filter = filter,
            },
            new()
            {
                Query = (sparse.Values, sparse.Indices),
                Using = VectorPayloadKeys.SparseVectorName,
                Limit = prefetchLimit,
                Filter = filter,
            },
        };

        if (!query.IncludeStageRanks)
        {
            var fused = await client.QueryAsync(
                collection,
                query: Fusion.Rrf,
                prefetch: prefetch,
                filter: filter,
                limit: limit,
                cancellationToken: cancellationToken);

            return fused.Select(point => ToResult(point, null, null)).ToList();
        }

        var batch = await client.QueryBatchAsync(
            collection,
            [
                new QueryPoints
                {
                    CollectionName = collection,
                    Query = Fusion.Rrf,
                    Prefetch = { prefetch },
                    Filter = filter,
                    Limit = limit,
                    WithPayload = new WithPayloadSelector { Enable = true },
                },
                new QueryPoints
                {
                    CollectionName = collection,
                    Query = dense,
                    Using = VectorPayloadKeys.DenseVectorName,
                    Filter = filter,
                    Limit = prefetchLimit,
                    WithPayload = new WithPayloadSelector { Enable = false },
                },
                new QueryPoints
                {
                    CollectionName = collection,
                    Query = (sparse.Values, sparse.Indices),
                    Using = VectorPayloadKeys.SparseVectorName,
                    Filter = filter,
                    Limit = prefetchLimit,
                    WithPayload = new WithPayloadSelector { Enable = false },
                },
            ],
            cancellationToken: cancellationToken);

        var denseRanks = RankById(batch.Count > 1 ? batch[1].Result : []);
        var sparseRanks = RankById(batch.Count > 2 ? batch[2].Result : []);
        return batch[0].Result
            .Select(point => ToResult(
                point,
                denseRanks.TryGetValue(point.Id.Uuid, out var denseRank) ? denseRank : null,
                sparseRanks.TryGetValue(point.Id.Uuid, out var sparseRank) ? sparseRank : null))
            .ToList();
    }

    /// <summary>One vector only, so there is nothing to fuse.</summary>
    private static async Task<IReadOnlyList<HybridSearchResult>> SearchSingleAsync(
        QdrantClient client,
        string collection,
        VectorQuery query,
        CancellationToken cancellationToken)
    {
        var filter = QdrantTranslation.ToQdrant(query.Filter);
        var limit = (ulong)Math.Max(1, query.Limit);
        var points = query.HasDense
            ? await client.QueryAsync(
                collection,
                query: query.Dense!,
                usingVector: VectorPayloadKeys.DenseVectorName,
                filter: filter,
                limit: limit,
                cancellationToken: cancellationToken)
            : await client.QueryAsync(
                collection,
                query: (query.Sparse!.Values, query.Sparse.Indices),
                usingVector: VectorPayloadKeys.SparseVectorName,
                filter: filter,
                limit: limit,
                cancellationToken: cancellationToken);

        return points
            .Select((point, index) => ToResult(point, query.HasDense ? index + 1 : null, query.HasDense ? null : index + 1))
            .ToList();
    }

    private static Dictionary<string, int> RankById(IEnumerable<ScoredPoint> points)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        var rank = 0;
        foreach (var point in points)
        {
            rank++;
            ranks.TryAdd(point.Id.Uuid, rank);
        }

        return ranks;
    }

    private static HybridSearchResult ToResult(ScoredPoint point, int? denseRank, int? sparseRank)
    {
        var chunkId = Guid.Parse(point.Id.Uuid);
        var documentId = point.Payload.TryGetValue(VectorPayloadKeys.DocumentId, out var documentValue)
            && Guid.TryParse(documentValue.StringValue, out var parsed)
            ? parsed
            : Guid.Empty;
        var chunkIndex = (int)(point.Payload.TryGetValue(VectorPayloadKeys.ChunkIndex, out var index) ? index.IntegerValue : 0);
        return new HybridSearchResult(chunkId, documentId, chunkIndex, point.Score, denseRank, sparseRank);
    }
}
