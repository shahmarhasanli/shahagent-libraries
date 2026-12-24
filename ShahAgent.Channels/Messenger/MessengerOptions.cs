namespace ShahAgent.Channels;

public sealed class MessengerOptions
{
    /// <summary>The id of the Facebook page.</summary>
    public required string PageId { get; init; }

    /// <summary>The access token of the page. Called for each request, so you can renew it.</summary>
    public required Func<CancellationToken, ValueTask<string>> AccessToken { get; init; }

    /// <summary>From the settings of the Meta app. It proves that a webhook call comes from Meta.</summary>
    public required string AppSecret { get; init; }

    /// <summary>A random text you choose and also enter in the Meta app. See <see cref="MessengerChannel.AnswerVerification"/>.</summary>
    public required string VerifyToken { get; init; }

    public string ApiVersion { get; init; } = "v27.0";

    /// <summary>Change it only for tests: it receives the access token.</summary>
    public Uri ApiBaseUrl { get; init; } = new("https://graph.facebook.com");
}

/// <summary>A message with something that only Messenger has.</summary>
public sealed record MessengerMessage : OutgoingMessage
{
    /// <summary>
    /// Shows up to 3 buttons as quick replies too. They disappear after the answer, so the customer can't press an old one later.
    /// </summary>
    public bool AsQuickReplies { get; init; }
}
