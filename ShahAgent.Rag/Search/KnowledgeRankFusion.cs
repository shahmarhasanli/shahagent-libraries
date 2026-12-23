namespace ShahAgent.Rag;

/// <summary>A fused hit. <see cref="Score"/> is the RRF score; ranks are 1-based and null when the point was absent from that list.</summary>
public sealed record HybridSearchResult(Guid ChunkId, Guid DocumentId, int ChunkIndex, float Score, int? DenseRank = null, int? SparseRank = null);

/// <summary>
/// Merges the result lists of several query legs (the primary hybrid query plus dense-only legs for rewrite variants)
/// with reciprocal rank fusion. Legs score on different scales (Qdrant RRF scores vs raw cosine similarity), so their
/// scores are never compared directly: only each hit's rank within its own leg counts.
/// </summary>
public static class KnowledgeRankFusion
{
    /// <summary>The usual RRF constant; it damps the gap between the top ranks so no single leg dominates.</summary>
    public const int RrfK = 60;

    /// <summary>
    /// Fuses the legs, best first. A single leg is returned unchanged (its own scores and order). With several legs
    /// each hit's score becomes the sum of 1 / (<see cref="RrfK"/> + rank) over the legs that found it. Dense and
    /// sparse stage ranks are kept from the first leg that reported them.
    /// </summary>
    public static List<HybridSearchResult> Fuse(IReadOnlyList<IReadOnlyList<HybridSearchResult>> legs)
    {
        var nonEmpty = legs.Where(leg => leg.Count > 0).ToList();
        if (nonEmpty.Count == 0)
        {
            return [];
        }

        if (nonEmpty.Count == 1)
        {
            return nonEmpty[0]
                .GroupBy(hit => hit.ChunkId)
                .Select(group => group.First())
                .ToList();
        }

        var fused = new Dictionary<Guid, (HybridSearchResult Hit, double Score, int FirstSeen)>();
        var order = 0;
        foreach (var leg in nonEmpty)
        {
            var rank = 0;
            var seenInLeg = new HashSet<Guid>();
            foreach (var hit in leg)
            {
                if (!seenInLeg.Add(hit.ChunkId))
                {
                    continue;
                }

                rank++;
                var contribution = 1.0 / (RrfK + rank);
                if (fused.TryGetValue(hit.ChunkId, out var existing))
                {
                    var merged = existing.Hit with
                    {
                        DenseRank = existing.Hit.DenseRank ?? hit.DenseRank,
                        SparseRank = existing.Hit.SparseRank ?? hit.SparseRank,
                    };
                    fused[hit.ChunkId] = (merged, existing.Score + contribution, existing.FirstSeen);
                }
                else
                {
                    fused[hit.ChunkId] = (hit, contribution, order++);
                }
            }
        }

        return fused.Values
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.FirstSeen)
            .Select(entry => entry.Hit with { Score = (float)entry.Score })
            .ToList();
    }
}
