using System.Text;

using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace ShahAgent.Documents;

/// <summary>
/// PDF → blocks using PdfPig's layout analysis: nearest-neighbour words, Docstrum block segmentation and the
/// unsupervised reading-order detector (handles multi-column pages). Headings are inferred from font size relative to
/// the document's dominant body size, with bold short lines as a secondary signal. Running headers and footers
/// (lines repeated in the top or bottom margin of most pages, page numbers included) are removed before chunking.
/// </summary>
public sealed class PdfDocumentBlockExtractor : IDocumentBlockExtractor
{
    /// <summary>Share of the page height, from the top and from the bottom, where running headers and footers sit.</summary>
    private const double MarginZoneRatio = 0.15;

    /// <summary>A margin line must appear on at least this share of the pages (and <see cref="MinRepeatedPages"/>) to count as a running header or footer.</summary>
    private const double RepeatedPageShare = 0.5;

    /// <summary>Below this many pages repetition says too little, so nothing is removed.</summary>
    private const int MinRepeatedPages = 3;

    private const double HeadingSizeRatio = 1.15;
    private const int MaxHeadingChars = 160;
    private const int MaxBulletPrefixChars = 3;

    private static readonly string[] BulletMarkers = ["•", "◦", "▪", "‣", "-", "–", "—", "*", "·"];

    public bool CanHandle(string mimeType, string? fileName)
        => string.Equals(mimeType, "application/pdf", StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false);

    public Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DocumentBlock>>(Extract(content, cancellationToken));
    }

    public static List<DocumentBlock> Extract(Stream content, CancellationToken cancellationToken = default)
    {
        var blocks = new List<DocumentBlock>();
        using var document = PdfDocument.Open(content);

        // Pass 1: gather lines per page so the body font size can be estimated over the whole document.
        var pages = new List<(int Number, List<LineInfo> Lines)>();
        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add((page.Number, ReadLines(page)));
        }

        RemoveRunningHeadersAndFooters(pages);

        var bodySize = EstimateBodySize(pages.SelectMany(page => page.Lines));

        foreach (var (pageNumber, lines) in pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EmitBlocks(lines, pageNumber, bodySize, blocks);
        }

        return blocks;
    }

    private static List<LineInfo> ReadLines(Page page)
    {
        var lines = new List<LineInfo>();
        if (page.Letters.Count == 0)
        {
            return lines;
        }

        var words = NearestNeighbourWordExtractor.Instance.GetWords(page.Letters);
        var textBlocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
        IReadOnlyList<TextBlock> ordered;
        try
        {
            ordered = UnsupervisedReadingOrderDetector.Instance.Get(textBlocks).ToList();
        }
        catch
        {
            ordered = textBlocks;
        }

        foreach (var block in ordered)
        {
            var blockIndex = lines.Count == 0 ? 0 : lines[^1].BlockIndex + 1;
            foreach (var line in block.TextLines)
            {
                var text = CleanLine(line.Text);
                if (text.Length == 0)
                {
                    continue;
                }

                var letters = line.Words.SelectMany(word => word.Letters).ToList();
                var size = letters.Count == 0 ? 0 : Median(letters.Select(letter => letter.PointSize));
                var bold = letters.Count > 0 && letters.Count(IsBold) * 2 >= letters.Count;
                lines.Add(new LineInfo(text, size, bold, blockIndex, MarginZoneOf(line.BoundingBox, page.Height)));
            }
        }

        return lines;
    }

    private static void EmitBlocks(List<LineInfo> lines, int pageNumber, double bodySize, List<DocumentBlock> output)
    {
        var paragraph = new StringBuilder();
        var paragraphBlock = -1;

        void FlushParagraph()
        {
            if (paragraph.Length == 0)
            {
                return;
            }

            var text = paragraph.ToString().Trim();
            paragraph.Clear();
            if (text.Length > 0)
            {
                output.Add(DocumentBlock.Paragraph(text, pageNumber));
            }
        }

        foreach (var line in lines)
        {
            if (TryBulletText(line.Text, out var bulletText))
            {
                FlushParagraph();
                output.Add(DocumentBlock.ListItem(bulletText, pageNumber));
                paragraphBlock = line.BlockIndex;
                continue;
            }

            if (IsHeading(line, bodySize))
            {
                FlushParagraph();
                output.Add(DocumentBlock.Heading(line.Text, HeadingLevel(line, bodySize), pageNumber));
                paragraphBlock = line.BlockIndex;
                continue;
            }

            if (line.BlockIndex != paragraphBlock)
            {
                FlushParagraph();
                paragraphBlock = line.BlockIndex;
            }

            if (paragraph.Length > 0)
            {
                // Rejoin hyphenated line breaks; otherwise lines in a block are one flowing paragraph.
                if (paragraph[^1] == '-' && line.Text.Length > 0 && char.IsLower(line.Text[0]))
                {
                    paragraph.Length--;
                }
                else
                {
                    paragraph.Append(' ');
                }
            }

            paragraph.Append(line.Text);
        }

        FlushParagraph();
    }

    private static bool IsHeading(LineInfo line, double bodySize)
    {
        if (line.Text.Length > MaxHeadingChars || bodySize <= 0)
        {
            return false;
        }

        var endsLikeSentence = line.Text.EndsWith('.') || line.Text.EndsWith(',') || line.Text.EndsWith(';');
        if (line.Size >= bodySize * HeadingSizeRatio && !endsLikeSentence)
        {
            return true;
        }

        return line.Bold && line.Text.Length <= 80 && !endsLikeSentence && line.Size >= bodySize * 0.95;
    }

    private static int HeadingLevel(LineInfo line, double bodySize)
    {
        var ratio = bodySize <= 0 ? 1 : line.Size / bodySize;
        return ratio switch
        {
            >= 1.6 => 1,
            >= 1.3 => 2,
            >= 1.15 => 3,
            _ => 4,
        };
    }

    private static bool TryBulletText(string text, out string bulletText)
    {
        foreach (var marker in BulletMarkers)
        {
            if (text.Length > marker.Length + 1
                && text.StartsWith(marker, StringComparison.Ordinal)
                && char.IsWhiteSpace(text[marker.Length]))
            {
                bulletText = text[marker.Length..].Trim();
                return bulletText.Length > 0;
            }
        }

        // "1. ", "a) ", "iv. "
        var dot = text.IndexOfAny(['.', ')']);
        if (dot > 0 && dot <= MaxBulletPrefixChars && dot + 1 < text.Length && char.IsWhiteSpace(text[dot + 1])
            && text[..dot].All(character => char.IsLetterOrDigit(character)))
        {
            bulletText = text[(dot + 1)..].Trim();
            return bulletText.Length > 0;
        }

        bulletText = string.Empty;
        return false;
    }

    private static double EstimateBodySize(IEnumerable<LineInfo> lines)
    {
        // Mode of rounded sizes weighted by characters: the size most text is set in.
        var weights = new Dictionary<double, int>();
        foreach (var line in lines)
        {
            if (line.Size <= 0)
            {
                continue;
            }

            var key = Math.Round(line.Size, 1);
            weights[key] = weights.GetValueOrDefault(key) + line.Text.Length;
        }

        return weights.Count == 0 ? 0 : weights.MaxBy(pair => pair.Value).Key;
    }

    private static bool IsBold(Letter letter)
    {
        try
        {
            if (letter.Font?.IsBold == true)
            {
                return true;
            }
        }
        catch
        {
            // Some fonts expose no descriptor; fall through to the name heuristic.
        }

        return letter.FontName?.Contains("bold", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Where(value => value > 0).OrderBy(value => value).ToList();
        if (sorted.Count == 0)
        {
            return 0;
        }

        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d;
    }

    private static string CleanLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text.Trim())
        {
            if (char.IsWhiteSpace(character) || character == '\uFFFD')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static MarginZone MarginZoneOf(UglyToad.PdfPig.Core.PdfRectangle box, double pageHeight)
    {
        if (pageHeight <= 0)
        {
            return MarginZone.None;
        }

        // PDF coordinates start at the bottom of the page.
        var centre = (box.Top + box.Bottom) / 2 / pageHeight;
        return centre >= 1 - MarginZoneRatio ? MarginZone.Top
            : centre <= MarginZoneRatio ? MarginZone.Bottom
            : MarginZone.None;
    }

    /// <summary>
    /// Drops running headers and footers: margin lines whose text (numbers ignored, so "Page 3 of 10" matches
    /// "Page 4 of 10") repeats in the same margin on most pages. A line identical on every page is kept once (the
    /// first), so a title or a table header repeated on every page is not lost entirely; page counters and lines with
    /// no letters (bare page numbers, "- 3 -") are dropped everywhere.
    /// </summary>
    private static void RemoveRunningHeadersAndFooters(List<(int Number, List<LineInfo> Lines)> pages)
    {
        var pagesWithText = pages.Count(page => page.Lines.Count > 0);
        if (pagesWithText < MinRepeatedPages)
        {
            return;
        }

        var seen = new Dictionary<(MarginZone, string), (HashSet<int> Pages, HashSet<string> Texts)>();
        foreach (var (number, lines) in pages)
        {
            foreach (var line in lines.Where(line => line.Zone != MarginZone.None))
            {
                var key = (line.Zone, RepetitionKey(line.Text));
                if (!seen.TryGetValue(key, out var entry))
                {
                    seen[key] = entry = ([], new HashSet<string>(StringComparer.Ordinal));
                }

                entry.Pages.Add(number);
                entry.Texts.Add(line.Text);
            }
        }

        var threshold = Math.Max(MinRepeatedPages, (int)Math.Ceiling(pagesWithText * RepeatedPageShare));
        var repeated = seen
            .Where(pair => pair.Value.Pages.Count >= threshold)
            .ToDictionary(
                pair => pair.Key,
                // Identical on every page with words in it: a title or table header, so keep one copy.
                // Varying only in its numbers (a page counter) or with no words at all: drop every copy.
                pair => pair.Value.Texts.Count == 1 && pair.Value.Texts.First().Any(char.IsLetter));
        if (repeated.Count == 0)
        {
            return;
        }

        var keptOnce = new HashSet<(MarginZone, string)>();
        foreach (var (_, lines) in pages)
        {
            lines.RemoveAll(line =>
            {
                if (line.Zone == MarginZone.None)
                {
                    return false;
                }

                var key = (line.Zone, RepetitionKey(line.Text));
                if (!repeated.TryGetValue(key, out var keepOneCopy))
                {
                    return false;
                }

                return !keepOneCopy || !keptOnce.Add(key);
            });
        }
    }

    /// <summary>Lower-cased text with every digit run replaced by '#', so page numbers and dates do not break repetition.</summary>
    private static string RepetitionKey(string text)
    {
        var builder = new StringBuilder(text.Length);
        var inDigits = false;
        foreach (var character in text)
        {
            if (char.IsDigit(character))
            {
                if (!inDigits)
                {
                    builder.Append('#');
                    inDigits = true;
                }

                continue;
            }

            inDigits = false;
            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    private enum MarginZone
    {
        None,
        Top,
        Bottom,
    }

    private sealed record LineInfo(string Text, double Size, bool Bold, int BlockIndex, MarginZone Zone);
}
