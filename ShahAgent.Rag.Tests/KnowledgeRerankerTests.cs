using Microsoft.Extensions.Logging.Abstractions;

using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class KnowledgeRerankerTests
{
    private static KnowledgeChunkCandidate Candidate(string text, float score = 0.5f, string? heading = null)
        => new(Guid.NewGuid(), Guid.NewGuid(), "Doc", 0, text, score, heading);

    [Fact]
    public void ParseScores_ReadsIdsInEitherFormAndClampsScores()
    {
        var grades = KnowledgeReranker.ParseScores(
            "```json\n{\"scores\":[{\"id\":\"p1\",\"score\":3},{\"id\":\"2\",\"score\":7},{\"id\":\"p3\",\"score\":-1},{\"id\":\"p9\",\"score\":2},{\"id\":\"zz\",\"score\":1}]}\n```",
            count: 4);

        Assert.NotNull(grades);
        Assert.Equal(3, grades!.Count);
        Assert.Equal(3, grades[0]);
        Assert.Equal(3, grades[1]); // clamped
        Assert.Equal(0, grades[2]); // clamped
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no json here")]
    [InlineData("{\"other\":1}")]
    public void ParseScores_Unusable_ReturnsNull(string? content)
    {
        Assert.Null(KnowledgeReranker.ParseScores(content, 3));
    }

    [Fact]
    public void Apply_OrdersByGradeDropsZerosKeepsUngradedAndTail()
    {
        var a = Candidate("a");
        var b = Candidate("b");
        var c = Candidate("c");
        var d = Candidate("d"); // ungraded
        var tail = Candidate("tail");

        var result = KnowledgeReranker.Apply([a, b, c, d], [tail], new Dictionary<int, int> { [0] = 1, [1] = 3, [2] = 0 });

        Assert.Equal(1, result.Dropped);
        Assert.Equal([b.ChunkId, a.ChunkId, d.ChunkId, tail.ChunkId], result.Ranked.Select(x => x.ChunkId));
        Assert.Equal(1f, result.Ranked[0].Score);
        Assert.Equal(1f / 3f, result.Ranked[1].Score, 3);
        Assert.Equal([3, 1, null, null], result.Ranked.Select(x => x.RerankGrade));
    }

    [Fact]
    public void Apply_MinimumGradeTwo_DropsBarelyRelatedButKeepsUngradedAndTail()
    {
        var weak = Candidate("weak");
        var strong = Candidate("strong");
        var partial = Candidate("partial");
        var ungraded = Candidate("ungraded");
        var tail = Candidate("tail");

        var result = KnowledgeReranker.Apply(
            [weak, strong, partial, ungraded],
            [tail],
            new Dictionary<int, int> { [0] = 1, [1] = 3, [2] = 2 },
            minGrade: 2);

        Assert.Equal(1, result.Dropped);
        Assert.Equal([strong.ChunkId, partial.ChunkId, ungraded.ChunkId, tail.ChunkId], result.Ranked.Select(x => x.ChunkId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Apply_MinimumGradeBelowOne_StillOnlyDropsZeros(int minGrade)
    {
        var a = Candidate("a");
        var b = Candidate("b");

        var result = KnowledgeReranker.Apply([a, b], [], new Dictionary<int, int> { [0] = 0, [1] = 1 }, minGrade);

        Assert.Equal(1, result.Dropped);
        Assert.Equal([b.ChunkId], result.Ranked.Select(x => x.ChunkId));
    }

    [Fact]
    public void Apply_TiesKeepFusedOrder()
    {
        var a = Candidate("a");
        var b = Candidate("b");

        var result = KnowledgeReranker.Apply([a, b], [], new Dictionary<int, int> { [0] = 2, [1] = 2 });

        Assert.Equal([a.ChunkId, b.ChunkId], result.Ranked.Select(x => x.ChunkId));
    }

    [Fact]
    public void BuildPrompt_TruncatesPassagesAndIncludesSection()
    {
        var longText = new string('x', 2000);
        var prompt = KnowledgeReranker.BuildPrompt("question?", [Candidate(longText, heading: "Returns › Window")]);

        Assert.Contains("\"question\":\"question?\"", prompt);
        Assert.Contains("\"id\":\"p1\"", prompt);
        Assert.Contains("\"section\":\"Returns › Window\"", prompt);
        Assert.True(prompt.Length < 1000, "passage text must be truncated to the configured budget");
    }

    [Fact]
    public async Task RerankAsync_UsesModelGradesAndRespectsCandidateCount()
    {
        var ai = new ScriptedModelClient("{\"scores\":[{\"id\":\"p1\",\"score\":1},{\"id\":\"p2\",\"score\":3}]}");
        var reranker = new KnowledgeReranker(ai, NullLogger<KnowledgeReranker>.Instance);
        var first = Candidate("first");
        var second = Candidate("second");
        var third = Candidate("third");

        var result = await reranker.RerankAsync(new KnowledgeRerankRequest("q", [first, second, third], null, CandidateCount: 2));

        Assert.NotNull(result);
        Assert.Equal([second.ChunkId, first.ChunkId, third.ChunkId], result!.Ranked.Select(x => x.ChunkId));
        Assert.Contains("\"id\":\"p2\"", ai.LastInstruction);
        Assert.DoesNotContain("third", ai.LastInstruction);
    }

    [Fact]
    public async Task RerankAsync_SingleCandidateOrFailure_ReturnsNull()
    {
        var failing = new KnowledgeReranker(new ScriptedModelClient(null) { Exception = new TimeoutException() }, NullLogger<KnowledgeReranker>.Instance);
        var fine = new KnowledgeReranker(new ScriptedModelClient("{\"scores\":[]}"), NullLogger<KnowledgeReranker>.Instance);

        Assert.Null(await fine.RerankAsync(new KnowledgeRerankRequest("q", [Candidate("only")], null, 20)));
        Assert.Null(await failing.RerankAsync(new KnowledgeRerankRequest("q", [Candidate("a"), Candidate("b")], null, 20)));
        Assert.Null(await fine.RerankAsync(new KnowledgeRerankRequest("q", [Candidate("a"), Candidate("b")], null, 20))); // empty grades
    }
}
