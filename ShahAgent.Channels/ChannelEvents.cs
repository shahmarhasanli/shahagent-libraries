using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Something that arrived in a webhook call.</summary>
public abstract record ChannelEvent
{
    /// <summary>The same when the platform delivers the event again. Unique within one <see cref="AccountId"/>.</summary>
    public required string Id { get; init; }

    public required string Channel { get; init; }

    public required string AccountId { get; init; }

    /// <summary>What the platform sent, for details this library doesn't read.</summary>
    public required JsonElement Raw { get; init; }
}

/// <summary>A customer wrote, sent a file or pressed a button. Everything in it is text from a stranger.</summary>
public sealed record IncomingMessage : ChannelEvent
{
    /// <summary>The platform's id of the message. For a pressed button: of the message with the button.</summary>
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

    public SharedContact? Contact { get; init; }
}

/// <summary>A customer changed a message. Each change has its own <see cref="ChannelEvent.Id"/>.</summary>
public sealed record EditedMessage : ChannelEvent
{
    /// <summary>The message as it is now, with the <see cref="ChannelEvent.Id"/> it had when it was new.</summary>
    public required IncomingMessage Message { get; init; }
}

/// <summary>Something this library doesn't read. It is reported, so nothing disappears silently.</summary>
public sealed record UnknownEvent : ChannelEvent
{
    /// <summary>The platform's name for it.</summary>
    public required string Kind { get; init; }
}

/// <param name="Id">Stays the same when the person changes their name.</param>
/// <param name="Name">Chosen by the person, so it proves nothing.</param>
/// <param name="IsBot">Answering another bot can go on for ever.</param>
public sealed record ChannelSender(string Id, string? Name = null, string? Username = null, bool IsBot = false);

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
public sealed record SharedContact(string? Name, string PhoneNumber, bool IsSender);
