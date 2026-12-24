using System.Globalization;
using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Turns a Telegram update into a <see cref="ChannelEvent"/>. It never fails: what it can't read is an <see cref="UnknownEvent"/>.</summary>
internal sealed class TelegramReader(string accountId, TimeProvider time)
{
    public ChannelEvent Read(JsonElement update, long updateId)
    {
        if (update.Get("message") is { } message && ReadMessage(message, update) is { } incoming)
        {
            return incoming;
        }

        if (update.Get("edited_message") is { } edited && ReadMessage(edited, update) is { } changed)
        {
            return new EditedMessage
            {
                Id = $"{changed.Id}:edit:{Format(edited.Integer("edit_date") ?? updateId)}",
                Channel = changed.Channel,
                AccountId = accountId,
                Raw = update,
                Message = changed,
            };
        }

        if (update.Get("callback_query") is { } press && ReadButton(press, update) is { } pressed)
        {
            return pressed;
        }

        return new UnknownEvent
        {
            Id = $"update:{Format(updateId)}",
            Channel = TelegramChannel.ChannelName,
            AccountId = accountId,
            Raw = update,
            Kind = update.EnumerateObject().Select(property => property.Name).FirstOrDefault(name => name != "update_id") ?? "empty",
        };
    }

    private IncomingMessage? ReadMessage(JsonElement message, JsonElement update)
    {
        if (message.Get("chat") is not { } chat
            || chat.Integer("id") is not { } chatId
            || message.Integer("message_id") is not { } messageId
            || message.Get("from") is not { } from
            || ReadSender(from) is not { } sender)
        {
            return null;
        }

        var files = ReadFiles(message);
        var location = ReadLocation(message);
        var contact = ReadContact(message, sender);
        var text = message.Text("text") ?? message.Text("caption");
        if (text is null && files.Count == 0 && location is null && contact is null)
        {
            return null;
        }

        return new IncomingMessage
        {
            Id = $"chat:{Format(chatId)}:message:{Format(messageId)}",
            Channel = TelegramChannel.ChannelName,
            AccountId = accountId,
            Raw = update,
            MessageId = Format(messageId),
            ReplyTo = Format(chatId),
            Sender = sender,
            SentAt = ReadTime(message.Integer("date")) ?? time.GetUtcNow(),
            Text = text,
            ReplyToMessageId = message.Get("reply_to_message")?.Integer("message_id") is { } answered ? Format(answered) : null,
            IsGroup = IsGroup(chat),
            Files = files,
            Location = location,
            Contact = contact,
        };
    }

    private IncomingMessage? ReadButton(JsonElement press, JsonElement update)
    {
        if (press.Text("id") is not { } id
            || press.Text("data") is not { } data
            || press.Get("from") is not { } from
            || ReadSender(from) is not { } sender
            || press.Get("message") is not { } message
            || message.Get("chat") is not { } chat
            || chat.Integer("id") is not { } chatId
            || message.Integer("message_id") is not { } messageId)
        {
            return null;
        }

        var title = message.Get("reply_markup")?.Items("inline_keyboard")
            .Where(row => row.ValueKind == JsonValueKind.Array)
            .SelectMany(row => row.EnumerateArray())
            .FirstOrDefault(button => button.Text("callback_data") == data)
            .Text("text");

        return new IncomingMessage
        {
            Id = TelegramChannel.ButtonIdPrefix + id,
            Channel = TelegramChannel.ChannelName,
            AccountId = accountId,
            Raw = update,
            MessageId = Format(messageId),
            ReplyTo = Format(chatId),
            Sender = sender,
            SentAt = time.GetUtcNow(), // Telegram says only when the message with the button was sent.
            Text = title,
            ButtonId = data,
            IsGroup = IsGroup(chat),
        };
    }

    private static ChannelSender? ReadSender(JsonElement from)
    {
        var name = string.Join(' ', new[] { from.Text("first_name"), from.Text("last_name") }.OfType<string>());
        return from.Integer("id") is { } id
            ? new ChannelSender(Format(id), name.Length > 0 ? name : null, from.Text("username"), from.True("is_bot"))
            : null;
    }

    private static List<ChannelFile> ReadFiles(JsonElement message)
    {
        var files = new List<ChannelFile>();

        // Telegram sends one photo in several sizes.
        Add(ChannelFileKind.Image, message.Items("photo").OrderByDescending(photo => photo.Integer("width") * photo.Integer("height")).FirstOrDefault());
        Add(ChannelFileKind.Audio, message.Get("audio"));
        Add(ChannelFileKind.Voice, message.Get("voice"));
        Add(ChannelFileKind.Video, message.Get("video") ?? message.Get("video_note") ?? message.Get("animation"));
        Add(ChannelFileKind.Sticker, message.Get("sticker"));

        // An animation is there a second time as a document.
        if (message.Get("animation") is null)
        {
            Add(ChannelFileKind.Document, message.Get("document"));
        }

        return files;

        void Add(ChannelFileKind kind, JsonElement? file)
        {
            if (file?.Text("file_id") is { } id)
            {
                files.Add(new ChannelFile(kind, id, file.Value.Text("mime_type"), file.Value.Text("file_name"), file.Value.Integer("file_size")));
            }
        }
    }

    private static ChannelLocation? ReadLocation(JsonElement message)
    {
        var venue = message.Get("venue");
        return (venue?.Get("location") ?? message.Get("location")) is { } location
            && location.Decimal("latitude") is { } latitude
            && location.Decimal("longitude") is { } longitude
                ? new ChannelLocation(latitude, longitude, venue?.Text("title"), venue?.Text("address"))
                : null;
    }

    private static SharedContact? ReadContact(JsonElement message, ChannelSender sender)
    {
        if (message.Get("contact") is not { } contact || contact.Text("phone_number") is not { } phone)
        {
            return null;
        }

        var name = string.Join(' ', new[] { contact.Text("first_name"), contact.Text("last_name") }.OfType<string>());
        return new SharedContact(name.Length > 0 ? name : null, phone, contact.Integer("user_id") is { } id && Format(id) == sender.Id);
    }

    /// <summary>Some cultures write the minus of a group id with another character.</summary>
    private static string Format(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static bool IsGroup(JsonElement chat) => chat.Text("type") is not "private";

    internal static DateTimeOffset? ReadTime(long? unixSeconds)
        => unixSeconds is > 0 and <= 253_402_300_799 ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value) : null;
}
