using System.Net;

namespace ShahAgent.Connectors;

/// <summary>
/// Google's MCP servers answer a refused <c>tools/list</c> with the public tool list in the body,
/// so the body says nothing about why. The reason is in the headers (<c>WWW-Authenticate</c> with
/// <c>insufficient_scope</c> or <c>invalid_token</c>, or Google's own error headers). The SDK's error
/// message drops headers, so on 401/403 this handler fails the request itself with a message
/// that includes them. Callers translate it like any other HTTP failure.
/// </summary>
public sealed class McpAuthChallengeHandler : DelegatingHandler
{
    public const string ChallengeMarker = "WWW-Authenticate: ";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            return response;
        }

        var message = DescribeRefusal(response);
        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException(message, inner: null, status);
    }

    internal static string DescribeRefusal(HttpResponseMessage response)
    {
        var challenge = string.Join(", ", response.Headers.WwwAuthenticate.Select(value => value.ToString()));
        var extra = response.Headers
            .Where(header => header.Key.StartsWith("x-goog", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("error", StringComparison.OrdinalIgnoreCase))
            .Select(header => $"{header.Key}: {string.Join(",", header.Value)}")
            .ToList();

        var text = $"{(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()}). "
            + ChallengeMarker
            + (string.IsNullOrWhiteSpace(challenge) ? "(none sent)" : challenge);

        return extra.Count == 0 ? text : $"{text}; {string.Join("; ", extra)}";
    }
}
