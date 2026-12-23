namespace ShahAgent.Rag;

/// <param name="Title">Shown as the source of a passage, and embedded with every chunk.</param>
/// <param name="Payload">Fields for your access filter, stored on every chunk (see <see cref="VectorPoint"/>).</param>
public sealed record RagDocument(
    Guid DocumentId,
    string Title,
    byte[] Content,
    string MimeType,
    string? FileName = null,
    IReadOnlyDictionary<string, object?>? Payload = null);

/// <summary>A chunk that is now in the index. Store it: <see cref="IRagChunkSource"/> reads the text from your storage.</summary>
public sealed record RagIndexedChunk(
    Guid ChunkId,
    Guid DocumentId,
    int ChunkIndex,
    string Text,
    string? HeadingPath,
    int? PageStart,
    int? PageEnd);

/// <summary>Puts a file into a collection: parse → chunk → embed → store the vectors, replacing the document's old ones.</summary>
public sealed class RagIndexer(
    IKnowledgeDocumentBlockReader blockReader,
    IRagEmbedder embedder,
    Bm25SparseEncoder sparseEncoder,
    IVectorIndex index,
    ChunkEmbedder chunkEmbedder)
{
    private const int UpsertBatchSize = 128;

    /// <summary>
    /// Returns the document's chunks. Replace the document's stored chunks with them right away: hits without stored text
    /// are left out, so until then search does not find the document. The old vectors are removed only after all new ones are
    /// written, so a failure before that leaves the old version searchable; leftovers go with the next successful run.
    /// </summary>
    public async Task<IReadOnlyList<RagIndexedChunk>> IndexAsync(
        string collection,
        RagDocument document,
        int chunkMaxTokens = StructuredChunker.DefaultChunkTokens,
        int chunkOverlapTokens = StructuredChunker.DefaultOverlapTokens,
        CancellationToken cancellationToken = default)
    {
        if (!embedder.IsEnabled)
        {
            throw new InvalidOperationException("Indexing needs an embedding model.");
        }

        var blocks = await blockReader.ReadAsync(document.Content, document.MimeType, document.FileName, cancellationToken);
        var chunks = new StructuredChunker(chunkMaxTokens, chunkOverlapTokens).Chunk(blocks);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException($"'{document.Title}' contains no text to index.");
        }

        var vectors = await chunkEmbedder.EmbedAsync(
            embedder,
            chunks.Select(chunk => StructuredChunker.BuildEmbeddingText(document.Title, chunk)).ToList(),
            cancellationToken);

        var run = Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, object?>(document.Payload ?? new Dictionary<string, object?>()) { [VectorPayloadKeys.IndexRun] = run };
        var points = new List<VectorPoint>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            if (vectors[i] is not { Length: > 0 } dense)
            {
                throw new InvalidOperationException($"The embedding model returned no vector for chunk {i} of '{document.Title}'.");
            }

            points.Add(new VectorPoint(
                Guid.NewGuid(),
                document.DocumentId,
                i,
                dense,
                sparseEncoder.EncodeDocument(ChunkEmbedder.BuildKeywordText(chunks[i])),
                payload));
        }

        await index.EnsureCollectionAsync(collection, points[0].Dense.Length, cancellationToken);
        foreach (var batch in points.Chunk(UpsertBatchSize))
        {
            await index.UpsertAsync(collection, batch, cancellationToken);
        }

        await index.DeleteAsync(
            collection,
            new VectorFilter
            {
                Must = [VectorCondition.IsDocument(document.DocumentId)],
                MustNot = [VectorCondition.IsEqual(VectorPayloadKeys.IndexRun, run)],
            },
            cancellationToken);

        return chunks
            .Select((chunk, i) => new RagIndexedChunk(points[i].ChunkId, document.DocumentId, i, chunk.Text, chunk.HeadingPath, chunk.PageStart, chunk.PageEnd))
            .ToList();
    }
}
