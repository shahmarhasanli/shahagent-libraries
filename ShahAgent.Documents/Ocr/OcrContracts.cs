namespace ShahAgent.Documents;

/// <summary>A page picture ready to send to an OCR engine.</summary>
public sealed record OcrPageImage(byte[] Bytes, string MimeType, int Width, int Height);

/// <param name="Engine">Name of a registered engine, see <see cref="KnowledgeOcrEngines"/>. Empty or not registered means off.</param>
/// <param name="MaxPages">Most scanned pages read per document; 0 reads none.</param>
public sealed record OcrOptions(string? Engine, int MaxPages = KnowledgeOcrEngines.DefaultMaxPages);

/// <summary>
/// Turns the raw picture found in a PDF into something an OCR engine accepts: decoded, shrunk to fit and re-encoded.
/// The app supplies it, so this library does not choose an image package (and its licence) for you.
/// </summary>
public interface IOcrImagePreparer
{
    /// <summary>Returns null when the picture cannot be decoded; that page is skipped.</summary>
    OcrPageImage? Prepare(byte[] image, int maxDimension);
}

public sealed record OcrTextCacheEntry(int Page, string Text, string? Model);

/// <summary>Optional store of text already read from a file, so processing it again does not pay for OCR twice.</summary>
public interface IOcrTextCache
{
    /// <summary>Entries keyed by 1-based page number.</summary>
    Task<IReadOnlyDictionary<int, OcrTextCacheEntry>> GetAsync(string cacheKey, string contentHash, CancellationToken cancellationToken);

    Task SaveAsync(string cacheKey, string contentHash, IReadOnlyList<OcrTextCacheEntry> entries, CancellationToken cancellationToken);
}
