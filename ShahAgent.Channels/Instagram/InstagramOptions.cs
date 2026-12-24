namespace ShahAgent.Channels;

public sealed class InstagramOptions
{
    /// <summary>
    /// The id of the professional account as webhook calls have it. Instagram has more than one id for an account: this is the
    /// <c>user_id</c> of <c>/me?fields=user_id</c>, not the <c>id</c>.
    /// </summary>
    public required string UserId { get; init; }

    /// <summary>Called for each request, so you can renew the token: it ends after 60 days.</summary>
    public required Func<CancellationToken, ValueTask<string>> AccessToken { get; init; }

    /// <summary>The secret of the Instagram app in the Meta app. It proves that a webhook call comes from Meta.</summary>
    public required string AppSecret { get; init; }

    /// <summary>A random text you choose and also enter in the Meta app. See <see cref="InstagramChannel.AnswerVerification"/>.</summary>
    public required string VerifyToken { get; init; }

    public string ApiVersion { get; init; } = "v27.0";

    /// <summary>
    /// For an account that signed in with Instagram. For one that is connected through a Facebook page, use
    /// <c>https://graph.facebook.com</c> with the token of the page. It receives the access token.
    /// </summary>
    public Uri ApiBaseUrl { get; init; } = new("https://graph.instagram.com");
}
