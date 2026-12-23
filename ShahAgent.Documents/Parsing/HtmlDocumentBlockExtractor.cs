using System.Net;
using System.Text;

namespace ShahAgent.Documents;

/// <summary>
/// HTML → blocks without a DOM dependency: a single pass over the markup that drops <c>script</c>/<c>style</c>/
/// <c>head</c> content, maps <c>h1</c>–<c>h6</c> to headings, <c>li</c> to list items, <c>tr</c> to table rows
/// (cells joined with " | ") and every other block-level boundary to a paragraph break (<c>br</c> is a soft break
/// that keeps the paragraph together). Entities are decoded.
/// </summary>
public sealed class HtmlDocumentBlockExtractor : IDocumentBlockExtractor
{
    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "head", "noscript", "template", "svg", "iframe", "nav", "footer",
    };

    private static readonly HashSet<string> BlockBoundaryElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "aside", "main", "header", "hr", "blockquote", "pre",
        "ul", "ol", "dl", "dt", "dd", "table", "thead", "tbody", "tfoot", "figure", "figcaption", "address", "form", "fieldset",
    };

    public bool CanHandle(string mimeType, string? fileName)
        => mimeType.Contains("html", StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ?? false)
            || (fileName?.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ?? false);

    public async Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var html = await reader.ReadToEndAsync(cancellationToken);
        return Extract(html);
    }

    public static List<DocumentBlock> Extract(string? html)
    {
        var blocks = new List<DocumentBlock>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return blocks;
        }

        var text = new StringBuilder();
        var cells = new List<string>();
        var skipDepth = 0;
        string? skipElement = null;
        var headingLevel = 0;
        var inListItem = false;
        var inTableRow = false;
        var inCell = false;

        void Flush()
        {
            var value = Decode(text);
            if (value.Length == 0)
            {
                return;
            }

            if (headingLevel > 0)
            {
                blocks.Add(DocumentBlock.Heading(value, headingLevel));
            }
            else if (inListItem)
            {
                blocks.Add(DocumentBlock.ListItem(value));
            }
            else
            {
                blocks.Add(DocumentBlock.Paragraph(value));
            }
        }

        void FlushCell()
        {
            var value = Decode(text);
            if (value.Length > 0)
            {
                cells.Add(value);
            }
        }

        void FlushRow()
        {
            if (inCell)
            {
                FlushCell();
                inCell = false;
            }

            if (cells.Count > 0)
            {
                blocks.Add(DocumentBlock.TableRow(cells));
                cells.Clear();
            }
        }

        var position = 0;
        while (position < html.Length)
        {
            var open = html.IndexOf('<', position);
            if (open < 0)
            {
                if (skipDepth == 0)
                {
                    text.Append(html, position, html.Length - position);
                }

                break;
            }

            if (open > position && skipDepth == 0)
            {
                text.Append(html, position, open - position);
            }

            // Comments and doctype/processing instructions.
            if (string.CompareOrdinal(html, open, "<!--", 0, 4) == 0)
            {
                var endComment = html.IndexOf("-->", open + 4, StringComparison.Ordinal);
                position = endComment < 0 ? html.Length : endComment + 3;
                continue;
            }

            var close = html.IndexOf('>', open + 1);
            if (close < 0)
            {
                break;
            }

            var tagBody = html.AsSpan(open + 1, close - open - 1).Trim();
            position = close + 1;
            if (tagBody.Length == 0 || tagBody[0] is '!' or '?')
            {
                continue;
            }

            var isClosing = tagBody[0] == '/';
            if (isClosing)
            {
                tagBody = tagBody[1..].TrimStart();
            }

            var nameEnd = 0;
            while (nameEnd < tagBody.Length && !char.IsWhiteSpace(tagBody[nameEnd]) && tagBody[nameEnd] != '/')
            {
                nameEnd++;
            }

            var name = tagBody[..nameEnd].ToString().ToLowerInvariant();
            var selfClosing = tagBody.Length > 0 && tagBody[^1] == '/';

            if (skipDepth > 0)
            {
                if (string.Equals(name, skipElement, StringComparison.Ordinal))
                {
                    skipDepth += isClosing ? -1 : selfClosing ? 0 : 1;
                    if (skipDepth == 0)
                    {
                        skipElement = null;
                    }
                }

                continue;
            }

            if (SkippedElements.Contains(name))
            {
                if (!isClosing && !selfClosing)
                {
                    Flush();
                    text.Clear();
                    skipDepth = 1;
                    skipElement = name;
                }

                continue;
            }

            if (name.Length == 2 && name[0] == 'h' && char.IsDigit(name[1]) && name[1] is >= '1' and <= '6')
            {
                if (!isClosing)
                {
                    Flush();
                    text.Clear();
                    headingLevel = name[1] - '0';
                }
                else
                {
                    Flush();
                    text.Clear();
                    headingLevel = 0;
                }

                continue;
            }

            switch (name)
            {
                case "li":
                    Flush();
                    text.Clear();
                    inListItem = !isClosing;
                    continue;
                case "tr":
                    if (isClosing)
                    {
                        FlushRow();
                        inTableRow = false;
                    }
                    else
                    {
                        Flush();
                        text.Clear();
                        FlushRow();
                        inTableRow = true;
                    }

                    continue;
                case "td":
                case "th":
                    if (inTableRow)
                    {
                        if (inCell || isClosing)
                        {
                            FlushCell();
                        }

                        text.Clear();
                        inCell = !isClosing;
                        continue;
                    }

                    break;
            }

            if (BlockBoundaryElements.Contains(name))
            {
                if (inTableRow)
                {
                    // Block markup inside a cell: keep the cell text flowing.
                    text.Append(' ');
                    continue;
                }

                Flush();
                text.Clear();
                if (isClosing && name is "ul" or "ol")
                {
                    inListItem = false;
                }

                continue;
            }

            // Inline element: its boundaries become a space so adjacent words do not fuse.
            text.Append(' ');
        }

        if (inTableRow)
        {
            FlushRow();
        }
        else
        {
            Flush();
        }

        return blocks;
    }

    private static string Decode(StringBuilder text)
    {
        var value = WebUtility.HtmlDecode(text.ToString()).Replace('\u00A0', ' ');
        text.Clear();
        return KnowledgeQueryText.NormalizeWhitespace(value);
    }
}
