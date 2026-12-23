namespace ShahAgent.Rag;

/// <summary>Retrieval strategies reported in <see cref="RagRetrievalResult.Method"/>.</summary>
public static class KnowledgeRetrievalMethods
{
    public const string None = "none";
    public const string Semantic = "semantic";
    public const string Hybrid = "hybrid";
    public const string Keyword = "keyword";
}

public sealed record KnowledgeRetrievalStage(string Name, long ElapsedMilliseconds, int? Count = null);

/// <summary>
/// What a rerank cut was made from plus the shaping limits that followed it. Only set when the rerank ran and nothing
/// reordered the candidates between the rerank and shaping.
/// </summary>
public sealed record KnowledgeRerankReplay(KnowledgeRerankTrace Trace, int MaxChunks, int MaxChunksPerDocument);

/// <summary>
/// Where the pipeline reads chunk text. <b>This is the access boundary:</b> every method must return only chunks the
/// current reader may see, checked against your own data and not only against the vector filter, whose payload can be out
/// of date. The pipeline never shows, reranks or extends a chunk that was not returned here.
/// </summary>
public interface IRagChunkSource
{
    /// <summary>
    /// The readable chunks among <paramref name="chunkIds"/>, in any order. Leave out the rest. Score, ranks and grade are
    /// filled in by the pipeline.
    /// </summary>
    Task<IReadOnlyList<KnowledgeChunkCandidate>> LoadAsync(IReadOnlyList<Guid> chunkIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Readable chunks that contain any of the terms, best first with a score in (0, 1] (see <see cref="RagKeywordScore"/>).
    /// Used when vector search is unavailable or finds nothing; return an empty list to go without.
    /// </summary>
    Task<IReadOnlyList<KnowledgeChunkCandidate>> SearchKeywordsAsync(IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The chunks around hits, to turn them into continuous passages. The windows only name documents that
    /// <see cref="LoadAsync"/> or <see cref="SearchKeywordsAsync"/> returned for this question; if access differs between
    /// chunks of one document, check it here too. Chunks outside the windows are ignored.
    /// </summary>
    Task<IReadOnlyList<KnowledgeNeighborChunk>> LoadNeighborsAsync(
        IReadOnlyList<(Guid DocumentId, int FromIndex, int ToIndex)> windows,
        CancellationToken cancellationToken = default);
}

/// <param name="DenseQueries">Embeddings of the question and its variants, the main one first. Empty when embeddings are off.</param>
/// <param name="Text">The question to search for.</param>
/// <param name="BoostKeywords">Exact terms that should weigh more.</param>
public sealed record RagCandidateQuery(
    IReadOnlyList<float[]> DenseQueries,
    string Text,
    IReadOnlyList<string> BoostKeywords,
    int Limit,
    bool IncludeStageRanks);

/// <param name="ElapsedMilliseconds">Time spent in the vector store.</param>
public sealed record RagCandidateHits(IReadOnlyList<HybridSearchResult> Hits, long ElapsedMilliseconds);

/// <summary>Finds candidate chunks in a vector store. <see cref="HybridCandidateSearch"/> is the one to use.</summary>
public interface IRagCandidateSearch
{
    /// <summary>One of <see cref="KnowledgeRetrievalMethods"/>, reported when this search found the passages.</summary>
    string Method { get; }

    /// <summary>Name of the search in <see cref="RagRetrievalResult.Stages"/>.</summary>
    string StageName { get; }

    /// <summary>True when the search also works without embeddings.</summary>
    bool SupportsKeywords { get; }

    Task<RagCandidateHits> SearchAsync(RagCandidateQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Changes the order of the ranked candidates before the final cut, for example to prefer newer documents.</summary>
/// <param name="StageName">Name of this step in <see cref="RagRetrievalResult.Stages"/>.</param>
/// <param name="ApplyAsync">Returns the same candidates in a new order. When it fails, the old order is kept.</param>
public sealed record RagReorder(
    string StageName,
    Func<IReadOnlyList<KnowledgeChunkCandidate>, CancellationToken, Task<IReadOnlyList<KnowledgeChunkCandidate>>> ApplyAsync);

public sealed record RagRetrievalOptions
{
    /// <summary>Most passages to return.</summary>
    public int MaxChunks { get; init; } = 5;

    /// <summary>Candidates fetched per requested passage, so access checks and reranking have enough to choose from.</summary>
    public int CandidateMultiplier { get; init; } = 4;

    public int EmbeddingQueryMaxChars { get; init; } = 1000;

    public bool QueryRewriteEnabled { get; init; } = true;

    public bool RerankEnabled { get; init; } = true;

    /// <summary>How many candidates the reranker sees; the rest keep their order after them.</summary>
    public int RerankCandidateCount { get; init; } = 20;

    /// <summary>Lowest grade (1 to 3) a passage needs to be kept.</summary>
    public int RerankMinGrade { get; init; } = 1;

    /// <summary>Most chunks from one document before other documents get a turn (0 = no cap).</summary>
    public int MaxChunksPerDocument { get; init; } = 2;

    /// <summary>Chunks on each side of a hit that are merged into its passage (0 = none).</summary>
    public int NeighborChunks { get; init; } = 1;

    /// <summary>Upper bound on the tokens of all passages together (0 = no bound).</summary>
    public int MaxContextTokens { get; init; } = 2000;

    /// <summary><see cref="RerankMinGrade"/> within the reranker's range.</summary>
    public int EffectiveRerankMinGrade => Math.Clamp(RerankMinGrade, KnowledgeReranker.MinKeptGrade, KnowledgeReranker.MaxScore);
}

/// <summary>What the user asked, before anything is searched.</summary>
public sealed record RagQuestion
{
    public required string Query { get; init; }

    /// <summary>Longer text to embed instead of <see cref="Query"/>, for example the last few messages.</summary>
    public string? ContextQuery { get; init; }

    /// <summary>
    /// Recent messages, oldest first. When set and rewriting is enabled, the model turns them into a standalone query and
    /// decides whether knowledge is needed at all.
    /// </summary>
    public IReadOnlyList<RagMessage>? Conversation { get; init; }

    /// <summary>Your id for the customer, workspace or user the search is for; passed on to <see cref="IRagModelClient"/>.</summary>
    public Guid? ScopeId { get; init; }

    public Guid? ConversationId { get; init; }

    /// <summary>Id of the newest message in <see cref="Conversation"/>; keys the rewrite cache.</summary>
    public Guid? LastMessageId { get; init; }

    /// <summary>Always search, also for greetings and other small talk.</summary>
    public bool SkipIntentGate { get; init; }

    /// <summary>Other phrasings to search too. Used only when no rewrite ran.</summary>
    public IReadOnlyList<string> QueryVariants { get; init; } = [];

    /// <summary>Exact terms that should weigh more. Used only when no rewrite ran.</summary>
    public IReadOnlyList<string> BoostKeywords { get; init; } = [];
}

/// <summary>What to search for, from <see cref="RagRetriever.PlanAsync"/>.</summary>
/// <param name="Gated">Nothing needs to be searched: the message is small talk, or the model said knowledge is not needed.</param>
public sealed record RagQueryPlan(
    string Query,
    string? RewrittenQuery,
    string EmbeddingText,
    IReadOnlyList<string> Variants,
    IReadOnlyList<string> Keywords,
    bool Gated,
    IReadOnlyList<KnowledgeRetrievalStage> Stages,
    Guid? ScopeId = null)
{
    public string EffectiveQuery => RewrittenQuery ?? Query;
}

/// <summary>Where to search. Built per request, because it carries what the reader may see.</summary>
/// <param name="Chunks">Reads chunk text and enforces access.</param>
/// <param name="Search">The vector search, or null to use keywords only.</param>
/// <param name="Embedder">Must use the model the searched index was built with; null when embeddings are off.</param>
public sealed record RagSearchTarget(
    IRagChunkSource Chunks,
    IRagCandidateSearch? Search,
    IRagEmbedder? Embedder,
    RagReorder? Reorder = null,
    bool IncludeStageRanks = false);

/// <param name="CandidateCount">Hits before the access check.</param>
/// <param name="AccessibleCandidateCount">Hits the reader may see.</param>
/// <param name="FallbackUsed">The passages come from the keyword fallback.</param>
public sealed record RagRetrievalResult(
    IReadOnlyList<KnowledgeRetrievedPassage> Passages,
    string Query,
    string? RewrittenQuery,
    string Method,
    bool Gated,
    bool FallbackUsed,
    int CandidateCount,
    int AccessibleCandidateCount,
    bool RerankApplied,
    IReadOnlyList<KnowledgeRetrievalStage> Stages,
    KnowledgeRerankReplay? RerankReplay = null);

/// <summary>Scores a keyword match for <see cref="IRagChunkSource.SearchKeywordsAsync"/>.</summary>
public static class RagKeywordScore
{
    /// <summary>How many different terms the text contains counts most, then how often. The result is in (0, 1].</summary>
    public static float Compute(string text, IReadOnlyList<string> terms)
    {
        var distinctTerms = 0;
        var occurrences = 0;
        foreach (var term in terms)
        {
            var count = KnowledgeQueryText.CountOccurrences(text, term);
            if (count > 0)
            {
                distinctTerms++;
                occurrences += count;
            }
        }

        return distinctTerms == 0
            ? 0.05f
            : Math.Min(1f, (distinctTerms / (float)terms.Count) * 0.8f + Math.Min(occurrences, 10) * 0.02f);
    }
}
