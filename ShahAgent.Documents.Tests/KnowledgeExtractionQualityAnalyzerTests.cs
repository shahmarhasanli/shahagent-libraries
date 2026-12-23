using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Documents.Tests;

public sealed class KnowledgeExtractionQualityAnalyzerTests
{
    private const string EnglishParagraph =
        "Items can be returned within fourteen days of delivery. Refunds are paid to the original card within five business days. "
        + "Opened software and gift cards cannot be returned. Contact support if the item arrived damaged and we will arrange a pickup.";

    private const string AzerbaijaniParagraph =
        "Məhsulları çatdırılmadan sonra on dörd gün ərzində qaytara bilərsiniz. Pul beş iş günü ərzində kartınıza qaytarılır. "
        + "Açılmış proqram təminatı və hədiyyə kartları qaytarılmır. Məhsul zədəli gəlibsə, dəstək xidmətinə yazın.";

    private const string TurkishParagraph =
        "Ürünleri teslimattan sonra on dört gün içinde iade edebilirsiniz. Ödeme beş iş günü içinde kartınıza yapılır. "
        + "Açılmış yazılım ve hediye kartları iade edilmez. Ürün hasarlı geldiyse destek ekibine yazın, kargoyu biz ayarlarız.";

    [Theory]
    [InlineData(EnglishParagraph)]
    [InlineData(AzerbaijaniParagraph)]
    [InlineData(TurkishParagraph)]
    public void CleanText_IsGood(string paragraph)
    {
        var blocks = new List<DocumentBlock> { DocumentBlock.Heading("Returns", 1) };
        blocks.AddRange(Enumerable.Range(0, 4).Select(_ => DocumentBlock.Paragraph(paragraph)));

        var report = Analyze(blocks);

        Assert.Equal(KnowledgeExtractionQualityStatus.Good, report.Status);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void PrivateUseGlyphs_AreGarbledText()
    {
        // A font with no Unicode map: most characters come out as private-use code points.
        var garbled = new string(Enumerable.Range(0, 200).Select(i => (char)(0xE000 + (i % 50))).ToArray());
        var blocks = new[]
        {
            DocumentBlock.Paragraph(EnglishParagraph, page: 1),
            DocumentBlock.Paragraph(garbled, page: 2),
        };

        var report = Analyze(blocks, isPdf: true);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.GarbledText);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Poor, issue.Severity);
        Assert.Equal([2], issue.Pages);
        Assert.Equal(KnowledgeExtractionQualityStatus.Poor, report.Status);
    }

    [Fact]
    public void OneGarbledPage_InACleanDocument_IsAWarning()
    {
        var garbled = new string(Enumerable.Range(0, 100).Select(i => (char)(0xE000 + i)).ToArray()) + " " + EnglishParagraph[..60];
        var blocks = Enumerable.Range(1, 8).Select(page => DocumentBlock.Paragraph(EnglishParagraph, page)).ToList();
        blocks.Add(DocumentBlock.Paragraph(garbled, page: 9));

        var report = Analyze(blocks, isPdf: true);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.GarbledText);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Warning, issue.Severity);
        Assert.Equal([9], issue.Pages);

        // The value is the broken page's share, not the whole document's (which would show as about 0%).
        Assert.True(issue.Value > KnowledgeExtractionQualityAnalyzer.GarbledWarningShare);
    }

    [Fact]
    public void SymbolFontBullets_AreNotGarbledText()
    {
        // Word bullets from the Symbol font (U+F0B7) on a short-line checklist page.
        var checklist = string.Join(" ", Enumerable.Repeat(" Box  ok", 20));

        var report = Analyze([DocumentBlock.Paragraph(checklist, page: 1)], isPdf: true);

        Assert.DoesNotContain(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.GarbledText);
    }

    [Fact]
    public void AzerbaijaniSchwaReadAsWindows1252_IsMojibake()
    {
        // "ə" (C9 99) read as Windows-1252 becomes "É™" and is the only broken letter here.
        var broken = "MÉ™hsullar É™rzindÉ™ qaytarÄ±la bilÉ™r vÉ™ pul geri verilir";
        var blocks = Enumerable.Range(0, 5).Select(_ => DocumentBlock.Paragraph(broken.Replace("Ä±", "i"))).ToList();

        var report = Analyze(blocks);

        Assert.Contains(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.Mojibake);
    }

    [Fact]
    public void ChineseAndThaiText_IsNotMissingSpaces()
    {
        const string chinese = "商品在交付后十四天内可以退货退款将在五个工作日内退回到原始卡上";
        const string thai = "สามารถคืนสินค้าได้ภายในสิบสี่วันหลังจากได้รับสินค้าและจะได้รับเงินคืน";
        var blocks = Enumerable.Range(0, 30)
            .Select(i => DocumentBlock.Paragraph($"{(i % 2 == 0 ? chinese : thai)} {EnglishParagraph}"))
            .ToList();

        var report = Analyze(blocks);

        Assert.Equal(KnowledgeExtractionQualityStatus.Good, report.Status);
    }

    [Fact]
    public void LowTextDensity_WithTwoOtherWarnings_StaysWarning()
    {
        var issues = new List<KnowledgeExtractionIssue>
        {
            new(KnowledgeExtractionIssueCodes.LowTextDensity, KnowledgeExtractionIssueSeverity.Warning, 80, 200, []),
            new(KnowledgeExtractionIssueCodes.DuplicateChunks, KnowledgeExtractionIssueSeverity.Warning, 0.3, 0.2, []),
            new(KnowledgeExtractionIssueCodes.MissingSpaces, KnowledgeExtractionIssueSeverity.Warning, 0.05, 0.03, []),
        };

        Assert.Equal(KnowledgeExtractionQualityStatus.Warning, KnowledgeExtractionQualityAnalyzer.ResolveStatus(issues));
    }

    [Fact]
    public void Utf8ReadAsLatin1_IsMojibake()
    {
        // "Məhsul çatdırılması şərtləri" decoded with the wrong charset.
        var broken = "MÉ™hsul Ã§atdÄ±rÄ±lmasÄ± ÅŸÉ™rtlÉ™ri â€“ qaytarma ÅŸÉ™rtlÉ™ri";
        var blocks = Enumerable.Range(0, 5).Select(_ => DocumentBlock.Paragraph(broken)).ToList();

        var report = Analyze(blocks);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.Mojibake);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Poor, issue.Severity);
    }

    [Fact]
    public void GluedWords_AreMissingSpaces()
    {
        var glued = string.Join(" ", Enumerable.Repeat("Refundsarepaidtotheoriginalcardwithinfivedays and then", 20));

        var report = Analyze([DocumentBlock.Paragraph(glued, page: 3)]);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.MissingSpaces);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Poor, issue.Severity);
        Assert.Equal([3], issue.Pages);
    }

    [Fact]
    public void AFewLongWords_AreNotMissingSpaces()
    {
        // Real long words (or a pasted identifier) in normal text stay below the threshold.
        var text = EnglishParagraph + " Donaudampfschifffahrtsgesellschaftskapitän " + EnglishParagraph;

        var report = Analyze([DocumentBlock.Paragraph(text)]);

        Assert.DoesNotContain(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.MissingSpaces);
    }

    [Fact]
    public void SpacedOutLetters_AreLetterSpacing()
    {
        var spaced = "R e t u r n s   p o l i c y   a n d   r e f u n d s";
        var blocks = Enumerable.Range(0, 6).Select(_ => DocumentBlock.Paragraph(spaced)).ToList();
        blocks.Add(DocumentBlock.Paragraph(EnglishParagraph));

        var report = Analyze(blocks);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.LetterSpacing);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Poor, issue.Severity);
    }

    [Fact]
    public void SingleLetterWords_InNormalText_AreNotLetterSpacing()
    {
        var text = string.Join(" ", Enumerable.Repeat("I bought a lamp and a chair, then I returned a chair.", 10));

        var report = Analyze([DocumentBlock.Paragraph(text)]);

        Assert.DoesNotContain(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.LetterSpacing);
    }

    [Fact]
    public void PdfWithNearlyEmptyPages_IsLowTextDensity()
    {
        var blocks = Enumerable.Range(1, 5).Select(page => DocumentBlock.Paragraph($"Figure {page}", page)).ToList();

        var report = Analyze(blocks, isPdf: true);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.LowTextDensity);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Warning, issue.Severity);
        Assert.Equal([1, 2, 3, 4, 5], issue.Pages);
    }

    [Fact]
    public void LowTextDensity_IgnoresOcrPagesAndNonPdfFiles()
    {
        var blocks = Enumerable.Range(1, 5).Select(page => DocumentBlock.Paragraph($"Slide {page}", page)).ToList();

        Assert.DoesNotContain(Analyze(blocks, isPdf: false).Issues, i => i.Code == KnowledgeExtractionIssueCodes.LowTextDensity);
        Assert.DoesNotContain(
            Analyze(blocks, isPdf: true, ocrPages: new HashSet<int> { 1, 2, 3 }).Issues,
            i => i.Code == KnowledgeExtractionIssueCodes.LowTextDensity);
    }

    [Theory]
    [InlineData(10, 8, KnowledgeExtractionIssueSeverity.Warning)]
    [InlineData(10, 2, KnowledgeExtractionIssueSeverity.Poor)]
    public void UnreadScannedPages_AreReported(int scanned, int read, string severity)
    {
        var report = Analyze([DocumentBlock.Paragraph(EnglishParagraph, page: 1)], scannedPageCount: scanned, scannedPagesRead: read);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.ScannedPagesUnread);
        Assert.Equal(severity, issue.Severity);
        Assert.Equal(scanned - read, issue.Value);
    }

    [Fact]
    public void RepeatedChunks_AreDuplicates()
    {
        var hashes = new[] { "a", "b", "a", "a", "c", "a" };

        var report = Analyze([DocumentBlock.Paragraph(EnglishParagraph)], hashes: hashes);

        var issue = Assert.Single(report.Issues, i => i.Code == KnowledgeExtractionIssueCodes.DuplicateChunks);
        Assert.Equal(0.5, issue.Value);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Warning, issue.Severity);
    }

    [Fact]
    public void LongDocumentWithoutHeadings_IsInfoOnly()
    {
        var hashes = Enumerable.Range(0, 12).Select(i => i.ToString()).ToArray();

        var report = Analyze([DocumentBlock.Paragraph(EnglishParagraph)], hashes: hashes);

        var issue = Assert.Single(report.Issues);
        Assert.Equal(KnowledgeExtractionIssueCodes.NoStructure, issue.Code);
        Assert.Equal(KnowledgeExtractionIssueSeverity.Info, issue.Severity);
        Assert.Equal(KnowledgeExtractionQualityStatus.Good, report.Status);
    }

    [Fact]
    public void NoStructure_IsSkippedWhenHeadingsAreNotExpected()
    {
        var hashes = Enumerable.Range(0, 12).Select(i => i.ToString()).ToArray();

        var report = Analyze([DocumentBlock.Paragraph(EnglishParagraph)], hashes: hashes, expectsHeadings: false);

        Assert.Empty(report.Issues);
    }

    [Fact]
    public void ThreeWarnings_MakeTheDocumentPoor()
    {
        var issues = Enumerable.Range(0, 3)
            .Select(i => new KnowledgeExtractionIssue($"code{i}", KnowledgeExtractionIssueSeverity.Warning, 1, 1, []))
            .ToList();

        Assert.Equal(KnowledgeExtractionQualityStatus.Poor, KnowledgeExtractionQualityAnalyzer.ResolveStatus(issues));
        Assert.Equal(KnowledgeExtractionQualityStatus.Warning, KnowledgeExtractionQualityAnalyzer.ResolveStatus(issues.Take(2).ToList()));
    }

    [Fact]
    public void Issues_RoundTripThroughJson()
    {
        var issues = new List<KnowledgeExtractionIssue>
        {
            new(KnowledgeExtractionIssueCodes.MissingSpaces, KnowledgeExtractionIssueSeverity.Poor, 0.2, 0.15, [3, 4]),
        };

        var json = KnowledgeExtractionQualityAnalyzer.SerializeIssues(issues);
        var back = KnowledgeExtractionQualityAnalyzer.DeserializeIssues(json);

        Assert.Contains("\"code\":\"missing_spaces\"", json, StringComparison.Ordinal);
        var issue = Assert.Single(back);
        Assert.Equal(issues[0].Code, issue.Code);
        Assert.Equal([3, 4], issue.Pages);
        Assert.Empty(KnowledgeExtractionQualityAnalyzer.DeserializeIssues("not json"));
        Assert.Empty(KnowledgeExtractionQualityAnalyzer.DeserializeIssues(null));
    }

    private static KnowledgeExtractionQualityReport Analyze(
        IReadOnlyList<DocumentBlock> blocks,
        IReadOnlyList<string>? hashes = null,
        bool isPdf = false,
        IReadOnlySet<int>? ocrPages = null,
        int scannedPageCount = 0,
        int scannedPagesRead = 0,
        bool expectsHeadings = true)
        => KnowledgeExtractionQualityAnalyzer.Analyze(new KnowledgeExtractionQualityInput(
            blocks,
            hashes ?? ["h1"],
            scannedPageCount,
            scannedPagesRead,
            ocrPages ?? new HashSet<int>(),
            isPdf,
            expectsHeadings));
}
