using System.Collections.Concurrent;

namespace ShahAgent.Rag;

/// <summary>
/// <see cref="IVectorIndex"/> that keeps everything in memory, for tests and for trying things out without a server. It
/// compares the query with every point and forgets them when the process ends, so use Qdrant for real data.
/// </summary>
public sealed class InMemoryVectorIndex : IVectorIndex
{
    private sealed record Collection(int VectorSize, Dictionary<Guid, VectorPoint> Points);

    private readonly ConcurrentDictionary<string, Collection> _collections = new(StringComparer.Ordinal);

    public Task EnsureCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorSize);
        var existing = _collections.GetOrAdd(collection, _ => new Collection(vectorSize, []));
        return existing.VectorSize == vectorSize
            ? Task.CompletedTask
            : throw new KnowledgeIndexDimensionMismatchException(collection, (ulong)existing.VectorSize, vectorSize);
    }

    public Task<bool> CollectionExistsAsync(string collection, CancellationToken cancellationToken = default)
        => Task.FromResult(_collections.ContainsKey(collection));

    public Task DeleteCollectionAsync(string collection, CancellationToken cancellationToken = default)
    {
        _collections.TryRemove(collection, out _);
        return Task.CompletedTask;
    }

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default)
    {
        if (!_collections.TryGetValue(collection, out var target))
        {
            throw new InvalidOperationException($"Collection '{collection}' does not exist.");
        }

        if (points.FirstOrDefault(point => point.Dense.Length != target.VectorSize) is { } wrong)
        {
            throw new KnowledgeIndexDimensionMismatchException(collection, (ulong)target.VectorSize, wrong.Dense.Length);
        }

        lock (target)
        {
            foreach (var point in points)
            {
                target.Points[point.ChunkId] = point;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HybridSearchResult>> SearchAsync(string collection, VectorQuery query, CancellationToken cancellationToken = default)
    {
        if (!_collections.TryGetValue(collection, out var target) || (!query.HasDense && !query.HasSparse))
        {
            return Task.FromResult<IReadOnlyList<HybridSearchResult>>([]);
        }

        List<VectorPoint> all;
        lock (target)
        {
            all = target.Points.Values.ToList();
        }

        var limit = Math.Max(1, query.Limit);
        var candidates = all.Where(point => query.Filter is null || Matches(point, query.Filter)).ToList();
        var dense = query.HasDense ? Rank(candidates, point => Cosine(query.Dense!, point.Dense), limit * 2, keepZero: true) : [];
        var sparse = query.HasSparse ? RankByKeywords(all, candidates, query.Sparse!, limit * 2) : [];

        IEnumerable<HybridSearchResult> hits;
        if (query.HasDense && query.HasSparse)
        {
            var denseRanks = dense.Select((hit, i) => (hit.Point.ChunkId, Rank: i + 1)).ToDictionary(hit => hit.ChunkId, hit => hit.Rank);
            var sparseRanks = sparse.Select((hit, i) => (hit.Point.ChunkId, Rank: i + 1)).ToDictionary(hit => hit.ChunkId, hit => hit.Rank);
            hits = dense.Concat(sparse)
                .Select(hit => hit.Point)
                .DistinctBy(point => point.ChunkId)
                .Select(point =>
                {
                    int? denseRank = denseRanks.TryGetValue(point.ChunkId, out var d) ? d : null;
                    int? sparseRank = sparseRanks.TryGetValue(point.ChunkId, out var s) ? s : null;
                    // Reciprocal rank fusion, like the server: a missing rank adds nothing.
                    var score = (denseRank is null ? 0 : 1f / (1 + denseRank.Value)) + (sparseRank is null ? 0 : 1f / (1 + sparseRank.Value));
                    return ToResult(point, score, query.IncludeStageRanks ? denseRank : null, query.IncludeStageRanks ? sparseRank : null);
                })
                .OrderByDescending(hit => hit.Score);
        }
        else
        {
            hits = (query.HasDense ? dense : sparse)
                .Select((hit, i) => ToResult(hit.Point, hit.Score, query.HasDense ? i + 1 : null, query.HasDense ? null : i + 1));
        }

        return Task.FromResult<IReadOnlyList<HybridSearchResult>>(hits.Take(limit).ToList());
    }

    public Task SetPayloadAsync(string collection, VectorFilter filter, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default)
        => ChangeAsync(collection, points =>
        {
            foreach (var point in Matching(points, filter))
            {
                points[point.ChunkId] = WithPayload(point, payload);
            }
        });

    public Task UpdatePayloadAsync(string collection, IReadOnlyList<VectorPayloadUpdate> updates, CancellationToken cancellationToken = default)
        => ChangeAsync(collection, points =>
        {
            foreach (var update in updates)
            {
                if (points.TryGetValue(update.ChunkId, out var point))
                {
                    points[update.ChunkId] = WithPayload(point, update.Payload);
                }
            }
        });

    public Task UpdateSparseVectorsAsync(string collection, IReadOnlyList<VectorSparseUpdate> updates, CancellationToken cancellationToken = default)
        => ChangeAsync(collection, points =>
        {
            foreach (var update in updates)
            {
                if (!update.Sparse.IsEmpty && points.TryGetValue(update.ChunkId, out var point))
                {
                    points[update.ChunkId] = point with { Sparse = update.Sparse };
                }
            }
        });

    public Task DeleteAsync(string collection, VectorFilter filter, CancellationToken cancellationToken = default)
        => ChangeAsync(collection, points =>
        {
            foreach (var point in Matching(points, filter))
            {
                points.Remove(point.ChunkId);
            }
        });

    public Task DeletePointsAsync(string collection, IReadOnlyCollection<Guid> chunkIds, CancellationToken cancellationToken = default)
        => ChangeAsync(collection, points =>
        {
            foreach (var id in chunkIds)
            {
                points.Remove(id);
            }
        });

    private Task ChangeAsync(string collection, Action<Dictionary<Guid, VectorPoint>> change)
    {
        if (_collections.TryGetValue(collection, out var target))
        {
            lock (target)
            {
                change(target.Points);
            }
        }

        return Task.CompletedTask;
    }

    private static List<VectorPoint> Matching(Dictionary<Guid, VectorPoint> points, VectorFilter filter)
        => filter.IsEmpty
            ? throw new ArgumentException("A filter without conditions would match every point in the collection.", nameof(filter))
            : points.Values.Where(point => Matches(point, filter)).ToList();

    private static VectorPoint WithPayload(VectorPoint point, IReadOnlyDictionary<string, object?> changes)
    {
        var payload = new Dictionary<string, object?>(point.Payload ?? new Dictionary<string, object?>());
        foreach (var (key, value) in changes)
        {
            payload[key] = value;
        }

        return point with
        {
            Payload = payload,
            ChunkIndex = changes.TryGetValue(VectorPayloadKeys.ChunkIndex, out var index) && index is int position ? position : point.ChunkIndex,
        };
    }

    private static bool Matches(VectorPoint point, VectorFilter filter)
        => filter.Must.All(condition => Matches(point, condition))
            && !filter.MustNot.Any(condition => Matches(point, condition))
            && (filter.Should.Count == 0 || filter.Should.Any(condition => Matches(point, condition)));

    private static bool Matches(VectorPoint point, VectorCondition condition) => condition switch
    {
        VectorCondition.Keyword keyword => Texts(point, keyword.Key).Contains(keyword.Value, StringComparer.Ordinal),
        VectorCondition.AnyKeyword any => Texts(point, any.Key).Intersect(any.Values, StringComparer.Ordinal).Any(),
        VectorCondition.Flag flag => Field(point, flag.Key) is bool value && value == flag.Value,
        VectorCondition.Nested nested => Matches(point, nested.Filter),
        _ => throw new NotSupportedException($"Unknown vector condition {condition.GetType().Name}."),
    };

    private static object? Field(VectorPoint point, string key)
        => key == VectorPayloadKeys.DocumentId ? point.DocumentId : point.Payload?.GetValueOrDefault(key);

    private static IEnumerable<string> Texts(VectorPoint point, string key) => Field(point, key) switch
    {
        string text => [text],
        Guid id => [VectorPayloadKeys.Format(id)],
        IEnumerable<string> list => list,
        _ => [],
    };

    private static List<(VectorPoint Point, float Score)> RankByKeywords(
        List<VectorPoint> all,
        List<VectorPoint> candidates,
        SparseVector query,
        int limit)
    {
        // Rare words count more. The rest of BM25 is already in the stored vectors.
        var weights = query.Indices.Zip(query.Values).ToDictionary(
            term => term.First,
            term =>
            {
                var containing = all.Count(point => point.Sparse is { } sparse && sparse.Indices.Contains(term.First));
                return term.Second * MathF.Log(1 + (all.Count - containing + 0.5f) / (containing + 0.5f));
            });
        return Rank(
            candidates,
            point => point.Sparse is { } sparse ? sparse.Indices.Zip(sparse.Values).Sum(term => weights.GetValueOrDefault(term.First) * term.Second) : 0,
            limit,
            keepZero: false);
    }

    private static List<(VectorPoint Point, float Score)> Rank(IEnumerable<VectorPoint> points, Func<VectorPoint, float> score, int limit, bool keepZero)
        => points
            .Select(point => (Point: point, Score: score(point)))
            .Where(hit => keepZero || hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .Take(limit)
            .ToList();

    private static float Cosine(float[] a, float[] b)
    {
        float dot = 0, lengthA = 0, lengthB = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            dot += a[i] * b[i];
            lengthA += a[i] * a[i];
            lengthB += b[i] * b[i];
        }

        return lengthA == 0 || lengthB == 0 ? 0 : dot / MathF.Sqrt(lengthA * lengthB);
    }

    private static HybridSearchResult ToResult(VectorPoint point, float score, int? denseRank, int? sparseRank)
        => new(point.ChunkId, point.DocumentId, point.ChunkIndex, score, denseRank, sparseRank);
}
