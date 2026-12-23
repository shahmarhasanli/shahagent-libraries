using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class KnowledgeQueryRewriterTests
{
    [Fact]
    public void Parse_AcceptsFencedJsonAndNormalisesLists()
    {
        const string content = """
            ```json
            {"standalone":"  What is the   return window for SKU-4471? ","variants":["return policy SKU-4471","SKU-4471 refund", "third", "What is the return window for SKU-4471?"],"needsKnowledge":true,"keywords":["SKU-4471","sku-4471","a",""]}
            ```
            """;

        var result = KnowledgeQueryRewriter.Parse(content);

        Assert.NotNull(result);
        Assert.Equal("What is the return window for SKU-4471?", result!.Standalone);
        Assert.Equal(["return policy SKU-4471", "SKU-4471 refund"], result.Variants); // capped at 2, standalone duplicate removed
        Assert.True(result.NeedsKnowledge);
        Assert.Equal(["SKU-4471"], result.Keywords); // case-insensitive dedupe, short/empty dropped
    }

    [Fact]
    public void Parse_NeedsKnowledgeFalse_AllowsEmptyStandalone()
    {
        var result = KnowledgeQueryRewriter.Parse("{\"standalone\":\"\",\"needsKnowledge\":false}");

        Assert.NotNull(result);
        Assert.False(result!.NeedsKnowledge);
        Assert.Equal(string.Empty, result.Standalone);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Sure! Here is nothing useful.")]
    [InlineData("{\"standalone\":\"\"}")]
    [InlineData("{not json")]
    public void Parse_UnusableContent_ReturnsNull(string? content)
    {
        Assert.Null(KnowledgeQueryRewriter.Parse(content));
    }

    [Fact]
    public async Task RewriteAsync_CachesPerConversationAndMessage()
    {
        var ai = new ScriptedModelClient("{\"standalone\":\"refund window\",\"needsKnowledge\":true}");
        var rewriter = new KnowledgeQueryRewriter(ai, new MemoryCache(new MemoryCacheOptions()), NullLogger<KnowledgeQueryRewriter>.Instance);
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var request = new KnowledgeQueryRewriteRequest([new RagMessage("user", "and for that one?")], Guid.NewGuid(), conversationId, messageId);

        var first = await rewriter.RewriteAsync(request);
        var second = await rewriter.RewriteAsync(request);
        var other = await rewriter.RewriteAsync(request with { LastMessageId = Guid.NewGuid() });

        Assert.Equal("refund window", first!.Standalone);
        Assert.Same(first, second);
        Assert.NotNull(other);
        Assert.Equal(2, ai.Calls);
    }

    [Fact]
    public async Task RewriteAsync_ModelFailure_ReturnsNullInsteadOfThrowing()
    {
        var ai = new ScriptedModelClient(null) { Exception = new InvalidOperationException("provider down") };
        var rewriter = new KnowledgeQueryRewriter(ai, new MemoryCache(new MemoryCacheOptions()), NullLogger<KnowledgeQueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync(new KnowledgeQueryRewriteRequest([new RagMessage("user", "hello")], null, null, null));

        Assert.Null(result);
    }

    [Fact]
    public async Task RewriteAsync_Timeout_ReturnsNull()
    {
        var ai = new ScriptedModelClient(null) { Delay = TimeSpan.FromSeconds(30) };
        var rewriter = new KnowledgeQueryRewriter(ai, new MemoryCache(new MemoryCacheOptions()), NullLogger<KnowledgeQueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync(new KnowledgeQueryRewriteRequest([new RagMessage("user", "hello")], null, null, null));

        Assert.Null(result);
    }

    [Fact]
    public async Task RewriteAsync_EmptyMessages_ReturnsNullWithoutCallingModel()
    {
        var ai = new ScriptedModelClient("{}");
        var rewriter = new KnowledgeQueryRewriter(ai, new MemoryCache(new MemoryCacheOptions()), NullLogger<KnowledgeQueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync(new KnowledgeQueryRewriteRequest([new RagMessage("user", "   ")], null, null, null));

        Assert.Null(result);
        Assert.Equal(0, ai.Calls);
    }
}

/// <summary>Returns a fixed reply, optionally after a delay or by throwing.</summary>
internal sealed class ScriptedModelClient(string? content) : IRagModelClient
{
    public int Calls { get; private set; }
    public RagModelCall? LastCall { get; private set; }
    public string? LastInstruction => LastCall?.Input;
    public Exception? Exception { get; init; }
    public TimeSpan Delay { get; init; }

    public async Task<string?> CompleteJsonAsync(RagModelCall call, CancellationToken cancellationToken)
    {
        Calls++;
        LastCall = call;
        if (Exception is not null)
        {
            throw Exception;
        }

        await Task.Delay(Delay, cancellationToken);
        return content;
    }
}
