using System.Net;

namespace ShahAgent.Connectors;

/// <summary>
/// Checks the URL of every request and follows redirects itself, so each hop is checked too. Another host never gets a
/// credential.
/// </summary>
/// <param name="checkUrl">Throws when the URL is not allowed.</param>
/// <param name="checkRedirect">For a redirect to another host, when that needs a stricter check.</param>
public class OutboundHttpHandler(
    Func<Uri, CancellationToken, Task> checkUrl,
    Func<Uri, CancellationToken, Task>? checkRedirect = null) : DelegatingHandler
{
    public const int MaxRedirects = 5;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var currentRequest = request;
        HttpResponseMessage? response = null;
        var check = checkUrl;

        for (var redirectCount = 0; redirectCount <= MaxRedirects; redirectCount++)
        {
            if (currentRequest.RequestUri is null)
            {
                throw new InvalidOperationException("The request has no URL.");
            }

            await check(currentRequest.RequestUri, cancellationToken);
            response = await base.SendAsync(currentRequest, cancellationToken);

            if (!IsRedirectStatusCode(response.StatusCode) || redirectCount == MaxRedirects)
            {
                return response;
            }

            var redirectUri = ResolveRedirectUri(currentRequest.RequestUri, response.Headers.Location);
            if (redirectUri is null)
            {
                return response;
            }

            response.Dispose();
            if (!IsSameOrigin(currentRequest.RequestUri, redirectUri))
            {
                check = checkRedirect ?? checkUrl;
            }

            currentRequest = CreateRedirectRequest(currentRequest, redirectUri, response.StatusCode);
        }

        return response!;
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static Uri? ResolveRedirectUri(Uri requestUri, Uri? location)
    {
        if (location is null)
        {
            return null;
        }

        return location.IsAbsoluteUri ? location : new Uri(requestUri, location);
    }

    private static HttpRequestMessage CreateRedirectRequest(
        HttpRequestMessage request,
        Uri redirectUri,
        HttpStatusCode statusCode)
    {
        var redirectRequest = new HttpRequestMessage(GetRedirectMethod(request.Method, statusCode), redirectUri);
        var sameOrigin = request.RequestUri is not null && IsSameOrigin(request.RequestUri, redirectUri);

        foreach (var header in request.Headers)
        {
            // Another host only gets headers that can't hold a secret. An API names its own key
            // header, so credentials can't be recognised by name.
            if (!sameOrigin && !IsHarmlessHeader(header.Key))
            {
                continue;
            }

            if (ShouldCopyRequestHeader(header.Key))
            {
                redirectRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return redirectRequest;
    }

    private static bool IsSameOrigin(Uri first, Uri second)
        => Uri.Compare(first, second, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static HttpMethod GetRedirectMethod(HttpMethod originalMethod, HttpStatusCode statusCode)
    {
        if (statusCode is HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
        {
            return originalMethod;
        }

        return HttpMethod.Get;
    }

    private static bool ShouldCopyRequestHeader(string headerName)
        => !string.Equals(headerName, "Host", StringComparison.OrdinalIgnoreCase);

    private static bool IsHarmlessHeader(string headerName)
        => headerName.ToLowerInvariant() is "accept" or "accept-encoding" or "accept-language" or "user-agent";
}
