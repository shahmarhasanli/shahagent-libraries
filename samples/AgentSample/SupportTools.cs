using System.ComponentModel;

using Microsoft.Extensions.AI;

using ShahAgent.Agents;

/// <summary>The agent's three tools, and the rules every call passes first.</summary>
internal sealed class SupportTools(
    Shop shop,
    Func<string, CancellationToken, Task<string>> searchDocuments,
    IToolApprovalStore<ToolApproval> store,
    AgentTracing tracing) : IToolApprovalRunner<ToolApproval>
{
    public const string RefundId = "shop.refund";

    /// <summary>For one run. The customer comes from the sign-in, never from the model.</summary>
    /// <param name="approval">Only when repeating a call that a person approved.</param>
    public List<AITool> For(string customer, AiApprovedToolCall? approval = null)
    {
        var pipeline = new ToolGuardPipeline(
            new ToolCallLimitGuard(8),
            new OwnOrdersOnly(shop),
            new ToolApprovalGuard(new ToolApprovals<ToolApproval>(store), (call, _) => new(RefundRules.NeedsApproval(call, shop))));

        return new[]
        {
            Tool(SearchDocuments, "docs.search", isWrite: false),
            Tool(FindOrder, "shop.find-order", isWrite: false),
            Tool(RefundOrder, RefundId, isWrite: true),
        }.WithGuards(pipeline, customer, approval, onChecked: (call, refused) =>
            Console.WriteLine($"  [{call.Name}: {(refused is null ? "allowed" : refused.Contains(ToolApprovalGuard.ReasonCode) ? "waits for approval" : "refused")}]"),
            tracing);
    }

    /// <summary>Runs an approved call for the same customer. All rules are checked again, except the need for approval.</summary>
    public Task<ToolApprovalOutcome> RunAsync(ToolApproval approval, CancellationToken cancellationToken)
    {
        var tool = For(approval.RequestedBy!, approval.CreatePass()).Single(tool => ToolMetadata.GetId(tool) == approval.ToolId);
        return ApprovedToolCallRunner.RunAsync((AIFunction)tool, approval, TimeSpan.FromSeconds(30), cancellationToken);
    }

    private static AIFunction Tool(Delegate method, string id, bool isWrite)
        => AIFunctionFactory.Create(method, new AIFunctionFactoryOptions { AdditionalProperties = ToolMetadata.Create(id, isWrite) });

    [Description("Searches the company's documents: policies, prices, handbook.")]
    private async Task<string> SearchDocuments(string question, CancellationToken cancellationToken)
        => UntrustedPromptContent.Wrap("documents", await searchDocuments(question, cancellationToken)) ?? "Nothing found.";

    [Description("Finds one of the customer's orders.")]
    private string FindOrder(string orderId)
    {
        var order = shop.Find(orderId)!;
        return FormattableString.Invariant($"Order {order.Id}: {order.Total:0.##} EUR, {shop.Refunded(orderId):0.##} EUR refunded. {order.Status}.");
    }

    [Description("Refunds an order, fully or in part. Large refunds wait for a team member.")]
    private string RefundOrder(string orderId, [Description("Amount in EUR, for example 12.50")] decimal amount)
        => shop.TryRefund(orderId, amount)
            ? FormattableString.Invariant($"Refunded {amount:0.##} EUR for order {orderId}.")
            : AiToolError.Serialize(AiToolErrorCategory.Business, "The amount must be above zero and not more than what is left to refund.");
}
