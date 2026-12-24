using System.Net.Http.Headers;
using System.Text;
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

    public static ByteArrayContent JsonContent(Dictionary<string, object?> payload)
        => new(JsonSerializer.SerializeToUtf8Bytes(payload)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

    /// <summary>A file for a form.</summary>
    public static HttpContent FileContent(string field, OutgoingFile file)
    {
        var bytes = new ReadOnlyMemoryContent(file.Content!.Value);
        bytes.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.MimeType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");

        // .NET encodes "qiymət.pdf" in a way the platforms show as it is, so the name is written as plain UTF-8.
        var name = string.Concat(file.Name!.Select(character => char.IsControl(character) || character is '"' or '\\' or '/' ? '_' : character));
        bytes.Headers.TryAddWithoutValidation(
            "Content-Disposition",
            $"form-data; name=\"{field}\"; filename=\"{Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name))}\"");
        return bytes;
    }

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

    /// <param name="createRequest">Returns null for an address the platform's files don't come from. It is asked again after each redirect.</param>
    public static async Task<(byte[] Content, string? MimeType)> DownloadAsync(
        HttpClient http,
        Uri url,
        Func<Uri, HttpRequestMessage?> createRequest,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        // HttpClient's own timeout ends with the headers.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(http.Timeout);
        try
        {
            using var response = await FollowAsync(http, url, createRequest, timeout.Token);
            if (!response.IsSuccessStatusCode)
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

            return (content.ToArray(), response.Content.Headers.ContentType?.MediaType);
        }
        catch (Exception ex) when (IsConnectionProblem(ex, cancellationToken))
        {
            throw ConnectionFailure(ex, sends: false);
        }
    }

    private static async Task<HttpResponseMessage> FollowAsync(
        HttpClient http, Uri url, Func<Uri, HttpRequestMessage?> createRequest, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            using var request = createRequest(url) ?? throw new ChannelException(
                ChannelFailure.FileUnavailable, $"The file is at {url.Host}, which is not an address of the platform.");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // A client of the app may have followed a redirect itself.
            if (response.RequestMessage?.RequestUri is { } final && final != url && createRequest(final) is null)
            {
                response.Dispose();
                throw new ChannelException(ChannelFailure.FileUnavailable, "The file was moved to an address that is not the platform's.");
            }

            if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location || hop == 3)
            {
                return response;
            }

            response.Dispose();
            url = new Uri(url, location);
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
