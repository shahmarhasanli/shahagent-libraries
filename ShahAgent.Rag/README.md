# ShahAgent.Rag

Answers questions from your own documents: index files, search them by meaning and by keywords, rerank with any chat model,
and get passages with their sources. It works with any model that has a Microsoft.Extensions.AI client.

A complete app is in [`samples/RagSample`](https://github.com/shahmarhasanli/shahagent-libraries/tree/main/samples/RagSample).

## Set up

```csharp
services.AddLogging();
services.AddDocumentParsing();
services.AddRagPipeline();
services.AddQdrantVectorIndex(new QdrantVectorIndexOptions(
    "http://localhost:6334",                     // the gRPC port, not 6333
    FilterFields: [new VectorField("team")]));   // the fields your filters use
services.AddSingleton<IRagEmbedder>(new EmbeddingGeneratorRagEmbedder(embeddingGenerator));
services.AddSingleton<IRagModelClient>(new ChatClientRagModelClient(chatClient));
```

For tests, or to try it without a server, register `InMemoryVectorIndex` as `IVectorIndex` instead of Qdrant.

## Index a file

```csharp
var chunks = await indexer.IndexAsync("customer-42", new RagDocument(
    documentId, "Handbook", bytes, "application/pdf", "handbook.pdf",
    new Dictionary<string, object?> { ["team"] = "support" }));
// Replace this document's chunks in your database with the returned ones, right away.
```

The library stores vectors, not text. Search finds a document once you have stored its chunks.

## Ask

```csharp
var result = await retriever.RetrieveAsync(
    new RagQuestion { Query = "How long do refunds take?", ScopeId = customerId },
    new RagSearchTarget(
        new YourChunkSource(database, reader),
        new HybridCandidateSearch(encoder, index, "customer-42", filter),
        embedder));

var prompt = KnowledgePassageFormatter.FormatInstruction(result.Passages);
```

Rewriting the question and reranking are quick model calls with a limit of 3 and 4 seconds. When one fails or is too slow,
search goes on without it. Use a fast model with reasoning off.

## Your app is responsible for access

The library doesn't know your users. Two things keep one reader's data from another:

1. **`IRagChunkSource` is the access check.** It must return only chunks this reader may see, checked against your own data.
   Nothing reaches a model or the result without passing it.
2. **Collections separate customers.** Give each customer its own, and choose the name on the server, never from user input.

The `VectorFilter` is not the access check. It keeps hidden chunks from using up the candidates, but the fields stored with
the vectors can be out of date.
