using Microsoft.Extensions.DependencyInjection;

namespace ShahAgent.Documents;

public static class DocumentsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the built-in extractors and <see cref="IKnowledgeDocumentBlockReader"/>. The first extractor that can
    /// handle a file wins, so register your own <see cref="IDocumentBlockExtractor"/> before calling this to override one.
    /// </summary>
    public static IServiceCollection AddDocumentParsing(this IServiceCollection services)
    {
        foreach (var extractor in KnowledgeDocumentBlockReader.DefaultExtractors())
        {
            services.AddSingleton(extractor);
        }

        services.AddSingleton<IKnowledgeDocumentBlockReader, KnowledgeDocumentBlockReader>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IKnowledgeScannedPageReader"/> and the Azure Document Intelligence engine. The app must also
    /// register an <see cref="IOcrImagePreparer"/>, bind <see cref="AzureDocumentIntelligenceOcrSettings"/> to use Azure,
    /// and may add its own <see cref="IKnowledgeOcrEngine"/> and <see cref="IOcrTextCache"/>.
    /// </summary>
    public static IServiceCollection AddDocumentOcr(this IServiceCollection services)
    {
        services.AddHttpClient(AzureDocumentIntelligenceOcrEngine.HttpClientName)
            // The engine enforces its own per-page TimeoutSeconds; the 100 s default would cut it short.
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            // The key header is not stripped on redirect, so never follow one off the configured endpoint.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddScoped<IKnowledgeOcrEngine, AzureDocumentIntelligenceOcrEngine>();
        services.AddScoped<IKnowledgeScannedPageReader, KnowledgeScannedPageReader>();
        return services;
    }
}
