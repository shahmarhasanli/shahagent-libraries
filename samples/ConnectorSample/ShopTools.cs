using System.Text.Json;

using Microsoft.Extensions.AI;

using ShahAgent.Agents;
using ShahAgent.Connectors;

/// <summary>The tools of both systems, and the rules every call passes first.</summary>
internal sealed class ShopTools(
    OpenApiConnector shop,
    McpConnector delivery,
    IReadOnlyList<McpAcceptedTool> acceptedTools,
    IToolApprovalStore<ToolApproval> store) : IToolApprovalRunner<ToolApproval>
{
    /// <summary>For one run. The customer comes from the sign-in, never from the model.</summary>
    /// <param name="approval">Only when repeating a call that a person approved.</param>
    public List<AITool> For(string customer, AiApprovedToolCall? approval = null)
    {
        // The API can also delete orders. Nobody named that here, so no model can do it.
        var tools = shop.Tools("getOrder", "getProduct", "refundOrder").ToList();

        var offer = delivery.AcceptedTools(acceptedTools);
        tools.AddRange(offer.Tools);
        foreach (var tool in offer.HeldBack)
        {
            Console.WriteLine($"  [{tool.Name}: held back, {(tool.Current is null ? "the server no longer has it" : $"it now says \"{tool.Current.Description}\"")}]");
        }

        // The result of an approved call goes to the team and the approval, not straight to the model.
        var marked = approval is null ? tools.Select(tool => new TextFromOutside(tool)) : tools.AsEnumerable();

        var pipeline = new ToolGuardPipeline(
            new ToolCallLimitGuard(8),
            new OwnOrdersOnly(shop.Tool("getOrder")),
            // Everything that changes something waits for a person.
            new ToolApprovalGuard(new ToolApprovals<ToolApproval>(store), (call, _) => new(call.IsWrite
                ? new ToolApprovalRequest(Scope: "console", RequestedBy: (string?)call.Context)
                : null)));
        return marked.WithGuards(pipeline, customer, approval, onChecked: (call, refused) =>
            Console.WriteLine($"  [{call.Name}: {(refused is null ? "allowed" : refused.Contains(ToolApprovalGuard.ReasonCode) ? "waits for approval" : "refused by a rule")}]"));
    }

    /// <summary>Runs an approved call for the same customer. All rules are checked again, except the need for approval.</summary>
    public Task<ToolApprovalOutcome> RunAsync(ToolApproval approval, CancellationToken cancellationToken)
    {
        var tool = For(approval.RequestedBy!, approval.CreatePass()).Single(tool => ToolMetadata.GetId(tool) == approval.ToolId);
        return ApprovedToolCallRunner.RunAsync((AIFunction)tool, approval, TimeSpan.FromSeconds(30), cancellationToken);
    }
}

/// <summary>
/// The shop's API has one key for all customers and gives out any order, so this app must check whose order it is. It asks the same
/// API, without the model.
/// </summary>
internal sealed class OwnOrdersOnly(AIFunction getOrder) : IToolGuard
{
    public async ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (!call.TryGetArgument("orderId", out var orderId))
        {
            return null;
        }

        var answer = await getOrder.InvokeAsync(new() { ["orderId"] = orderId }, cancellationToken);
        using var json = JsonDocument.Parse(answer!.ToString()!);
        return json.RootElement.TryGetProperty("body", out var order)
            && order.ValueKind == JsonValueKind.Object
            && order.TryGetProperty("customer", out var customer)
            && customer.GetString() == (string?)call.Context
                ? null
                // The same answer for an unknown order, so nobody can find out which orders exist.
                : AiToolError.Serialize(AiToolErrorCategory.Permission, "This customer has no such order. Do not retry.");
    }
}

/// <summary>Anyone who can write into the other system could otherwise give the model orders.</summary>
internal sealed class TextFromOutside(AIFunction tool) : DelegatingAIFunction(tool)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => UntrustedPromptContent.Wrap(Name, (await base.InvokeCoreAsync(arguments, cancellationToken))?.ToString());
}
