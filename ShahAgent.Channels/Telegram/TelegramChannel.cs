using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>One Telegram bot. Create it once and keep it.</summary>
public sealed partial class TelegramChannel : IChannel
{
    /// <summary>The header to pass to <see cref="Receive"/>.</summary>
    public const string ProofHeader = "X-Telegram-Bot-Api-Secret-Token";

    internal const string ChannelName = "telegram";
    internal const string ButtonIdPrefix = "callback:";

    private const int CaptionLength = 1024;
    private const int PhotoUploadBytes = 10 * 1024 * 1024;
    private const int FileUploadBytes = 50 * 1024 * 1024;

    private readonly TelegramOptions _options;
    private readonly HttpClient _http;
    private readonly TelegramReader _reader;

    /// <param name="http">
    /// Leave it out unless you need a proxy or a test. The address of each request contains the bot token, so clients that log
    /// addresses, such as those of <c>IHttpClientFactory</c>, write the token to your log.
    /// </param>
    /// <exception cref="ArgumentException">The token, the secret or the address can't be right.</exception>
    public TelegramChannel(TelegramOptions options, HttpClient? http = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!BotTokenPattern().IsMatch(options.BotToken ?? string.Empty))
        {
            throw new ArgumentException("This is not a bot token. It looks like 123456:ABC-DEF.", nameof(options));
        }

        if (!WebhookSecretPattern().IsMatch(options.WebhookSecret ?? string.Empty))
        {
            throw new ArgumentException(
                "The webhook secret is needed: 1 to 256 letters, digits, underscores and hyphens.", nameof(options));
        }

        if (options.ApiBaseUrl is not { IsAbsoluteUri: true } url || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
        {
            throw new ArgumentException("The address of the Bot API must start with https.", nameof(options));
        }

        _options = options;
        _http = http ?? ChannelHttp.Default;
        AccountId = options.BotToken![..options.BotToken!.IndexOf(':')];
        _reader = new TelegramReader(AccountId, time ?? TimeProvider.System);
    }

    public string Name => ChannelName;

    public string AccountId { get; }

    public ChannelLimits Limits { get; } = new(TextLength: 4096, ButtonIdBytes: 64, DownloadBytes: 20 * 1024 * 1024);

    /// <inheritdoc/>
    /// <param name="proof">The value of the header <see cref="ProofHeader"/>.</param>
    public IReadOnlyList<ChannelEvent> Receive(ReadOnlyMemory<byte> body, string? proof)
    {
        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(proof ?? string.Empty), Encoding.UTF8.GetBytes(_options.WebhookSecret)))
        {
            throw new ChannelException(ChannelFailure.NotFromPlatform, "The webhook call does not have the secret of this bot.");
        }

        return Json.TryParse(body) is { ValueKind: JsonValueKind.Object } update && update.Integer("update_id") is { } updateId
            ? [_reader.Read(update, updateId)]
            : throw new ChannelException(ChannelFailure.InvalidPayload, "The webhook call is not a Telegram update.");
    }

    /// <inheritdoc/>
    /// <param name="to">The id of a chat, or the <c>@name</c> of a public channel. A bot can't write first: the person must start it.</param>
    /// <param name="message">Use <see cref="TelegramMessage"/> for formatting and rows of buttons.</param>
    public async Task<SentMessage> SendAsync(string to, OutgoingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckRecipient(to);
        var parts = BuildParts(to.Trim(), message);

        var sent = new List<string>();
        foreach (var part in parts)
        {
            try
            {
                var result = await CallAsync(part.Method, part.CreateContent(), sends: true, cancellationToken);
                sent.Add(result.Integer("message_id")?.ToString(CultureInfo.InvariantCulture)
                    ?? throw new ChannelException(ChannelFailure.OutcomeUnknown, "Telegram did not say which message it sent."));
            }
            catch (ChannelException ex) when (sent.Count > 0)
            {
                throw new ChannelException(ex.Failure, ex.Message) { RetryAfter = ex.RetryAfter, SentMessageIds = sent };
            }
        }

        return new SentMessage(sent);
    }

    /// <inheritdoc/>
    public async Task<DownloadedFile> DownloadAsync(ChannelFile file, long? maxBytes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var limit = Math.Min(maxBytes ?? Limits.DownloadBytes, Limits.DownloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxBytes));
        if (file.Size > limit)
        {
            throw ChannelHttp.TooLarge(limit);
        }

        JsonElement info;
        try
        {
            info = await CallAsync("getFile", JsonContent(new() { ["file_id"] = file.Id }), sends: false, cancellationToken);
        }
        catch (ChannelException ex) when (ex.Failure == ChannelFailure.Refused)
        {
            throw new ChannelException(ChannelFailure.FileUnavailable, ex.Message);
        }

        if (info.Integer("file_size") > limit)
        {
            throw ChannelHttp.TooLarge(limit);
        }

        // The path is joined with the bot token, so it must stay below it.
        if (info.Text("file_path") is not { } path || !FilePathPattern().IsMatch(path) || path.Contains("..", StringComparison.Ordinal))
        {
            throw new ChannelException(ChannelFailure.FileUnavailable, "Telegram did not say where the file is.");
        }

        var content = await ChannelHttp.DownloadAsync(_http, Address($"file/bot{_options.BotToken}/{path}"), limit, cancellationToken);
        return new DownloadedFile(content, file.MimeType, file.Name);
    }

    /// <summary>Shows "typing..." for about five seconds, or until your message arrives.</summary>
    /// <exception cref="ChannelException"/>
    public async Task SendTypingAsync(string to, CancellationToken cancellationToken = default)
    {
        CheckRecipient(to);
        await CallAsync("sendChatAction", JsonContent(new() { ["chat_id"] = to.Trim(), ["action"] = "typing" }), sends: false, cancellationToken);
    }

    /// <summary>Call it for every pressed button: until then the customer sees it loading.</summary>
    /// <param name="press">An <see cref="IncomingMessage"/> with a <see cref="IncomingMessage.ButtonId"/>.</param>
    /// <param name="notice">A short text shown over the chat.</param>
    /// <exception cref="ChannelException"/>
    public async Task AnswerButtonAsync(IncomingMessage press, string? notice = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(press);
        if (press.Channel != ChannelName || !press.Id.StartsWith(ButtonIdPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("This is not a pressed Telegram button.", nameof(press));
        }

        var payload = new Dictionary<string, object?> { ["callback_query_id"] = press.Id[ButtonIdPrefix.Length..] };
        if (!string.IsNullOrWhiteSpace(notice))
        {
            payload["text"] = notice.Trim();
        }

        await CallAsync("answerCallbackQuery", JsonContent(payload), sends: false, cancellationToken);
    }

    /// <summary>Tells Telegram where to send messages, and the secret to send with them. Once is enough, until either changes.</summary>
    /// <exception cref="ChannelException"/>
    public async Task SetWebhookAsync(Uri url, CancellationToken cancellationToken = default)
    {
        if (url is not { IsAbsoluteUri: true } || url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Telegram needs a public https address.", nameof(url));
        }

        await CallAsync(
            "setWebhook",
            JsonContent(new()
            {
                ["url"] = url.AbsoluteUri,
                ["secret_token"] = _options.WebhookSecret,
                ["allowed_updates"] = new[] { "message", "edited_message", "callback_query" },
            }),
            sends: false,
            cancellationToken);
    }

    /// <summary>Shows whether Telegram reaches your server. Look here when no messages arrive.</summary>
    /// <exception cref="ChannelException"/>
    public async Task<TelegramWebhookInfo> GetWebhookInfoAsync(CancellationToken cancellationToken = default)
    {
        var info = await CallAsync("getWebhookInfo", JsonContent([]), sends: false, cancellationToken);
        return new TelegramWebhookInfo(
            info.Text("url"),
            info.Integer("pending_update_count") ?? 0,
            info.Text("last_error_message"),
            TelegramReader.ReadTime(info.Integer("last_error_date")));
    }

    private sealed record Part(string Method, Func<HttpContent> CreateContent);

    /// <summary>Everything is checked here, before the first part is sent.</summary>
    private List<Part> BuildParts(string to, OutgoingMessage message)
    {
        if (message.File is not null && message.Location is not null)
        {
            throw Invalid("A message can't have a file and a location.");
        }

        var parseMode = (message as TelegramMessage)?.ParseMode;
        var text = message.Text?.Trim() ?? string.Empty;
        var caption = message.File is { Kind: not ChannelFileKind.Sticker } && text.Length <= CaptionLength && text.Length > 0;
        var texts = caption || text.Length == 0 ? [] : parseMode is null ? TextSplitter.Split(text, Limits.TextLength) : [text];

        var payloads = new List<(string Method, Dictionary<string, object?> Payload, OutgoingFile? Upload)>();
        if (message.File is { } file)
        {
            CheckUpload(file);
            var payload = new Dictionary<string, object?>();
            if (file.Content is null)
            {
                payload[Field(file.Kind)] = file.PlatformId ?? file.Url!.AbsoluteUri;
            }

            if (caption)
            {
                payload["caption"] = text;
                AddParseMode(payload, parseMode);
            }

            payloads.Add(("send" + char.ToUpperInvariant(Field(file.Kind)[0]) + Field(file.Kind)[1..], payload, file.Content is null ? null : file));
        }

        if (message.Location is { } location)
        {
            payloads.Add(BuildLocation(location));
        }

        foreach (var part in texts)
        {
            var payload = new Dictionary<string, object?> { ["text"] = part };
            AddParseMode(payload, parseMode);
            payloads.Add(("sendMessage", payload, null));
        }

        if (payloads.Count == 0)
        {
            throw Invalid("A message needs a text, a file or a location.");
        }

        if (message.ReplyToMessageId is { } reply)
        {
            payloads[0].Payload["reply_parameters"] = new Dictionary<string, object?>
            {
                ["message_id"] = long.TryParse(reply, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    ? id
                    : throw Invalid("The id of the message to answer is not a Telegram message id."),
                ["allow_sending_without_reply"] = true, // The customer may have deleted it.
            };
        }

        if (BuildKeyboard(message) is { } keyboard)
        {
            payloads[^1].Payload["reply_markup"] = keyboard;
        }

        return payloads.ConvertAll(item =>
        {
            item.Payload["chat_id"] = to;
            return new Part(item.Method, () => item.Upload is null ? JsonContent(item.Payload) : UploadContent(item.Payload, item.Upload));
        });
    }

    private static (string Method, Dictionary<string, object?> Payload, OutgoingFile? Upload) BuildLocation(ChannelLocation location)
    {
        var payload = new Dictionary<string, object?> { ["latitude"] = location.Latitude, ["longitude"] = location.Longitude };
        if (string.IsNullOrWhiteSpace(location.Name) || string.IsNullOrWhiteSpace(location.Address))
        {
            return ("sendLocation", payload, null);
        }

        payload["title"] = location.Name.Trim();
        payload["address"] = location.Address.Trim();
        return ("sendVenue", payload, null);
    }

    private Dictionary<string, object?>? BuildKeyboard(OutgoingMessage message)
    {
        var rows = message is TelegramMessage { ButtonRows.Count: > 0 } telegram
            ? telegram.ButtonRows
            : message.Buttons.Select(button => (IReadOnlyList<MessageButton>)[button]).ToList();
        if (rows.Count == 0)
        {
            return null;
        }

        foreach (var button in rows.SelectMany(row => row))
        {
            if (string.IsNullOrWhiteSpace(button.Title) || string.IsNullOrWhiteSpace(button.Id))
            {
                throw Invalid("A button needs an id and a title.");
            }

            if (Encoding.UTF8.GetByteCount(button.Id) > Limits.ButtonIdBytes)
            {
                throw Invalid($"The id of a button can have at most {Limits.ButtonIdBytes} bytes.");
            }
        }

        return new Dictionary<string, object?>
        {
            ["inline_keyboard"] = rows
                .Select(row => row.Select(button => new Dictionary<string, string> { ["text"] = button.Title, ["callback_data"] = button.Id }))
                .ToList(),
        };
    }

    private void CheckUpload(OutgoingFile file)
    {
        var limit = file.Kind == ChannelFileKind.Image ? PhotoUploadBytes : FileUploadBytes;
        if (file.Content?.Length > limit && _options.ApiBaseUrl.Host == "api.telegram.org")
        {
            throw Invalid($"The file is larger than Telegram's limit of {limit} bytes.");
        }
    }

    private static void AddParseMode(Dictionary<string, object?> payload, string? parseMode)
    {
        if (!string.IsNullOrWhiteSpace(parseMode))
        {
            payload["parse_mode"] = parseMode.Trim();
        }
    }

    private static string Field(ChannelFileKind kind) => kind switch
    {
        ChannelFileKind.Image => "photo",
        ChannelFileKind.Audio => "audio",
        ChannelFileKind.Voice => "voice",
        ChannelFileKind.Video => "video",
        ChannelFileKind.Sticker => "sticker",
        _ => "document",
    };

    private static void CheckRecipient(string to)
    {
        if (!RecipientPattern().IsMatch(to?.Trim() ?? string.Empty))
        {
            throw Invalid("The recipient must be the id of a chat, or the @name of a public channel.");
        }
    }

    private static ChannelException Invalid(string message) => new(ChannelFailure.InvalidMessage, message);

    private static ByteArrayContent JsonContent(Dictionary<string, object?> payload)
        => new(JsonSerializer.SerializeToUtf8Bytes(payload)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

    private static MultipartFormDataContent UploadContent(Dictionary<string, object?> payload, OutgoingFile file)
    {
        var content = new MultipartFormDataContent();
        foreach (var (name, value) in payload)
        {
            content.Add(new StringContent(value as string ?? JsonSerializer.Serialize(value)), name);
        }

        var bytes = new ReadOnlyMemoryContent(file.Content!.Value);
        bytes.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.MimeType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");

        // .NET encodes "qiymət.pdf" in a way Telegram shows as it is, so the name is written as plain UTF-8.
        var fileName = string.Concat(file.Name!.Select(character => char.IsControl(character) || character is '"' or '\\' or '/' ? '_' : character));
        bytes.Headers.TryAddWithoutValidation(
            "Content-Disposition",
            $"form-data; name=\"{Field(file.Kind)}\"; filename=\"{Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(fileName))}\"");
        content.Add(bytes);
        return content;
    }

    /// <summary>Calls a method of the Bot API and returns its <c>result</c>.</summary>
    /// <param name="sends">The customer sees the result, so a lost answer must not be repeated.</param>
    private async Task<JsonElement> CallAsync(string method, HttpContent content, bool sends, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Address($"bot{_options.BotToken}/{method}")) { Content = content };
        var (status, body, retryAfter) = await ChannelHttp.SendAsync(_http, request, sends, cancellationToken);
        if (body is { } answer && answer.True("ok") && answer.Get("result") is { } result)
        {
            return result;
        }

        var code = (int)(body?.Integer("error_code") ?? status);
        var description = (body?.Text("description") ?? "no reason given").Replace(_options.BotToken, "***", StringComparison.Ordinal);
        throw new ChannelException(ReadFailure(code, description, sends), $"Telegram {method} failed with {code}: {description}")
        {
            RetryAfter = code != 429 ? null
                : body?.Get("parameters")?.Integer("retry_after") is { } seconds ? TimeSpan.FromSeconds(seconds)
                : retryAfter,
        };
    }

    private static ChannelFailure ReadFailure(int code, string description, bool sends) => code switch
    {
        429 => ChannelFailure.RateLimited,
        401 or 404 => ChannelFailure.InvalidCredentials, // 404: no bot has this token.
        403 => ChannelFailure.RecipientUnavailable,
        400 when description.Contains("chat not found", StringComparison.OrdinalIgnoreCase)
            || description.Contains("PEER_ID_INVALID", StringComparison.OrdinalIgnoreCase) => ChannelFailure.RecipientUnavailable,
        >= 300 and < 500 => ChannelFailure.Refused,
        _ => sends ? ChannelFailure.OutcomeUnknown : ChannelFailure.NotReached,
    };

    private Uri Address(string path) => new($"{_options.ApiBaseUrl.AbsoluteUri.TrimEnd('/')}/{path}");

    [GeneratedRegex(@"^[0-9]+:[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex BotTokenPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,256}\z", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookSecretPattern();

    [GeneratedRegex(@"^(-?[0-9]{1,20}|@[A-Za-z0-9_]{4,64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex RecipientPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_./-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FilePathPattern();
}
