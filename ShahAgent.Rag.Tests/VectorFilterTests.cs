using Qdrant.Client.Grpc;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class VectorFilterTests
{
    [Fact]
    public void ToQdrant_NothingToFilter_ReturnsNull()
    {
        Assert.Null(QdrantTranslation.ToQdrant((VectorFilter?)null));
        Assert.Null(QdrantTranslation.ToQdrant(new VectorFilter()));
    }

    [Fact]
    public void ToQdrant_KeepsEveryConditionInItsPlace()
    {
        var filter = QdrantTranslation.ToQdrant(new VectorFilter
        {
            Must =
            [
                VectorCondition.IsEqual("lang", "en"),
                VectorCondition.Group(new VectorFilter
                {
                    Should = [VectorCondition.IsEqual("public", true), VectorCondition.IsAnyOf("team", ["a", "b"])],
                }),
            ],
            MustNot = [VectorCondition.IsEqual("archived", true)],
            Should = [VectorCondition.IsEqual("kind", "faq")],
        });

        static Condition Field(string key, Match match) => new() { Field = new FieldCondition { Key = key, Match = match } };
        Assert.Equal(
            new Filter
            {
                Must =
                {
                    Field("lang", new Match { Keyword = "en" }),
                    new Condition
                    {
                        Filter = new Filter
                        {
                            Should =
                            {
                                Field("public", new Match { Boolean = true }),
                                Field("team", new Match { Keywords = new RepeatedStrings { Strings = { "a", "b" } } }),
                            },
                        },
                    },
                },
                MustNot = { Field("archived", new Match { Boolean = true }) },
                Should = { Field("kind", new Match { Keyword = "faq" }) },
            },
            filter);
    }

    [Fact]
    public void ConditionsThatWouldMatchTheWrongPoints_AreRefused()
    {
        // An empty "any of" is not sent: a caller with an empty access list must decide what that means.
        Assert.Throws<ArgumentException>(() => VectorCondition.IsAnyOf("team", []));
        Assert.Throws<ArgumentException>(() => VectorCondition.Group(new VectorFilter()));
    }

    [Fact]
    public async Task WritesWithoutConditions_AreRefusedBeforeAnyRequest()
    {
        var index = new QdrantVectorIndex(
            new QdrantClientPool((_, _) => throw new InvalidOperationException("No request expected.")),
            new QdrantVectorIndexOptions("http://localhost:1"));

        await Assert.ThrowsAsync<ArgumentException>(() => index.DeleteAsync("docs", new VectorFilter()));
        await Assert.ThrowsAsync<ArgumentException>(() => index.SetPayloadAsync("docs", new VectorFilter(), new Dictionary<string, object?> { ["a"] = 1 }));
    }
}
