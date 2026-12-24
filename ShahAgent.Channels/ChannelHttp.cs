using System.Text.Json;

namespace ShahAgent.Channels;

internal static class ChannelHttp
{
    /// <summary>Follows no redirects, so a key can't reach another host, and keeps no cookies.</summary>
    public static HttpClient Default { get; } = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    /// <param name="sends">The request makes something happen, so a lost answer leaves open whether it did.</param>
    public static async Task<(int Status, JsonElement? Body, TimeSpan? RetryAfter)> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        bool sends,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return ((int)response.StatusCode, Json.TryParse(body), response.Headers.RetryAfter?.Delta);
        }
        catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
        {
            throw ConnectionFailure(ex, sends);
        }
    }

    public static async Task<byte[]> DownloadAsync(HttpClient http, Uri url, long maxBytes, CancellationToken cancellationToken)
    {
        // HttpClient's own timeout ends with the headers.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri?.Authority != url.Authority)
            {
                throw new ChannelException(
                    ChannelFailure.FileUnavailable, $"The file could not be downloaded (status {(int)response.StatusCode}).");
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                throw TooLarge(maxBytes);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var content = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (content.Length + read > maxBytes)
                {
                    throw TooLarge(maxBytes);
                }

                content.Write(buffer, 0, read);
            }

            return content.ToArray();
        }
        catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
        {
            throw ConnectionFailure(ex, sends: false);
        }
    }

    public static ChannelException TooLarge(long maxBytes)
        => new(ChannelFailure.FileUnavailable, $"The file is larger than the limit of {maxBytes} bytes.");

    private static bool IsConnectionProblem(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    // The original exception is left out: a handler of the app could put the address in it, and Telegram's holds the bot token.
    private static ChannelException ConnectionFailure(Exception ex, bool sends)
    {
        var error = (ex as HttpRequestException)?.HttpRequestError;
        var neverConnected = error is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError;
        var cause = ex is OperationCanceledException ? "timeout" : error?.ToString() ?? ex.GetType().Name;

        return sends && !neverConnected
            ? new(ChannelFailure.OutcomeUnknown, $"The connection was lost ({cause}), so it is not known whether the message was sent.")
            : new(ChannelFailure.NotReached, $"The platform could not be reached ({cause}).");
    }
}
