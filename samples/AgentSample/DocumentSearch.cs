using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using ShahAgent.Documents;
using ShahAgent.Rag;

/// <summary>Search over the public documents of RagSample, in memory. See that sample for the details.</summary>
internal sealed class DocumentSearch(IServiceProvider services, bool rerank)
{
    private const string Collection = "agent-sample";

    private readonly ChunkStore _store = new();

    public async Task IndexAsync(string folder)
    {
        var indexer = services.GetRequiredService<RagIndexer>();
        // Only this folder, not "staff-only" below it: the agent talks to customers.
        foreach (var path in Directory.EnumerateFiles(folder, "*.pdf").Order())
        {
            var name = Path.GetFileName(path);
            var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));
            _store.Replace(id, name, staffOnly: false, await indexer.IndexAsync(
                Collection, new RagDocument(id, name, await File.ReadAllBytesAsync(path), "application/pdf", name)));
        }
    }

    public async Task<string> SearchAsync(string question, CancellationToken cancellationToken)
    {
        var result = await services.GetRequiredService<RagRetriever>().RetrieveAsync(
            new RagQuestion { Query = question },
            new RagSearchTarget(
                _store.For(isStaff: false),
                new HybridCandidateSearch(
                    services.GetRequiredService<Bm25SparseEncoder>(), services.GetRequiredService<IVectorIndex>(), Collection, filter: null),
                services.GetRequiredService<IRagEmbedder>()),
            new RagRetrievalOptions { MaxChunks = 3, RerankEnabled = rerank },
            cancellationToken);
        return string.Join("\n", result.Passages.Select(passage => $"{KnowledgePassageFormatter.FormatCitation(passage)}: {passage.Text}"));
    }
}
