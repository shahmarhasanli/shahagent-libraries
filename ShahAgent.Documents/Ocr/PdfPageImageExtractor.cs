using UglyToad.PdfPig;

namespace ShahAgent.Documents;

public static class PdfPageImageExtractor
{
    /// <summary>
    /// Returns the largest embedded image on each requested page. Scanned PDFs store each page as one
    /// full-page picture, so this is the page's content. Pages whose image cannot be decoded are skipped.
    /// </summary>
    public static IReadOnlyDictionary<int, byte[]> ExtractLargestImages(byte[] pdfBytes, IReadOnlyCollection<int> pageNumbers)
    {
        var images = new Dictionary<int, byte[]>();
        if (pageNumbers.Count == 0)
        {
            return images;
        }

        try
        {
            using var document = PdfDocument.Open(pdfBytes);
            foreach (var pageNumber in pageNumbers)
            {
                if (pageNumber < 1 || pageNumber > document.NumberOfPages)
                {
                    continue;
                }

                var page = document.GetPage(pageNumber);
                var largest = page.GetImages()
                    .OrderByDescending(image => image.Bounds.Width * image.Bounds.Height)
                    .FirstOrDefault();
                if (largest is null)
                {
                    continue;
                }

                if (largest.TryGetPng(out var png) && png is { Length: > 0 })
                {
                    images[pageNumber] = png;
                }
                else if (!largest.RawMemory.IsEmpty)
                {
                    // JPEG (DCTDecode) streams are complete image files as stored.
                    images[pageNumber] = largest.RawMemory.ToArray();
                }
            }
        }
        catch (Exception)
        {
            // A PDF that cannot be reopened yields no page images; callers report the pages as unread.
        }

        return images;
    }
}
