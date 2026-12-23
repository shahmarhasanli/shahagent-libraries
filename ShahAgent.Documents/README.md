# ShahAgent.Documents

Turns files into text that an AI app can search: PDF, Word, Excel, PowerPoint, HTML, CSV and plain text, with optional OCR
for scanned PDF pages.

## Quick start

```csharp
services.AddDocumentParsing();

// reader is IKnowledgeDocumentBlockReader
var blocks = await reader.ReadAsync(bytes, "application/pdf", "handbook.pdf", cancellationToken);
var chunks = new StructuredChunker(maxTokens: 400, overlapTokens: 60).Chunk(blocks);
```

Each block knows its heading level and page. Chunks don't run across sections, stay within the token limit in every
language, and keep their heading path and pages, so an answer can name its source.

`KnowledgeExtractionQualityAnalyzer` warns about text that came out garbled. `KnowledgeChunkHashing` tells you which chunks
changed, so only those need a new embedding.

## Scanned pages

```csharp
services.AddDocumentOcr();
services.Configure<AzureDocumentIntelligenceOcrSettings>(configuration.GetSection("DocumentIntelligence"));
services.AddSingleton<IOcrImagePreparer, YourImagePreparer>();
```

You supply:

- `IOcrImagePreparer`: turns a page picture into one the OCR engine accepts. The library has no image package of its own,
  because their licences differ and that choice belongs to each app.
- `IKnowledgeOcrEngine` (optional): your own engine next to Azure Document Intelligence.
- `IOcrTextCache` (optional): keeps text already read, so the same page isn't paid for twice.
