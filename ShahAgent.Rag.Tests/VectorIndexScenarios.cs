using Xunit;

namespace ShahAgent.Rag.Tests;

/// <summary>What every <see cref="IVectorIndex"/> must do. Run against the in-memory index always and against Qdrant when there is one.</summary>
/// <param name="reopen">Another client of the same store, without anything the first one remembers.</param>
internal sealed class VectorIndexScenarios(IVectorIndex index, string collection, Func<IVectorIndex> reopen)
{
    private static readonly Guid DocA = Guid.NewGuid();
    private static readonly Guid DocB = Guid.NewGuid();
    private static readonly Guid Dogs = Guid.NewGuid();
    private static readonly Guid Cats = Guid.NewGuid();
    private static readonly Guid Secret = Guid.NewGuid();

    public async Task Search_FusesBothListsAndReportsRanks()
    {
        await SeedAsync();

        var hits = await index.SearchAsync(collection, new VectorQuery([1, 0, 0], new SparseVector([7], [1f]), null, 10, IncludeStageRanks: true));

        Assert.Equal(3, hits.Count);
        var dogs = hits.Single(hit => hit.ChunkId == Dogs);
        Assert.Equal(1, dogs.DenseRank);
        Assert.Null(dogs.SparseRank);
        Assert.Equal((DocA, 0), (dogs.DocumentId, dogs.ChunkIndex));
        Assert.Equal(1, hits.Single(hit => hit.ChunkId == Cats).SparseRank);
    }

    public async Task Search_WithOneVector_UsesOnlyThatList()
    {
        await SeedAsync();

        Assert.Equal(Dogs, (await index.SearchAsync(collection, new VectorQuery([1, 0, 0], null, null, 1))).Single().ChunkId);
        Assert.Equal(Cats, (await index.SearchAsync(collection, new VectorQuery(null, new SparseVector([7], [1f]), null, 10))).Single().ChunkId);
    }

    public async Task Search_FilterHidesPointsInEveryMode()
    {
        await SeedAsync();
        var filter = new VectorFilter
        {
            Must = [VectorCondition.IsAnyOf("team", ["red", "blue"])],
            MustNot = [VectorCondition.IsEqual("isPrivate", true)],
        };

        foreach (var ranks in new[] { false, true })
        {
            var hits = await index.SearchAsync(collection, new VectorQuery([0, 0, 1], new SparseVector([7, 9], [1f, 1f]), filter, 10, ranks));
            Assert.Equal(new[] { Dogs, Cats }.Order(), hits.Select(hit => hit.ChunkId).Order());
        }

        Assert.DoesNotContain(await index.SearchAsync(collection, new VectorQuery([0, 0, 1], null, filter, 10)), hit => hit.ChunkId == Secret);
        Assert.Empty(await index.SearchAsync(collection, new VectorQuery(null, new SparseVector([9], [1f]), filter, 10)));
    }

    public async Task Writes_ChangeWhatSearchFinds()
    {
        await SeedAsync();
        var isPrivate = VectorFilter.Where(VectorCondition.IsEqual("isPrivate", true));

        await index.SetPayloadAsync(collection, VectorFilter.Where(VectorCondition.IsDocument(DocA)), new Dictionary<string, object?> { ["isPrivate"] = true });
        Assert.Equal(3, (await SearchAllAsync(isPrivate)).Count);

        await index.UpdatePayloadAsync(collection, [new(Dogs, new Dictionary<string, object?> { ["isPrivate"] = null, [VectorPayloadKeys.ChunkIndex] = 5 })]);
        Assert.DoesNotContain(await SearchAllAsync(isPrivate), hit => hit.ChunkId == Dogs);
        Assert.Equal(5, (await SearchAllAsync(null)).Single(hit => hit.ChunkId == Dogs).ChunkIndex);

        await index.UpdateSparseVectorsAsync(collection, [new(Dogs, new SparseVector([42], [1f]))]);
        Assert.Equal(Dogs, (await index.SearchAsync(collection, new VectorQuery(null, new SparseVector([42], [1f]), null, 10))).Single().ChunkId);

        await index.DeletePointsAsync(collection, [Cats]);
        await index.DeleteAsync(collection, VectorFilter.Where(VectorCondition.IsDocument(DocB)));
        Assert.Equal([Dogs], (await SearchAllAsync(null)).Select(hit => hit.ChunkId));
    }

    public async Task MissingCollection_CountsAsEmpty_AndAnotherSizeIsRefused()
    {
        Assert.False(await index.CollectionExistsAsync(collection));
        Assert.Empty(await SearchAllAsync(null));
        await index.DeletePointsAsync(collection, [Dogs]);

        await index.EnsureCollectionAsync(collection, 3);
        var error = await Assert.ThrowsAsync<KnowledgeIndexDimensionMismatchException>(() => reopen().EnsureCollectionAsync(collection, 8));
        Assert.Equal((3ul, 8), (error.ExistingSize, error.ExpectedSize));
    }

    private Task<IReadOnlyList<HybridSearchResult>> SearchAllAsync(VectorFilter? filter)
        => index.SearchAsync(collection, new VectorQuery([1, 1, 1], null, filter, 10));

    private async Task SeedAsync()
    {
        await index.EnsureCollectionAsync(collection, 3);
        await index.UpsertAsync(collection,
        [
            new(Dogs, DocA, 0, [1, 0, 0], null, Payload("red", false)),
            new(Cats, DocA, 1, [0, 1, 0], new SparseVector([7], [1f]), Payload("blue", false)),
            new(Secret, DocB, 0, [0, 0, 1], new SparseVector([9], [1f]), Payload("red", true)),
        ]);
    }

    private static Dictionary<string, object?> Payload(string team, bool isPrivate)
        => new() { ["team"] = new[] { team }, ["isPrivate"] = isPrivate };
}
