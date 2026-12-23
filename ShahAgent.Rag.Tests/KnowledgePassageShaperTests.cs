using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class KnowledgePassageShaperTests
{
    [Fact]
    public void MergeOverlapping_RemovesIngestionOverlap()
    {
        const string left = "The quick brown fox jumps over the lazy dog near the river bank.";
        const string right = "over the lazy dog near the river bank. Then it ran away.";

        var merged = KnowledgePassageShaper.MergeOverlapping(left, right);

        Assert.Equal("The quick brown fox jumps over the lazy dog near the river bank. Then it ran away.", merged);
    }

    [Fact]
    public void MergeOverlapping_NoOverlap_JoinsWithNewline()
    {
        var merged = KnowledgePassageShaper.MergeOverlapping("First chunk of text that is long enough.", "Completely different second chunk text.");

        Assert.Equal("First chunk of text that is long enough.\nCompletely different second chunk text.", merged);
    }

    [Fact]
    public void SelectWithDocumentCap_ZeroMeansUnlimited()
    {
        var documentId = Guid.NewGuid();
        var ranked = Enumerable.Range(0, 5)
            .Select(i => Candidate(documentId, i, 1f - i * 0.1f))
            .ToList();

        var selected = KnowledgePassageShaper.SelectWithDocumentCap(ranked, 3, 0);

        Assert.Equal(3, selected.Count);
    }

    [Fact]
    public void BuildPassages_WithoutNeighbors_ProducesOnePassagePerHit()
    {
        var documentId = Guid.NewGuid();
        var hits = new List<KnowledgeChunkCandidate> { Candidate(documentId, 0, 0.9f), Candidate(documentId, 7, 0.8f) };

        var passages = KnowledgePassageShaper.BuildPassages(hits, [], 0, "semantic");

        Assert.Equal(2, passages.Count);
        Assert.All(passages, passage => Assert.Single(passage.ChunkIds));
    }

    [Fact]
    public void BuildPassages_AdjacentHitsWithoutNeighborWindow_StillMerge()
    {
        var documentId = Guid.NewGuid();
        var hits = new List<KnowledgeChunkCandidate> { Candidate(documentId, 3, 0.7f), Candidate(documentId, 4, 0.9f) };

        var passages = KnowledgePassageShaper.BuildPassages(hits, [], 0, "semantic");

        var passage = Assert.Single(passages);
        Assert.Equal(3, passage.ChunkIndexStart);
        Assert.Equal(4, passage.ChunkIndexEnd);
        Assert.Equal(hits[1].ChunkId, passage.PrimaryChunkId);
        Assert.Equal(0.9f, passage.Score);
    }

    [Fact]
    public void ApplyBudget_DropsPassageWhenRemainingIsTooSmallToBeUseful()
    {
        var passages = new List<KnowledgeRetrievedPassage>
        {
            Passage(Words(900)),
            Passage(Words(500)),
        };

        // 900 tokens used, 30 left: below MinTruncatedPassageTokens, so the second passage is dropped.
        var kept = KnowledgePassageShaper.ApplyBudget(passages, 930);

        Assert.Single(kept);
    }

    [Fact]
    public void ApplyBudget_TruncatesPassageThatCrossesTheTokenBudget()
    {
        var passages = new List<KnowledgeRetrievedPassage>
        {
            Passage(Words(300)),
            Passage(Words(500)),
            Passage(Words(50)),
        };

        var kept = KnowledgePassageShaper.ApplyBudget(passages, 500);

        Assert.Equal(2, kept.Count);
        var total = kept.Sum(passage => KnowledgeTokenCounter.CountTokens(passage.Text));
        Assert.True(total <= 500, $"{total} tokens kept");
        Assert.EndsWith("…", kept[1].Text);
    }

    /// <summary>"word word word…": each " word" is one cl100k token, so <paramref name="count"/> ≈ tokens.</summary>
    private static string Words(int count) => string.Join(' ', Enumerable.Repeat("word", count));

    private static KnowledgeChunkCandidate Candidate(Guid documentId, int chunkIndex, float score)
        => new(Guid.NewGuid(), documentId, "Doc", chunkIndex, $"Chunk {chunkIndex} text content for testing.", score);

    private static KnowledgeRetrievedPassage Passage(string text)
        => new([Guid.NewGuid()], Guid.NewGuid(), Guid.NewGuid(), "Doc", 0, 0, null, null, null, text, 0.5f, "semantic");
}
