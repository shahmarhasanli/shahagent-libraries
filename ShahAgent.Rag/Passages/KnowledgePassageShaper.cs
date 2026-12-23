namespace ShahAgent.Rag;

/// <summary>A chunk that matched the query, with everything needed to render it.</summary>
public sealed record KnowledgeChunkCandidate(
    Guid ChunkId,
    Guid DocumentId,
    string DocumentName,
    int ChunkIndex,
    string Text,
    float Score,
    string? HeadingPath = null,
    int? PageStart = null,
    int? PageEnd = null,
    KnowledgeCandidateRanks? Ranks = null,
    // The reranker's 0–3 grade (see KnowledgeReranker); null when it was not graded.
    int? RerankGrade = null,
    // Extra facts your app attached to the chunk (for example who may see it). Carried along, never interpreted here.
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>1-based positions of a hit in each hybrid stage; null when the point was absent from that list.</summary>
public sealed record KnowledgeCandidateRanks(int? DenseRank, int? SparseRank, int FusedRank);

/// <summary>A chunk loaded only to extend a hit (no score of its own).</summary>
public sealed record KnowledgeNeighborChunk(
    Guid ChunkId,
    Guid DocumentId,
    int ChunkIndex,
    string Text,
    string? HeadingPath = null,
    int? PageStart = null,
    int? PageEnd = null);

/// <summary>
/// Pure post-processing of ranked candidates: diversity cap per document, neighbour merge into continuous passages,
/// and the token budget. Kept free of IO so it can be unit-tested exhaustively.
/// </summary>
public static class KnowledgePassageShaper
{
    /// <summary>Minimum tokens a truncated passage must keep to be worth including.</summary>
    public const int MinTruncatedPassageTokens = 50;

    private const int MinOverlapChars = 20;

    // Chunk overlap is at most StructuredChunker.MaxOverlapTokens tokens; this comfortably covers that in any script.
    private const int MaxOverlapChars = 2000;

    /// <summary>
    /// Takes the best <paramref name="maxChunks"/> candidates while letting each document contribute at most
    /// <paramref name="maxPerDocument"/> (0 = unlimited). If the cap leaves slots unused, the remaining best candidates
    /// fill them so a single-document corpus still returns a full result.
    /// </summary>
    public static List<KnowledgeChunkCandidate> SelectWithDocumentCap(
        IReadOnlyList<KnowledgeChunkCandidate> ranked,
        int maxChunks,
        int maxPerDocument)
    {
        if (maxChunks <= 0 || ranked.Count == 0)
        {
            return [];
        }

        var selected = new List<KnowledgeChunkCandidate>(Math.Min(maxChunks, ranked.Count));
        var chosen = new HashSet<Guid>();
        var perDocument = new Dictionary<Guid, int>();

        foreach (var candidate in ranked)
        {
            if (selected.Count >= maxChunks)
            {
                break;
            }

            if (!chosen.Add(candidate.ChunkId))
            {
                continue;
            }

            perDocument.TryGetValue(candidate.DocumentId, out var used);
            if (maxPerDocument > 0 && used >= maxPerDocument)
            {
                chosen.Remove(candidate.ChunkId);
                continue;
            }

            perDocument[candidate.DocumentId] = used + 1;
            selected.Add(candidate);
        }

        if (selected.Count < maxChunks)
        {
            foreach (var candidate in ranked)
            {
                if (selected.Count >= maxChunks)
                {
                    break;
                }

                if (chosen.Add(candidate.ChunkId))
                {
                    selected.Add(candidate);
                }
            }
        }

        return selected;
    }

    /// <summary>The (document, chunk index) windows that <see cref="BuildPassages"/> will need loaded.</summary>
    public static IReadOnlyList<(Guid DocumentId, int FromIndex, int ToIndex)> NeighborWindows(
        IReadOnlyList<KnowledgeChunkCandidate> selected,
        int neighborChunks)
    {
        if (neighborChunks <= 0)
        {
            return [];
        }

        return selected
            .GroupBy(candidate => candidate.DocumentId)
            .Select(group => (
                group.Key,
                Math.Max(0, group.Min(candidate => candidate.ChunkIndex) - neighborChunks),
                group.Max(candidate => candidate.ChunkIndex) + neighborChunks))
            .ToList();
    }

    /// <summary>
    /// Merges each selected hit with up to <paramref name="neighborChunks"/> chunks on either side. Hits from the same
    /// document whose windows touch collapse into one passage. Passages keep the rank order of their best hit.
    /// </summary>
    public static List<KnowledgeRetrievedPassage> BuildPassages(
        IReadOnlyList<KnowledgeChunkCandidate> selected,
        IReadOnlyList<KnowledgeNeighborChunk> neighbors,
        int neighborChunks,
        string method)
    {
        if (selected.Count == 0)
        {
            return [];
        }

        var rankByChunk = new Dictionary<Guid, int>();
        for (var i = 0; i < selected.Count; i++)
        {
            rankByChunk.TryAdd(selected[i].ChunkId, i);
        }

        var available = new Dictionary<(Guid DocumentId, int ChunkIndex), KnowledgeNeighborChunk>();
        foreach (var neighbor in neighbors)
        {
            available[(neighbor.DocumentId, neighbor.ChunkIndex)] = neighbor;
        }

        foreach (var hit in selected)
        {
            available[(hit.DocumentId, hit.ChunkIndex)] = new KnowledgeNeighborChunk(
                hit.ChunkId, hit.DocumentId, hit.ChunkIndex, hit.Text, hit.HeadingPath, hit.PageStart, hit.PageEnd);
        }

        var window = Math.Max(0, neighborChunks);
        var passages = new List<(int Rank, KnowledgeRetrievedPassage Passage)>();

        foreach (var documentGroup in selected.GroupBy(candidate => candidate.DocumentId))
        {
            var hits = documentGroup.OrderBy(candidate => candidate.ChunkIndex).ToList();
            var rangeStart = Math.Max(0, hits[0].ChunkIndex - window);
            var rangeEnd = hits[0].ChunkIndex + window;
            var rangeHits = new List<KnowledgeChunkCandidate> { hits[0] };

            for (var i = 1; i <= hits.Count; i++)
            {
                var next = i < hits.Count ? hits[i] : null;
                var nextStart = next is null ? int.MaxValue : Math.Max(0, next.ChunkIndex - window);

                if (next is not null && nextStart <= rangeEnd + 1)
                {
                    rangeEnd = Math.Max(rangeEnd, next.ChunkIndex + window);
                    rangeHits.Add(next);
                    continue;
                }

                passages.Add(BuildPassage(rangeHits, rangeStart, rangeEnd, available, rankByChunk, method));

                if (next is not null)
                {
                    rangeStart = nextStart;
                    rangeEnd = next.ChunkIndex + window;
                    rangeHits = [next];
                }
            }
        }

        return passages
            .OrderBy(entry => entry.Rank)
            .Select(entry => entry.Passage)
            .ToList();
    }

    /// <summary>
    /// Keeps passages in order until <paramref name="maxContextTokens"/> is reached. The passage that crosses the line is
    /// cut at a word boundary when at least <see cref="MinTruncatedPassageTokens"/> remain; later passages are dropped.
    /// </summary>
    public static List<KnowledgeRetrievedPassage> ApplyBudget(IReadOnlyList<KnowledgeRetrievedPassage> passages, int maxContextTokens)
    {
        if (maxContextTokens <= 0)
        {
            return passages.ToList();
        }

        var kept = new List<KnowledgeRetrievedPassage>(passages.Count);
        var used = 0;
        foreach (var passage in passages)
        {
            var remaining = maxContextTokens - used;
            if (remaining <= 0)
            {
                break;
            }

            var passageTokens = KnowledgeTokenCounter.CountTokens(passage.Text);
            if (passageTokens <= remaining)
            {
                kept.Add(passage);
                used += passageTokens;
                continue;
            }

            if (remaining >= MinTruncatedPassageTokens)
            {
                kept.Add(passage with { Text = KnowledgeTokenCounter.TruncateToTokens(passage.Text, remaining) });
            }

            break;
        }

        return kept;
    }

    /// <summary>
    /// Joins two adjacent chunk texts, dropping the part of <paramref name="right"/> that repeats the tail of
    /// <paramref name="left"/> (the ingestion overlap). Falls back to a newline join when no overlap is found.
    /// </summary>
    public static string MergeOverlapping(string left, string right)
    {
        if (string.IsNullOrEmpty(left))
        {
            return right ?? string.Empty;
        }

        if (string.IsNullOrEmpty(right))
        {
            return left;
        }

        var maxOverlap = Math.Min(MaxOverlapChars, Math.Min(left.Length, right.Length));
        for (var overlap = maxOverlap; overlap >= MinOverlapChars; overlap--)
        {
            if (string.CompareOrdinal(left, left.Length - overlap, right, 0, overlap) == 0)
            {
                var remainder = right[overlap..];
                return remainder.Length == 0 ? left : left + remainder;
            }
        }

        return left + "\n" + right;
    }

    private static (int Rank, KnowledgeRetrievedPassage Passage) BuildPassage(
        List<KnowledgeChunkCandidate> hits,
        int rangeStart,
        int rangeEnd,
        Dictionary<(Guid DocumentId, int ChunkIndex), KnowledgeNeighborChunk> available,
        Dictionary<Guid, int> rankByChunk,
        string method)
    {
        var primary = hits.OrderByDescending(hit => hit.Score).ThenBy(hit => rankByChunk[hit.ChunkId]).First();
        var documentId = primary.DocumentId;

        var chunkIds = new List<Guid>();
        string? text = null;
        var previousIndex = -1;
        int? firstIndex = null;
        int? lastIndex = null;
        string? headingPath = null;
        int? pageStart = null;
        int? pageEnd = null;

        for (var index = rangeStart; index <= rangeEnd; index++)
        {
            if (!available.TryGetValue((documentId, index), out var chunk))
            {
                continue;
            }

            chunkIds.Add(chunk.ChunkId);
            firstIndex ??= index;
            lastIndex = index;
            headingPath ??= chunk.HeadingPath;
            pageStart ??= chunk.PageStart;
            pageEnd = chunk.PageEnd ?? pageEnd;

            if (text is null)
            {
                text = chunk.Text;
            }
            else if (previousIndex == index - 1)
            {
                text = MergeOverlapping(text, chunk.Text);
            }
            else
            {
                text = text + "\n…\n" + chunk.Text;
            }

            previousIndex = index;
        }

        var passage = new KnowledgeRetrievedPassage(
            chunkIds,
            primary.ChunkId,
            documentId,
            primary.DocumentName,
            firstIndex ?? primary.ChunkIndex,
            lastIndex ?? primary.ChunkIndex,
            headingPath ?? primary.HeadingPath,
            pageStart ?? primary.PageStart,
            pageEnd ?? primary.PageEnd,
            text ?? primary.Text,
            primary.Score,
            method,
            primary.Ranks,
            primary.RerankGrade,
            primary.Metadata);

        return (hits.Min(hit => rankByChunk[hit.ChunkId]), passage);
    }
}
