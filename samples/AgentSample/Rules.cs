using System.Globalization;

using ShahAgent.Agents;

/// <summary>The customer may only see and refund their own orders. An approval does not change that.</summary>
internal sealed class OwnOrdersOnly(Shop shop) : IToolGuard
{
    public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
        => new(!call.TryGetArgument("orderId", out var orderId) || shop.Find(orderId)?.Customer == (string?)call.Context
            ? null
            // The same answer for an unknown order, so nobody can find out which orders exist.
            : AiToolError.Serialize(AiToolErrorCategory.Permission, "This customer has no such order. Do not retry."));
}

internal static class RefundRules
{
    /// <summary>What the agent may refund on its own, for one order in total: otherwise it could split a large refund.</summary>
    public const decimal WithoutApproval = 50;

    public static ToolApprovalRequest? NeedsApproval(ToolCall call, Shop shop)
    {
        if (call.ToolId != SupportTools.RefundId)
        {
            return null;
        }

        return call.TryGetArgument("orderId", out var orderId)
            && call.TryGetArgument("amount", out var text)
            && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            && shop.Refunded(orderId!) + amount <= WithoutApproval
                ? null
                : new ToolApprovalRequest(Scope: "console", RequestedBy: (string?)call.Context, Reason: "refund over the limit");
    }
}
