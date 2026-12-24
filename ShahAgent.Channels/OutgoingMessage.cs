namespace ShahAgent.Channels;

/// <summary>What to send. It needs a text, a file or a location, and can have buttons.</summary>
public record OutgoingMessage
{
    /// <summary>Plain text. With a file it becomes the caption, or a message of its own when it is too long for one.</summary>
    public string? Text { get; init; }

    public OutgoingFile? File { get; init; }

    public ChannelLocation? Location { get; init; }

    /// <summary>
    /// Under the last message. WhatsApp shows up to 3 with short titles as buttons, and up to 10 as a menu when
    /// <see cref="WhatsAppOptions.MenuTitle"/> is set. Messenger and Instagram show up to 13 with titles of up to 20 characters.
    /// </summary>
    public IReadOnlyList<MessageButton> Buttons { get; init; } = [];

    /// <summary>The <see cref="IncomingMessage.MessageId"/> to answer.</summary>
    public string? ReplyToMessageId { get; init; }

    public static OutgoingMessage FromText(string text) => new() { Text = text };
}

/// <param name="Id">
/// Comes back as <see cref="IncomingMessage.ButtonId"/>. People can send any id, also one you never offered, so check it.
/// </param>
public sealed record MessageButton(string Id, string Title);

public sealed class OutgoingFile
{
    private OutgoingFile(ChannelFileKind kind) => Kind = kind;

    public ChannelFileKind Kind { get; }

    public Uri? Url { get; private init; }

    public string? PlatformId { get; private init; }

    public ReadOnlyMemory<byte>? Content { get; private init; }

    public string? Name { get; private init; }

    public string? MimeType { get; private init; }

    /// <summary>The platform downloads the file from this address, so it must be public.</summary>
    /// <param name="name">What the customer sees. Only WhatsApp uses it here.</param>
    public static OutgoingFile FromUrl(ChannelFileKind kind, Uri url, string? name = null)
        => url is { IsAbsoluteUri: true } && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)
            ? new(kind) { Url = url, Name = name }
            : throw new ArgumentException("The address must be a full http or https address.", nameof(url));

    /// <summary>A file the platform already has, for example <see cref="ChannelFile.Id"/> on Telegram.</summary>
    /// <param name="name">What the customer sees. Only WhatsApp uses it here.</param>
    public static OutgoingFile FromPlatformId(ChannelFileKind kind, string id, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new(kind) { PlatformId = id, Name = name };
    }

    /// <summary>Not possible on Instagram, which only takes a public address.</summary>
    /// <param name="name">What the customer sees, with its ending.</param>
    public static OutgoingFile FromBytes(ChannelFileKind kind, ReadOnlyMemory<byte> content, string name, string? mimeType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return content.IsEmpty
            ? throw new ArgumentException("The file is empty.", nameof(content))
            : new(kind) { Content = content, Name = name, MimeType = mimeType };
    }
}
