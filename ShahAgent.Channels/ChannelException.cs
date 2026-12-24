namespace ShahAgent.Channels;

public enum ChannelFailure
{
    /// <summary>The webhook call has no valid proof that the platform sent it. Nothing in it was read.</summary>
    NotFromPlatform,

    /// <summary>The webhook call is not what the platform sends.</summary>
    InvalidPayload,

    /// <summary>What you want to send isn't possible on this platform. Nothing was sent.</summary>
    InvalidMessage,

    /// <summary>The platform doesn't accept the key. Nothing was sent.</summary>
    InvalidCredentials,

    /// <summary>
    /// The person hasn't written for a while (24 hours on WhatsApp), so only an approved template can be sent. See <see cref="ReplyWindow"/>.
    /// </summary>
    ReplyWindowClosed,

    /// <summary>The person can't be written to, for example because they blocked the account. Don't try again.</summary>
    RecipientUnavailable,

    /// <summary>Too many messages. Try again after <see cref="ChannelException.RetryAfter"/>.</summary>
    RateLimited,

    /// <summary>The platform refused for another reason. Nothing was sent.</summary>
    Refused,

    /// <summary>The platform wasn't reached, or says that it can't take messages right now. Nothing was sent, so you can try again.</summary>
    NotReached,

    /// <summary>The connection broke or the platform failed: the message may have arrived. Sending it again can send it twice.</summary>
    OutcomeUnknown,

    /// <summary>The file is gone or larger than allowed.</summary>
    FileUnavailable,
}

/// <summary>Something did not work. The message is for your log, not for customers. It never holds a key, but can quote the platform's
/// answer.</summary>
public sealed class ChannelException(ChannelFailure failure, string message) : Exception(message)
{
    public ChannelFailure Failure { get; } = failure;

    public TimeSpan? RetryAfter { get; init; }

    /// <summary>What was already sent, when a message was sent in parts and a later part failed.</summary>
    public IReadOnlyList<string> SentMessageIds { get; init; } = [];
}
