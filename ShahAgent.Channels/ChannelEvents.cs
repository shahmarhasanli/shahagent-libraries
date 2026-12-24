using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Something that arrived in a webhook call.</summary>
public abstract record ChannelEvent
{
    /// <summary>The same when the platform delivers the event again. Unique within one <see cref="AccountId"/>.</summary>
    public required string Id { get; init; }

    public required string Channel { get; init; }

    public required string AccountId { get; init; }

    /// <summary>What the platform sent for this event, for details this library doesn't read.</summary>
    public required JsonElement Raw { get; init; }
}

/// <summary>A customer wrote, sent a file or pressed a button. Everything in it is text from a stranger.</summary>
public sealed record IncomingMessage : ChannelEvent
{
    /// <summary>
    /// The platform's id of the message. A pressed button is often no message of its own: then it is the message with the button.
    /// </summary>
    public required string MessageId { get; init; }

    /// <summary>Where an answer goes: pass it to <see cref="IChannel.SendAsync"/>.</summary>
    public required string ReplyTo { get; init; }

    public required ChannelSender Sender { get; init; }

    public required DateTimeOffset SentAt { get; init; }

    /// <summary>The text, the caption of a file, or the title of the pressed button.</summary>
    public string? Text { get; init; }

    /// <summary>The <see cref="MessageButton.Id"/> of the pressed button.</summary>
    public string? ButtonId { get; init; }

    /// <summary>The message this one answers.</summary>
    public string? ReplyToMessageId { get; init; }

    /// <summary>Several people can read what you send to <see cref="ReplyTo"/>.</summary>
    public bool IsGroup { get; init; }

    public IReadOnlyList<ChannelFile> Files { get; init; } = [];

    public ChannelLocation? Location { get; init; }

    /// <summary>Phone numbers the customer shared. One person with two numbers is there twice.</summary>
    public IReadOnlyList<SharedContact> Contacts { get; init; } = [];

    /// <summary>What the customer put into the cart of a WhatsApp catalog.</summary>
    public ChannelOrder? Order { get; init; }

    /// <summary>What the customer filled in, in a form of WhatsApp (a "Flow").</summary>
    public JsonElement? FormAnswers { get; init; }
}

/// <summary>A customer changed a message. Each change has its own <see cref="ChannelEvent.Id"/>.</summary>
public sealed record EditedMessage : ChannelEvent
{
    /// <summary>The message as it is now, with the <see cref="ChannelEvent.Id"/> it had when it was new.</summary>
    public required IncomingMessage Message { get; init; }
}

/// <summary>A customer deleted a message. Delete your copy too.</summary>
public sealed record DeletedMessage : ChannelEvent
{
    public required string MessageId { get; init; }

    public required ChannelSender Sender { get; init; }
}

/// <summary>A customer reacted to a message with an emoji.</summary>
public sealed record MessageReaction : ChannelEvent
{
    public required string MessageId { get; init; }

    public required ChannelSender Sender { get; init; }

    /// <summary>Null when the customer took the reaction back.</summary>
    public string? Emoji { get; init; }
}

public enum MessageState
{
    Sent,
    Delivered,
    Read,

    /// <summary>A voice message was played.</summary>
    Played,

    /// <summary>It never arrived. <see cref="MessageStatus.Failure"/> says why.</summary>
    Failed,
}

/// <summary>
/// What became of a message you sent. The events can arrive in any order, so never go back from <see cref="MessageState.Read"/> to
/// <see cref="MessageState.Delivered"/>.
/// </summary>
public sealed record MessageStatus : ChannelEvent
{
    /// <summary>One of <see cref="SentMessage.MessageIds"/>.</summary>
    public required string MessageId { get; init; }

    public required MessageState State { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>
    /// Why it failed. WhatsApp often accepts a message first and says only here that the reply window is closed or the person can't
    /// be reached.
    /// </summary>
    public ChannelFailure? Failure { get; init; }

    /// <summary>The platform's words for your log.</summary>
    public string? FailureDetails { get; init; }

    /// <summary>What you sent along with the message, for example <see cref="WhatsAppMessage.CallbackData"/>.</summary>
    public string? CallbackData { get; init; }
}

/// <summary>A customer has read everything you sent up to a time. Messenger doesn't say which messages those are.</summary>
public sealed record ConversationRead : ChannelEvent
{
    public required ChannelSender Reader { get; init; }

    public required DateTimeOffset Until { get; init; }
}

/// <summary>Something this library doesn't read. It is reported, so nothing disappears silently.</summary>
public sealed record UnknownEvent : ChannelEvent
{
    /// <summary>The platform's name for it.</summary>
    public required string Kind { get; init; }
}

/// <param name="Id">
/// Stays the same when the person changes their name. On WhatsApp it is their user id for your business, which changes with their number.
/// </param>
/// <param name="Name">Chosen by the person, so it proves nothing.</param>
/// <param name="IsBot">Answering another bot can go on for ever.</param>
/// <param name="PhoneNumber">Confirmed by the platform. Digits only, with the country code. Null when the platform doesn't show it.</param>
public sealed record ChannelSender(
    string Id, string? Name = null, string? Username = null, bool IsBot = false, string? PhoneNumber = null);

public enum ChannelFileKind
{
    Document,
    Image,
    Audio,
    Voice,
    Video,
    Sticker,
}

/// <summary>A file in a message. Get its content with <see cref="IChannel.DownloadAsync"/>.</summary>
/// <param name="Name">What the sender claims. Never use it as a path.</param>
public sealed record ChannelFile(ChannelFileKind Kind, string Id, string? MimeType = null, string? Name = null, long? Size = null);

public sealed record ChannelLocation(double Latitude, double Longitude, string? Name = null, string? Address = null);

/// <param name="IsSender">
/// True when the platform confirms that it is the sender's own number. Otherwise it can be anybody's: don't look up an account with it.
/// </param>
/// <param name="WasRequested">
/// Sent with WhatsApp's button that shares the person's own number, see <see cref="WhatsAppMessage.AskForPhoneNumber"/>. WhatsApp doesn't
/// promise that it is theirs, so ask for a code before you show anything private.
/// </param>
public sealed record SharedContact(string? Name, string PhoneNumber, bool IsSender, bool WasRequested = false);

public sealed record ChannelOrder(string? CatalogId, IReadOnlyList<ChannelOrderItem> Items);

/// <param name="Price">For one piece, as the customer saw it. Look up your own price before you sell.</param>
public sealed record ChannelOrderItem(string ProductId, long Quantity, decimal? Price, string? Currency);
