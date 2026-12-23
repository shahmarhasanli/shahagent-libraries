using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace ShahAgent.Documents;

/// <summary>
/// DOCX → blocks. Heading paragraphs come from the <c>Heading N</c> / <c>Title</c> styles, list paragraphs from
/// numbering properties, and tables are emitted row by row with cells joined by " | " so the row stays one unit.
/// </summary>
public sealed class DocxDocumentBlockExtractor : IDocumentBlockExtractor
{
    private const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public bool CanHandle(string mimeType, string? fileName)
        => string.Equals(mimeType, DocxMimeType, StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ?? false);

    public Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DocumentBlock>>(Extract(content));
    }

    public static List<DocumentBlock> Extract(Stream content)
    {
        var blocks = new List<DocumentBlock>();
        using var document = WordprocessingDocument.Open(content, isEditable: false);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null)
        {
            return blocks;
        }

        var styles = LoadStyleNames(document.MainDocumentPart);

        foreach (var element in body.ChildElements)
        {
            AppendElement(element, styles, blocks);
        }

        return blocks;
    }

    private static void AppendElement(OpenXmlElement element, IReadOnlyDictionary<string, string> styles, List<DocumentBlock> blocks)
    {
        switch (element)
        {
            case Paragraph paragraph:
                AppendParagraph(paragraph, styles, blocks);
                break;
            case Table table:
                foreach (var row in table.Elements<TableRow>())
                {
                    var cells = row.Elements<TableCell>()
                        .Select(cell => string.Join(" ", cell.Descendants<Paragraph>().Select(ParagraphText).Where(text => text.Length > 0)))
                        .ToList();
                    if (cells.Any(cell => cell.Length > 0))
                    {
                        blocks.Add(DocumentBlock.TableRow(cells));
                    }
                }

                break;
            case SdtBlock contentControl:
                foreach (var child in contentControl.SdtContentBlock?.ChildElements ?? Enumerable.Empty<OpenXmlElement>())
                {
                    AppendElement(child, styles, blocks);
                }

                break;
        }
    }

    private static void AppendParagraph(Paragraph paragraph, IReadOnlyDictionary<string, string> styles, List<DocumentBlock> blocks)
    {
        var text = ParagraphText(paragraph);
        if (text.Length == 0)
        {
            return;
        }

        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        var styleName = styleId is not null && styles.TryGetValue(styleId, out var resolved) ? resolved : styleId ?? string.Empty;

        if (TryHeadingLevel(styleName, out var level) || TryHeadingLevel(styleId ?? string.Empty, out level))
        {
            blocks.Add(DocumentBlock.Heading(text, level));
            return;
        }

        var isListItem = paragraph.ParagraphProperties?.NumberingProperties is not null
            || styleName.Contains("List", StringComparison.OrdinalIgnoreCase);
        blocks.Add(isListItem ? DocumentBlock.ListItem(text) : DocumentBlock.Paragraph(text));
    }

    private static bool TryHeadingLevel(string styleName, out int level)
    {
        level = 0;
        if (string.IsNullOrEmpty(styleName))
        {
            return false;
        }

        if (styleName.Equals("Title", StringComparison.OrdinalIgnoreCase))
        {
            level = 1;
            return true;
        }

        if (styleName.Equals("Subtitle", StringComparison.OrdinalIgnoreCase))
        {
            level = 2;
            return true;
        }

        var normalized = styleName.Replace(" ", string.Empty);
        if (normalized.StartsWith("heading", StringComparison.OrdinalIgnoreCase) || normalized.StartsWith("başlık", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(normalized.Where(char.IsDigit).ToArray());
            level = int.TryParse(digits, out var parsed) ? Math.Clamp(parsed, 1, 6) : 1;
            return true;
        }

        return false;
    }

    private static string ParagraphText(Paragraph paragraph)
    {
        // InnerText concatenates runs; tabs and breaks become spaces so words do not fuse.
        var text = string.Concat(paragraph.Descendants().Select(node => node switch
        {
            Text run => run.Text,
            TabChar => " ",
            Break => " ",
            CarriageReturn => " ",
            _ => string.Empty,
        }));

        return KnowledgeQueryText.NormalizeWhitespace(text);
    }

    private static IReadOnlyDictionary<string, string> LoadStyleNames(MainDocumentPart? mainPart)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var styles = mainPart?.StyleDefinitionsPart?.Styles;
        if (styles is null)
        {
            return map;
        }

        foreach (var style in styles.Elements<Style>())
        {
            var id = style.StyleId?.Value;
            var name = style.StyleName?.Val?.Value;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
            {
                map[id] = name;
            }
        }

        return map;
    }
}
