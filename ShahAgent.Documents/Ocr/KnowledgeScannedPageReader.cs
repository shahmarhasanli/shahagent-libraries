using System.Security.Cryptography;

using Microsoft.Extensions.Logging;

using UglyToad.PdfPig;

namespace ShahAgent.Documents;

/// <summary>Names of the well-known engines for reading scanned PDF pages. An app can register others under its own names.</summary>
public static class KnowledgeOcrEngines
{
    /// <summary>Scanned pages are not read; a fully scanned PDF fails with "Document text content is empty".</summary>
    public const string Off = "off";

    /// <summary>A vision-capable chat model. The app supplies this engine, see <see cref="IKnowledgeOcrEngine"/>.</summary>
    public const string Vision = "vision";

    /// <summary>Azure AI Document Intelligence (<see cref="AzureDocumentIntelligenceOcrEngine"/>), configured server-wide.</summary>
    public const string AzureDocumentIntelligence = "azure-document-intelligence";

    public const int DefaultMaxPages = 50;
    public const int MaxPagesLimit = 500;

    public static readonly IReadOnlyList<string> All = [Off, Vision, AzureDocumentIntelligence];

    /// <summary>The canonical engine name, or null when <paramref name="value"/> is empty or not a known engine.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        return All.Contains(trimmed) ? trimmed : null;
    }
}

public sealed record KnowledgeOcrPageResult(string? Text, string? Model, string? Error);

/// <summary>Reads the text of one scanned page image. Implementations are picked by <see cref="Name"/>.</summary>
public interface IKnowledgeOcrEngine
{
    string Name { get; }

    int MaxImageDimension { get; }

    Task<KnowledgeOcrPageResult> ReadPageAsync(OcrPageImage image, CancellationToken cancellationToken);
}

/// <param name="Blocks">Blocks parsed from the text read off scanned pages, each tagged with its page.</param>
/// <param name="ScannedPageCount">Pages that are images with (almost) no text layer.</param>
/// <param name="PagesRead">Scanned pages whose text is now available (freshly read or from the cache).</param>
/// <param name="Error">Why reading stopped early (provider down, AI budget reached), if it did.</param>
public sealed record KnowledgeScannedPagesResult(
    IReadOnlyList<DocumentBlock> Blocks,
    int ScannedPageCount,
    int PagesRead,
    string? Error)
{
    public static readonly KnowledgeScannedPagesResult None = new([], 0, 0, null);
}

public interface IKnowledgeScannedPageReader
{
    Task<KnowledgeScannedPagesResult> ReadAsync(
        byte[] pdf,
        Guid documentId,
        OcrOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Finds the image-only pages of a PDF and reads them with the chosen OCR engine, up to
/// <see cref="OcrOptions.MaxPages"/> pages. Text already read for the same file
/// content is reused from the text cache, so re-indexing a document does not pay for OCR again.
/// </summary>
public sealed class KnowledgeScannedPageReader(
    IEnumerable<IKnowledgeOcrEngine> engines,
    IOcrImagePreparer imagePreparer,
    ILogger<KnowledgeScannedPageReader> logger,
    IOcrTextCache? textCache = null) : IKnowledgeScannedPageReader
{
    /// <summary>A page with images and fewer visible characters than this is treated as scanned (same rule as chat files).</summary>
    public const int ScannedPageTextThreshold = 40;

    private readonly IReadOnlyList<IKnowledgeOcrEngine> _engines = engines.ToList();

    public async Task<KnowledgeScannedPagesResult> ReadAsync(
        byte[] pdf,
        Guid documentId,
        OcrOptions options,
        CancellationToken cancellationToken = default)
    {
        var scannedPages = FindScannedPages(pdf);
        if (scannedPages.Count == 0)
        {
            return KnowledgeScannedPagesResult.None;
        }

        var engineName = options.Engine?.Trim();
        var engine = _engines.FirstOrDefault(candidate => string.Equals(candidate.Name, engineName, StringComparison.OrdinalIgnoreCase));
        var maxPages = Math.Clamp(options.MaxPages, 0, KnowledgeOcrEngines.MaxPagesLimit);
        if (engine is null || maxPages == 0)
        {
            return new KnowledgeScannedPagesResult([], scannedPages.Count, 0, null);
        }

        var pagesToRead = scannedPages.Take(maxPages).ToList();
        var cacheKey = CacheFileRef(documentId, engine.Name);
        var contentHash = Convert.ToHexString(SHA256.HashData(pdf)).ToLowerInvariant();
        var cached = textCache is null
            ? new Dictionary<int, OcrTextCacheEntry>()
            : await textCache.GetAsync(cacheKey, contentHash, cancellationToken);

        var texts = new SortedDictionary<int, string>();
        foreach (var page in pagesToRead)
        {
            if (cached.TryGetValue(page, out var entry) && !string.IsNullOrWhiteSpace(entry.Text))
            {
                texts[page] = entry.Text;
            }
        }

        string? error = null;
        var newEntries = new List<OcrTextCacheEntry>();
        var uncached = pagesToRead.Where(page => !texts.ContainsKey(page)).ToList();
        var images = PdfPageImageExtractor.ExtractLargestImages(pdf, uncached);
        foreach (var page in uncached)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!images.TryGetValue(page, out var imageBytes)
                || imagePreparer.Prepare(imageBytes, engine.MaxImageDimension) is not { } image)
            {
                continue;
            }

            var result = await engine.ReadPageAsync(image, cancellationToken);
            if (result.Text is null)
            {
                // Provider unavailable or budget reached: later pages would fail the same way.
                error = result.Error ?? "The OCR engine returned no text.";
                break;
            }

            texts[page] = result.Text;
            newEntries.Add(new OcrTextCacheEntry(page, result.Text, result.Model));
        }

        if (textCache is not null && newEntries.Count > 0)
        {
            await textCache.SaveAsync(cacheKey, contentHash, newEntries, cancellationToken);
        }

        if (error is not null)
        {
            logger.LogWarning(
                "OCR of knowledge document {DocumentId} stopped after {Read} of {Total} scanned pages: {Error}",
                documentId,
                texts.Count,
                scannedPages.Count,
                error);
        }

        var blocks = new List<DocumentBlock>();
        foreach (var (page, text) in texts)
        {
            blocks.AddRange(PlainTextDocumentBlockExtractor.Extract(text).Select(block => block with { Page = page }));
        }

        return new KnowledgeScannedPagesResult(blocks, scannedPages.Count, texts.Count, error);
    }

    /// <summary>
    /// Cache key of the text one engine read from a document. Each engine has its own entries, so switching engines
    /// reads the pages again instead of reusing the other engine's text. <c>vision</c> keeps the original key, so pages
    /// it read before engines were keyed separately stay cached.
    /// </summary>
    public static string CacheFileRef(Guid documentId, string engineName) =>
        engineName == KnowledgeOcrEngines.Vision
            ? $"knowledge:{documentId:N}"
            : $"knowledge:{documentId:N}:{engineName}";

    /// <summary>1-based numbers of pages that carry images but (almost) no text layer.</summary>
    public static List<int> FindScannedPages(byte[] pdf)
    {
        var pages = new List<int>();
        try
        {
            using var document = PdfDocument.Open(pdf);
            foreach (var page in document.GetPages())
            {
                if (page.NumberOfImages > 0
                    && page.Letters.Count(letter => !string.IsNullOrWhiteSpace(letter.Value)) < ScannedPageTextThreshold)
                {
                    pages.Add(page.Number);
                }
            }
        }
        catch (Exception)
        {
            // An unreadable PDF has no pages to OCR; the text extractor reports the real problem.
        }

        return pages;
    }
}
