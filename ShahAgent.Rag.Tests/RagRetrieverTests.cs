using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class RagRetrieverTests
{
    private static readonly RagRetrievalOptions Options = new() { NeighborChunks = 1, MaxChunksPerDocument = 0 };

    [Fact]
    public async Task ChunksTheSourceRefuses_NeverReachTheRerankerTheNeighborsOrTheResult()
    {
        var source = new MemoryChunkSource();
        var open = source.Add("Open", "refunds take five days", "open neighbour");
        var secret = source.Add("Secret", "refund fraud cases", "secret neighbour");
        source.Hidden.Add(secret[0].DocumentId);
        var reranker = new RecordingReranker();
        var search = new FixedSearch(secret[0], secret[1], open[0], open[1]);
        var scopeId = Guid.NewGuid();

        var result = await Retriever(reranker).RetrieveAsync(new RagQuestion { Query = "refund policy", ScopeId = scopeId }, Target(source, search), Options);

        Assert.Equal((4, 2), (result.CandidateCount, result.AccessibleCandidateCount));
        Assert.Equal(scopeId, reranker.ScopeId);
        Assert.All(reranker.Seen, candidate => Assert.Equal(open[0].DocumentId, candidate.DocumentId));
        Assert.All(source.NeighborRequests, id => Assert.Equal(open[0].DocumentId, id));
        Assert.All(result.Passages, passage => Assert.DoesNotContain("secret", passage.Text));
        Assert.NotEmpty(result.Passages);
    }

    [Fact]
    public async Task EverythingRefused_FallsBackToTheSourcesOwnKeywordSearch_AndFindsNothing()
    {
        var source = new MemoryChunkSource();
        var secret = source.Add("Secret", "refund fraud cases");
        source.Hidden.Add(secret[0].DocumentId);

        var result = await Retriever().RetrieveAsync(new RagQuestion { Query = "refund policy" }, Target(source, new FixedSearch(secret[0])), Options);

        Assert.Empty(result.Passages);
        Assert.Equal((KnowledgeRetrievalMethods.None, 1, 0), (result.Method, result.CandidateCount, result.AccessibleCandidateCount));
    }

    [Fact]
    public async Task ChunksTheSourceAddsOnItsOwn_AreIgnored()
    {
        var source = new MemoryChunkSource { ReturnEverything = true };
        var open = source.Add("Open", "refunds take five days");
        var unasked = source.Add("Unasked", "not a hit");

        var result = await Retriever().RetrieveAsync(new RagQuestion { Query = "refund policy" }, Target(source, new FixedSearch(open[0])), Options);

        Assert.Equal([open[0].DocumentId], result.Passages.Select(passage => passage.DocumentId));
        Assert.DoesNotContain(result.Passages, passage => passage.DocumentId == unasked[0].DocumentId);
    }

    [Fact]
    public async Task SearchFailure_FallsBackToKeywords()
    {
        var source = new MemoryChunkSource();
        source.Add("Open", "refunds take five days");

        var result = await Retriever().RetrieveAsync(new RagQuestion { Query = "refunds policy" }, Target(source, new FixedSearch { Fails = true }), Options);

        Assert.True(result.FallbackUsed);
        Assert.Equal(KnowledgeRetrievalMethods.Keyword, result.Method);
        Assert.Single(result.Passages);
        Assert.Contains(result.Stages, stage => stage.Name == "semantic_error");
    }

    [Fact]
    public async Task SmallTalk_IsNotSearched()
    {
        var search = new FixedSearch();

        var result = await Retriever().RetrieveAsync(new RagQuestion { Query = "hello" }, Target(new MemoryChunkSource(), search), Options);

        Assert.True(result.Gated);
        Assert.Null(search.LastQuery);
    }

    [Fact]
    public async Task Reorder_ChangesTheOrder_AndAFailureKeepsIt()
    {
        var source = new MemoryChunkSource();
        var a = source.Add("A", "refunds a");
        var b = source.Add("B", "refunds b");
        var target = Target(source, new FixedSearch(a[0], b[0]));

        var reversed = await Retriever().RetrieveAsync(
            new RagQuestion { Query = "refund policy" },
            target with { Reorder = new RagReorder("newest", (ranked, _) => Task.FromResult<IReadOnlyList<KnowledgeChunkCandidate>>(ranked.Reverse().ToList())) },
            Options);
        var failed = await Retriever().RetrieveAsync(
            new RagQuestion { Query = "refund policy" },
            target with { Reorder = new RagReorder("newest", (_, _) => throw new InvalidOperationException()) },
            Options);

        Assert.Equal(["B", "A"], reversed.Passages.Select(passage => passage.DocumentName));
        Assert.Contains(reversed.Stages, stage => stage is { Name: "newest", Count: 2 });
        Assert.Equal(["A", "B"], failed.Passages.Select(passage => passage.DocumentName));
    }

    [Fact]
    public async Task HybridSearch_SendsKeywordsOnce_AndTheFilterWithEveryPhrasing()
    {
        var index = new RecordingIndex();
        var filter = VectorFilter.Where(VectorCondition.IsEqual("team", "red"));
        var target = new RagSearchTarget(new MemoryChunkSource(), new HybridCandidateSearch(new Bm25SparseEncoder(), index, "docs", filter), new FakeEmbedder());

        await Retriever().RetrieveAsync(new RagQuestion { Query = "refund policy", QueryVariants = ["money back"] }, target, Options);

        Assert.Equal(2, index.Queries.Count);
        Assert.All(index.Queries, query => Assert.Same(filter, query.Filter));
        Assert.All(index.Queries, query => Assert.True(query.HasDense));
        Assert.Equal([true, false], index.Queries.Select(query => query.HasSparse));
    }

    private static RagRetriever Retriever(IKnowledgeReranker? reranker = null) => new(null, reranker, NullLogger.Instance);

    private static RagSearchTarget Target(IRagChunkSource source, IRagCandidateSearch search) => new(source, search, new FakeEmbedder());

    private sealed class RecordingReranker : IKnowledgeReranker
    {
        public IReadOnlyList<KnowledgeChunkCandidate> Seen { get; private set; } = [];
        public Guid? ScopeId { get; private set; }

        public Task<KnowledgeRerankResult?> RerankAsync(KnowledgeRerankRequest request, CancellationToken cancellationToken = default)
        {
            Seen = request.Candidates;
            ScopeId = request.ScopeId;
            return Task.FromResult<KnowledgeRerankResult?>(null);
        }
    }

    private sealed class FixedSearch(params KnowledgeChunkCandidate[] hits) : IRagCandidateSearch
    {
        public bool Fails { get; init; }
        public RagCandidateQuery? LastQuery { get; private set; }
        public string Method => KnowledgeRetrievalMethods.Hybrid;
        public string StageName => "search";
        public bool SupportsKeywords => true;

        public Task<RagCandidateHits> SearchAsync(RagCandidateQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            return Fails
                ? throw new HttpRequestException("down")
                : Task.FromResult(new RagCandidateHits(
                    hits.Select((hit, i) => new HybridSearchResult(hit.ChunkId, hit.DocumentId, hit.ChunkIndex, 1f - i * 0.1f)).ToList(), 0));
        }
    }
}

internal sealed class FakeEmbedder : IRagEmbedder
{
    public int FailuresLeft { get; set; }
    public List<IReadOnlyList<string>> Batches { get; } = [];
    public bool IsEnabled => true;

    public Task<float[]?> GenerateAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult<float[]?>([1f, 0f]);

    public Task<float[]?[]> GenerateBatchAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        if (FailuresLeft-- > 0)
        {
            throw new HttpRequestException("down");
        }

        Batches.Add(texts);
        return Task.FromResult(texts.Select(text => (float[]?)[text.Length, 1f]).ToArray());
    }
}

internal sealed class MemoryChunkSource : IRagChunkSource
{
    private readonly List<KnowledgeChunkCandidate> _chunks = [];

    public HashSet<Guid> Hidden { get; } = [];
    public List<Guid> NeighborRequests { get; } = [];
    public bool ReturnEverything { get; init; }

    public List<KnowledgeChunkCandidate> Add(string name, params string[] texts)
    {
        var documentId = Guid.NewGuid();
        var added = texts.Select((text, i) => new KnowledgeChunkCandidate(Guid.NewGuid(), documentId, name, i, text, 0f)).ToList();
        _chunks.AddRange(added);
        return added;
    }

    private IEnumerable<KnowledgeChunkCandidate> Readable => _chunks.Where(chunk => !Hidden.Contains(chunk.DocumentId));

    public Task<IReadOnlyList<KnowledgeChunkCandidate>> LoadAsync(IReadOnlyList<Guid> chunkIds, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<KnowledgeChunkCandidate>>(Readable.Where(chunk => ReturnEverything || chunkIds.Contains(chunk.ChunkId)).ToList());

    public Task<IReadOnlyList<KnowledgeChunkCandidate>> SearchKeywordsAsync(IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<KnowledgeChunkCandidate>>(Readable
            .Where(chunk => terms.Any(term => chunk.Text.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Select(chunk => chunk with { Score = RagKeywordScore.Compute(chunk.Text, terms) })
            .OrderByDescending(chunk => chunk.Score)
            .Take(limit)
            .ToList());

    public Task<IReadOnlyList<KnowledgeNeighborChunk>> LoadNeighborsAsync(IReadOnlyList<(Guid DocumentId, int FromIndex, int ToIndex)> windows, CancellationToken cancellationToken = default)
    {
        NeighborRequests.AddRange(windows.Select(window => window.DocumentId));
        return Task.FromResult<IReadOnlyList<KnowledgeNeighborChunk>>(_chunks
            .Select(chunk => new KnowledgeNeighborChunk(chunk.ChunkId, chunk.DocumentId, chunk.ChunkIndex, chunk.Text))
            .ToList());
    }
}

/// <summary>Records what is sent to the index and finds nothing.</summary>
internal sealed class RecordingIndex : IVectorIndex
{
    public List<VectorQuery> Queries { get; } = [];
    public List<string> Writes { get; } = [];
    public List<VectorPoint> Points { get; } = [];
    public VectorFilter? LastDelete { get; private set; }
    public bool FailUpserts { get; init; }

    public Task EnsureCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken = default) => Write($"ensure {collection} {vectorSize}");
    public Task<bool> CollectionExistsAsync(string collection, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeleteCollectionAsync(string collection, CancellationToken cancellationToken = default) => Write("drop");

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken cancellationToken = default)
    {
        if (FailUpserts)
        {
            throw new HttpRequestException("down");
        }

        Points.AddRange(points);
        return Write($"upsert {points.Count}");
    }

    public Task<IReadOnlyList<HybridSearchResult>> SearchAsync(string collection, VectorQuery query, CancellationToken cancellationToken = default)
    {
        Queries.Add(query);
        return Task.FromResult<IReadOnlyList<HybridSearchResult>>([]);
    }

    public Task SetPayloadAsync(string collection, VectorFilter filter, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default) => Write("payload");
    public Task UpdatePayloadAsync(string collection, IReadOnlyList<VectorPayloadUpdate> updates, CancellationToken cancellationToken = default) => Write("payload");
    public Task UpdateSparseVectorsAsync(string collection, IReadOnlyList<VectorSparseUpdate> updates, CancellationToken cancellationToken = default) => Write("sparse");

    public Task DeleteAsync(string collection, VectorFilter filter, CancellationToken cancellationToken = default)
    {
        LastDelete = filter;
        return Write("delete");
    }

    public Task DeletePointsAsync(string collection, IReadOnlyCollection<Guid> chunkIds, CancellationToken cancellationToken = default) => Write("delete points");

    private Task Write(string what)
    {
        Writes.Add(what);
        return Task.CompletedTask;
    }
}
