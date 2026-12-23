using System.Text.Json;

using Microsoft.Extensions.AI;

using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class ToolGuardTests
{
    private readonly List<string> _ran = [];

    [Fact]
    public async Task Pipeline_RunsRulesInOrder_AndStopsAtTheFirstRefusal()
    {
        var asked = new List<string>();
        var pipeline = new ToolGuardPipeline(
            new Rule(_ => { asked.Add("first"); return null; }),
            new Rule(_ => { asked.Add("second"); return "no"; }),
            new Rule(_ => { asked.Add("third"); return "never"; }));

        Assert.Equal("no", await pipeline.CheckAsync(Call()));
        Assert.Equal(["first", "second"], asked);
    }

    [Fact]
    public async Task Tool_RunsOnlyWhenEveryRuleAllowsIt()
    {
        var limit = new Rule(call => call.TryGetArgument("AMOUNT", out var amount) && decimal.Parse(amount!) > 200 ? "too much" : null);

        Assert.Equal("refunded 100", (await Invoke(Refund().WithGuards(new ToolGuardPipeline(limit)), 100))?.ToString());
        Assert.Equal("too much", await Invoke(Refund().WithGuards(new ToolGuardPipeline(limit)), 900));
        Assert.Equal(["100"], _ran);
    }

    [Fact]
    public async Task RuleThatThrows_KeepsTheToolFromRunning()
    {
        var tools = Refund().WithGuards(new ToolGuardPipeline(new Rule(_ => throw new InvalidOperationException("database down"))));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Invoke(tools, 1));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task ApprovedCall_SkipsOnlyTheRulesAnApprovalAnswers()
    {
        var needsApproval = new Rule(_ => "needs approval", skipWhenApproved: true);
        var ownData = new Rule(call => (string?)call.Context == "owner" ? null : "not yours");
        AiApprovedToolCall Approval() => new(Guid.NewGuid(), "shop.refund", AiToolCallArguments.Hash(new Dictionary<string, object?> { ["amount"] = "900" }));
        var pipeline = new ToolGuardPipeline(needsApproval, ownData);

        var tools = Refund().WithGuards(pipeline, "owner", Approval());
        Assert.Equal("needs approval", await Invoke(tools, 901));
        Assert.Equal("refunded 900", (await Invoke(tools, 900))?.ToString());
        Assert.Equal("needs approval", await Invoke(tools, 900));
        Assert.Equal("not yours", await Invoke(Refund().WithGuards(pipeline, "stranger", Approval()), 900));
        Assert.Equal(["900"], _ran);
    }

    [Fact]
    public async Task SameArgumentInTwoCasings_IsRefused()
    {
        var tool = (AIFunction)Assert.Single(Refund().WithGuards(new ToolGuardPipeline(new Rule(_ => null))));

        var result = (string)(await tool.InvokeAsync(new AIFunctionArguments { ["Amount"] = 1, ["amount"] = 900 }))!;

        Assert.Equal(GuardedAIFunction.ArgumentNameReasonCode, JsonDocument.Parse(result).RootElement.GetProperty("reasonCode").GetString());
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task ApprovedCall_CannotSmuggleOtherArgumentsPastTheHash()
    {
        var hash = AiToolCallArguments.Hash(new Dictionary<string, object?> { ["amount"] = "900" });
        var pipeline = new ToolGuardPipeline(new Rule(_ => "needs approval", skipWhenApproved: true));
        foreach (var arguments in new AIFunctionArguments[] { new() { ["amount"] = 5000, [" amount"] = 900 }, new() { ["Amount"] = "900" } })
        {
            var tool = (AIFunction)Assert.Single(Refund().WithGuards(pipeline, approval: new AiApprovedToolCall(Guid.NewGuid(), "shop.refund", hash)));
            Assert.Contains("tool_guard.", (string)(await tool.InvokeAsync(arguments))!);
        }

        // The pipeline itself refuses the pair too, for apps that don't use GuardedAIFunction.
        var call = Call() with { Arguments = new Dictionary<string, object?> { ["amount"] = 5000, [" amount"] = 900 } };
        Assert.Contains(ToolGuardPipeline.AmbiguousArgumentsReasonCode, await pipeline.CheckAsync(call));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task App_SeesNotesAndRefusals()
    {
        var seen = new List<string>();
        var pipeline = new ToolGuardPipeline(new Rule(call => { call.AddNote("large"); return call.Context as string; }));
        void Log(ToolCall call, string? refused) => seen.Add($"{call.Notes.Single()}:{refused ?? "ran"}");

        await Invoke(Refund().WithGuards(pipeline, onChecked: Log), 1);
        await Invoke(Refund().WithGuards(pipeline, "no", onChecked: Log), 1);

        Assert.Equal(["large:ran", "large:no"], seen);
    }

    [Fact]
    public async Task Rules_SeeWhatTheToolIs()
    {
        var seen = new List<ToolCall>();
        var pipeline = new ToolGuardPipeline(new Rule(call => { seen.Add(call); return "stop"; }));
        AIFunction plain = AIFunctionFactory.Create(() => "x", "plain");
        AIFunction read = AIFunctionFactory.Create(() => "x", new AIFunctionFactoryOptions { Name = "find", AdditionalProperties = ToolMetadata.Create("shop.find", isWrite: false, "shop") });

        foreach (var tool in new[] { plain, read }.WithGuards(pipeline, context: 7).Cast<AIFunction>())
        {
            await tool.InvokeAsync();
        }

        Assert.Equal([("plain", null, true), ("shop.find", "shop", false)], seen.Select(call => (call.ToolId, call.Group, call.IsWrite)));
        Assert.All(seen, call => Assert.Equal(7, call.Context));
    }

    [Fact]
    public async Task CallLimit_HoldsWhenCallsRunTogether()
    {
        var tools = Refund().WithGuards(new ToolGuardPipeline(new ToolCallLimitGuard(3)));

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () => await Invoke(tools, 1))));

        Assert.Equal(17, results.Count(result => result?.ToString()!.Contains(ToolCallLimitGuard.ReasonCode) == true));
    }

    private AIFunction[] Refund() =>
    [
        AIFunctionFactory.Create(
            (decimal amount) =>
            {
                lock (_ran)
                {
                    _ran.Add(amount.ToString());
                }

                return $"refunded {amount}";
            },
            new AIFunctionFactoryOptions { Name = "refund", AdditionalProperties = ToolMetadata.Create("shop.refund", isWrite: true) }),
    ];

    private static async Task<object?> Invoke(List<AITool> tools, decimal amount)
        => await ((AIFunction)Assert.Single(tools)).InvokeAsync(new AIFunctionArguments { ["amount"] = amount });

    private static ToolCall Call() => new("shop.refund", "refund", null, true, new Dictionary<string, object?>());

    private sealed class Rule(Func<ToolCall, string?> check, bool skipWhenApproved = false) : IToolGuard
    {
        public bool SkipWhenApproved => skipWhenApproved;

        public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken) => new(check(call));
    }
}
