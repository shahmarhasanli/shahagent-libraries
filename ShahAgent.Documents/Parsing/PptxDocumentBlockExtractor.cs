using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;

using A = DocumentFormat.OpenXml.Drawing;

namespace ShahAgent.Documents;

/// <summary>
/// PPTX → blocks. Each slide is a page; the title placeholder becomes a level-1 heading (falling back to
/// "Slide N"), body paragraphs become paragraphs or list items (bulleted/indented), tables are emitted row by row
/// and speaker notes are appended as paragraphs.
/// </summary>
public sealed class PptxDocumentBlockExtractor : IDocumentBlockExtractor
{
    public const string PptxMimeType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";

    public bool CanHandle(string mimeType, string? fileName)
        => string.Equals(mimeType, PptxMimeType, StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) ?? false);

    public Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DocumentBlock>>(Extract(content));
    }

    public static List<DocumentBlock> Extract(Stream content)
    {
        var blocks = new List<DocumentBlock>();
        using var document = PresentationDocument.Open(content, isEditable: false);
        var presentationPart = document.PresentationPart;
        var slideIds = presentationPart?.Presentation?.SlideIdList?.Elements<SlideId>().ToList();
        if (presentationPart is null || slideIds is null || slideIds.Count == 0)
        {
            return blocks;
        }

        var page = 0;
        foreach (var slideId in slideIds)
        {
            var relationshipId = slideId.RelationshipId?.Value;
            if (string.IsNullOrEmpty(relationshipId) || presentationPart.GetPartById(relationshipId) is not SlidePart slidePart)
            {
                continue;
            }

            page++;
            AppendSlide(slidePart, page, blocks);
        }

        return blocks;
    }

    private static void AppendSlide(SlidePart slidePart, int page, List<DocumentBlock> blocks)
    {
        var shapeTree = slidePart.Slide?.CommonSlideData?.ShapeTree;
        if (shapeTree is null)
        {
            return;
        }

        var slideBlocks = new List<DocumentBlock>();
        string? title = null;

        foreach (var element in shapeTree.ChildElements)
        {
            switch (element)
            {
                case Shape shape when IsFooterPlaceholder(shape):
                    // Footer text, date and slide number repeat on every slide and carry no content.
                    break;

                case Shape shape:
                    var isTitle = IsTitlePlaceholder(shape);
                    foreach (var paragraph in shape.TextBody?.Elements<A.Paragraph>() ?? Enumerable.Empty<A.Paragraph>())
                    {
                        var text = ParagraphText(paragraph);
                        if (text.Length == 0)
                        {
                            continue;
                        }

                        if (isTitle && title is null)
                        {
                            title = text;
                            continue;
                        }

                        slideBlocks.Add(IsBulleted(paragraph) ? DocumentBlock.ListItem(text, page) : DocumentBlock.Paragraph(text, page));
                    }

                    break;
                case GraphicFrame frame:
                    foreach (var row in frame.Descendants<A.TableRow>())
                    {
                        var cells = row.Elements<A.TableCell>()
                            .Select(cell => string.Join(" ", cell.TextBody?.Elements<A.Paragraph>().Select(ParagraphText).Where(text => text.Length > 0) ?? []))
                            .ToList();
                        if (cells.Any(cell => cell.Length > 0))
                        {
                            slideBlocks.Add(DocumentBlock.TableRow(cells, page));
                        }
                    }

                    break;
                case GroupShape group:
                    foreach (var shape in group.Descendants<Shape>())
                    {
                        foreach (var paragraph in shape.TextBody?.Elements<A.Paragraph>() ?? Enumerable.Empty<A.Paragraph>())
                        {
                            var text = ParagraphText(paragraph);
                            if (text.Length > 0)
                            {
                                slideBlocks.Add(IsBulleted(paragraph) ? DocumentBlock.ListItem(text, page) : DocumentBlock.Paragraph(text, page));
                            }
                        }
                    }

                    break;
            }
        }

        var notes = slidePart.NotesSlidePart?.NotesSlide?.Descendants<A.Paragraph>()
            .Select(ParagraphText)
            .Where(text => text.Length > 0 && !IsSlideNumber(text))
            .ToList() ?? [];

        if (title is null && slideBlocks.Count == 0 && notes.Count == 0)
        {
            return;
        }

        blocks.Add(DocumentBlock.Heading(title ?? $"Slide {page}", 1, page));
        blocks.AddRange(slideBlocks);
        foreach (var note in notes)
        {
            blocks.Add(DocumentBlock.Paragraph(note, page));
        }
    }

    private static bool IsTitlePlaceholder(Shape shape)
    {
        var placeholder = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape;
        var type = placeholder?.Type?.Value;
        return type == PlaceholderValues.Title || type == PlaceholderValues.CenteredTitle;
    }

    private static bool IsFooterPlaceholder(Shape shape)
    {
        var type = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
        return type == PlaceholderValues.Footer || type == PlaceholderValues.DateAndTime || type == PlaceholderValues.SlideNumber;
    }

    private static bool IsBulleted(A.Paragraph paragraph)
    {
        var properties = paragraph.ParagraphProperties;
        if (properties is null)
        {
            return false;
        }

        if (properties.GetFirstChild<A.NoBullet>() is not null)
        {
            return false;
        }

        return properties.Level is { Value: > 0 }
            || properties.GetFirstChild<A.CharacterBullet>() is not null
            || properties.GetFirstChild<A.AutoNumberedBullet>() is not null
            || properties.GetFirstChild<A.PictureBullet>() is not null;
    }

    private static bool IsSlideNumber(string text) => text.Length <= 3 && text.All(char.IsDigit);

    private static string ParagraphText(A.Paragraph paragraph)
    {
        var text = string.Concat(paragraph.Descendants().Select(node => node switch
        {
            A.Text run => run.Text,
            A.Break => " ",
            _ => string.Empty,
        }));

        return KnowledgeQueryText.NormalizeWhitespace(text);
    }
}
