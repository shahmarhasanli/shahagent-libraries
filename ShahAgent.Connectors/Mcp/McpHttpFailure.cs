using System.Net;

namespace ShahAgent.Connectors;

/// <summary>The error text for a request that an MCP server refused.</summary>
public static class McpHttpFailure
{
    /// A rejected credential is indistinguishable from a missing one in the vendor's response body,
    /// so the request side of the story is spelled out here instead of leaving only the raw status.
    public static string Describe(
        string summary,
        HttpStatusCode statusCode,
        McpTransportAuthContext auth,
        string body)
    {
        var message = $"{summary} with HTTP {(int)statusCode}: {TruncateBody(body)}";
        if (statusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            return message;
        }

        string hint;
        if (string.IsNullOrWhiteSpace(auth.AuthValue))
        {
            hint = "no credential was attached to the request, so the server is not connected";
        }
        else if (body.Contains("insufficient_scope", StringComparison.OrdinalIgnoreCase))
        {
            hint = "the sign-in did not grant every permission the server needs, so reconnect it and allow all "
                + "the requested permissions on the consent screen";
        }
        else if (statusCode == HttpStatusCode.Forbidden)
        {
            // 401 means a bad token; 403 means the token was accepted but access was refused.
            hint = "the server accepted the credential but refused access. Check that the signed-in account has access. "
                + "For Google's MCP servers, the MCP service (for example calendarmcp.googleapis.com) and its API must "
                + "be enabled in the Google Cloud project that owns the OAuth app, and the consent screen must allow the scopes";
        }
        else
        {
            hint = $"a {ApiToolAuthTypes.Normalize(auth.AuthType)} credential was attached but the server rejected it, "
                + "so reconnect the server to authorize it again";
        }

        return $"{message} ({hint})";
    }

    /// Some servers (Google's) put the whole public tool list in the body of a refusal, which
    /// buries the reason, so only the start of the body is kept.
    private static string TruncateBody(string body)
    {
        const int MaxLength = 600;
        var trimmed = body?.Trim() ?? string.Empty;
        return trimmed.Length <= MaxLength ? trimmed : trimmed[..MaxLength] + " ...";
    }
}
