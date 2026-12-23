using ShahAgent.Agents;

namespace ShahAgent.Connectors;

/// <summary>What the model reads when a remote call failed. It must never lead to a change being made twice.</summary>
internal static class ToolFailure
{
    /// <param name="extra">More fields for the model.</param>
    public static string FromStatus(string server, int status, bool isWrite, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var (category, isRetryable) = AiToolError.CategorizeStatus(status);
        var reason = $"{server} answered with status {status}.";

        // "Too many requests" is refused before anything happens. After other temporary errors a change may have been made.
        return isRetryable && isWrite && status != 429
            ? MaybeChanged(reason, extra)
            : AiToolError.Serialize(category, reason, isRetryable, extra: extra);
    }

    public static string NoAnswer(string reason, bool isWrite)
        => isWrite ? MaybeChanged(reason) : AiToolError.Serialize(AiToolErrorCategory.Transient, reason, isRetryable: true);

    /// <summary>There was no access token, so the call itself was never sent.</summary>
    public static string NotSignedIn(OAuthTokenException error)
    {
        var (category, isRetryable) = error.StatusCode is { } status && (int)status >= 500
            ? (AiToolErrorCategory.Transient, true)
            : (AiToolErrorCategory.Permission, false);
        return AiToolError.Serialize(category, "The sign-in to this system failed. Nothing was sent.", isRetryable);
    }

    private static string MaybeChanged(string reason, IReadOnlyDictionary<string, object?>? extra = null)
        => AiToolError.Serialize(
            AiToolErrorCategory.Transient,
            $"{reason} It is not known whether the change was made. Do not repeat the call; check the current state first.",
            extra: extra);
}
