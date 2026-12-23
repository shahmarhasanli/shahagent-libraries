using System.Text.Json.Nodes;

using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class ToolCallTests
{
    private static readonly Dictionary<string, object?> Refund = new() { ["orderId"] = "42", ["amount"] = 12.5m };

    [Fact]
    public void ApprovedCall_PassesOnceWithTheSameArgumentsOnly()
    {
        var pass = new AiApprovedToolCall(Guid.NewGuid(), "shop.refund", AiToolCallArguments.Hash(Refund));

        Assert.False(pass.TryUse("shop.refund", new Dictionary<string, object?>(Refund) { ["amount"] = 1250m }));
        Assert.False(pass.TryUse("shop.refund", new Dictionary<string, object?>(Refund) { ["note"] = "extra" }));
        Assert.False(pass.TryUse("shop.cancel", Refund));
        Assert.False(pass.TryUse(null, Refund));
        Assert.False(pass.IsUsed);

        Assert.True(pass.TryUse("Shop.Refund", new Dictionary<string, object?> { ["Amount"] = "12.5", ["ORDERID"] = "42" }));
        Assert.False(pass.TryUse("shop.refund", Refund));
    }

    [Fact]
    public async Task ApprovedCall_UsedFromManyThreads_PassesOnce()
    {
        var pass = new AiApprovedToolCall(Guid.NewGuid(), "shop.refund", AiToolCallArguments.Hash(Refund));

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => pass.TryUse("shop.refund", Refund))));

        Assert.Single(results, passed => passed);
    }

    [Theory]
    [InlineData("""{"orderId":"42","count":2,"tags":["a"]}""", null)]
    [InlineData("""{"orderId":"42","note":null}""", null)]
    [InlineData("""{"count":2.5,"other":1}""", "Invalid arguments: other is not an argument of this tool; orderId is required; count must be integer.")]
    [InlineData("""{"orderId":null}""", "Invalid arguments: orderId is required.")]
    [InlineData("""{"orderId":42,"note":true}""", "Invalid arguments: orderId must be string; note must be string or null.")]
    public void ArgumentCheck_NamesEveryProblem(string arguments, string? expected)
    {
        var schema = JsonNode.Parse("""
            {"properties":{"orderId":{"type":"string"},"count":{"type":"integer"},"tags":{"type":"array"},"note":{"type":["string","null"]}},"required":["orderId"]}
            """)!.AsObject();

        Assert.Equal(expected, AiToolArgumentCheck.Check(schema, JsonNode.Parse(arguments)!.AsObject()));
    }

    [Fact]
    public async Task Gate_RunsOneCallAtATime_AndIsFreeAgainAfterAFailure()
    {
        var gate = new AiToolExecutionGate();
        var running = 0;
        var most = 0;

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => gate.RunExclusiveAsync(async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
        })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RunExclusiveAsync(() => throw new InvalidOperationException()));

        Assert.Equal(1, most);
        Assert.Equal(7, await gate.RunExclusiveAsync(() => gate.RunExclusiveAsync(() => Task.FromResult(7))).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(AiToolExecutionGate.IsIsolated(AiToolExecutionGate.IsolatedScopeMetadata));
        Assert.False(AiToolExecutionGate.IsIsolated(new Dictionary<string, object?>()));
    }
}
