using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Turns a WhatsApp webhook call into events. It never fails: what it can't read is an <see cref="UnknownEvent"/>.</summary>
internal sealed class WhatsAppReader(string accountId, TimeProvider time)
{
    public List<ChannelEvent> Read(JsonElement body)
    {
        var events = new List<ChannelEvent>();
        foreach (var entry in body.Items("entry"))
        {
            foreach (var change in entry.Items("changes"))
            {
                ReadChange(change, entry, events);
            }
        }

        return events;
    }

    private void ReadChange(JsonElement change, JsonElement entry, List<ChannelEvent> events)
    {
        var field = change.Text("field") ?? "unknown";
        var value = change.Get("value") ?? change;

        // One call can hold messages for several numbers of the same app.
        var account = value.Get("metadata")?.Text("phone_number_id") ?? entry.Text("id") ?? accountId;
        var before = events.Count;
        if (field == "messages")
        {
            events.AddRange(value.Items("messages").Select(message => ReadMessage(message, value, account)));
            events.AddRange(value.Items("statuses").Select(status => ReadStatus(status, account)));
        }

        if (events.Count == before || value.Items("errors").Any())
        {
            events.Add(Unknown(field == "messages" ? "errors" : field, change, account));
        }
    }

    private ChannelEvent ReadMessage(JsonElement message, JsonElement value, string account)
    {
        var type = message.Text("type") ?? "message";

        // An answer to a group would go to one person, or the other way round, so groups are left to the app.
        if (message.Text("id") is not { } id || message.Get("group_id") is not null || ReadSender(message, value) is not { } sender)
        {
            return Unknown(message.Get("group_id") is null ? type : "group", message, account);
        }

        return type switch
        {
            "reaction" when message.Get("reaction") is { } reaction && reaction.Text("message_id") is { } target => new MessageReaction
            {
                Id = id, Channel = WhatsAppChannel.ChannelName, AccountId = account, Raw = message,
                MessageId = target, Sender = sender, Emoji = reaction.Text("emoji"),
            },
            "revoke" when message.Get("revoke")?.Text("original_message_id") is { } deleted => new DeletedMessage
            {
                Id = id, Channel = WhatsAppChannel.ChannelName, AccountId = account, Raw = message, MessageId = deleted, Sender = sender,
            },
            "edit" when message.Get("edit") is { } edit
                && edit.Text("original_message_id") is { } original
                && edit.Get("message") is { } changed
                && ReadContent(changed, original, message, sender, account) is { } content => new EditedMessage
                {
                    Id = id, Channel = WhatsAppChannel.ChannelName, AccountId = account, Raw = message, Message = content,
                },
            _ => (ChannelEvent?)ReadContent(message, id, message, sender, account) ?? Unknown(type, message, account),
        };
    }

    private IncomingMessage? ReadContent(JsonElement content, string id, JsonElement message, ChannelSender sender, string account)
    {
        var type = content.Text("type") ?? string.Empty;
        var part = content.Get(type);
        var incoming = new IncomingMessage
        {
            Id = id,
            Channel = WhatsAppChannel.ChannelName,
            AccountId = account,
            Raw = message,
            MessageId = id,
            ReplyTo = sender.PhoneNumber ?? sender.Id,
            Sender = sender,
            SentAt = ReadTime(message),
            ReplyToMessageId = content.Get("context")?.Text("id"),
        };

        return type switch
        {
            "text" when part?.Text("body") is { } text => incoming with { Text = text },
            "button" when (part?.Text("payload") ?? part?.Text("text")) is { } pressed
                => incoming with { ButtonId = pressed, Text = part?.Text("text") },
            "interactive" when part is { } interactive => ReadInteractive(interactive, incoming),
            "image" => ReadFile(part, ChannelFileKind.Image, incoming),
            "video" => ReadFile(part, ChannelFileKind.Video, incoming),
            "document" => ReadFile(part, ChannelFileKind.Document, incoming),
            "sticker" => ReadFile(part, ChannelFileKind.Sticker, incoming),
            "audio" => ReadFile(part, part?.True("voice") == true ? ChannelFileKind.Voice : ChannelFileKind.Audio, incoming),
            "location" when part?.Decimal("latitude") is { } latitude && part?.Decimal("longitude") is { } longitude
                => incoming with { Location = new(latitude, longitude, part?.Text("name"), part?.Text("address")) },
            "contacts" when ReadContacts(content, sender) is { Count: > 0 } contacts => incoming with { Contacts = contacts },
            "order" when part is { } order => incoming with { Text = order.Text("text"), Order = ReadOrder(order) },
            _ => null,
        };
    }

    private static IncomingMessage? ReadInteractive(JsonElement interactive, IncomingMessage incoming)
    {
        if ((interactive.Get("button_reply") ?? interactive.Get("list_reply")) is { } reply && reply.Text("id") is { } id)
        {
            return incoming with { ButtonId = id, Text = reply.Text("title") };
        }

        return interactive.Get("nfm_reply")?.Text("response_json") is { } json && Json.TryParse(Encoding.UTF8.GetBytes(json)) is { } answers
            ? incoming with { FormAnswers = answers }
            : null;
    }

    private static IncomingMessage? ReadFile(JsonElement? file, ChannelFileKind kind, IncomingMessage incoming)
        => file?.Text("id") is { } id
            ? incoming with
            {
                Text = file.Value.Text("caption"),
                Files = [new ChannelFile(kind, id, file.Value.Text("mime_type"), file.Value.Text("filename"))],
            }
            : null;

    private static List<SharedContact> ReadContacts(JsonElement content, ChannelSender sender)
        => content.Items("contacts")
            .SelectMany(contact => contact.Items("phones").Select(phone => (contact, phone)))
            .Where(item => (item.phone.Text("phone") ?? item.phone.Text("wa_id")) is not null)
            .Select(item => new SharedContact(
                item.contact.Get("name")?.Text("formatted_name") ?? item.contact.Get("name")?.Text("first_name"),
                (item.phone.Text("phone") ?? item.phone.Text("wa_id"))!,
                IsSender: sender.PhoneNumber is not null && item.phone.Text("wa_id") == sender.PhoneNumber,
                WasRequested: item.contact.Text("origin") == "contact_request"))
            .ToList();

    private static ChannelOrder ReadOrder(JsonElement order) => new(
        order.Text("catalog_id"),
        order.Items("product_items")
            .Where(item => item.Text("product_retailer_id") is not null)
            .Select(item => new ChannelOrderItem(
                item.Text("product_retailer_id")!,
                item.Integer("quantity") ?? 1,
                item.Get("item_price") is { ValueKind: JsonValueKind.Number } price && price.TryGetDecimal(out var amount) ? amount : null,
                item.Text("currency")))
            .ToList());

    private static ChannelSender? ReadSender(JsonElement message, JsonElement value)
    {
        var phone = WhatsAppAddress.PhoneNumber(message.Text("from"));
        var userId = message.Text("from_user_id") ?? (message.Text("from") is { } from && WhatsAppAddress.IsUserId(from) ? from : null);
        if (phone is null && userId is null)
        {
            return null;
        }

        // Never take "the first contact": in a batch that can be somebody else.
        var contact = value.Items("contacts").FirstOrDefault(contact =>
            (phone is not null && contact.Text("wa_id") == phone) || (userId is not null && contact.Text("user_id") == userId));
        userId ??= contact.Text("user_id");
        var profile = contact.Get("profile");
        return new ChannelSender(userId ?? phone!, profile?.Text("name"), profile?.Text("username"), PhoneNumber: phone);
    }

    private ChannelEvent ReadStatus(JsonElement status, string account)
    {
        MessageState? state = status.Text("status") switch
        {
            "sent" => MessageState.Sent,
            "delivered" => MessageState.Delivered,
            "read" => MessageState.Read,
            "played" => MessageState.Played,
            "failed" => MessageState.Failed,
            _ => null,
        };
        if (state is null || status.Text("id") is not { } messageId)
        {
            return Unknown("status", status, account);
        }

        var error = status.Items("errors").FirstOrDefault();
        return new MessageStatus
        {
            Id = $"{messageId}:status:{status.Text("status")}",
            Channel = WhatsAppChannel.ChannelName,
            AccountId = account,
            Raw = status,
            MessageId = messageId,
            State = state.Value,
            At = ReadTime(status),
            Failure = state == MessageState.Failed ? MetaFailures.Read(error.Integer("code") ?? -1) : null,
            FailureDetails = state == MessageState.Failed ? $"{error.Integer("code")}: {MetaFailures.Describe(error)}" : null,
            CallbackData = status.Text("biz_opaque_callback_data"),
        };
    }

    private static UnknownEvent Unknown(string kind, JsonElement raw, string account) => new()
    {
        // Not everything has an id, but a repeated call has the same content.
        Id = raw.Text("id") ?? $"content:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw.GetRawText())))}",
        Channel = WhatsAppChannel.ChannelName,
        AccountId = account,
        Raw = raw,
        Kind = kind,
    };

    private DateTimeOffset ReadTime(JsonElement element)
        => long.TryParse(element.Text("timestamp"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? Json.Time(seconds) ?? time.GetUtcNow()
            : time.GetUtcNow();
}
