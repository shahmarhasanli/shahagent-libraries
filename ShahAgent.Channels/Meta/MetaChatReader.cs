using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Turns a webhook call of Messenger or Instagram into events. It never fails: what it can't read is an <see cref="UnknownEvent"/>.</summary>
internal sealed class MetaChatReader(string channel, string accountId, TimeProvider time)
{
    public List<ChannelEvent> Read(JsonElement body)
    {
        var events = new List<ChannelEvent>();
        foreach (var entry in body.Items("entry"))
        {
            // One call can hold messages for several accounts of the same app.
            var account = entry.Text("id") ?? accountId;
            foreach (var item in entry.Items("messaging"))
            {
                events.AddRange(ReadItem(item, account));
            }

            // Another app or a person has these conversations now, so they must not be answered.
            events.AddRange(entry.Items("standby").Select(item => Unknown("standby", item, account)));
            foreach (var change in entry.Items("changes"))
            {
                // Comments, posts and so on. Only the test button of the Meta app sends messages here.
                var isMessage = change.Get("value") is { } value && value.Get("sender") is not null && value.Get("recipient") is not null;
                events.AddRange(isMessage
                    ? ReadItem(change.Get("value")!.Value, account)
                    : [Unknown(change.Text("field") ?? "change", change, account)]);
            }
        }

        return events;
    }

    private IEnumerable<ChannelEvent> ReadItem(JsonElement item, string account)
    {
        if (item.Get("sender")?.Text("id") is not { } senderId)
        {
            return [Unknown(KindOf(item), item, account)];
        }

        var sender = new ChannelSender(senderId);
        var message = item.Get("message");
        if (message?.True("is_echo") == true || message?.True("is_self") == true || item.True("is_self") || senderId == account)
        {
            return [Unknown("echo", item, account)]; // From the business itself: this app, or a person in Meta's inbox.
        }

        if (item.Get("delivery") is { } delivery && delivery.Items("mids").Any())
        {
            return delivery.Items("mids")
                .Select(mid => mid.AsText())
                .OfType<string>()
                .Select(mid => Status(mid, MessageState.Delivered, "delivered", item, account));
        }

        return
        [
            (message is { } content ? ReadMessage(content, item, sender, account) : null)
                ?? ReadPostback(item, sender, account)
                ?? ReadEdit(item, sender, account)
                ?? ReadReaction(item, sender, account)
                ?? ReadRead(item, sender, account)
                ?? Unknown(message is { } unread ? KindOfMessage(unread) : KindOf(item), item, account),
        ];
    }

    private ChannelEvent? ReadMessage(JsonElement message, JsonElement item, ChannelSender sender, string account)
    {
        if (message.Text("mid") is not { } id)
        {
            return null;
        }

        if (message.True("is_deleted"))
        {
            return new DeletedMessage { Id = $"{id}:deleted", Channel = channel, AccountId = account, Raw = item, MessageId = id, Sender = sender };
        }

        var text = message.Text("text");
        var files = message.Items("attachments").Select(ReadFile).OfType<ChannelFile>().DistinctBy(file => file.Id).ToList();
        return text is null && files.Count == 0
            ? null
            : NewMessage(id, id, item, sender, account) with
            {
                Text = text,
                ButtonId = message.Get("quick_reply")?.Text("payload"),
                ReplyToMessageId = message.Get("reply_to")?.Text("mid"),
                Files = files,
            };
    }

    private static ChannelFile? ReadFile(JsonElement attachment)
    {
        ChannelFileKind? kind = attachment.Text("type") switch
        {
            "image" when attachment.Get("payload")?.Get("sticker_id") is not null => ChannelFileKind.Sticker,
            "image" => ChannelFileKind.Image,
            "sticker" => ChannelFileKind.Sticker,
            "video" => ChannelFileKind.Video,
            "audio" => ChannelFileKind.Audio,
            "file" => ChannelFileKind.Document,
            _ => null,
        };
        return kind is not null && attachment.Get("payload")?.Text("url") is { } url ? new ChannelFile(kind.Value, url) : null;
    }

    private IncomingMessage? ReadPostback(JsonElement item, ChannelSender sender, string account)
    {
        if (item.Get("postback") is not { } postback || postback.Text("payload") is not { } payload)
        {
            return null;
        }

        // Its "mid" can be the message with the button, which can be pressed again.
        var id = ReadTime(item) is { } at
            ? string.Create(CultureInfo.InvariantCulture, $"postback:{postback.Text("mid") ?? sender.Id}:{at.ToUnixTimeMilliseconds()}")
            : ContentId(item);
        return NewMessage(id, postback.Text("mid") ?? id, item, sender, account) with { ButtonId = payload, Text = postback.Text("title") };
    }

    private EditedMessage? ReadEdit(JsonElement item, ChannelSender sender, string account)
        => item.Get("message_edit") is { } edit && edit.Text("mid") is { } id && edit.Text("text") is { } text
            ? new EditedMessage
            {
                Id = $"edit:{id}:{edit.Integer("num_edit")?.ToString(CultureInfo.InvariantCulture) ?? edit.Text("num_edit")}",
                Channel = channel, AccountId = account, Raw = item,
                Message = NewMessage(id, id, item, sender, account) with { Text = text },
            }
            : null;

    private MessageReaction? ReadReaction(JsonElement item, ChannelSender sender, string account)
    {
        if (item.Get("reaction") is not { } reaction || reaction.Text("mid") is not { } id)
        {
            return null;
        }

        var isRemoved = reaction.Text("action") == "unreact";
        var emoji = reaction.Text("emoji") ?? reaction.Text("reaction");
        return isRemoved || emoji is not null
            ? new MessageReaction
            {
                Id = ContentId(item), Channel = channel, AccountId = account, Raw = item,
                MessageId = id, Sender = sender, Emoji = isRemoved ? null : emoji,
            }
            : null;
    }

    private ChannelEvent? ReadRead(JsonElement item, ChannelSender sender, string account)
    {
        if (item.Get("read") is not { } read)
        {
            return null;
        }

        if (read.Text("mid") is { } id)
        {
            return Status(id, MessageState.Read, "read", item, account);
        }

        return ReadTime(read, "watermark") is { } until
            ? new ConversationRead
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"read:{sender.Id}:{until.ToUnixTimeMilliseconds()}"),
                Channel = channel, AccountId = account, Raw = item, Reader = sender, Until = until,
            }
            : null;
    }

    private MessageStatus Status(string messageId, MessageState state, string name, JsonElement item, string account) => new()
    {
        Id = $"{messageId}:status:{name}",
        Channel = channel,
        AccountId = account,
        Raw = item,
        MessageId = messageId,
        State = state,
        At = ReadTime(item) ?? time.GetUtcNow(),
    };

    private IncomingMessage NewMessage(string id, string messageId, JsonElement item, ChannelSender sender, string account) => new()
    {
        Id = id,
        Channel = channel,
        AccountId = account,
        Raw = item,
        MessageId = messageId,
        ReplyTo = sender.Id,
        Sender = sender,
        SentAt = ReadTime(item) ?? time.GetUtcNow(),
    };

    private UnknownEvent Unknown(string kind, JsonElement raw, string account)
        => new() { Id = ContentId(raw), Channel = channel, AccountId = account, Raw = raw, Kind = kind };

    // Not everything has an id, but a repeated call has the same content.
    private static string ContentId(JsonElement raw)
        => $"content:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw.GetRawText())))}";

    /// <summary>For example <c>share</c> for a post that somebody sent without a text.</summary>
    private static string KindOfMessage(JsonElement message)
        => message.True("is_unsupported")
            ? "unsupported"
            : message.Items("attachments").Select(attachment => attachment.Text("type")).FirstOrDefault(type => type is not null) ?? "message";

    private static string KindOf(JsonElement item)
        => item.ValueKind == JsonValueKind.Object
            ? item.EnumerateObject().Select(property => property.Name).FirstOrDefault(name => name is not ("sender" or "recipient" or "timestamp")) ?? "unknown"
            : "unknown";

    /// <summary>Meta sends milliseconds in most places and seconds in some, as a number or as a text.</summary>
    private static DateTimeOffset? ReadTime(JsonElement element, string name = "timestamp")
    {
        var value = element.Integer(name)
            ?? (long.TryParse(element.Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null);
        return value is > 100_000_000_000 and <= 253_402_300_799_999
            ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value)
            : value is <= 100_000_000_000 ? Json.Time(value) : null;
    }
}
