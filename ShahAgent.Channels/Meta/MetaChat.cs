using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>What is different between Messenger and Instagram.</summary>
/// <param name="ObjectName">What Meta calls the platform in a webhook call.</param>
/// <param name="HasButtonTemplate">Up to 3 buttons stay under the message. Otherwise they are quick replies, which disappear after the answer.</param>
/// <param name="TakesUploads">Whether a file can be sent without a public address.</param>
internal sealed record MetaChatPlatform(
    string Name, string Label, string ObjectName, int TextLength, bool CountsBytes, bool HasButtonTemplate, bool TakesUploads);

/// <summary>Messenger and Instagram, which share one format.</summary>
internal sealed partial class MetaChat(MetaChatPlatform platform, MetaApi api)
{
    public const long MaxFileBytes = 25 * 1024 * 1024;
    public const int ButtonIdLength = 1000;

    private const int ButtonTitleLength = 20;
    private const int ButtonTemplateTextLength = 640;
    private const int MaxButtons = 3;
    private const int MaxQuickReplies = 13;

    public async Task<SentMessage> SendAsync(string to, OutgoingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(message);

        // Everything is checked before the first part is sent.
        var recipient = Recipient(to);
        var (messages, upload) = Build(message);
        if (upload is { } file)
        {
            file.Payload["attachment_id"] = await UploadAsync(file.File, cancellationToken);
        }

        var sent = new List<string>();
        foreach (var content in messages)
        {
            var payload = new Dictionary<string, object?> { ["recipient"] = recipient, ["messaging_type"] = "RESPONSE", ["message"] = content };
            if (sent.Count == 0 && message.ReplyToMessageId is { } answered)
            {
                payload["reply_to"] = new { mid = answered.Trim() };
            }

            try
            {
                var answer = await CallAsync(payload, "send", sends: true, cancellationToken);
                sent.Add(answer.Text("message_id")
                    ?? throw new ChannelException(ChannelFailure.OutcomeUnknown, $"{platform.Label} did not say which message it sent."));
            }
            catch (ChannelException ex) when (sent.Count > 0)
            {
                throw new ChannelException(ex.Failure, ex.Message) { RetryAfter = ex.RetryAfter, SentMessageIds = sent };
            }
        }

        return new SentMessage(sent);
    }

    /// <param name="action"><c>typing_on</c> or <c>mark_seen</c>.</param>
    public Task ShowAsync(string to, string action, CancellationToken cancellationToken)
        => CallAsync(new() { ["recipient"] = Recipient(to), ["sender_action"] = action }, action, sends: false, cancellationToken);

    public async Task<DownloadedFile> DownloadAsync(ChannelFile file, long? maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var limit = Math.Min(maxBytes ?? MaxFileBytes, MaxFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxBytes));
        if (!Uri.TryCreate(file.Id, UriKind.Absolute, out var url))
        {
            throw new ChannelException(ChannelFailure.FileUnavailable, $"This is not the id of a {platform.Label} file.");
        }

        var (content, mimeType) = await api.DownloadPublicAsync(url, limit, cancellationToken);
        return new DownloadedFile(content, file.MimeType ?? mimeType, file.Name);
    }

    private (List<Dictionary<string, object?>> Messages, (OutgoingFile File, Dictionary<string, object?> Payload)? Upload) Build(OutgoingMessage message)
    {
        if (message is TelegramMessage or WhatsAppMessage)
        {
            throw Invalid($"A {message.GetType().Name} can't be sent on {platform.Label}.");
        }

        if (message.Location is not null)
        {
            throw Invalid($"{platform.Label} can't send a location. Send a link to a map instead.");
        }

        if (message.ReplyToMessageId is { } answered && string.IsNullOrWhiteSpace(answered))
        {
            throw Invalid("The id of the message to answer is missing.");
        }

        var text = message.Text?.Trim() ?? string.Empty;
        if (message.Buttons.Count > 0 && text.Length == 0)
        {
            throw Invalid($"Buttons need a text on {platform.Label}.");
        }

        var messages = new List<Dictionary<string, object?>>();
        (OutgoingFile, Dictionary<string, object?>)? upload = null;
        if (message.File is { } file)
        {
            var payload = FilePayload(file);
            upload = file.Content is null ? null : (file, payload);
            messages.Add(Attachment(FileType(file.Kind), payload));
        }

        if (text.Length > 0)
        {
            messages.AddRange(message.Buttons.Count > 0 ? TextWithButtons(text, message.Buttons, message is MessengerMessage { AsQuickReplies: true }) : Split(text).Select(Text));
        }

        return messages.Count > 0 ? (messages, upload) : throw Invalid("A message needs a text or a file.");
    }

    private List<Dictionary<string, object?>> TextWithButtons(string text, IReadOnlyList<MessageButton> buttons, bool asQuickReplies)
    {
        if (buttons.Any(button => string.IsNullOrWhiteSpace(button.Id) || string.IsNullOrWhiteSpace(button.Title)))
        {
            throw Invalid("A button needs an id and a title.");
        }

        if (buttons.Count > MaxQuickReplies || buttons.Any(button => button.Id.Length > ButtonIdLength || button.Title.Length > ButtonTitleLength))
        {
            throw Invalid($"{platform.Label} shows at most {MaxQuickReplies} buttons, with {ButtonTitleLength} characters and an id of {ButtonIdLength}.");
        }

        // The buttons belong to the end of the text.
        var asTemplate = !asQuickReplies && platform.HasButtonTemplate && buttons.Count <= MaxButtons;
        var last = (asTemplate ? TextSplitter.Split(text, ButtonTemplateTextLength) : Split(text))[^1];
        var messages = Split(text[..^last.Length]).ConvertAll(Text);
        if (asTemplate)
        {
            messages.Add(Attachment("template", new()
            {
                ["template_type"] = "button",
                ["text"] = last,
                ["buttons"] = buttons.Select(button => new { type = "postback", title = button.Title, payload = button.Id }).ToList(),
            }));
        }
        else
        {
            var message = Text(last);
            message["quick_replies"] = buttons.Select(button => new { content_type = "text", title = button.Title, payload = button.Id }).ToList();
            messages.Add(message);
        }

        return messages;
    }

    private List<string> Split(string text) => TextSplitter.Split(text, platform.TextLength, platform.CountsBytes);

    private static Dictionary<string, object?> Text(string text) => new() { ["text"] = text };

    private static Dictionary<string, object?> Attachment(string type, Dictionary<string, object?> payload)
        => new() { ["attachment"] = new Dictionary<string, object?> { ["type"] = type, ["payload"] = payload } };

    private string FileType(ChannelFileKind kind) => kind switch
    {
        ChannelFileKind.Image => "image",
        ChannelFileKind.Video => "video",
        ChannelFileKind.Audio or ChannelFileKind.Voice => "audio",
        ChannelFileKind.Document => "file",
        _ => throw Invalid($"{platform.Label} can't send a sticker. Send it as an image."),
    };

    private Dictionary<string, object?> FilePayload(OutgoingFile file)
    {
        if (file.Url is { } url)
        {
            return new() { ["url"] = url.AbsoluteUri };
        }

        if (file.PlatformId is { } id)
        {
            return IdPattern().IsMatch(id.Trim())
                ? new() { ["attachment_id"] = id.Trim() }
                : throw Invalid($"This is not the id of an uploaded {platform.Label} file. A file from a customer has to be downloaded and sent as new.");
        }

        if (!platform.TakesUploads)
        {
            throw Invalid($"{platform.Label} can only send a file from a public address. Use {nameof(OutgoingFile)}.{nameof(OutgoingFile.FromUrl)}.");
        }

        if (file.Content!.Value.Length > MaxFileBytes)
        {
            throw Invalid($"The file is larger than the limit of {MaxFileBytes} bytes.");
        }

        return string.IsNullOrWhiteSpace(file.MimeType)
            ? throw Invalid($"{platform.Label} needs the MIME type of a file, for example application/pdf.")
            : [];
    }

    private async Task<string> UploadAsync(OutgoingFile file, CancellationToken cancellationToken)
    {
        var description = Attachment(FileType(file.Kind), new() { ["is_reusable"] = true });
        var content = new MultipartFormDataContent
        {
            { new StringContent(JsonSerializer.Serialize(description)), "message" },
            ChannelHttp.FileContent("filedata", file),
        };
        var answer = await api.CallAsync(HttpMethod.Post, "me/message_attachments", content, "upload", sends: false, cancellationToken);
        return answer.Text("attachment_id") ?? throw new ChannelException(ChannelFailure.NotReached, $"{platform.Label} did not take the file.");
    }

    private Task<JsonElement> CallAsync(Dictionary<string, object?> payload, string action, bool sends, CancellationToken cancellationToken)
        => api.CallAsync(HttpMethod.Post, "me/messages", ChannelHttp.JsonContent(payload), action, sends, cancellationToken);

    private object Recipient(string to)
        => IdPattern().IsMatch(to.Trim())
            ? new { id = to.Trim() }
            : throw Invalid($"The recipient must be the id {platform.Label} gave this person, not a name.");

    private static ChannelException Invalid(string message) => new(ChannelFailure.InvalidMessage, message);

    [GeneratedRegex(@"^[0-9]{1,40}\z", RegexOptions.CultureInvariant)]
    public static partial Regex IdPattern();
}
