using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace ShahAgent.Rag.Tests;

public sealed class LibraryContractTests
{
    private static readonly string[] ForbiddenReferences =
        ["ShahAgent", "Microsoft.EntityFrameworkCore", "Microsoft.SemanticKernel", "Microsoft.AspNetCore", "SixLabors"];

    [Fact]
    public void Library_DoesNotReferenceTheAppOrItsFrameworks()
    {
        var references = typeof(KnowledgeReranker).Assembly.GetReferencedAssemblies()
            .Select(name => name.Name!)
            .Where(name => name != "ShahAgent.Documents")
            .ToList();

        Assert.DoesNotContain(
            references,
            name => ForbiddenReferences.Any(forbidden => name == forbidden || name.StartsWith(forbidden + ".", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AddRagRanking_WorksWithAnyChatClient()
    {
        var chat = new FakeChatClient("{\"scores\":[{\"id\":\"p1\",\"score\":0},{\"id\":\"p2\",\"score\":3}]}");
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddRagRanking()
            .AddSingleton<IChatClient>(chat)
            .AddScoped<IRagModelClient, ChatClientRagModelClient>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IKnowledgeQueryRewriter>());

        var result = await scope.ServiceProvider.GetRequiredService<IKnowledgeReranker>().RerankAsync(
            new KnowledgeRerankRequest("Which?", [Candidate("first"), Candidate("second")], null, 10));

        Assert.Equal(["second"], result!.Ranked.Select(candidate => candidate.Text));
        Assert.Equal([ChatRole.System, ChatRole.User], chat.Messages!.Select(message => message.Role));
        Assert.Equal(KnowledgeReranker.DefaultInstructions, chat.Messages![0].Text);
        Assert.StartsWith("Grade these passages: {\"question\":\"Which?\"", chat.Messages[1].Text);
        Assert.Equal("knowledge_rerank", Assert.IsType<ChatResponseFormatJson>(chat.Options!.ResponseFormat).SchemaName);
        Assert.Equal(KnowledgeReranker.MaxOutputTokens, chat.Options.MaxOutputTokens);
    }

    [Fact]
    public async Task ModelCalls_CarryTheScopeAndMessagesOfTheRequest()
    {
        var scopeId = Guid.NewGuid();
        var chat = new FakeChatClient("{\"standalone\":\"refund window\",\"needsKnowledge\":true}");
        RagModelCall? seen = null;
        var client = new ChatClientRagModelClient(chat, (call, options) =>
        {
            seen = call;
            options.ModelId = "small-model";
        });
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var rewriter = new KnowledgeQueryRewriter(client, cache, Microsoft.Extensions.Logging.Abstractions.NullLogger<KnowledgeQueryRewriter>.Instance);

        var result = await rewriter.RewriteAsync(new KnowledgeQueryRewriteRequest(
            [new RagMessage("assistant", "Hi"), new RagMessage("user", "And refunds?")], scopeId, null, null));

        Assert.Equal("refund window", result!.Standalone);
        Assert.Equal(scopeId, seen!.ScopeId);
        Assert.Equal(RagModelPurposes.QueryRewrite, seen.Purpose);
        Assert.Equal("small-model", chat.Options!.ModelId);
        Assert.Equal(
            [ChatRole.System, ChatRole.Assistant, ChatRole.User, ChatRole.User],
            chat.Messages!.Select(message => message.Role));
    }

    private static KnowledgeChunkCandidate Candidate(string text) => new(Guid.NewGuid(), Guid.NewGuid(), "Doc", 0, text, 0.5f);

    private sealed class FakeChatClient(string reply) : IChatClient
    {
        public List<ChatMessage>? Messages { get; private set; }
        public ChatOptions? Options { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Messages = messages.ToList();
            Options = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
