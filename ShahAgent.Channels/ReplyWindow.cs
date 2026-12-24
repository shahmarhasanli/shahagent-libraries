namespace ShahAgent.Channels;

/// <summary>
/// On WhatsApp, Messenger and Instagram you can answer freely for 24 hours after the customer's last message. After that, WhatsApp only
/// takes a template that Meta approved (<see cref="WhatsAppMessage.Template"/>), and the other two take nothing. Telegram has no such limit.
/// </summary>
public static class ReplyWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromHours(24);

    /// <param name="lastCustomerMessage">Null when the customer has never written.</param>
    public static bool IsOpen(DateTimeOffset? lastCustomerMessage, DateTimeOffset now) => lastCustomerMessage + Length > now;
}
