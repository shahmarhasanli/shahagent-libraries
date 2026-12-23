using System.Diagnostics;

namespace ShahAgent.Rag;

/// <summary>
/// The retrieval pipeline: query rewrite and intent gate → embed → candidate search (over-fetched) → load the readable
/// chunks → keyword fallback → rerank → optional reorder → per-document cap → neighbour merge → token budget.
/// </summary>
/// <remarks>
/// It knows nothing about users or permissions. <see cref="IRagChunkSource"/> decides what the reader may see.
/// </remarks>
public sealed class RagRetriever(
    IKnowledgeQueryRewriter? queryRewriter,
    IKnowledgeReranker? reranker,
    ILogger logger)
{
    private const int MaxCandidateFetch = 200;
    private const int MinCandidateFetch = 20;

    /// <summary>Both steps in one call. Use them separately when building the target is expensive, to skip it for small talk.</summary>
    public async Task<RagRetrievalResult> RetrieveAsync(
        RagQuestion question,
        RagSearchTarget target,
        RagRetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new RagRetrievalOptions();
        var plan = await PlanAsync(question, options, cancellationToken);
        return await SearchAsync(plan, target, options, cancellationToken);
    }

    /// <summary>Works out what to search for, and whether to search at all.</summary>
    public async Task<RagQueryPlan> PlanAsync(RagQuestion question, RagRetrievalOptions options, CancellationToken cancellationToken = default)
    {
        var query = KnowledgeQueryText.NormalizeWhitespace(question.Query);
        var stages = new List<KnowledgeRetrievalStage>();

        // The model turns the conversation into a standalone query; its verdict replaces the heuristic gate.
        if (query.Length > 0 && queryRewriter is not null && options.QueryRewriteEnabled && question.Conversation is { Count: > 0 } conversation)
        {
            var timer = Stopwatch.StartNew();
            var rewrite = await queryRewriter.RewriteAsync(
                new KnowledgeQueryRewriteRequest(conversation, question.ScopeId, question.ConversationId, question.LastMessageId),
                cancellationToken);
            stages.Add(new KnowledgeRetrievalStage("rewrite", timer.ElapsedMilliseconds, rewrite is null ? 0 : 1));

            if (rewrite is not null)
            {
                var standalone = rewrite.Standalone.Length > 0 ? rewrite.Standalone : null;
                return new RagQueryPlan(
                    query,
                    standalone,
                    standalone ?? BuildEmbeddingText(question, query, options),
                    rewrite.Variants,
                    rewrite.Keywords,
                    Gated: !rewrite.NeedsKnowledge && !question.SkipIntentGate,
                    stages,
                    question.ScopeId);
            }
        }

        var gated = query.Length == 0 || (!question.SkipIntentGate && KnowledgeQueryText.IsSocialOrTrivial(query));
        return new RagQueryPlan(
            query,
            null,
            BuildEmbeddingText(question, query, options),
            question.QueryVariants,
            question.BoostKeywords,
            gated,
            gated ? [] : stages,
            question.ScopeId);
    }

    /// <summary>Runs the plan. A gated plan returns an empty result without searching.</summary>
    public async Task<RagRetrievalResult> SearchAsync(
        RagQueryPlan plan,
        RagSearchTarget target,
        RagRetrievalOptions options,
        CancellationToken cancellationToken = default)
    {
        if (plan.Gated)
        {
            return new RagRetrievalResult([], plan.Query, plan.RewrittenQuery, KnowledgeRetrievalMethods.None, true, false, 0, 0, false, plan.Stages);
        }

        var stages = plan.Stages.ToList();
        var maxChunks = Math.Max(1, options.MaxChunks);
        var fetchLimit = (int)Math.Clamp((long)maxChunks * Math.Clamp(options.CandidateMultiplier, 1, 20), MinCandidateFetch, MaxCandidateFetch);
        var method = KnowledgeRetrievalMethods.None;
        var candidateCount = 0;
        var fallbackUsed = false;
        List<KnowledgeChunkCandidate> ranked = [];

        // --- Stage 1: vector candidates ---
        var embedder = target.Embedder is { IsEnabled: true } enabled ? enabled : null;
        if (target.Search is { } search && (embedder is not null || search.SupportsKeywords))
        {
            try
            {
                var denseQueries = embedder is null ? [] : await EmbedAsync(embedder, plan, stages, cancellationToken);
                if (denseQueries.Count > 0 || search.SupportsKeywords)
                {
                    var found = await search.SearchAsync(
                        new RagCandidateQuery(denseQueries, plan.EffectiveQuery, plan.Keywords, fetchLimit, target.IncludeStageRanks),
                        cancellationToken);
                    stages.Add(new KnowledgeRetrievalStage(search.StageName, found.ElapsedMilliseconds, found.Hits.Count));
                    candidateCount = found.Hits.Count;

                    if (found.Hits.Count > 0)
                    {
                        var timer = Stopwatch.StartNew();
                        ranked = await LoadHitsAsync(target, found.Hits, cancellationToken);
                        stages.Add(new KnowledgeRetrievalStage("hydrate", timer.ElapsedMilliseconds, ranked.Count));
                        if (ranked.Count > 0)
                        {
                            method = search.Method;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A provider or vector-store hiccup must not take the answer down: fall through to the keyword path.
                logger.LogWarning(ex, "Semantic knowledge retrieval failed; falling back to keyword search.");
                stages.Add(new KnowledgeRetrievalStage("semantic_error", 0));
                ranked = [];
            }
        }

        // --- Stage 2: keyword fallback ---
        if (ranked.Count == 0)
        {
            var timer = Stopwatch.StartNew();
            var terms = plan.Keywords
                .Where(keyword => keyword.Length >= 3)
                .Concat(KnowledgeQueryText.ExtractKeywordTerms(plan.EffectiveQuery))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();
            if (terms.Count > 0)
            {
                ranked = (await target.Chunks.SearchKeywordsAsync(terms, fetchLimit, cancellationToken)).ToList();
            }

            stages.Add(new KnowledgeRetrievalStage("keyword", timer.ElapsedMilliseconds, ranked.Count));
            if (ranked.Count > 0)
            {
                method = KnowledgeRetrievalMethods.Keyword;
                fallbackUsed = true;
                candidateCount = Math.Max(candidateCount, ranked.Count);
            }
        }

        var accessibleCandidateCount = ranked.Count;

        // --- Stage 3: listwise rerank ---
        var rerankApplied = false;
        KnowledgeRerankTrace? rerankTrace = null;
        if (reranker is not null && options.RerankEnabled && ranked.Count > 1)
        {
            var timer = Stopwatch.StartNew();
            var reranked = await reranker.RerankAsync(
                new KnowledgeRerankRequest(
                    plan.EffectiveQuery,
                    ranked,
                    plan.ScopeId,
                    Math.Clamp(options.RerankCandidateCount, 1, 50),
                    options.EffectiveRerankMinGrade),
                cancellationToken);
            if (reranked is not null)
            {
                ranked = reranked.Ranked.ToList();
                rerankApplied = true;
                rerankTrace = reranked.Trace;
            }

            stages.Add(new KnowledgeRetrievalStage("rerank", timer.ElapsedMilliseconds, reranked?.Dropped));
        }

        // --- Stage 4: the app's own tie-break ---
        if (target.Reorder is { } reorder && ranked.Count > 1)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                var reordered = await reorder.ApplyAsync(ranked, cancellationToken);
                var moved = reordered.Where((candidate, index) => candidate.ChunkId != ranked[index].ChunkId).Count();
                ranked = reordered.ToList();
                rerankTrace = null; // the order changed after the cut, so a replay would no longer match
                stages.Add(new KnowledgeRetrievalStage(reorder.StageName, timer.ElapsedMilliseconds, moved));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Retrieval step {Stage} failed; keeping the previous order.", reorder.StageName);
            }
        }

        // --- Stage 5: shaping ---
        var shapeTimer = Stopwatch.StartNew();
        var maxPerDocument = Math.Max(0, options.MaxChunksPerDocument);
        var selected = KnowledgePassageShaper.SelectWithDocumentCap(ranked, maxChunks, maxPerDocument);
        var neighborChunks = Math.Clamp(options.NeighborChunks, 0, 5);
        var neighbors = neighborChunks > 0 && selected.Count > 0
            ? await LoadNeighborsAsync(target.Chunks, KnowledgePassageShaper.NeighborWindows(selected, neighborChunks), cancellationToken)
            : [];
        var passages = KnowledgePassageShaper.BuildPassages(selected, neighbors, neighborChunks, method);
        passages = KnowledgePassageShaper.ApplyBudget(passages, Math.Max(0, options.MaxContextTokens));
        stages.Add(new KnowledgeRetrievalStage("shape", shapeTimer.ElapsedMilliseconds, passages.Count));

        return new RagRetrievalResult(
            passages,
            plan.Query,
            plan.RewrittenQuery,
            method,
            Gated: false,
            fallbackUsed,
            candidateCount,
            accessibleCandidateCount,
            rerankApplied,
            stages,
            rerankTrace is null ? null : new KnowledgeRerankReplay(rerankTrace, maxChunks, maxPerDocument));
    }

    private static async Task<List<float[]>> EmbedAsync(
        IRagEmbedder embedder,
        RagQueryPlan plan,
        List<KnowledgeRetrievalStage> stages,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        float[]?[] embeddings = plan.Variants.Count == 0
            ? [await embedder.GenerateAsync(plan.EmbeddingText, cancellationToken)]
            : await embedder.GenerateBatchAsync([plan.EmbeddingText, .. plan.Variants], cancellationToken);
        var usable = embeddings.OfType<float[]>().Where(embedding => embedding.Length > 0).ToList();
        stages.Add(new KnowledgeRetrievalStage("embed", timer.ElapsedMilliseconds, usable.Count));
        return usable;
    }

    /// <summary>Reads the hits through the chunk source, which leaves out what the reader may not see.</summary>
    private static async Task<List<KnowledgeChunkCandidate>> LoadHitsAsync(
        RagSearchTarget target,
        IReadOnlyList<HybridSearchResult> hits,
        CancellationToken cancellationToken)
    {
        var best = new Dictionary<Guid, (float Score, KnowledgeCandidateRanks? Ranks)>();
        for (var position = 0; position < hits.Count; position++)
        {
            var hit = hits[position];
            if (!best.TryGetValue(hit.ChunkId, out var existing) || hit.Score > existing.Score)
            {
                best[hit.ChunkId] = (hit.Score, target.IncludeStageRanks ? new KnowledgeCandidateRanks(hit.DenseRank, hit.SparseRank, position + 1) : null);
            }
        }

        var chunks = await target.Chunks.LoadAsync(best.Keys.ToList(), cancellationToken);
        return chunks
            .Where(chunk => best.ContainsKey(chunk.ChunkId))
            .Select(chunk => chunk with { Score = best[chunk.ChunkId].Score, Ranks = best[chunk.ChunkId].Ranks })
            .OrderByDescending(chunk => chunk.Score)
            .ThenBy(chunk => chunk.ChunkIndex)
            .ToList();
    }

    private static async Task<List<KnowledgeNeighborChunk>> LoadNeighborsAsync(
        IRagChunkSource source,
        IReadOnlyList<(Guid DocumentId, int FromIndex, int ToIndex)> windows,
        CancellationToken cancellationToken)
    {
        if (windows.Count == 0)
        {
            return [];
        }

        var windowsByDocument = windows.ToLookup(window => window.DocumentId);
        return (await source.LoadNeighborsAsync(windows, cancellationToken))
            .Where(chunk => windowsByDocument[chunk.DocumentId].Any(window => chunk.ChunkIndex >= window.FromIndex && chunk.ChunkIndex <= window.ToIndex))
            .ToList();
    }

    /// <summary>Context text keeps its line structure: message boundaries help the embedding model more than they cost.</summary>
    private static string BuildEmbeddingText(RagQuestion question, string query, RagRetrievalOptions options)
    {
        var text = question.ContextQuery?.Trim() is { Length: > 0 } context ? context : query;
        var maxChars = Math.Clamp(options.EmbeddingQueryMaxChars, 100, 4000);
        return text.Length > maxChars ? KnowledgeQueryText.TruncateAtWordBoundary(text, maxChars) : text;
    }
}
