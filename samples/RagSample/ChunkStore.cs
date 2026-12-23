using ShahAgent.Rag;

/// <summary>Keeps chunk text in memory. A real app uses its database.</summary>
internal sealed class ChunkStore
{
    private sealed record Document(string Title, bool StaffOnly, IReadOnlyList<RagIndexedChunk> Chunks);

    private readonly Dictionary<Guid, Document> _documents = [];

    public void Replace(Guid documentId, string title, bool staffOnly, IReadOnlyList<RagIndexedChunk> chunks)
        => _documents[documentId] = new Document(title, staffOnly, chunks);

    /// <summary>What one reader may see. This is where access is enforced.</summary>
    public IRagChunkSource For(bool isStaff)
        => new Source(_documents.Where(document => isStaff || !document.Value.StaffOnly).ToDictionary());

    private sealed class Source(Dictionary<Guid, Document> readable) : IRagChunkSource
    {
        public Task<IReadOnlyList<KnowledgeChunkCandidate>> LoadAsync(IReadOnlyList<Guid> chunkIds, CancellationToken cancellationToken = default)
        {
            var wanted = chunkIds.ToHashSet();
            return Result(Candidates(chunk => wanted.Contains(chunk.ChunkId) ? 1 : 0));
        }

        public Task<IReadOnlyList<KnowledgeChunkCandidate>> SearchKeywordsAsync(IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken = default)
            => Result(Candidates(chunk => terms.Any(term => chunk.Text.Contains(term, StringComparison.OrdinalIgnoreCase))
                    ? RagKeywordScore.Compute(chunk.Text, terms)
                    : 0)
                .OrderByDescending(candidate => candidate.Score)
                .Take(limit));

        public Task<IReadOnlyList<KnowledgeNeighborChunk>> LoadNeighborsAsync(
            IReadOnlyList<(Guid DocumentId, int FromIndex, int ToIndex)> windows,
            CancellationToken cancellationToken = default)
            => Result(windows
                .SelectMany(window => readable.TryGetValue(window.DocumentId, out var document)
                    ? document.Chunks.Where(chunk => chunk.ChunkIndex >= window.FromIndex && chunk.ChunkIndex <= window.ToIndex)
                    : [])
                .DistinctBy(chunk => chunk.ChunkId)
                .Select(chunk => new KnowledgeNeighborChunk(
                    chunk.ChunkId, chunk.DocumentId, chunk.ChunkIndex, chunk.Text, chunk.HeadingPath, chunk.PageStart, chunk.PageEnd)));

        private IEnumerable<KnowledgeChunkCandidate> Candidates(Func<RagIndexedChunk, float> score)
            => from document in readable.Values
               from chunk in document.Chunks
               let value = score(chunk)
               where value > 0
               select new KnowledgeChunkCandidate(
                   chunk.ChunkId, chunk.DocumentId, document.Title, chunk.ChunkIndex, chunk.Text, value, chunk.HeadingPath, chunk.PageStart, chunk.PageEnd);

        private static Task<IReadOnlyList<T>> Result<T>(IEnumerable<T> items) => Task.FromResult<IReadOnlyList<T>>(items.ToList());
    }
}
