using System.Text.Json;

using Microsoft.Extensions.AI;

using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class ToolApprovalTests : IToolApprovalRunner<ToolApproval>, IToolApprovalNotifier<ToolApproval>
{
    private readonly InMemoryToolApprovalStore _store = new();
    private readonly Clock _clock = new();
    private readonly List<string> _ran = [];
    private readonly List<string> _told = [];
    private readonly ToolApprovals<ToolApproval> _approvals;
    private bool _notifierFails;
    private Func<ToolApproval, Task>? _beforeRun;

    public ToolApprovalTests() => _approvals = new(_store, this, this, timeProvider: _clock);

    [Fact]
    public async Task Call_WaitsThenRunsOnceWithExactlyTheApprovedArguments()
    {
        Assert.Contains(ToolApprovalGuard.ReasonCode, await Ask(900));
        Assert.Contains(ToolApprovalGuard.ReasonCode, await Ask(900)); // the model asks again
        Assert.Empty(_ran);
        var waiting = Assert.Single(_store.List());

        var done = await _approvals.ApproveAsync(waiting, "boss");

        Assert.Equal((ToolApprovalStatus.Executed, "boss", "refunded"), (done!.Status, done.DecidedBy, done.ResultJson));
        Assert.Equal(["o-1 900 True 2"], _ran);
        Assert.Equal(["Pending", "Executed"], _told);
        Assert.Null(await _approvals.ApproveAsync(waiting, "boss"));
        Assert.Null(await _approvals.RejectAsync(waiting, "boss"));
        Assert.Single(_ran);
        Assert.Contains(ToolApprovalGuard.ReasonCode, await Ask(900)); // the approval was for one call
    }

    [Fact]
    public async Task ManyPeopleApproveAtOnce_ToolRunsOnce()
    {
        await Ask(900);
        var waiting = Assert.Single(_store.List());

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => _approvals.ApproveAsync(waiting, $"p{i}"))));

        Assert.Single(results, result => result is not null);
        Assert.Single(_ran);
    }

    [Fact]
    public async Task ChangedArguments_AreNotRun()
    {
        await Ask(900);
        var original = Assert.Single(_store.List());
        var store = new InMemoryToolApprovalStore();
        await store.AddOrGetWaitingAsync(original with { ArgumentsJson = original.ArgumentsJson.Replace("900", "9000") }, _clock.Now, default);

        var done = await new ToolApprovals<ToolApproval>(store, this, timeProvider: _clock).ApproveAsync(original, "boss");

        Assert.Equal(ToolApprovalStatus.Failed, done!.Status);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task ExpiredApproval_CantRunEvenBeforeItIsClosed()
    {
        await Ask(900);
        var waiting = Assert.Single(_store.List());
        _clock.Now = _clock.Now.AddHours(24);

        Assert.Null(await _approvals.ApproveAsync(waiting, "boss"));
        Assert.Equal(1, await _approvals.ExpireAsync());
        Assert.Equal(0, await _approvals.ExpireAsync());
        Assert.Null(await _approvals.ApproveAsync(waiting, "boss"));
        Assert.Empty(_ran);
        Assert.Equal(["Pending", "Expired"], _told);
        Assert.Contains(ToolApprovalGuard.ReasonCode, await Ask(900));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public async Task RejectedApproval_NeverRuns()
    {
        await Ask(900);

        var rejected = await _approvals.RejectAsync(Assert.Single(_store.List()), "boss", "wrong order");

        Assert.Equal((ToolApprovalStatus.Rejected, "wrong order"), (rejected!.Status, rejected.Note));
        Assert.Null(await _approvals.ApproveAsync(rejected, "boss"));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task RulesThatApprovalDoesNotAnswer_StillHoldAtApproval()
    {
        await Ask(900);
        _closed = true; // the shop closed while the call waited

        var done = await _approvals.ApproveAsync(Assert.Single(_store.List()), "boss");

        Assert.Equal((ToolApprovalStatus.Failed, "Closed."), (done!.Status, done.Error));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task RunnerFails_IsRecorded_AndIsNotTriedAgain()
    {
        await Ask(900);
        _beforeRun = _ => throw new InvalidOperationException("secret detail");

        var done = await _approvals.ApproveAsync(Assert.Single(_store.List()), "boss");

        Assert.Equal((ToolApprovalStatus.Failed, "The tool call failed."), (done!.Status, done.Error));
        Assert.Null(await _approvals.ApproveAsync(done, "boss"));
    }

    [Fact]
    public async Task CallerLeavesWhileTheToolRuns_OutcomeIsStillSaved()
    {
        await Ask(900);
        using var caller = new CancellationTokenSource();
        _beforeRun = _ => caller.CancelAsync();
        _ignoreCancellation = true;

        await _approvals.ApproveAsync(Assert.Single(_store.List()), "boss", caller.Token);

        Assert.Equal(ToolApprovalStatus.Executed, Assert.Single(_store.List()).Status);
    }

    [Fact]
    public async Task CallerLeavesAndTheRunStops_StaysApprovedAndNeverRunsAgain()
    {
        await Ask(900);
        using var caller = new CancellationTokenSource();
        _beforeRun = async _ =>
        {
            await caller.CancelAsync();
            caller.Token.ThrowIfCancellationRequested();
        };
        var waiting = Assert.Single(_store.List());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _approvals.ApproveAsync(waiting, "boss", caller.Token));

        Assert.Equal(ToolApprovalStatus.Approved, Assert.Single(_store.List()).Status);
        Assert.Null(await _approvals.ApproveAsync(waiting, "boss"));
    }

    [Fact]
    public async Task FailedNotification_ChangesNothing()
    {
        _notifierFails = true;
        Assert.Contains(ToolApprovalGuard.ReasonCode, await Ask(900));

        Assert.Equal(ToolApprovalStatus.Executed, (await _approvals.ApproveAsync(Assert.Single(_store.List()), "boss"))!.Status);
    }

    [Fact]
    public async Task SameCallFromSomeoneElse_IsItsOwnRequest()
    {
        await Ask(900);
        await Ask(900, "other");

        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public async Task SlowTool_IsStopped()
    {
        var approval = new ToolApproval { Id = Guid.NewGuid(), ToolId = "slow", ToolName = "slow", ArgumentsJson = "{}", ArgumentsHash = AiToolCallArguments.Hash(new Dictionary<string, object?>()), CreatedAt = _clock.Now, ExpiresAt = _clock.Now };
        var tool = AIFunctionFactory.Create((CancellationToken token) => Task.Delay(Timeout.Infinite, token), "slow");

        var outcome = await ApprovedToolCallRunner.RunAsync(tool, approval, TimeSpan.FromMilliseconds(20), default);

        Assert.Equal((false, "The tool did not answer in time."), (outcome.Succeeded, outcome.Error));
    }

    [Theory]
    [InlineData("""{"type":"string"}""")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}]}""")]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"string"}]}""")]
    [InlineData("""{"description":"no type"}""")]
    public async Task TextArgument_ReachesTheToolAsText(string schema)
    {
        foreach (var text in new[] { "12345", "true", "null", "\"quoted\"", "{\"a\":1}" })
        {
            var tool = new RawTool(schema);
            var outcome = await ApprovedToolCallRunner.RunAsync(tool, Approved("raw", text), TimeSpan.FromSeconds(30), default);

            Assert.True(outcome.Succeeded);
            Assert.Equal(text, Assert.IsType<string>(tool.Received));
        }
    }

    [Fact]
    public async Task ValueThatWouldChange_AndWrongTool_AreNotRun()
    {
        var number = new RawTool("""{"type":"integer"}""");

        Assert.False((await ApprovedToolCallRunner.RunAsync(number, Approved("raw", "null"), TimeSpan.FromSeconds(30), default)).Succeeded);
        Assert.False((await ApprovedToolCallRunner.RunAsync(number, Approved("other", "5"), TimeSpan.FromSeconds(30), default)).Succeeded);
        Assert.Null(number.Received);
    }

    [Fact]
    public async Task OtherCallInTheApprovedRun_IsRefusedAndNotSentAgain()
    {
        var pass = new AiApprovedToolCall(Guid.NewGuid(), "shop.refund", "another hash");

        var result = await Refund("ann", pass).InvokeAsync(new AIFunctionArguments { ["orderId"] = "o-1", ["amount"] = 900 });

        Assert.Contains(ToolApprovalGuard.MismatchReasonCode, result?.ToString());
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task UnreadableStoredArguments_AreRecordedAsFailed()
    {
        var broken = Approved("shop.refund", "1") with { ArgumentsJson = "{", ExpiresAt = _clock.Now.AddHours(1) };
        await _store.AddOrGetWaitingAsync(broken, _clock.Now, default);

        Assert.Equal(ToolApprovalStatus.Failed, (await _approvals.ApproveAsync(broken, "boss"))!.Status);
    }

    private ToolApproval Approved(string toolId, string value)
    {
        var arguments = AiToolCallArguments.Normalize(new Dictionary<string, object?> { ["value"] = value });
        return new ToolApproval
        {
            Id = Guid.NewGuid(),
            ToolId = toolId,
            ToolName = toolId,
            ArgumentsJson = AiToolCallArguments.ToJson(arguments),
            ArgumentsHash = AiToolCallArguments.Hash(arguments),
            CreatedAt = _clock.Now,
            ExpiresAt = _clock.Now,
        };
    }

    /// <summary>Has the schema it is given, like a tool from an MCP server.</summary>
    private sealed class RawTool(string schema) : AIFunction
    {
        public object? Received { get; private set; }

        public override string Name => "raw";

        public override JsonElement JsonSchema { get; } =
            JsonDocument.Parse($$$"""{"type":"object","properties":{"value":{{{schema}}}}}""").RootElement;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Received = arguments["value"];
            return default;
        }
    }

    private bool _closed;
    private bool _ignoreCancellation;

    private AIFunction Refund(string user, AiApprovedToolCall? pass = null)
    {
        var pipeline = new ToolGuardPipeline(
            new Open(() => _closed),
            new ToolApprovalGuard(_approvals, (call, _) => new(new ToolApprovalRequest("chat-1", (string?)call.Context)), timeProvider: _clock));
        var tool = AIFunctionFactory.Create(
            (string orderId, decimal amount, bool notify, int[] lines) =>
            {
                lock (_ran)
                {
                    _ran.Add($"{orderId} {amount} {notify} {lines.Length}");
                }

                return "refunded";
            },
            new AIFunctionFactoryOptions { Name = "refund", AdditionalProperties = ToolMetadata.Create("shop.refund", isWrite: true) });
        return (AIFunction)Assert.Single(new[] { tool }.WithGuards(pipeline, user, pass));
    }

    private async Task<string?> Ask(decimal amount, string user = "ann")
        => (await Refund(user).InvokeAsync(new AIFunctionArguments { ["orderId"] = "o-1", ["amount"] = amount, ["notify"] = true, ["lines"] = new[] { 1, 2 } }))?.ToString();

    async Task<ToolApprovalOutcome> IToolApprovalRunner<ToolApproval>.RunAsync(ToolApproval approval, CancellationToken cancellationToken)
    {
        await (_beforeRun?.Invoke(approval) ?? Task.CompletedTask);
        return await ApprovedToolCallRunner.RunAsync(
            Refund(approval.RequestedBy!, approval.CreatePass()),
            approval,
            TimeSpan.FromSeconds(30),
            _ignoreCancellation ? CancellationToken.None : cancellationToken);
    }

    Task IToolApprovalNotifier<ToolApproval>.RequestedAsync(ToolApproval approval, CancellationToken cancellationToken) => Tell(approval);

    Task IToolApprovalNotifier<ToolApproval>.DecidedAsync(ToolApproval approval, CancellationToken cancellationToken) => Tell(approval);

    private Task Tell(ToolApproval approval)
    {
        _told.Add(approval.Status.ToString());
        return _notifierFails ? throw new InvalidOperationException("mail server down") : Task.CompletedTask;
    }

    private sealed class Open(Func<bool> closed) : IToolGuard
    {
        public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
            => new(closed() ? AiToolError.Serialize(AiToolErrorCategory.Business, "Closed.") : null);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Now { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
