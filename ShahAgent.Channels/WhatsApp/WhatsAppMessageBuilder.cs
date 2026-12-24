using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>Turns a message into what WhatsApp expects. Everything is checked here, before the first part is sent.</summary>
internal sealed partial class WhatsAppMessageBuilder(string? menuTitle)
{
    public const int TextLength = 4096;

    private const int CaptionLength = 1024;
    private const int ButtonTextLength = 1024;
    private const int ButtonTitleLength = 20;
    private const int MenuItemTitleLength = 24;
    private const int MenuItemIdLength = 200;
    private const int CallbackDataLength = 512;

    /// <summary>One message for WhatsApp. <paramref name="Upload"/> has to be uploaded first, and its id put into <paramref name="Payload"/>.</summary>
    public sealed record Part(string Type, Dictionary<string, object?> Payload, OutgoingFile? Upload = null);

    public List<Dictionary<string, object?>> Build(string to, OutgoingMessage message, out (OutgoingFile File, Dictionary<string, object?> Payload)? upload)
    {
        var parts = BuildParts(message);
        var envelopes = parts.ConvertAll(part => Envelope(to, part));
        if (message.ReplyToMessageId is { } reply)
        {
            envelopes[0]["context"] = new Dictionary<string, object?> { ["message_id"] = NotBlank(reply, "The id of the message to answer") };
        }

        if (message is WhatsAppMessage { CallbackData: { } data })
        {
            if (data.Length is 0 or > CallbackDataLength)
            {
                throw Invalid($"The callback data must have 1 to {CallbackDataLength} characters.");
            }

            envelopes.ForEach(envelope => envelope["biz_opaque_callback_data"] = data);
        }

        upload = parts.Find(part => part.Upload is not null) is { } file ? (file.Upload!, file.Payload) : null;
        return envelopes;
    }

    public static Dictionary<string, object?> Reaction(string to, string messageId, string? emoji) => Envelope(
        to,
        new Part("reaction", new() { ["message_id"] = NotBlank(messageId, "The id of the message"), ["emoji"] = emoji ?? string.Empty }));

    private static Dictionary<string, object?> Envelope(string to, Part part)
    {
        var isUserId = WhatsAppAddress.IsUserId(to.Trim());
        return new()
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            [isUserId ? "recipient" : "to"] = isUserId ? to.Trim() : WhatsAppAddress.PhoneNumber(to)
                ?? throw Invalid("The recipient must be a phone number with its country code, or a WhatsApp user id."),
            ["type"] = part.Type,
            [part.Type] = part.Payload,
        };
    }

    private List<Part> BuildParts(OutgoingMessage message)
    {
        var text = message.Text?.Trim() ?? string.Empty;
        if (message is WhatsAppMessage { Template: not null } or WhatsAppMessage { Interactive: not null })
        {
            var special = (WhatsAppMessage)message;
            if (text.Length > 0 || message.File is not null || message.Location is not null || message.Buttons.Count > 0
                || (special.Template is not null && special.Interactive is not null))
            {
                throw Invalid("A template or an interactive message can't have anything else with it.");
            }

            return [special.Template is { } template ? BuildTemplate(template) : BuildInteractive(special.Interactive!.Value)];
        }

        if (message.File is not null && message.Location is not null)
        {
            throw Invalid("A message can't have a file and a location.");
        }

        if (message.Buttons.Count > 0 && text.Length == 0)
        {
            throw Invalid("Buttons need a text on WhatsApp.");
        }

        var parts = new List<Part>();
        var isCaption = message.File is { Kind: ChannelFileKind.Image or ChannelFileKind.Video or ChannelFileKind.Document }
            && message.Buttons.Count == 0
            && text.Length is > 0 and <= CaptionLength;
        if (message.File is { } file)
        {
            parts.Add(BuildFile(file, isCaption ? text : null));
        }

        if (message.Location is { } location)
        {
            parts.Add(BuildLocation(location));
        }

        if (text.Length > 0 && !isCaption)
        {
            parts.AddRange(message.Buttons.Count > 0
                ? BuildTextWithButtons(text, message.Buttons, LinkPreview(message))
                : TextSplitter.Split(text, TextLength).Select(part => BuildText(part, LinkPreview(message))));
        }

        return parts.Count > 0 ? parts : throw Invalid("A message needs a text, a file or a location.");
    }

    private static bool LinkPreview(OutgoingMessage message) => message is not WhatsAppMessage { LinkPreview: false };

    private static Part BuildText(string text, bool linkPreview)
    {
        var payload = new Dictionary<string, object?> { ["body"] = text };
        if (linkPreview && (text.Contains("https://", StringComparison.OrdinalIgnoreCase) || text.Contains("http://", StringComparison.OrdinalIgnoreCase)))
        {
            payload["preview_url"] = true;
        }

        return new("text", payload);
    }

    private List<Part> BuildTextWithButtons(string text, IReadOnlyList<MessageButton> buttons, bool linkPreview)
    {
        if (buttons.Any(button => string.IsNullOrWhiteSpace(button.Id) || string.IsNullOrWhiteSpace(button.Title)))
        {
            throw Invalid("A button needs an id and a title.");
        }

        if (buttons.DistinctBy(button => button.Id).Count() < buttons.Count || buttons.DistinctBy(button => button.Title).Count() < buttons.Count)
        {
            throw Invalid("Each button needs its own id and title.");
        }

        var asButtons = buttons.Count <= 3 && buttons.All(button => button.Title.Length <= ButtonTitleLength);
        if (!asButtons && menuTitle is null)
        {
            throw Invalid($"WhatsApp shows at most 3 buttons with {ButtonTitleLength} characters. For more, set {nameof(WhatsAppOptions.MenuTitle)}.");
        }

        if (buttons.Count > 10
            || buttons.Any(button => button.Id.Length > MenuItemIdLength || button.Title.Length > MenuItemTitleLength))
        {
            throw Invalid($"WhatsApp shows at most 10 choices, with {MenuItemTitleLength} characters and an id of {MenuItemIdLength}.");
        }

        // The buttons belong to the end of the text.
        var last = TextSplitter.Split(text, asButtons ? ButtonTextLength : TextLength)[^1];
        var parts = TextSplitter.Split(text[..^last.Length], TextLength).ConvertAll(part => BuildText(part, linkPreview));
        parts.Add(new("interactive", new()
        {
            ["type"] = asButtons ? "button" : "list",
            ["body"] = new Dictionary<string, object?> { ["text"] = last },
            ["action"] = asButtons
                ? new Dictionary<string, object?>
                {
                    ["buttons"] = buttons.Select(button => new { type = "reply", reply = new { id = button.Id, title = button.Title } }).ToList(),
                }
                : new Dictionary<string, object?>
                {
                    ["button"] = menuTitle,
                    ["sections"] = new[] { new { title = menuTitle, rows = buttons.Select(button => new { id = button.Id, title = button.Title }).ToList() } },
                },
        }));
        return parts;
    }

    private static Part BuildFile(OutgoingFile file, string? caption)
    {
        var type = file.Kind switch
        {
            ChannelFileKind.Image => "image",
            ChannelFileKind.Video => "video",
            ChannelFileKind.Audio or ChannelFileKind.Voice => "audio",
            ChannelFileKind.Sticker => "sticker",
            _ => "document",
        };

        var payload = new Dictionary<string, object?>();
        if (file.PlatformId is { } id)
        {
            payload["id"] = id.Trim();
        }
        else if (file.Url is { } url)
        {
            payload["link"] = url.AbsoluteUri;
        }
        else
        {
            CheckUpload(file);
        }

        if (caption is not null)
        {
            payload["caption"] = caption;
        }

        if (type == "document" && !string.IsNullOrWhiteSpace(file.Name))
        {
            payload["filename"] = file.Name.Trim();
        }

        return new(type, payload, file.Content is null ? null : file);
    }

    private static void CheckUpload(OutgoingFile file)
    {
        const int Megabyte = 1024 * 1024;
        var limit = file.Kind switch
        {
            ChannelFileKind.Image => 5 * Megabyte,
            ChannelFileKind.Document => 100 * Megabyte,
            ChannelFileKind.Sticker => 500 * 1024,
            _ => 16 * Megabyte,
        };
        if (file.Content!.Value.Length > limit)
        {
            throw Invalid($"The file is larger than WhatsApp's limit of {limit} bytes.");
        }

        if (string.IsNullOrWhiteSpace(file.MimeType))
        {
            throw Invalid("WhatsApp needs the MIME type of a file, for example application/pdf.");
        }
    }

    private static Part BuildLocation(ChannelLocation location)
    {
        var payload = new Dictionary<string, object?> { ["latitude"] = location.Latitude, ["longitude"] = location.Longitude };
        if (!string.IsNullOrWhiteSpace(location.Name))
        {
            payload["name"] = location.Name.Trim();
        }

        if (!string.IsNullOrWhiteSpace(location.Address))
        {
            payload["address"] = location.Address.Trim();
        }

        return new("location", payload);
    }

    private static Part BuildTemplate(WhatsAppTemplate template)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = NotBlank(template.Name, "The name of the template"),
            ["language"] = new { code = NotBlank(template.Language, "The language of the template") },
        };
        if (template.Components is { } components)
        {
            payload["components"] = components.ValueKind == JsonValueKind.Array ? components : throw Invalid("The components must be a JSON array.");
        }
        else if (template.TextValues.Count > 0)
        {
            var values = template.TextValues.Select(value => new
            {
                type = "text",
                text = NotBlank(SpacesPattern().Replace(value ?? string.Empty, " "), "Each value of the template"),
            });
            payload["components"] = new[] { new { type = "body", parameters = values.ToList() } };
        }

        return new("template", payload);
    }

    private static Part BuildInteractive(JsonElement interactive)
        => interactive.ValueKind == JsonValueKind.Object
            ? new("interactive", interactive.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value))
            : throw Invalid("The interactive message must be a JSON object.");

    private static string NotBlank(string value, string what)
        => string.IsNullOrWhiteSpace(value) ? throw Invalid($"{what} is missing.") : value.Trim();

    private static ChannelException Invalid(string message) => new(ChannelFailure.InvalidMessage, message);

    [GeneratedRegex(@"\s*[\r\n\t]\s*|\s{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex SpacesPattern();
}
