using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace ShahAgent.Documents.Tests;

public sealed class LibraryContractTests
{
    private static readonly string[] ForbiddenReferences =
        ["ShahAgent", "Microsoft.EntityFrameworkCore", "Microsoft.SemanticKernel", "Microsoft.AspNetCore", "SixLabors"];

    [Fact]
    public void Library_DoesNotReferenceTheAppOrItsFrameworks()
    {
        var references = typeof(DocumentBlock).Assembly.GetReferencedAssemblies().Select(name => name.Name!).ToList();

        Assert.DoesNotContain(
            references,
            name => ForbiddenReferences.Any(forbidden => name == forbidden || name.StartsWith(forbidden + ".", StringComparison.Ordinal)));
    }

    /// <summary>Stored chunk hashes decide which embeddings are reused, so a changed hash means paying to embed again.</summary>
    [Fact]
    public void ChunkHash_IsStable()
        => Assert.Equal(
            "6208ba473602fc94998ea3c8ad7a80a4001d3fb351fde116dc90daf3b0e81b8b",
            KnowledgeChunkHashing.Compute("  Dogs:  40 AZN\n per dose "));

    [Fact]
    public void AddDocumentParsing_RegistersTheDefaultExtractorsInOrder()
    {
        using var provider = new ServiceCollection().AddDocumentParsing().BuildServiceProvider();

        Assert.Equal(
            KnowledgeDocumentBlockReader.DefaultExtractors().Select(extractor => extractor.GetType()),
            provider.GetServices<IDocumentBlockExtractor>().Select(extractor => extractor.GetType()));
        Assert.True(provider.GetRequiredService<IKnowledgeDocumentBlockReader>().Supports("application/pdf", "a.pdf"));
    }

    [Fact]
    public void AddDocumentOcr_ResolvesOnceTheAppSuppliesAnImagePreparer()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddDocumentOcr()
            .AddSingleton<IOcrImagePreparer, NoImages>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();

        Assert.IsType<KnowledgeScannedPageReader>(scope.ServiceProvider.GetRequiredService<IKnowledgeScannedPageReader>());
        Assert.Equal(
            KnowledgeOcrEngines.AzureDocumentIntelligence,
            Assert.Single(scope.ServiceProvider.GetServices<IKnowledgeOcrEngine>()).Name);
    }

    private sealed class NoImages : IOcrImagePreparer
    {
        public OcrPageImage? Prepare(byte[] image, int maxDimension) => null;
    }
}
