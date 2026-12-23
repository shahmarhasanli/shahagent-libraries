using System.Diagnostics;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

using OpenTelemetry;
using OpenTelemetry.Trace;

using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class AgentTracingTests : IDisposable
{
    private const string Secret = "4111-secret";
    private readonly AgentTracing _tracing = new($"Test.Agents.{Guid.NewGuid():N}", "customer.id");
    private readonly Collector _exported = new();
    private readonly TracerProvider _provider;

    public AgentTracingTests()
        => _provider = Sdk.CreateTracerProviderBuilder()
            .SetSampler(new AgentRunSampler(_tracing.RunTag))
            .AddSource(_tracing.Source.Name, _tracing.ChatClientSourceName)
            .AddProcessor(new ErrorTextRemover())
            .AddProcessor(_exported)
            .Build()!;

    public void Dispose() => _provider.Dispose();

    [Fact]
    public async Task ARunShowsWhatHappenedToEachToolCall_ButNoTextFromAnyone()
    {
        using (_tracing.StartRun("support.run", "customer-1"))
        {
            await AskAsync("find", "refund", "delete", "crash");
        }

        var run = Assert.Single(_exported.Spans, span => span.DisplayName == "support.run");
        Assert.Equal("customer-1", run.GetTagItem("customer.id"));
        Assert.All(_exported.Spans, span => Assert.Equal(run.TraceId, span.TraceId));
        Assert.Equal(
            ["shop.find ran ", "shop.refund waiting tool_guard.approval_requested", "shop.delete refused not_allowed", "shop.crash failed "],
            _exported.Spans.Where(span => span.DisplayName.StartsWith("tool ", StringComparison.Ordinal))
                .Select(span => $"{span.GetTagItem("tool.id")} {span.GetTagItem("tool.outcome")} {span.GetTagItem("tool.reason_code")}"));
        Assert.Contains(_exported.Spans, span => span.Source.Name == _tracing.ChatClientSourceName);
        foreach (var span in _exported.Spans)
        {
            Assert.DoesNotContain(Secret, Everything(span));
        }
    }

    [Fact]
    public async Task AModelCallThatFails_ShowsTheErrorType_NotItsText()
    {
        using (_tracing.StartRun("support.run", "customer-1"))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => Client(new BrokenModel()).GetResponseAsync(Secret));
        }

        var call = Assert.Single(_exported.Spans, span => span.DisplayName == "chat");
        Assert.Equal((ActivityStatusCode.Error, nameof(HttpRequestException)), (call.Status, call.StatusDescription));
        Assert.All(_exported.Spans, span => Assert.DoesNotContain(Secret, Everything(span)));
    }

    [Fact]
    public async Task WithoutARun_NothingIsExported()
    {
        await AskAsync("find");

        Assert.Empty(_exported.Spans);
    }

    [Fact]
    public void ARunInsideAnUntracedRequest_IsItsOwnTrace_AndPutsTheRequestBack()
    {
        using var request = new Activity("request").Start();

        using (var run = _tracing.StartRun("support.run", "customer-1"))
        {
            Assert.Equal(default, run!.Activity.ParentSpanId);
            using var step = _tracing.StartStep("step");
            Assert.Equal(run.Activity.SpanId, step!.ParentSpanId);
            Assert.Same(step, _tracing.Current);
        }

        Assert.Same(request, Activity.Current);
        Assert.Null(_tracing.Current);
        Assert.Equal(["step", "support.run"], _exported.Spans.Select(span => span.DisplayName));
    }

    [Fact]
    public void ARunThatBelongsToNobody_IsNotExported()
    {
        _tracing.StartRun("support.run", "")?.Dispose();

        Assert.Empty(_exported.Spans);
    }

    [Fact]
    public void Registration_NeedsAValidEndpoint()
    {
        Assert.Empty(new ServiceCollection().AddAgentTracing(_tracing, new AgentTracingExport("", "shop")));

        using var services = new ServiceCollection()
            .AddAgentTracing(_tracing, new AgentTracingExport("http://localhost:4317", "shop"))
            .BuildServiceProvider();
        Assert.NotNull(services.GetService<TracerProvider>());
    }

    private async Task AskAsync(params string[] toolNames)
    {
        AIFunction Tool(string name) => AIFunctionFactory.Create(
            (string card) => name == "crash" ? throw new InvalidOperationException($"no card {card}") : $"found {card}",
            new AIFunctionFactoryOptions { Name = name, AdditionalProperties = ToolMetadata.Create($"shop.{name}", isWrite: name != "find") });

        var approvals = new ToolApprovals<ToolApproval>(new InMemoryToolApprovalStore(), new NoRunner());
        var pipeline = new ToolGuardPipeline(
            new NoDeletes(),
            new ToolApprovalGuard(approvals, (call, _) => new(call.Name == "refund" ? new ToolApprovalRequest("chat", "customer-1") : null)));
        await Client(new OneCallPerTool(toolNames)).GetResponseAsync(
            $"My card is {Secret}",
            new ChatOptions { Tools = [.. toolNames.Select(Tool).WithGuards(pipeline, tracing: _tracing)] });
    }

    private IChatClient Client(IChatClient model)
        => model.AsBuilder().UseFunctionInvocation().UseOpenTelemetry(sourceName: _tracing.ChatClientSourceName).Build();

    private static string Everything(Activity span)
        => string.Join(
            "\n",
            [
                span.DisplayName,
                span.StatusDescription,
                .. span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"),
                .. span.Baggage.Select(item => $"{item.Key}={item.Value}"),
                .. span.Events.SelectMany(item => item.Tags.Select(tag => $"{item.Name} {tag.Key}={tag.Value}")),
            ]);

    private sealed class NoDeletes : IToolGuard
    {
        public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
            => new(call.Name == "delete"
                ? AiToolError.Serialize(AiToolErrorCategory.Permission, $"Not for {Secret}.", reasonCode: "not_allowed")
                : null);
    }

    private sealed class NoRunner : IToolApprovalRunner<ToolApproval>
    {
        public Task<ToolApprovalOutcome> RunAsync(ToolApproval approval, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>A model that calls each tool once and then answers.</summary>
    private sealed class OneCallPerTool(string[] toolNames) : IChatClient
    {
        private int _next;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(_next < toolNames.Length
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{_next}", toolNames[_next++], new Dictionary<string, object?> { ["card"] = Secret })])
                : new ChatMessage(ChatRole.Assistant, $"Done with {Secret}")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class BrokenModel : DelegatingChatClient
    {
        public BrokenModel()
            : base(new OneCallPerTool([]))
        {
        }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new HttpRequestException($"rejected: {messages.Last().Text}");
    }

    private sealed class Collector : BaseProcessor<Activity>
    {
        public List<Activity> Spans { get; } = [];

        public override void OnEnd(Activity data) => Spans.Add(data);
    }
}
