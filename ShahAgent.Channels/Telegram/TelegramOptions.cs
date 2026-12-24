namespace ShahAgent.Channels;

public sealed class TelegramOptions
{
    /// <summary>From @BotFather. Whoever has it controls the bot.</summary>
    public required string BotToken { get; init; }

    /// <summary>
    /// A long random text you choose: 1 to 256 letters, digits, <c>_</c> and <c>-</c>. Telegram sends it with every webhook call,
    /// which is the only proof that a call comes from Telegram. <see cref="TelegramChannel.SetWebhookAsync"/> tells Telegram.
    /// </summary>
    public required string WebhookSecret { get; init; }

    /// <summary>Change it only for a Bot API server of your own: it receives the bot token.</summary>
    public Uri ApiBaseUrl { get; init; } = new("https://api.telegram.org");
}

/// <summary>What only Telegram can do.</summary>
public sealed record TelegramMessage : OutgoingMessage
{
    /// <summary>
    /// <c>HTML</c> or <c>MarkdownV2</c>. Escape what customers or the model wrote, or Telegram may refuse the message. A formatted text
    /// is never split, because that could cut a tag in two.
    /// </summary>
    public string? ParseMode { get; init; }

    /// <summary>Buttons next to each other, row by row. Used instead of <see cref="OutgoingMessage.Buttons"/>.</summary>
    public IReadOnlyList<IReadOnlyList<MessageButton>> ButtonRows { get; init; } = [];
}

/// <param name="Url">Null when no webhook is set.</param>
/// <param name="LastError">Why Telegram's last call to your server failed.</param>
public sealed record TelegramWebhookInfo(string? Url, long PendingUpdates, string? LastError, DateTimeOffset? LastErrorAt);
