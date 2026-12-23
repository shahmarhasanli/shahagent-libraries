using System.Diagnostics;

namespace ShahAgent.Rag;

/// <summary>One request to the vector store. Either vector may be null, in which case only the other is searched.</summary>
public delegate Task<IReadOnlyList<HybridSearchResult>> HybridSearchRequest(
    float[]? dense,
    SparseVector? sparse,
    int limit,
    bool includeStageRanks,
    CancellationToken cancellationToken);

/// <summary>
/// Searches by meaning and by keywords together, once per phrasing of the question, and merges the lists by rank.
/// </summary>
/// <param name="prepare">
/// Runs once per search, before the first request. The place to work out the reader's filter when that needs a query of its own.
/// </param>
public sealed class HybridCandidateSearch(
    Bm25SparseEncoder sparseEncoder,
    Func<CancellationToken, Task<HybridSearchRequest>> prepare) : IRagCandidateSearch
{
    /// <param name="filter">What the reader may see. Null searches the whole collection.</param>
    public HybridCandidateSearch(Bm25SparseEncoder sparseEncoder, IVectorIndex index, string collection, VectorFilter? filter)
        : this(
            sparseEncoder,
            _ => Task.FromResult<HybridSearchRequest>((dense, sparse, limit, includeStageRanks, cancellationToken)
                => index.SearchAsync(collection, new VectorQuery(dense, sparse, filter, limit, includeStageRanks), cancellationToken)))
    {
    }

    public string Method => KnowledgeRetrievalMethods.Hybrid;

    public string StageName => "hybrid_search";

    public bool SupportsKeywords => true;

    public async Task<RagCandidateHits> SearchAsync(RagCandidateQuery query, CancellationToken cancellationToken = default)
    {
        var boostTerms = query.BoostKeywords.Concat(KnowledgeQueryText.ExtractKeywordTerms(query.Text, maxTerms: 5))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var sparse = sparseEncoder.EncodeQuery(query.Text + " " + string.Join(' ', query.BoostKeywords), boostTerms: boostTerms);
        var search = await prepare(cancellationToken);

        var timer = Stopwatch.StartNew();
        // Keywords are searched once, together with the main phrasing; the other phrasings add dense-only lists.
        var lists = new List<IReadOnlyList<HybridSearchResult>>
        {
            await search(query.DenseQueries.Count > 0 ? query.DenseQueries[0] : null, sparse, query.Limit, query.IncludeStageRanks, cancellationToken),
        };
        foreach (var variant in query.DenseQueries.Skip(1))
        {
            lists.Add(await search(variant, null, query.Limit, false, cancellationToken));
        }

        // The first list has fused scores and the others raw cosine scores: merge by rank, not score.
        return new RagCandidateHits(KnowledgeRankFusion.Fuse(lists), timer.ElapsedMilliseconds);
    }
}
