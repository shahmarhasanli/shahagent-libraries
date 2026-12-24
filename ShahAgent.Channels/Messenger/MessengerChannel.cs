namespace ShahAgent.Channels;

/// <summary>The private messages of one Facebook page. Create it once and keep it.</summary>
public sealed class MessengerChannel : IChannel
{
    /// <summary>The header to pass to <see cref="Receive"/>.</summary>
    public const string ProofHeader = MetaWebhook.ProofHeader;

    private static readonly MetaChatPlatform Platform = new(
        "messenger", "Messenger", ObjectName: "page", TextLength: 2000, CountsBytes: false, HasButtonTemplate: true, TakesUploads: true);

    private readonly MessengerOptions _options;
    private readonly MetaChat _chat;
    private readonly MetaChatReader _reader;

    /// <exception cref="ArgumentException">Something in the options is missing or can't be right.</exception>
    public MessengerChannel(MessengerOptions options, HttpClient? http = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!MetaChat.IdPattern().IsMatch(options.PageId ?? string.Empty))
        {
            throw new ArgumentException("The page id is a number from the Meta app.", nameof(options));
        }

        MetaWebhook.CheckOptions(options.AccessToken, options.AppSecret, options.VerifyToken, options.ApiVersion, options.ApiBaseUrl);
        _options = options;
        _chat = new MetaChat(Platform, new MetaApi(Platform.Label, http ?? ChannelHttp.Default, options.ApiBaseUrl, options.ApiVersion, options.AccessToken));
        _reader = new MetaChatReader(Platform.Name, options.PageId!, time ?? TimeProvider.System);
    }

    public string Name => Platform.Name;

    /// <summary>The <see cref="MessengerOptions.PageId"/>.</summary>
    public string AccountId => _options.PageId;

    public ChannelLimits Limits { get; } = new(Platform.TextLength, MetaChat.ButtonIdLength, MetaChat.MaxFileBytes);

    /// <inheritdoc cref="WhatsAppChannel.AnswerVerification"/>
    public string? AnswerVerification(string? mode, string? verifyToken, string? challenge)
        => MetaWebhook.AnswerVerification(_options.VerifyToken, mode, verifyToken, challenge);

    /// <inheritdoc/>
    /// <remarks>
    /// When the Meta app has several accounts, a call can hold messages for all of them. Answer from the channel whose
    /// <see cref="AccountId"/> the event has.
    /// </remarks>
    /// <param name="proof">The value of the header <see cref="ProofHeader"/>.</param>
    public IReadOnlyList<ChannelEvent> Receive(ReadOnlyMemory<byte> body, string? proof)
        => _reader.Read(MetaWebhook.Open(body, proof, _options.AppSecret, Platform.ObjectName));

    /// <inheritdoc/>
    public Task<SentMessage> SendAsync(string to, OutgoingMessage message, CancellationToken cancellationToken = default)
        => _chat.SendAsync(to, message, cancellationToken);

    /// <inheritdoc/>
    public Task ShowTypingAsync(IncomingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ShowTypingAsync(message.ReplyTo, cancellationToken);
    }

    /// <summary>The same when you only kept the <see cref="IncomingMessage.ReplyTo"/>.</summary>
    /// <exception cref="ChannelException"/>
    public Task ShowTypingAsync(string to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(to);
        return _chat.ShowAsync(to, "typing_on", cancellationToken);
    }

    /// <summary>Shows the customer that you have read everything they wrote.</summary>
    /// <param name="to">Usually <see cref="IncomingMessage.ReplyTo"/>.</param>
    /// <exception cref="ChannelException"/>
    public Task MarkAsReadAsync(string to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(to);
        return _chat.ShowAsync(to, "mark_seen", cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The address of a file works only for a while, so download it soon.</remarks>
    public Task<DownloadedFile> DownloadAsync(ChannelFile file, long? maxBytes = null, CancellationToken cancellationToken = default)
        => _chat.DownloadAsync(file, maxBytes, cancellationToken);
}
