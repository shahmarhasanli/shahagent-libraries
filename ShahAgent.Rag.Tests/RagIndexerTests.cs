using System.Text;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class RagIndexerTests
{
    [Fact]
    public async Task Index_ReplacesTheDocument_AndReturnsTheChunksToStore()
    {
        var index = new RecordingIndex();
        var embedder = new FakeEmbedder();
        var document = Document("# Refunds\n\nRefunds take five days.");

        var chunks = await Indexer(index, embedder).IndexAsync("docs", document);

        Assert.Equal(["ensure docs 2", "upsert 1", "delete"], index.Writes);
        var point = Assert.Single(index.Points);
        var chunk = Assert.Single(chunks);
        Assert.Equal((chunk.ChunkId, document.DocumentId, 0), (point.ChunkId, point.DocumentId, point.ChunkIndex));
        Assert.Contains("five days", chunk.Text);
        Assert.StartsWith("Policy\n", Assert.Single(embedder.Batches)[0]);
        Assert.False(point.Sparse!.IsEmpty);
        Assert.Equal("red", point.Payload!["team"]);
        // Only the other versions of this document are deleted.
        Assert.Equal(VectorCondition.IsDocument(document.DocumentId), Assert.Single(index.LastDelete!.Must));
        Assert.Equal(VectorCondition.IsEqual(VectorPayloadKeys.IndexRun, (string)point.Payload["indexRun"]!), Assert.Single(index.LastDelete.MustNot));
    }

    [Fact]
    public async Task Index_WhenEmbeddingFails_LeavesTheOldVersionAlone()
    {
        var index = new RecordingIndex();

        await Assert.ThrowsAsync<HttpRequestException>(() => Indexer(index, new FakeEmbedder { FailuresLeft = 99 }).IndexAsync("docs", Document("Some text.")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Indexer(index, new FakeEmbedder()).IndexAsync("docs", Document("  ")));

        Assert.Empty(index.Writes);
    }

    [Fact]
    public async Task Index_WhenWritingFails_DoesNotDeleteTheOldVersion()
    {
        var index = new RecordingIndex { FailUpserts = true };

        await Assert.ThrowsAsync<HttpRequestException>(() => Indexer(index, new FakeEmbedder()).IndexAsync("docs", Document("Some text.")));

        Assert.Equal(["ensure docs 2"], index.Writes);
    }

    [Fact]
    public async Task ChunkEmbedder_SplitsIntoBatches_AndRetries()
    {
        var embedder = new FakeEmbedder { FailuresLeft = 2 };
        var delays = new List<int>();
        var texts = Enumerable.Range(1, ChunkEmbedder.BatchSize + 5).Select(i => new string('a', i)).ToList();

        var vectors = await new ChunkEmbedder(NullLogger.Instance) { RetryDelay = (attempt, _) => { delays.Add(attempt); return Task.CompletedTask; } }.EmbedAsync(embedder, texts);

        Assert.Equal([1, 2], delays);
        Assert.Equal([ChunkEmbedder.BatchSize, 5], embedder.Batches.Select(batch => batch.Count));
        Assert.Equal(texts.Select(text => (float)text.Length), vectors.Select(vector => vector![0]));
    }

    [Fact]
    public void AddRagPipeline_ResolvesWithTheAppsOwnServices()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddDocumentParsing()
            .AddRagPipeline()
            .AddQdrantVectorIndex(new QdrantVectorIndexOptions("http://localhost:6334"))
            .AddSingleton<IRagEmbedder>(new FakeEmbedder())
            .AddSingleton<IRagModelClient>(new NoModel())
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RagRetriever>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RagIndexer>());
    }

    [Fact]
    public async Task EmbeddingGeneratorAdapter_KeepsOrderAndReportsTheModel()
    {
        var embedder = new EmbeddingGeneratorRagEmbedder(new LengthGenerator());

        var vectors = await embedder.GenerateBatchAsync(["a", "bbb"]);

        Assert.Equal([1f, 3f], vectors.Select(vector => vector![0]));
        Assert.Equal(2f, (await embedder.GenerateAsync("cc"))![0]);
        Assert.Equal("length-model", embedder.ModelId);
    }

    private static RagDocument Document(string text) => new(
        Guid.NewGuid(), "Policy", Encoding.UTF8.GetBytes(text), "text/markdown", "policy.md", new Dictionary<string, object?> { ["team"] = "red" });

    private static RagIndexer Indexer(IVectorIndex index, IRagEmbedder embedder) => new(
        KnowledgeDocumentBlockReader.CreateDefault(),
        embedder,
        new Bm25SparseEncoder(),
        index,
        new ChunkEmbedder(NullLogger.Instance) { RetryDelay = (_, _) => Task.CompletedTask });

    private sealed class NoModel : IRagModelClient
    {
        public Task<string?> CompleteJsonAsync(RagModelCall call, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private sealed class LengthGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(value => new Embedding<float>(new float[] { value.Length }))));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("test", null, "length-model") : null;

        public void Dispose()
        {
        }
    }
}
