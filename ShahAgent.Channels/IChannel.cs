namespace ShahAgent.Channels;

/// <summary>One account on a messaging platform, for example one Telegram bot or one WhatsApp number. Create it once and keep it.</summary>
public interface IChannel
{
    /// <summary><c>telegram</c>, <c>whatsapp</c>, <c>messenger</c> or <c>instagram</c>.</summary>
    string Name { get; }

    /// <summary>The platform's id of this account. Never a secret.</summary>
    string AccountId { get; }

    ChannelLimits Limits { get; }

    /// <summary>
    /// Checks that the platform sent this webhook call, and reads it. Platforms repeat a call that wasn't answered in time, so
    /// skip events whose <see cref="ChannelEvent.Id"/> you have already handled.
    /// </summary>
    /// <param name="body">The body exactly as it arrived.</param>
    /// <param name="proof">The value of the header in which the platform proves who it is.</param>
    /// <exception cref="ChannelException">
    /// <see cref="ChannelFailure.NotFromPlatform"/>: answer 401. <see cref="ChannelFailure.InvalidPayload"/>: answer 400.
    /// </exception>
    IReadOnlyList<ChannelEvent> Receive(ReadOnlyMemory<byte> body, string? proof);

    /// <summary>Sends a message. What doesn't fit into one is sent as several, in order.</summary>
    /// <param name="to">Usually <see cref="IncomingMessage.ReplyTo"/>.</param>
    /// <exception cref="ChannelException">
    /// <see cref="ChannelException.Failure"/> says why, and <see cref="ChannelException.SentMessageIds"/> what was sent before.
    /// </exception>
    Task<SentMessage> SendAsync(string to, OutgoingMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Shows the customer that an answer is coming: about 5 seconds on Telegram, longer on the others. On WhatsApp it also marks the message as
    /// read. Only a nicety, so don't let a failure stop your answer.
    /// </summary>
    /// <exception cref="ChannelException"/>
    Task ShowTypingAsync(IncomingMessage message, CancellationToken cancellationToken = default);

    /// <summary>Downloads a file a customer sent.</summary>
    /// <param name="maxBytes">Not more than <see cref="ChannelLimits.DownloadBytes"/>, which is the default.</param>
    /// <exception cref="ChannelException"/>
    Task<DownloadedFile> DownloadAsync(ChannelFile file, long? maxBytes = null, CancellationToken cancellationToken = default);
}

/// <param name="TextLength">Longer texts are sent as several messages. Instagram counts UTF-8 bytes instead of characters.</param>
/// <param name="ButtonIdBytes">Longer ids are refused before anything is sent.</param>
/// <param name="DownloadBytes">The largest file that can be downloaded.</param>
public sealed record ChannelLimits(int TextLength, int ButtonIdBytes, long DownloadBytes);

/// <param name="MessageIds">One id for each message the platform made out of it.</param>
public sealed record SentMessage(IReadOnlyList<string> MessageIds);

/// <param name="Content">Written by a stranger: check it before you open or pass it on.</param>
/// <param name="MimeType">What the sender claims.</param>
/// <param name="Name">What the sender claims. Never use it as a path.</param>
public sealed record DownloadedFile(byte[] Content, string? MimeType, string? Name);
