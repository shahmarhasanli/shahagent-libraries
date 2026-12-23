using System.Security.Cryptography;
using System.Text;

namespace ShahAgent.Documents;

public interface IKnowledgeDocumentBlockReader
{
    bool Supports(string mimeType, string? fileName);

    /// <summary>Reads blocks from file content already in memory.</summary>
    Task<IReadOnlyList<DocumentBlock>> ReadAsync(
        byte[] content,
        string mimeType,
        string? fileName,
        CancellationToken cancellationToken = default);
}

/// <summary>Picks the extractor for a document's MIME type / extension and reads its blocks.</summary>
public sealed class KnowledgeDocumentBlockReader(IEnumerable<IDocumentBlockExtractor> extractors) : IKnowledgeDocumentBlockReader
{
    private readonly IReadOnlyList<IDocumentBlockExtractor> _extractors = extractors.ToList();

    public static KnowledgeDocumentBlockReader CreateDefault() => new(DefaultExtractors());

    public static IEnumerable<IDocumentBlockExtractor> DefaultExtractors() =>
    [
        new PdfDocumentBlockExtractor(),
        new DocxDocumentBlockExtractor(),
        new XlsxDocumentBlockExtractor(),
        new PptxDocumentBlockExtractor(),
        new CsvDocumentBlockExtractor(),
        new HtmlDocumentBlockExtractor(),
        new PlainTextDocumentBlockExtractor(),
    ];

    public bool Supports(string mimeType, string? fileName) => Resolve(mimeType, fileName) is not null;

    public async Task<IReadOnlyList<DocumentBlock>> ReadAsync(
        byte[] content,
        string mimeType,
        string? fileName,
        CancellationToken cancellationToken = default)
    {
        var extractor = Resolve(mimeType, fileName)
            ?? throw new InvalidOperationException($"Unsupported MIME type for text extraction: {mimeType}");

        using var stream = new MemoryStream(content, writable: false);
        return await extractor.ExtractAsync(stream, cancellationToken);
    }

    private IDocumentBlockExtractor? Resolve(string mimeType, string? fileName)
        => _extractors.FirstOrDefault(extractor => extractor.CanHandle(mimeType ?? string.Empty, fileName));
}

public static class KnowledgeChunkHashing
{
    /// <summary>Lower-case hex SHA-256 of the whitespace-normalised text; stable across platforms.</summary>
    public static string Compute(string text)
    {
        var normalized = KnowledgeQueryText.NormalizeWhitespace(text);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
