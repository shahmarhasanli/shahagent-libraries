using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace ShahAgent.Documents;

/// <summary>
/// XLSX → blocks. Each worksheet becomes a level-1 heading followed by one table row per non-empty row. The first
/// non-empty row of a sheet is treated as the header and prefixed to every value ("Header: value") so a row stays
/// meaningful once it is chunked away from the header line.
/// </summary>
public sealed class XlsxDocumentBlockExtractor : IDocumentBlockExtractor
{
    public const string XlsxMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>Guards against pathological sheets; rows beyond this are ignored.</summary>
    public const int MaxRowsPerSheet = 20_000;

    public bool CanHandle(string mimeType, string? fileName)
        => string.Equals(mimeType, XlsxMimeType, StringComparison.OrdinalIgnoreCase)
            || (fileName?.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ?? false);

    public Task<IReadOnlyList<DocumentBlock>> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DocumentBlock>>(Extract(content));
    }

    public static List<DocumentBlock> Extract(Stream content)
    {
        var blocks = new List<DocumentBlock>();
        using var document = SpreadsheetDocument.Open(content, isEditable: false);
        var workbookPart = document.WorkbookPart;
        var sheets = workbookPart?.Workbook?.Sheets?.Elements<Sheet>().ToList();
        if (workbookPart is null || sheets is null || sheets.Count == 0)
        {
            return blocks;
        }

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?
            .Elements<SharedStringItem>()
            .Select(item => KnowledgeQueryText.NormalizeWhitespace(item.InnerText))
            .ToList() ?? [];

        foreach (var sheet in sheets)
        {
            var relationshipId = sheet.Id?.Value;
            if (string.IsNullOrEmpty(relationshipId) || workbookPart.GetPartById(relationshipId) is not WorksheetPart worksheetPart)
            {
                continue;
            }

            var sheetData = worksheetPart.Worksheet?.GetFirstChild<SheetData>();
            if (sheetData is null)
            {
                continue;
            }

            var sheetName = KnowledgeQueryText.NormalizeWhitespace(sheet.Name?.Value ?? string.Empty);
            var sheetBlocks = new List<DocumentBlock>();
            string[]? header = null;
            var rowCount = 0;

            foreach (var row in sheetData.Elements<Row>())
            {
                if (++rowCount > MaxRowsPerSheet)
                {
                    break;
                }

                var cells = ReadRow(row, sharedStrings);
                if (cells.All(string.IsNullOrWhiteSpace))
                {
                    continue;
                }

                if (header is null)
                {
                    header = cells;
                    sheetBlocks.Add(DocumentBlock.TableRow(cells));
                    continue;
                }

                var labelled = new List<string>(cells.Length);
                for (var i = 0; i < cells.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(cells[i]))
                    {
                        continue;
                    }

                    var label = i < header.Length ? header[i] : string.Empty;
                    labelled.Add(string.IsNullOrWhiteSpace(label) ? cells[i] : $"{label}: {cells[i]}");
                }

                if (labelled.Count > 0)
                {
                    sheetBlocks.Add(DocumentBlock.TableRow(labelled));
                }
            }

            if (sheetBlocks.Count == 0)
            {
                continue;
            }

            if (sheetName.Length > 0)
            {
                blocks.Add(DocumentBlock.Heading(sheetName, 1));
            }

            blocks.AddRange(sheetBlocks);
        }

        return blocks;
    }

    private static string[] ReadRow(Row row, IReadOnlyList<string> sharedStrings)
    {
        var values = new List<string>();
        foreach (var cell in row.Elements<Cell>())
        {
            var columnIndex = ColumnIndex(cell.CellReference?.Value);
            while (columnIndex >= 0 && values.Count < columnIndex)
            {
                values.Add(string.Empty);
            }

            values.Add(CellText(cell, sharedStrings));
        }

        return values.ToArray();
    }

    private static string CellText(Cell cell, IReadOnlyList<string> sharedStrings)
    {
        if (cell.DataType?.Value == CellValues.SharedString)
        {
            return int.TryParse(cell.CellValue?.Text, out var index) && index >= 0 && index < sharedStrings.Count
                ? sharedStrings[index]
                : string.Empty;
        }

        if (cell.DataType?.Value == CellValues.InlineString)
        {
            return KnowledgeQueryText.NormalizeWhitespace(cell.InlineString?.InnerText ?? string.Empty);
        }

        if (cell.DataType?.Value == CellValues.Boolean)
        {
            return cell.CellValue?.Text == "1" ? "TRUE" : "FALSE";
        }

        return KnowledgeQueryText.NormalizeWhitespace(cell.CellValue?.Text ?? cell.InnerText ?? string.Empty);
    }

    /// <summary>"C7" → 2; null/invalid → -1.</summary>
    private static int ColumnIndex(string? cellReference)
    {
        if (string.IsNullOrEmpty(cellReference))
        {
            return -1;
        }

        var index = 0;
        var sawLetter = false;
        foreach (var character in cellReference)
        {
            if (!char.IsLetter(character))
            {
                break;
            }

            sawLetter = true;
            index = index * 26 + (char.ToUpperInvariant(character) - 'A' + 1);
        }

        return sawLetter ? index - 1 : -1;
    }
}
