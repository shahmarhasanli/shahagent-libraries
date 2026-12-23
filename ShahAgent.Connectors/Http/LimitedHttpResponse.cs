namespace ShahAgent.Connectors;

/// <summary>A response whose body was read up to a limit, so a huge one can't fill the server's memory.</summary>
public sealed record LimitedHttpResponse(HttpResponseMessage Response, byte[] Body, bool Truncated) : IDisposable
{
    /// <summary>
    /// Sends the request and reads at most <paramref name="maxBytes"/>. Fails like
    /// <see cref="HttpClient.SendAsync(HttpRequestMessage, CancellationToken)"/>: a timeout, which here covers
    /// the body too, is a <see cref="TaskCanceledException"/>, and a broken body an <see cref="HttpRequestException"/>.
    /// </summary>
    public static async Task<LimitedHttpResponse> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(client.Timeout);

        HttpResponseMessage? response = null;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;

            // One byte more than allowed tells a body that just fits from one that was cut.
            while (body.Length <= maxBytes
                && (read = await stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes + 1 - body.Length)),
                    timeout.Token)) > 0)
            {
                body.Write(buffer, 0, read);
            }

            var truncated = body.Length > maxBytes;
            if (truncated)
            {
                body.SetLength(maxBytes);
            }

            return new LimitedHttpResponse(response, body.ToArray(), truncated);
        }
        catch (Exception ex)
        {
            response?.Dispose();
            throw ex switch
            {
                OperationCanceledException when cancellationToken.IsCancellationRequested
                    => new TaskCanceledException(ex.Message, ex, cancellationToken),
                OperationCanceledException => new TaskCanceledException("The request timed out.", ex),
                IOException => new HttpRequestException("Error while copying content to a stream.", ex),
                _ => ex,
            };
        }
    }

    public void Dispose() => Response.Dispose();
}
