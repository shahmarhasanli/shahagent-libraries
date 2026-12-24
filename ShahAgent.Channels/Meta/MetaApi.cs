using System.Net.Http.Headers;
using System.Text.Json;

namespace ShahAgent.Channels;

/// <summary>Calls Meta's Graph API and turns its errors into a <see cref="ChannelException"/>.</summary>
internal sealed class MetaApi(string platform, HttpClient http, Uri baseUrl, string version, Func<CancellationToken, ValueTask<string>> accessToken)
{
    // Meta doesn't name the hosts of its files. These are the ones it uses, and only these get the token.
    private static readonly string[] FileHosts = ["fbsbx.com", "facebook.com"];

    /// <param name="action">For the error message, for example <c>send</c>.</param>
    /// <param name="sends">The customer sees the result, so a lost answer must not be repeated.</param>
    public async Task<JsonElement> CallAsync(
        HttpMethod method, string path, HttpContent? content, string action, bool sends, CancellationToken cancellationToken)
    {
        var token = await accessToken(cancellationToken);
        using var request = Authorized(method, new Uri($"{baseUrl.AbsoluteUri.TrimEnd('/')}/{version}/{path}"), token);
        request.Content = content;

        var (status, body, retryAfter) = await ChannelHttp.SendAsync(http, request, sends, cancellationToken);
        var error = body?.Get("error");
        if (status is >= 200 and < 300 && error is null && body is { } answer)
        {
            return answer;
        }

        var code = error?.Integer("code");
        var failure = code is not null ? MetaFailures.Read(code.Value)
            : status switch
            {
                401 or 403 => ChannelFailure.InvalidCredentials,
                429 => ChannelFailure.RateLimited,
                >= 300 and < 500 => ChannelFailure.Refused,
                _ => sends ? ChannelFailure.OutcomeUnknown : ChannelFailure.NotReached,
            };
        if (sends && (code is 2 or 131000 || (status >= 500 && code == 1)))
        {
            failure = ChannelFailure.OutcomeUnknown; // "Unknown error" doesn't say that nothing was sent.
        }

        var reason = (error is { } details ? MetaFailures.Describe(details) : "no reason given").Replace(token, "***", StringComparison.Ordinal);
        throw new ChannelException(failure, $"{platform} {action} failed with {code ?? status}: {reason}")
        {
            RetryAfter = failure == ChannelFailure.RateLimited ? retryAfter : null,
        };
    }

    public async Task<byte[]> DownloadAsync(Uri url, long maxBytes, CancellationToken cancellationToken)
    {
        var token = await accessToken(cancellationToken);
        return await ChannelHttp.DownloadAsync(
            http, url, address => IsFileHost(address) ? Authorized(HttpMethod.Get, address, token) : null, maxBytes, cancellationToken);
    }

    private bool IsFileHost(Uri url)
        => url.Authority == baseUrl.Authority
            || (url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && FileHosts.Any(host =>
                url.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase)
                || url.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)));

    private static HttpRequestMessage Authorized(HttpMethod method, Uri url, string token)
        => new(method, url) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
}
