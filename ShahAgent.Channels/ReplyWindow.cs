namespace ShahAgent.Channels;

/// <summary>
/// On WhatsApp you can answer freely for 24 hours after the customer's last message. After that only a template that Meta approved can
/// be sent (<see cref="WhatsAppMessage.Template"/>). Telegram has no such limit.
/// </summary>
public static class ReplyWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromHours(24);

    /// <param name="lastCustomerMessage">Null when the customer has never written.</param>
    public static bool IsOpen(DateTimeOffset? lastCustomerMessage, DateTimeOffset now) => lastCustomerMessage + Length > now;
}
