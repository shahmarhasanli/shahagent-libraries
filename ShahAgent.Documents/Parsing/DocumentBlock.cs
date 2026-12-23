namespace ShahAgent.Documents;

public enum DocumentBlockKind
{
    Heading,
    Paragraph,
    ListItem,
    TableRow,
}

/// <summary>
/// One structural unit produced by an extractor: a heading (with level), a paragraph, a list item or a table row
/// (cells already joined with " | "). <see cref="Page"/> is 1-based where the source has pages, otherwise null.
/// </summary>
public sealed record DocumentBlock(DocumentBlockKind Kind, string Text, int? Page = null, int HeadingLevel = 0)
{
    public static DocumentBlock Heading(string text, int level, int? page = null) => new(DocumentBlockKind.Heading, text, page, Math.Clamp(level, 1, 6));
    public static DocumentBlock Paragraph(string text, int? page = null) => new(DocumentBlockKind.Paragraph, text, page);
    public static DocumentBlock ListItem(string text, int? page = null) => new(DocumentBlockKind.ListItem, text, page);
    public static DocumentBlock TableRow(IEnumerable<string> cells, int? page = null)
        => new(DocumentBlockKind.TableRow, string.Join(" | ", cells.Select(cell => cell.Trim()).Where(cell => cell.Length > 0)), page);
}

/// <summary>A chunk ready for storage and embedding, with the structure it came from.</summary>
public sealed record StructuredChunk(
    string Text,
    string? HeadingPath,
    int? PageStart,
    int? PageEnd);

/// <summary>Reads a document into ordered <see cref="DocumentBlock"/>s. Implementations are chosen by MIME type.</summary>
public interface IDocumentBlockExtractor
{
    bool CanHandle(string mimeType, string? fileName);

    Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default);
}
