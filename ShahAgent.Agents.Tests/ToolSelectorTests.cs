using System.ComponentModel;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;

using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class ToolSelectorTests
{
    private static readonly string[] Topics = ["invoice", "shipment", "weather", "calendar", "refund"];
    private readonly WordEmbeddings _embeddings = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    [Fact]
    public async Task OffersTheToolsThatFitTheLatestMessages_BestFirst()
    {
        var selected = await Selector().SelectAsync(Tools(), ["what is the weather", "ok", "refund my order", "yes, the refund and the invoice, refund it"]);

        Assert.Equal(["refund", "invoice"], selected.Select(tool => tool.Name));
    }

    [Fact]
    public async Task EmbedsATool_OnlyOnceUntilItsDescriptionChanges()
    {
        await Selector().SelectAsync(Tools(), ["refund"]);
        Assert.Equal(Topics.Length + 1, _embeddings.Texts.Count);

        await Selector().SelectAsync(Tools(), ["weather"]);
        Assert.Equal(Topics.Length + 2, _embeddings.Texts.Count);

        await Selector().SelectAsync([.. Tools().Skip(1), Tool("invoice", "Another invoice text.")], ["weather"]);
        Assert.Equal(Topics.Length + 4, _embeddings.Texts.Count);
    }

    [Fact]
    public async Task OffersEveryTool_WhenThereIsNothingToSelectOrItFails()
    {
        var tools = Tools();

        Assert.Same(tools, await Selector(minToFilter: 6).SelectAsync(tools, ["refund"]));
        Assert.Same(tools, await Selector().SelectAsync(tools, [" ", ""]));
        _embeddings.Down = true;
        Assert.Same(tools, await Selector().SelectAsync(tools, ["refund"]));
    }

    [Fact]
    public async Task ACancelledRun_IsCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Selector().SelectAsync(Tools(), ["refund"], cancellationToken: cancelled.Token));
    }

    [Fact]
    public void Describe_UsesWhatTheModelReads_AlsoForAGuardedTool()
    {
        var tool = AIFunctionFactory.Create(
            ([Description("The order")] string orderId, int? days) => "ok",
            new AIFunctionFactoryOptions { Name = "track", Description = "Track an order. ", AdditionalProperties = ToolMetadata.Create("shop.track", false, "shop") });

        Assert.Equal("shop.track: Track an order. Parameters: orderId (The order); days", ToolSelector.Describe(tool));
        Assert.Equal(ToolSelector.Describe(tool), ToolSelector.Describe(new[] { tool }.WithGuards(new ToolGuardPipeline()).Single()));
    }

    private ToolSelector Selector(int minToFilter = 3)
        => new(_embeddings, _cache, new ToolSelectionOptions { MinToolsToFilter = minToFilter, MaxToolsOffered = 2 });

    private static List<AIFunction> Tools() => Topics.Select(topic => Tool(topic, $"Handles the {topic}.")).ToList();

    private static AIFunction Tool(string name, string description) => AIFunctionFactory.Create(() => "ok", name, description);

    /// <summary>One dimension per topic, counting how often it appears.</summary>
    private sealed class WordEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        public bool Down { get; set; }

        public List<string> Texts { get; } = [];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Down)
            {
                throw new HttpRequestException("down");
            }

            var texts = values.ToList();
            Texts.AddRange(texts);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(texts.Select(text
                => new Embedding<float>(Topics.Select(topic => 0.01f + text.ToLowerInvariant().Split(topic).Length - 1).ToArray()))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
