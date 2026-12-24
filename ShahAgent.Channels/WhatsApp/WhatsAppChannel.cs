using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>One WhatsApp number on Meta's official Cloud API. Create it once and keep it.</summary>
public sealed partial class WhatsAppChannel : IChannel
{
    /// <summary>The header to pass to <see cref="Receive"/>.</summary>
    public const string ProofHeader = MetaSignature.Header;

    internal const string ChannelName = "whatsapp";

    private readonly WhatsAppOptions _options;
    private readonly MetaApi _api;
    private readonly WhatsAppReader _reader;
    private readonly WhatsAppMessageBuilder _builder;

    /// <exception cref="ArgumentException">Something in the options is missing or can't be right.</exception>
    public WhatsAppChannel(WhatsAppOptions options, HttpClient? http = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PhoneNumberIdPattern().IsMatch(options.PhoneNumberId ?? string.Empty))
        {
            throw new ArgumentException("The phone number id is a number from the Meta app.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(options.AccessToken, nameof(options));
        if (string.IsNullOrWhiteSpace(options.AppSecret) || string.IsNullOrWhiteSpace(options.VerifyToken))
        {
            throw new ArgumentException("The app secret and the verify token are needed.", nameof(options));
        }

        if (options.MenuTitle is { } title && (string.IsNullOrWhiteSpace(title) || title.Length > 20))
        {
            throw new ArgumentException("The menu title must have 1 to 20 characters.", nameof(options));
        }

        if (!VersionPattern().IsMatch(options.ApiVersion ?? string.Empty))
        {
            throw new ArgumentException("The API version looks like v27.0.", nameof(options));
        }

        if (options.ApiBaseUrl is not { IsAbsoluteUri: true } url || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
        {
            throw new ArgumentException("The address of the API must start with https.", nameof(options));
        }

        _options = options;
        _api = new MetaApi("WhatsApp", http ?? ChannelHttp.Default, options.ApiBaseUrl, options.ApiVersion!, options.AccessToken);
        _reader = new WhatsAppReader(options.PhoneNumberId!, time ?? TimeProvider.System);
        _builder = new WhatsAppMessageBuilder(options.MenuTitle);
    }

    public string Name => ChannelName;

    /// <summary>The <see cref="WhatsAppOptions.PhoneNumberId"/>.</summary>
    public string AccountId => _options.PhoneNumberId;

    public ChannelLimits Limits { get; } = new(WhatsAppMessageBuilder.TextLength, ButtonIdBytes: 200, DownloadBytes: 100 * 1024 * 1024);

    /// <summary>
    /// Meta calls your webhook address once with <c>GET</c> before it uses it. Answer 200 with the returned text, or 403 when it is null.
    /// </summary>
    /// <param name="mode">The query value <c>hub.mode</c>.</param>
    /// <param name="verifyToken">The query value <c>hub.verify_token</c>.</param>
    /// <param name="challenge">The query value <c>hub.challenge</c>.</param>
    public string? AnswerVerification(string? mode, string? verifyToken, string? challenge)
        => mode == "subscribe" && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(verifyToken ?? string.Empty), Encoding.UTF8.GetBytes(_options.VerifyToken))
                ? challenge
                : null;

    /// <inheritdoc/>
    /// <remarks>
    /// When the Meta app has several numbers, a call can hold messages for all of them. Answer from the channel whose
    /// <see cref="AccountId"/> the event has.
    /// </remarks>
    /// <param name="proof">The value of the header <see cref="ProofHeader"/>.</param>
    public IReadOnlyList<ChannelEvent> Receive(ReadOnlyMemory<byte> body, string? proof)
    {
        if (!MetaSignature.IsValid(body.Span, proof, _options.AppSecret))
        {
            throw new ChannelException(ChannelFailure.NotFromPlatform, "The webhook call is not signed with the secret of this app.");
        }

        return Json.TryParse(body) is { } call && call.Text("object") == "whatsapp_business_account"
            ? _reader.Read(call)
            : throw new ChannelException(ChannelFailure.InvalidPayload, "The webhook call is not from WhatsApp.");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// WhatsApp only says that it took the message. Whether it arrived comes later as a <see cref="MessageStatus"/>.
    /// </remarks>
    /// <param name="to">A phone number with its country code, or the user id of someone who hides their number.</param>
    /// <param name="message">Use <see cref="WhatsAppMessage"/> for templates and forms.</param>
    public async Task<SentMessage> SendAsync(string to, OutgoingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(message);
        var payloads = _builder.Build(to, message, out var upload);
        if (upload is { } file)
        {
            file.Payload["id"] = await UploadAsync(file.File, cancellationToken);
        }

        var sent = new List<string>();
        foreach (var payload in payloads)
        {
            try
            {
                sent.Add(await SendAsync(payload, cancellationToken));
            }
            catch (ChannelException ex) when (sent.Count > 0)
            {
                throw new ChannelException(ex.Failure, ex.Message) { RetryAfter = ex.RetryAfter, SentMessageIds = sent };
            }
        }

        return new SentMessage(sent);
    }

    /// <summary>Reacts to a message with an emoji.</summary>
    /// <param name="emoji">Null takes the reaction back.</param>
    /// <exception cref="ChannelException"/>
    public async Task ReactAsync(string to, string messageId, string? emoji, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(to);
        await SendAsync(WhatsAppMessageBuilder.Reaction(to, messageId, emoji), cancellationToken);
    }

    /// <summary>Shows the customer the blue ticks, also for the messages before this one.</summary>
    /// <exception cref="ChannelException"/>
    public Task MarkAsReadAsync(string messageId, CancellationToken cancellationToken = default)
        => MarkAsReadAsync(messageId, showTyping: false, cancellationToken);

    /// <inheritdoc/>
    public Task ShowTypingAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return MarkAsReadAsync(message.MessageId, showTyping: true, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>WhatsApp keeps a customer's file for 7 days.</remarks>
    public async Task<DownloadedFile> DownloadAsync(ChannelFile file, long? maxBytes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var limit = Math.Min(maxBytes ?? Limits.DownloadBytes, Limits.DownloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxBytes));
        if (!FileIdPattern().IsMatch(file.Id))
        {
            throw new ChannelException(ChannelFailure.FileUnavailable, "This is not the id of a WhatsApp file.");
        }

        JsonElement info;
        try
        {
            info = await _api.CallAsync(
                HttpMethod.Get, $"{file.Id}?phone_number_id={AccountId}", content: null, "getting a file", sends: false, cancellationToken);
        }
        catch (ChannelException ex) when (ex.Failure == ChannelFailure.Refused)
        {
            throw new ChannelException(ChannelFailure.FileUnavailable, ex.Message);
        }

        if (info.Integer("file_size") > limit)
        {
            throw ChannelHttp.TooLarge(limit);
        }

        return Uri.TryCreate(info.Text("url"), UriKind.Absolute, out var url)
            ? new DownloadedFile(await _api.DownloadAsync(url, limit, cancellationToken), info.Text("mime_type") ?? file.MimeType, file.Name)
            : throw new ChannelException(ChannelFailure.FileUnavailable, "WhatsApp did not say where the file is.");
    }

    private async Task<string> SendAsync(Dictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        var answer = await _api.CallAsync(
            HttpMethod.Post, $"{AccountId}/messages", ChannelHttp.JsonContent(payload), "send", sends: true, cancellationToken);
        return answer.Items("messages").FirstOrDefault().Text("id")
            ?? throw new ChannelException(ChannelFailure.OutcomeUnknown, "WhatsApp did not say which message it sent.");
    }

    private async Task MarkAsReadAsync(string messageId, bool showTyping, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var payload = new Dictionary<string, object?>
        {
            ["messaging_product"] = "whatsapp",
            ["status"] = "read",
            ["message_id"] = messageId.Trim(),
        };
        if (showTyping)
        {
            payload["typing_indicator"] = new { type = "text" };
        }

        await _api.CallAsync(HttpMethod.Post, $"{AccountId}/messages", ChannelHttp.JsonContent(payload), "marking as read", sends: false, cancellationToken);
    }

    private async Task<string> UploadAsync(OutgoingFile file, CancellationToken cancellationToken)
    {
        var content = new MultipartFormDataContent
        {
            { new StringContent("whatsapp"), "messaging_product" },
            ChannelHttp.FileContent("file", file),
        };
        var answer = await _api.CallAsync(HttpMethod.Post, $"{AccountId}/media", content, "upload", sends: false, cancellationToken);
        return answer.Text("id") ?? throw new ChannelException(ChannelFailure.NotReached, "WhatsApp did not take the file.");
    }

    [GeneratedRegex(@"^[0-9]{1,30}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneNumberIdPattern();

    [GeneratedRegex(@"^v[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileIdPattern();
}
