using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

using ShahAgent.Documents;

using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

using Xunit;

using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace ShahAgent.Documents.Tests;

public sealed class DocumentFormatExtractorTests
{
    [Fact]
    public void Csv_HeaderPrefixesValues_HandlesQuotesAndSemicolons()
    {
        const string csv = "Product;Price;Notes\n\"Widget, large\";9.99;\"Says \"\"hi\"\"\nacross lines\"\nGadget;;Cheap\n\n";

        var blocks = CsvDocumentBlockExtractor.Extract(csv);

        Assert.Equal(3, blocks.Count);
        Assert.All(blocks, block => Assert.Equal(DocumentBlockKind.TableRow, block.Kind));
        Assert.Equal("Product | Price | Notes", blocks[0].Text);
        Assert.Equal("Product: Widget, large | Price: 9.99 | Notes: Says \"hi\" across lines", blocks[1].Text);
        Assert.Equal("Product: Gadget | Notes: Cheap", blocks[2].Text);
    }

    [Fact]
    public void Csv_CanHandle_ByMimeOrExtension()
    {
        var extractor = new CsvDocumentBlockExtractor();

        Assert.True(extractor.CanHandle("text/csv", "data.csv"));
        Assert.True(extractor.CanHandle("application/octet-stream", "data.csv"));
        Assert.False(extractor.CanHandle("text/plain", "notes.txt"));
    }

    [Fact]
    public void Html_MapsHeadingsListsTablesAndSkipsScripts()
    {
        const string html = """
            <!DOCTYPE html>
            <html><head><title>Ignored</title><style>p { color: red; }</style></head>
            <body>
              <script>var x = "<p>not text</p>";</script>
              <h1>Return &amp; Refund Policy</h1>
              <p>Items can be <strong>returned</strong> within 14&nbsp;days.<br/>No questions asked.</p>
              <h2>Steps</h2>
              <ul><li>Pack the item</li><li>Print the <a href="/l">label</a></li></ul>
              <table>
                <tr><th>Region</th><th>Days</th></tr>
                <tr><td>EU</td><td>3</td></tr>
              </table>
              <!-- <p>commented out</p> -->
              <div>Footer-ish text</div>
            </body></html>
            """;

        var blocks = HtmlDocumentBlockExtractor.Extract(html);

        Assert.Equal(
            [
                (DocumentBlockKind.Heading, "Return & Refund Policy"),
                (DocumentBlockKind.Paragraph, "Items can be returned within 14 days. No questions asked."),
                (DocumentBlockKind.Heading, "Steps"),
                (DocumentBlockKind.ListItem, "Pack the item"),
                (DocumentBlockKind.ListItem, "Print the label"),
                (DocumentBlockKind.TableRow, "Region | Days"),
                (DocumentBlockKind.TableRow, "EU | 3"),
                (DocumentBlockKind.Paragraph, "Footer-ish text"),
            ],
            blocks.Select(block => (block.Kind, block.Text)).ToArray());
        Assert.Equal(1, blocks[0].HeadingLevel);
        Assert.Equal(2, blocks[2].HeadingLevel);
    }

    [Fact]
    public void Xlsx_EachSheetBecomesHeadingPlusLabelledRows()
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook, autoSave: true))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var sheets = workbookPart.Workbook.AppendChild(new Sheets());

            var sharedStrings = workbookPart.AddNewPart<SharedStringTablePart>();
            sharedStrings.SharedStringTable = new SharedStringTable(
                new SharedStringItem(new Text("Shared Name")));

            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            worksheetPart.Worksheet = new Worksheet(new SheetData(
                Row(1, Inline("A1", "SKU"), Inline("B1", "Name"), Inline("C1", "Price")),
                Row(2, Inline("A2", "W-1"), Shared("B2", 0), Number("C2", "9.5")),
                Row(3),
                Row(4, Inline("A4", "W-2"), Number("C4", "12"))));
            sheets.Append(new Sheet { Id = workbookPart.GetIdOfPart(worksheetPart), SheetId = 1, Name = "Prices" });

            var emptyPart = workbookPart.AddNewPart<WorksheetPart>();
            emptyPart.Worksheet = new Worksheet(new SheetData());
            sheets.Append(new Sheet { Id = workbookPart.GetIdOfPart(emptyPart), SheetId = 2, Name = "Empty" });
        }

        stream.Position = 0;
        var blocks = XlsxDocumentBlockExtractor.Extract(stream);

        Assert.Equal(
            [
                (DocumentBlockKind.Heading, "Prices"),
                (DocumentBlockKind.TableRow, "SKU | Name | Price"),
                (DocumentBlockKind.TableRow, "SKU: W-1 | Name: Shared Name | Price: 9.5"),
                (DocumentBlockKind.TableRow, "SKU: W-2 | Price: 12"),
            ],
            blocks.Select(block => (block.Kind, block.Text)).ToArray());
    }

    [Fact]
    public void Pptx_SlidesBecomePagesWithTitleHeadingBulletsAndNotes()
    {
        using var stream = new MemoryStream();
        using (var document = PresentationDocument.Create(stream, PresentationDocumentType.Presentation, autoSave: true))
        {
            var presentationPart = document.AddPresentationPart();
            presentationPart.Presentation = new P.Presentation(new P.SlideIdList());

            var slide1 = AddSlide(presentationPart, 256, "Welcome", ["Agenda item one", "Agenda item two"]);
            var notesPart = slide1.AddNewPart<NotesSlidePart>();
            notesPart.NotesSlide = new P.NotesSlide(
                new P.CommonSlideData(new P.ShapeTree(
                    new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "" }, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(),
                    TextShape(2, "Remember to greet everyone", isTitle: false, bullets: false))));

            AddSlide(presentationPart, 257, null, ["Plain body text"]);
        }

        stream.Position = 0;
        var blocks = PptxDocumentBlockExtractor.Extract(stream);

        Assert.Equal(
            [
                (DocumentBlockKind.Heading, "Welcome", 1),
                (DocumentBlockKind.ListItem, "Agenda item one", 1),
                (DocumentBlockKind.ListItem, "Agenda item two", 1),
                (DocumentBlockKind.Paragraph, "Remember to greet everyone", 1),
                (DocumentBlockKind.Heading, "Slide 2", 2),
                (DocumentBlockKind.Paragraph, "Plain body text", 2),
            ],
            blocks.Select(block => (block.Kind, block.Text, block.Page ?? 0)).ToArray());
    }

    [Fact]
    public void Pptx_FooterDateAndSlideNumberPlaceholders_AreSkipped()
    {
        using var stream = new MemoryStream();
        using (var document = PresentationDocument.Create(stream, PresentationDocumentType.Presentation, autoSave: true))
        {
            var presentationPart = document.AddPresentationPart();
            presentationPart.Presentation = new P.Presentation(new P.SlideIdList());
            var slide = AddSlide(presentationPart, 256, "Pricing", ["Enterprise plan includes SSO"]);
            var tree = slide.Slide!.CommonSlideData!.ShapeTree!;
            tree.Append(PlaceholderTextShape(10, "Acme Corp - Confidential", P.PlaceholderValues.Footer));
            tree.Append(PlaceholderTextShape(11, "02.12.2026", P.PlaceholderValues.DateAndTime));
            tree.Append(PlaceholderTextShape(12, "7", P.PlaceholderValues.SlideNumber));
        }

        stream.Position = 0;
        var blocks = PptxDocumentBlockExtractor.Extract(stream);

        Assert.Equal(["Pricing", "Enterprise plan includes SSO"], blocks.Select(block => block.Text));
    }

    [Fact]
    public void Pdf_RunningHeaderAndPageNumbers_AreRemovedAndBodyKept()
    {
        var pdf = BuildPdf(pages: 4, page => [
            ("Acme Handbook - Confidential", 800),
            ($"Body text for page {page} about refunds and delivery", 600),
            ($"Page {page} of 4", 30),
        ]);

        var texts = ExtractPdfTexts(pdf);

        Assert.Equal(4, texts.Count(text => text.Contains("Body text for page", StringComparison.Ordinal)));
        Assert.DoesNotContain(texts, text => text.Contains("of 4", StringComparison.Ordinal));
        // One copy of a repeated line with words is kept, so a title or table header is never lost entirely.
        Assert.Single(texts, text => text.Contains("Acme Handbook", StringComparison.Ordinal));
    }

    [Fact]
    public void Pdf_BarePageNumbers_AreRemovedEverywhere()
    {
        var pdf = BuildPdf(pages: 3, page => [
            ($"Section {page} explains the warranty terms", 600),
            ($"{page}", 25),
        ]);

        var texts = ExtractPdfTexts(pdf);

        Assert.Equal(3, texts.Count);
        Assert.All(texts, text => Assert.Contains("warranty terms", text, StringComparison.Ordinal));
    }

    [Fact]
    public void Pdf_LineRepeatedInTheBodyArea_IsKeptOnEveryPage()
    {
        var pdf = BuildPdf(pages: 4, page => [
            ($"Step {page} of the setup guide", 600),
            ("Contact support if the light stays red", 420),
        ]);

        var texts = ExtractPdfTexts(pdf);

        Assert.Equal(4, texts.Count(text => text.Contains("Contact support", StringComparison.Ordinal)));
    }

    [Fact]
    public void Pdf_ShortDocumentsAndOneOffMarginLines_AreKept()
    {
        var twoPages = BuildPdf(pages: 2, page => [("Acme Handbook - Confidential", 800), ($"Body of page {page} with details", 600)]);
        var oneOffFooter = BuildPdf(pages: 4, page => page == 2
            ? [($"Body of page {page} with details", 600), ("Prices valid until March", 30)]
            : [($"Body of page {page} with details", 600)]);

        Assert.Equal(2, ExtractPdfTexts(twoPages).Count(text => text.Contains("Acme Handbook", StringComparison.Ordinal)));
        Assert.Contains(ExtractPdfTexts(oneOffFooter), text => text.Contains("Prices valid until March", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultReader_SupportsAllNewFormats()
    {
        var reader = KnowledgeDocumentBlockReader.CreateDefault();

        Assert.True(reader.Supports(XlsxDocumentBlockExtractor.XlsxMimeType, "a.xlsx"));
        Assert.True(reader.Supports(PptxDocumentBlockExtractor.PptxMimeType, "a.pptx"));
        Assert.True(reader.Supports("text/csv", "a.csv"));
        Assert.True(reader.Supports("text/html", "a.html"));
        Assert.True(reader.Supports("text/markdown", "a.md"));
        Assert.True(reader.Supports("application/octet-stream", "notes.md"));
        Assert.False(reader.Supports("application/octet-stream", "archive.zip"));
        Assert.False(reader.Supports("image/png", "a.png"));
    }

    /// <summary>A4 PDF where each page has the given lines at the given heights (points from the bottom, page is 842 high).</summary>
    private static byte[] BuildPdf(int pages, Func<int, (string Text, double Y)[]> linesForPage)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var page = 1; page <= pages; page++)
        {
            var pageBuilder = builder.AddPage(PageSize.A4);
            foreach (var (text, y) in linesForPage(page))
            {
                pageBuilder.AddText(text, 11, new PdfPoint(60, y), font);
            }
        }

        return builder.Build();
    }

    private static List<string> ExtractPdfTexts(byte[] pdf)
    {
        using var stream = new MemoryStream(pdf);
        return PdfDocumentBlockExtractor.Extract(stream).Select(block => block.Text).ToList();
    }

    private static P.Shape PlaceholderTextShape(uint id, string text, P.PlaceholderValues type)
        => new(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = id, Name = $"Placeholder {id}" },
                new P.NonVisualShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties(new P.PlaceholderShape { Type = type })),
            new P.ShapeProperties(),
            new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(text)))));

    private static Row Row(uint index, params Cell[] cells) => new(cells) { RowIndex = index };

    private static Cell Inline(string reference, string text)
        => new() { CellReference = reference, DataType = CellValues.InlineString, InlineString = new InlineString(new Text(text)) };

    private static Cell Shared(string reference, int index)
        => new() { CellReference = reference, DataType = CellValues.SharedString, CellValue = new CellValue(index.ToString()) };

    private static Cell Number(string reference, string value)
        => new() { CellReference = reference, CellValue = new CellValue(value) };

    private static SlidePart AddSlide(PresentationPart presentationPart, uint id, string? title, IReadOnlyList<string> bullets)
    {
        var slidePart = presentationPart.AddNewPart<SlidePart>();
        var shapes = new List<OpenXmlElement>
        {
            new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "" }, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(),
        };

        uint shapeId = 2;
        if (title is not null)
        {
            shapes.Add(TextShape(shapeId++, title, isTitle: true, bullets: false));
        }

        foreach (var bullet in bullets)
        {
            shapes.Add(TextShape(shapeId++, bullet, isTitle: false, bullets: title is not null));
        }

        slidePart.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(shapes)));

        var relationshipId = presentationPart.GetIdOfPart(slidePart);
        presentationPart.Presentation.SlideIdList!.Append(new P.SlideId { Id = id, RelationshipId = relationshipId });
        return slidePart;
    }

    private static P.Shape TextShape(uint id, string text, bool isTitle, bool bullets)
    {
        var nonVisual = new P.NonVisualShapeProperties(
            new P.NonVisualDrawingProperties { Id = id, Name = $"Shape {id}" },
            new P.NonVisualShapeDrawingProperties(),
            isTitle
                ? new P.ApplicationNonVisualDrawingProperties(new P.PlaceholderShape { Type = P.PlaceholderValues.Title })
                : new P.ApplicationNonVisualDrawingProperties());

        var paragraph = new A.Paragraph();
        if (bullets)
        {
            paragraph.Append(new A.ParagraphProperties(new A.CharacterBullet { Char = "•" }));
        }

        paragraph.Append(new A.Run(new A.Text(text)));

        return new P.Shape(
            nonVisual,
            new P.ShapeProperties(),
            new P.TextBody(new A.BodyProperties(), new A.ListStyle(), paragraph));
    }
}
