using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class InMemoryVectorIndexTests
{
    private readonly InMemoryVectorIndex _index = new();

    private VectorIndexScenarios Scenarios => new(_index, "docs", () => _index);

    [Fact]
    public Task Search_FusesBothListsAndReportsRanks() => Scenarios.Search_FusesBothListsAndReportsRanks();

    [Fact]
    public Task Search_WithOneVector_UsesOnlyThatList() => Scenarios.Search_WithOneVector_UsesOnlyThatList();

    [Fact]
    public Task Search_FilterHidesPointsInEveryMode() => Scenarios.Search_FilterHidesPointsInEveryMode();

    [Fact]
    public Task Writes_ChangeWhatSearchFinds() => Scenarios.Writes_ChangeWhatSearchFinds();

    [Fact]
    public Task MissingCollection_CountsAsEmpty_AndAnotherSizeIsRefused() => Scenarios.MissingCollection_CountsAsEmpty_AndAnotherSizeIsRefused();

    [Fact]
    public async Task Filters_FollowTheSameRulesAsQdrant()
    {
        var id = Guid.NewGuid();
        await _index.EnsureCollectionAsync("docs", 1);
        await _index.UpsertAsync("docs", [new(id, Guid.NewGuid(), 0, [1], null, new Dictionary<string, object?> { ["public"] = false, ["team"] = new[] { "a" } })]);

        async Task<bool> Finds(VectorFilter filter) => (await _index.SearchAsync("docs", new VectorQuery([1], null, filter, 5))).Count == 1;

        Assert.True(await Finds(VectorFilter.Where(VectorCondition.Group(new VectorFilter
        {
            Should = [VectorCondition.IsEqual("public", true), VectorCondition.IsAnyOf("team", ["a", "b"])],
        }))));
        // A missing field never matches, so "must" hides the point and "must not" keeps it.
        Assert.False(await Finds(VectorFilter.Where(VectorCondition.IsEqual("archived", false))));
        Assert.True(await Finds(new VectorFilter { MustNot = [VectorCondition.IsEqual("archived", true)] }));
        await Assert.ThrowsAsync<ArgumentException>(() => _index.DeleteAsync("docs", new VectorFilter()));
    }
}
