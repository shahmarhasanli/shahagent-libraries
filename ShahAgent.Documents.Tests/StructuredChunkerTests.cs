using System.Text;
using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Documents.Tests;

public sealed class StructuredChunkerTests
{
    private static string Sentence(string prefix, int count)
    {
        var builder = new StringBuilder();
        for (var i = 1; i <= count; i++)
        {
            builder.Append(prefix).Append(" sentence number ").Append(i).Append(" explains something useful. ");
        }

        return builder.ToString().Trim();
    }

    [Fact]
    public void Chunk_RecordsHeadingPathAndStartsChunkWithHeading()
    {
        var blocks = new List<DocumentBlock>
        {
            DocumentBlock.Heading("Returns policy", 1, page: 1),
            DocumentBlock.Heading("Refund timing", 2, page: 1),
            DocumentBlock.Paragraph("Refunds arrive within 5 business days.", page: 1),
        };

        var chunks = new StructuredChunker(1000, 100).Chunk(blocks);

        var chunk = Assert.Single(chunks);
        Assert.Equal("Returns policy › Refund timing", chunk.HeadingPath);
        Assert.StartsWith("Returns policy", chunk.Text);
        Assert.Contains("Refunds arrive within 5 business days.", chunk.Text);
        Assert.Equal(1, chunk.PageStart);
        Assert.Equal(1, chunk.PageEnd);
    }

    [Fact]
    public void Chunk_NewSectionAtSameLevelClosesPreviousChunk_WithoutOverlapLeak()
    {
        var blocks = new List<DocumentBlock>
        {
            DocumentBlock.Heading("Shipping", 1),
            DocumentBlock.Paragraph("We ship worldwide. Delivery takes 3 days."),
            DocumentBlock.Heading("Payments", 1),
            DocumentBlock.Paragraph("We accept cards and cash."),
        };

        var chunks = new StructuredChunker(2000, 200).Chunk(blocks);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("Shipping", chunks[0].HeadingPath);
        Assert.Equal("Payments", chunks[1].HeadingPath);
        Assert.DoesNotContain("Delivery takes 3 days", chunks[1].Text);
        Assert.StartsWith("Payments", chunks[1].Text);
    }

    [Fact]
    public void Chunk_SplitsLongSectionAndRepeatsTailSentenceAsOverlap()
    {
        var paragraph = Sentence("Alpha", 40); // ~400 tokens
        var blocks = new List<DocumentBlock>
        {
            DocumentBlock.Heading("Long section", 1),
            DocumentBlock.Paragraph(paragraph),
        };

        var chunks = new StructuredChunker(128, 24).Chunk(blocks);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, chunk => Assert.True(
            KnowledgeTokenCounter.CountTokens(chunk.Text) <= 128,
            $"chunk has {KnowledgeTokenCounter.CountTokens(chunk.Text)} tokens"));
        Assert.All(chunks, chunk => Assert.Equal("Long section", chunk.HeadingPath));

        for (var i = 1; i < chunks.Count; i++)
        {
            // The next chunk opens with the tail sentence(s) of the previous one (bounded by the overlap budget).
            var overlap = chunks[i].Text[..chunks[i].Text.IndexOf("\n\n", StringComparison.Ordinal)];
            Assert.True(KnowledgeTokenCounter.CountTokens(overlap) <= 24, $"overlap too long: {KnowledgeTokenCounter.CountTokens(overlap)} tokens");
            Assert.EndsWith(overlap, chunks[i - 1].Text);
        }

        // No content lost: every original sentence appears somewhere.
        var joined = string.Join(" ", chunks.Select(chunk => chunk.Text));
        foreach (var sentence in StructuredChunker.SplitSentences(paragraph))
        {
            Assert.Contains(sentence, joined);
        }
    }

    [Fact]
    public void Chunk_TracksPageSpanAcrossBlocks()
    {
        var blocks = new List<DocumentBlock>
        {
            DocumentBlock.Paragraph("Page one text.", page: 1),
            DocumentBlock.Paragraph("Page two text.", page: 2),
            DocumentBlock.Paragraph("Page three text.", page: 3),
        };

        var chunk = Assert.Single(new StructuredChunker(1000, 0).Chunk(blocks));

        Assert.Equal(1, chunk.PageStart);
        Assert.Equal(3, chunk.PageEnd);
        Assert.Null(chunk.HeadingPath);
    }

    [Fact]
    public void Chunk_KeepsTableRowsAndListItemsOnSeparateLines()
    {
        var blocks = new List<DocumentBlock>
        {
            DocumentBlock.Heading("Prices", 1),
            DocumentBlock.TableRow(["Plan", "Price"]),
            DocumentBlock.TableRow(["Basic", "10 AZN"]),
            DocumentBlock.TableRow(["Pro", "25 AZN"]),
            DocumentBlock.ListItem("Prices include VAT"),
        };

        var chunk = Assert.Single(new StructuredChunker(1000, 0).Chunk(blocks));

        Assert.Contains("Plan | Price\nBasic | 10 AZN\nPro | 25 AZN", chunk.Text);
        Assert.Contains("Prices include VAT", chunk.Text);
    }

    [Fact]
    public void Chunk_OversizeSingleSentenceIsHardSplitWithoutExceedingMax()
    {
        var giant = new string('x', 2500);
        var chunks = new StructuredChunker(StructuredChunker.MinChunkTokens, 0).Chunk([DocumentBlock.Paragraph(giant)]);

        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, chunk => Assert.True(KnowledgeTokenCounter.CountTokens(chunk.Text) <= StructuredChunker.MinChunkTokens));
        Assert.Equal(2500, chunks.Sum(chunk => chunk.Text.Length)); // nothing lost
    }

    [Fact]
    public void Chunk_MeasuresAzerbaijaniTextInTokensNotCharacters()
    {
        // Azerbaijani letters (ə, ş, ğ, ı) cost more tokens per character than English, which is why sizes are in tokens.
        var paragraph = string.Join(' ', Enumerable.Range(1, 40).Select(i =>
            $"Müştərilərimizə {i} iş günü ərzində qaytarılma şərtlərini ətraflı izah edirik."));
        var chunks = new StructuredChunker(100, 15).Chunk([DocumentBlock.Heading("Qaytarılma", 1), DocumentBlock.Paragraph(paragraph)]);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(
            KnowledgeTokenCounter.CountTokens(chunk.Text) <= 100,
            $"chunk has {KnowledgeTokenCounter.CountTokens(chunk.Text)} tokens"));
        Assert.All(chunks, chunk => Assert.Equal("Qaytarılma", chunk.HeadingPath));
        Assert.True(
            KnowledgeTokenCounter.CountTokens(paragraph) > paragraph.Length / 4,
            "Azerbaijani should take more tokens than the English rule of thumb of 4 characters per token");
    }

    [Fact]
    public void Constructor_ClampsSizesToSupportedRange()
    {
        var tooSmall = new StructuredChunker(10, 500);
        Assert.Equal(StructuredChunker.MinChunkTokens, tooSmall.MaxTokens);
        Assert.Equal(StructuredChunker.MinChunkTokens / 2, tooSmall.OverlapTokens);

        var tooLarge = new StructuredChunker(50_000, 5_000);
        Assert.Equal(StructuredChunker.MaxChunkTokens, tooLarge.MaxTokens);
        Assert.Equal(StructuredChunker.MaxOverlapTokens, tooLarge.OverlapTokens);

        var defaults = new StructuredChunker(StructuredChunker.DefaultChunkTokens, StructuredChunker.DefaultOverlapTokens);
        Assert.Equal(400, defaults.MaxTokens);
        Assert.Equal(60, defaults.OverlapTokens);
    }

    [Fact]
    public void BuildEmbeddingText_PrefixesTitleAndHeadingPath()
    {
        var chunk = new StructuredChunk("Body text.", "A › B", null, null);

        var text = StructuredChunker.BuildEmbeddingText("Handbook", chunk);

        Assert.Equal("Handbook\nA › B\n\nBody text.", text);
        Assert.Equal("Body text.", StructuredChunker.BuildEmbeddingText(null, chunk with { HeadingPath = null }));
    }

    [Fact]
    public void Chunk_EmptyOrWhitespaceBlocksAreIgnored()
    {
        var chunks = new StructuredChunker(500, 0).Chunk([DocumentBlock.Paragraph("   "), DocumentBlock.Paragraph("")]);

        Assert.Empty(chunks);
    }
}

public sealed class KnowledgeTokenCounterTests
{
    [Fact]
    public void CountTokens_UsesTheEmbeddingModelEncoding()
    {
        // Known cl100k_base counts.
        Assert.Equal(2, KnowledgeTokenCounter.CountTokens("hello world"));
        Assert.Equal(0, KnowledgeTokenCounter.CountTokens(string.Empty));
        Assert.Equal(0, KnowledgeTokenCounter.CountTokens(null));
    }

    [Fact]
    public void TruncateToTokens_StaysWithinBudgetAndEndsWithEllipsis()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 300));

        var truncated = KnowledgeTokenCounter.TruncateToTokens(text, 50);

        Assert.True(KnowledgeTokenCounter.CountTokens(truncated) <= 50, $"{KnowledgeTokenCounter.CountTokens(truncated)} tokens");
        Assert.EndsWith("word…", truncated); // cut on a word boundary
        Assert.Equal("short text", KnowledgeTokenCounter.TruncateToTokens("short text", 50));
    }
}

public sealed class PlainTextDocumentBlockExtractorTests
{
    [Fact]
    public void Extract_ParsesMarkdownHeadingsBulletsTablesAndParagraphs()
    {
        const string text = """
            # Intro

            First line of paragraph
            continues here.

            ## Details
            - item one
            - item two
            1. numbered
            | Col A | Col B |
            | --- | --- |
            | 1 | 2 |
            """;

        var blocks = PlainTextDocumentBlockExtractor.Extract(text);

        Assert.Collection(
            blocks,
            block => { Assert.Equal(DocumentBlockKind.Heading, block.Kind); Assert.Equal("Intro", block.Text); Assert.Equal(1, block.HeadingLevel); },
            block => { Assert.Equal(DocumentBlockKind.Paragraph, block.Kind); Assert.Equal("First line of paragraph continues here.", block.Text); },
            block => { Assert.Equal(DocumentBlockKind.Heading, block.Kind); Assert.Equal("Details", block.Text); Assert.Equal(2, block.HeadingLevel); },
            block => { Assert.Equal(DocumentBlockKind.ListItem, block.Kind); Assert.Equal("item one", block.Text); },
            block => { Assert.Equal(DocumentBlockKind.ListItem, block.Kind); Assert.Equal("item two", block.Text); },
            block => { Assert.Equal(DocumentBlockKind.ListItem, block.Kind); Assert.Equal("numbered", block.Text); },
            block => { Assert.Equal(DocumentBlockKind.TableRow, block.Kind); Assert.Equal("Col A | Col B", block.Text); },
            block => { Assert.Equal(DocumentBlockKind.TableRow, block.Kind); Assert.Equal("1 | 2", block.Text); });
    }

    [Fact]
    public void Extract_TreatsShortTitleCaseLineFollowedByTextAsHeading()
    {
        const string text = "Return Policy\nItems can be returned within 14 days.\n\nSHIPPING\nWe ship daily.\n\nThis is a normal sentence that is long enough.\nAnd more.";

        var blocks = PlainTextDocumentBlockExtractor.Extract(text);

        Assert.Equal(DocumentBlockKind.Heading, blocks[0].Kind);
        Assert.Equal("Return Policy", blocks[0].Text);
        Assert.Equal(DocumentBlockKind.Paragraph, blocks[1].Kind);
        Assert.Equal(DocumentBlockKind.Heading, blocks[2].Kind);
        Assert.Equal("SHIPPING", blocks[2].Text);
        Assert.Equal(DocumentBlockKind.Paragraph, blocks[3].Kind);
        Assert.Equal(DocumentBlockKind.Paragraph, blocks[4].Kind);
        Assert.Equal("This is a normal sentence that is long enough. And more.", blocks[4].Text);
    }

    [Fact]
    public void CanHandle_AcceptsPlainTextButNotHtmlOrCsv()
    {
        var extractor = new PlainTextDocumentBlockExtractor();

        Assert.True(extractor.CanHandle("text/plain", "a.txt"));
        Assert.True(extractor.CanHandle("text/markdown", "a.md"));
        Assert.False(extractor.CanHandle("text/html", "a.html"));
        Assert.False(extractor.CanHandle("text/csv", "a.csv"));
        Assert.False(extractor.CanHandle("application/pdf", "a.pdf"));
    }
}
