using System.Net.Sockets;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace ShahAgent.Rag.Tests;

/// <summary>
/// Runs against a real Qdrant (<c>docker compose up -d qdrant</c>), or the one in <c>QDRANT_TEST_URL</c>, which must be a
/// test server. Each test uses its own collection and drops it afterwards.
/// </summary>
public sealed class QdrantVectorIndexIntegrationTests : IAsyncLifetime
{
    private static readonly QdrantVectorIndexOptions Options = new(
        QdrantFactAttribute.Url,
        FilterFields: [new("team"), new("isPrivate", VectorFieldType.Bool)]);

    private readonly string _collection = $"rag_test_{Guid.NewGuid():N}";
    private readonly ServiceProvider _provider = new ServiceCollection().AddQdrantVectorIndex(Options).BuildServiceProvider();

    private IVectorIndex Index => _provider.GetRequiredService<IVectorIndex>();

    private VectorIndexScenarios Scenarios => new(Index, _collection, () => new QdrantVectorIndex(new QdrantClientPool(), Options));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (QdrantFactAttribute.IsRunning)
        {
            await Index.DeleteCollectionAsync(_collection);
        }

        await _provider.DisposeAsync();
    }

    [QdrantFact]
    public Task Search_FusesBothListsAndReportsRanks() => Scenarios.Search_FusesBothListsAndReportsRanks();

    [QdrantFact]
    public Task Search_WithOneVector_UsesOnlyThatList() => Scenarios.Search_WithOneVector_UsesOnlyThatList();

    [QdrantFact]
    public Task Search_FilterHidesPointsInEveryMode() => Scenarios.Search_FilterHidesPointsInEveryMode();

    [QdrantFact]
    public Task Writes_ChangeWhatSearchFinds() => Scenarios.Writes_ChangeWhatSearchFinds();

    [QdrantFact]
    public Task MissingCollection_CountsAsEmpty_AndAnotherSizeIsRefused() => Scenarios.MissingCollection_CountsAsEmpty_AndAnotherSizeIsRefused();
}

/// <summary>A test that is skipped when no Qdrant server is reachable.</summary>
internal sealed class QdrantFactAttribute : FactAttribute
{
    public static readonly string Url = Environment.GetEnvironmentVariable("QDRANT_TEST_URL") ?? "http://localhost:6334";

    private static readonly Lazy<bool> Running = new(() =>
    {
        try
        {
            var uri = new Uri(Url);
            using var socket = new TcpClient();
            return socket.ConnectAsync(uri.Host, uri.Port).Wait(TimeSpan.FromSeconds(3)) && socket.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
    });

    public static bool IsRunning => Running.Value;

    public QdrantFactAttribute()
    {
        if (!IsRunning)
        {
            Skip = $"No Qdrant server at {Url}. Start one with: docker compose up -d qdrant";
        }
    }
}
