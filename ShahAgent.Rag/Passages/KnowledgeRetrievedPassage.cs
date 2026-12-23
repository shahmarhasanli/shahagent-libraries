namespace ShahAgent.Rag;

/// <summary>
/// One passage handed to the model: a hit chunk merged with its neighbours. <see cref="ChunkIds"/> lists every chunk
/// the text came from in document order; <see cref="PrimaryChunkId"/> is the best-scoring hit among them.
/// </summary>
public sealed record KnowledgeRetrievedPassage(
    IReadOnlyList<Guid> ChunkIds,
    Guid PrimaryChunkId,
    Guid DocumentId,
    string DocumentName,
    int ChunkIndexStart,
    int ChunkIndexEnd,
    string? HeadingPath,
    int? PageStart,
    int? PageEnd,
    string Text,
    float Score,
    string Method,
    KnowledgeCandidateRanks? Ranks = null,
    // The reranker's 0–3 grade for the primary chunk; null when the rerank did not run or did not grade it.
    int? RerankGrade = null,
    // Extra facts your app attached to the chunk (for example who may see it). Carried along, never interpreted here.
    IReadOnlyDictionary<string, string>? Metadata = null);
