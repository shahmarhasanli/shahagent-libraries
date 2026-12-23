using System.Text;

namespace ShahAgent.Documents;

/// <summary>
/// CSV → blocks. The first row is the header; every following row becomes a table row with values prefixed by
/// their header ("Header: value") so a row remains self-describing inside any chunk. Handles quoted fields, embedded
/// newlines and auto-detects <c>,</c> / <c>;</c> / tab delimiters from the header line.
/// </summary>
public sealed class CsvDocumentBlockExtractor : IDocumentBlockExtractor
{
    public const int MaxRows = 50_000;

    public bool CanHandle(string mimeType, string? fileName)
        => mimeType.Contains("csv", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mimeType, "text/comma-separated-values", StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ?? false);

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

        var delimiter = DetectDelimiter(text);
        var rows = ParseRows(text, delimiter);
        string[]? header = null;

        foreach (var row in rows)
        {
            if (row.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            if (header is null)
            {
                header = row;
                blocks.Add(DocumentBlock.TableRow(row));
                continue;
            }

            var labelled = new List<string>(row.Length);
            for (var i = 0; i < row.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(row[i]))
                {
                    continue;
                }

                var label = i < header.Length ? header[i] : string.Empty;
                labelled.Add(string.IsNullOrWhiteSpace(label) ? row[i] : $"{label}: {row[i]}");
            }

            if (labelled.Count > 0)
            {
                blocks.Add(DocumentBlock.TableRow(labelled));
            }

            if (blocks.Count > MaxRows)
            {
                break;
            }
        }

        return blocks;
    }

    private static char DetectDelimiter(string text)
    {
        var firstLineEnd = text.IndexOf('\n');
        var firstLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var candidates = new[] { ',', ';', '\t', '|' };
        var best = ',';
        var bestCount = -1;
        foreach (var candidate in candidates)
        {
            var count = firstLine.Count(character => character == candidate);
            if (count > bestCount)
            {
                best = candidate;
                bestCount = count;
            }
        }

        return best;
    }

    private static List<string[]> ParseRows(string text, char delimiter)
    {
        var rows = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (inQuotes)
            {
                if (character == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(character);
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inQuotes = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(Normalize(field));
                    rows.Add(fields.ToArray());
                    fields.Clear();
                    break;
                default:
                    if (character == delimiter)
                    {
                        fields.Add(Normalize(field));
                    }
                    else
                    {
                        field.Append(character);
                    }

                    break;
            }
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(Normalize(field));
            rows.Add(fields.ToArray());
        }

        return rows;
    }

    private static string Normalize(StringBuilder field)
    {
        var value = KnowledgeQueryText.NormalizeWhitespace(field.ToString());
        field.Clear();
        return value;
    }
}
