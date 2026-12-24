using System.Collections.Concurrent;
using System.ComponentModel;

using Microsoft.Extensions.AI;

using ShahAgent.Agents;

/// <param name="Phone">The customer's own number, confirmed by the platform. Null when it isn't known.</param>
/// <param name="CanShareContact">Whether the platform lets the customer send their own number.</param>
internal sealed record Customer(string? Phone, bool CanShareContact);

/// <summary>Writes the answers. It doesn't care which platform a message came from.</summary>
internal sealed class Assistant(IChatClient model, Shop shop)
{
    private const string Instructions =
        "You are a shop's assistant in a messenger. Answer briefly, in the customer's language and without formatting. "
        + "Use the tools; don't guess. You can't change or cancel anything: say that the shop's team does that.";

    private const int RememberedMessages = 20;

    private readonly IChatClient _agent = model.AsBuilder().UseFunctionInvocation().Build();
    private readonly ConcurrentDictionary<string, List<ChatMessage>> _conversations = new();

    /// <param name="conversation">Whose conversation it is. Two customers must never share one.</param>
    public async Task<string> AnswerAsync(string conversation, Customer customer, string text, CancellationToken cancellationToken)
    {
        // Only one message at a time is answered, see Inbox. Otherwise this list would need a lock.
        var history = _conversations.GetOrAdd(conversation, _ => []);
        history.Add(new ChatMessage(ChatRole.User, text));

        var pipeline = new ToolGuardPipeline(new ToolCallLimitGuard(5), new OwnOrdersOnly(shop));
        var tools = new[]
        {
            AIFunctionFactory.Create(FindOrder),
            AIFunctionFactory.Create(OpeningHours),
        }.WithGuards(pipeline, customer);
        var reply = await _agent.GetResponseAsync(
            [new ChatMessage(ChatRole.System, Instructions), .. history], new ChatOptions { Tools = [.. tools] }, cancellationToken);

        history.Add(new ChatMessage(ChatRole.Assistant, reply.Text));
        history.RemoveRange(0, Math.Max(0, history.Count - RememberedMessages));
        return reply.Text;
    }

    [Description("Finds one of the customer's orders by its number.")]
    private string FindOrder(string orderId) => $"Order {orderId}: {shop.Find(orderId)!.Status}.";

    [Description("When the shop is open.")]
    private static string OpeningHours() => Shop.OpeningHours;
}

/// <summary>A customer sees only the orders of their own phone number, whatever they or the model say.</summary>
internal sealed class OwnOrdersOnly(Shop shop) : IToolGuard
{
    public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (!call.TryGetArgument("orderId", out var orderId))
        {
            return new((string?)null);
        }

        var customer = (Customer)call.Context!;
        if (customer.Phone is null)
        {
            return new(AiToolError.Serialize(AiToolErrorCategory.Permission, customer.CanShareContact
                ? "I don't know your phone number yet. Please share your own contact here: tap the paper clip, then Contact."
                : "I can't confirm here who you are, so I can't show orders. Please ask us on WhatsApp or Telegram."));
        }

        // The same answer for an unknown order, so nobody can find out which orders exist.
        return new(shop.Find(orderId)?.Phone == customer.Phone
            ? null
            : AiToolError.Serialize(AiToolErrorCategory.Permission, "There is no such order for your phone number."));
    }
}
