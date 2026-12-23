using System.Text;

namespace ShahAgent.Documents;

/// <summary>
/// Plain text → blocks. Blank lines separate paragraphs; lines that look like bullets become list items; short
/// lines in Title Case or ALL CAPS followed by a paragraph are treated as headings. Also serves Markdown-ish text
/// (<c>#</c> headings, <c>-</c>/<c>*</c> bullets, <c>|</c> table rows).
/// </summary>
public sealed class PlainTextDocumentBlockExtractor : IDocumentBlockExtractor
{
    private const int MaxHeadingChars = 100;

    private static readonly string[] TextExtensions = [".txt", ".md", ".markdown", ".text"];

    public bool CanHandle(string mimeType, string? fileName)
    {
        if (mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !mimeType.Contains("html", StringComparison.OrdinalIgnoreCase)
            && !mimeType.Contains("csv", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Generic upload types (octet-stream) are resolved by extension.
        return fileName is not null
            && !mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && TextExtensions.Any(extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        return Extract(text);
    }

    public static List<DocumentBlock> Extract(string? text)
    {
        var blocks = new List<DocumentBlock>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return blocks;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraph.Length == 0)
            {
                return;
            }

            blocks.Add(DocumentBlock.Paragraph(paragraph.ToString().Trim()));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (TryMarkdownHeading(line, out var headingText, out var level))
            {
                FlushParagraph();
                blocks.Add(DocumentBlock.Heading(headingText, level));
                continue;
            }

            if (TryBullet(line, out var bulletText))
            {
                FlushParagraph();
                blocks.Add(DocumentBlock.ListItem(bulletText));
                continue;
            }

            if (IsTableRow(line))
            {
                FlushParagraph();
                var cells = line.Trim('|').Split('|');
                if (cells.All(cell => cell.Trim().All(character => character is '-' or ':' or ' ')))
                {
                    continue; // markdown header separator
                }

                blocks.Add(DocumentBlock.TableRow(cells));
                continue;
            }

            if (paragraph.Length == 0 && LooksLikePlainHeading(line, i, lines))
            {
                blocks.Add(DocumentBlock.Heading(line.TrimEnd(':'), 2));
                continue;
            }

            if (paragraph.Length > 0)
            {
                paragraph.Append(' ');
            }

            paragraph.Append(line);
        }

        FlushParagraph();
        return blocks;
    }

    private static bool TryMarkdownHeading(string line, out string text, out int level)
    {
        level = 0;
        while (level < line.Length && line[level] == '#' && level < 6)
        {
            level++;
        }

        if (level > 0 && level < line.Length && line[level] == ' ')
        {
            text = line[(level + 1)..].Trim().TrimEnd('#').Trim();
            return text.Length > 0;
        }

        text = string.Empty;
        return false;
    }

    private static bool TryBullet(string line, out string text)
    {
        if (line.Length > 2 && (line[0] is '-' or '*' or '•' or '–') && line[1] == ' ')
        {
            text = line[2..].Trim();
            return text.Length > 0;
        }

        var dot = line.IndexOfAny(['.', ')']);
        if (dot > 0 && dot <= 3 && dot + 1 < line.Length && line[dot + 1] == ' ' && line[..dot].All(char.IsDigit))
        {
            text = line[(dot + 1)..].Trim();
            return text.Length > 0;
        }

        text = string.Empty;
        return false;
    }

    private static bool IsTableRow(string line)
        => line.Length > 2 && line[0] == '|' && line[^1] == '|' && line.Count(character => character == '|') >= 2;

    private static bool LooksLikePlainHeading(string line, int index, string[] lines)
    {
        if (line.Length > MaxHeadingChars || line.EndsWith('.') || line.EndsWith(',') || line.EndsWith(';'))
        {
            return false;
        }

        // Must be followed by content (not another blank/EOF) to count as a section title.
        var hasFollowingContent = false;
        for (var j = index + 1; j < lines.Length && j <= index + 2; j++)
        {
            if (lines[j].Trim().Length > 0)
            {
                hasFollowingContent = true;
                break;
            }
        }

        if (!hasFollowingContent)
        {
            return false;
        }

        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 12)
        {
            return false;
        }

        if (line.EndsWith(':'))
        {
            return true;
        }

        var letters = line.Where(char.IsLetter).ToList();
        if (letters.Count < 3)
        {
            return false;
        }

        var allCaps = letters.All(char.IsUpper);
        var titleCase = words.Count(word => char.IsUpper(word[0])) >= Math.Max(1, (int)Math.Ceiling(words.Length * 0.7));
        return allCaps || (titleCase && words.Length <= 8 && !line.Contains(". ", StringComparison.Ordinal));
    }
}
