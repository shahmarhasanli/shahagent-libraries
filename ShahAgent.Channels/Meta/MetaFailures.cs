using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Meta's error codes, which come as the answer to a request or later as the status of a message.</summary>
internal static class MetaFailures
{
    /// <summary>For an <c>error</c> object with a code.</summary>
    /// <param name="subcode">Messenger and Instagram say only here what really happened.</param>
    public static ChannelFailure Read(long code, long? subcode = null) => (code, subcode) switch
    {
        (_, 2018278 or 2534022) => ChannelFailure.ReplyWindowClosed,
        (551, _) or (_, 1545041 or 2018001 or 2534014) => ChannelFailure.RecipientUnavailable,
        (613, _) => ChannelFailure.RateLimited,
        (_, 2018300 or 2534037) => ChannelFailure.Refused, // Another app has this conversation: not a problem of the token.
        _ => Read(code),
    };

    private static ChannelFailure Read(long code) => code switch
    {
        131047 => ChannelFailure.ReplyWindowClosed,
        131026 or 130403 or 131050 => ChannelFailure.RecipientUnavailable, // Not on WhatsApp, blocked you, wants no advertising.
        4 or 80007 or 130429 or 131048 or 131056 => ChannelFailure.RateLimited,
        0 or 10 or 190 or (>= 200 and <= 299) => ChannelFailure.InvalidCredentials,
        2 or 131000 or 131016 or 133004 => ChannelFailure.NotReached, // Meta says that it failed for now.
        _ => ChannelFailure.Refused,
    };

    public static string Describe(JsonElement error)
    {
        var text = error.Text("message") ?? error.Text("title") ?? "no reason given";
        return error.Get("error_data")?.Text("details") is { } details && !text.Contains(details, StringComparison.Ordinal)
            ? $"{text} ({details})"
            : text;
    }
}
