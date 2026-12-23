using System.Net;

namespace ShahAgent.Connectors;

/// <summary>Everything needed to get a new access token. <see cref="ToString"/> never shows a secret.</summary>
public sealed record OAuthConnection
{
    /// <summary>One of <see cref="ApiToolOAuthGrantTypes"/>: a person signed in, or the app signs in as itself.</summary>
    public string GrantType { get; init; } = ApiToolOAuthGrantTypes.AuthorizationCode;

    public string? TokenUrl { get; init; }
    public string? ClientId { get; init; }

    /// <summary>May be missing after a person signed in: many clients have no secret.</summary>
    public string? ClientSecret { get; init; }

    /// <summary>Only used when the app signs in as itself.</summary>
    public string? Scopes { get; init; }

    /// <summary>The API the token is for. MCP servers need it, see <see cref="McpOAuthServerMetadata.Resource"/>.</summary>
    public string? Resource { get; init; }

    public string? AccessToken { get; init; }

    /// <summary>When it is not known, a new token is requested for every call that can get one.</summary>
    public DateTimeOffset? AccessTokenExpiresAt { get; init; }

    public string? RefreshToken { get; init; }

    public override string ToString() => $"OAuth connection to {TokenUrl}";
}

/// <param name="RefreshToken">Null when the sign-in server sent none and there was none before.</param>
/// <param name="ExpiresAt">Null when the sign-in server did not say.</param>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => $"OAuth tokens until {ExpiresAt:O}";
}

/// <summary>Your storage. Encrypt the tokens and the client secret: whoever has them can act as the person who signed in.</summary>
public interface IOAuthTokenStore
{
    /// <summary>Null when there is no such connection. Read the current values, not a cached copy.</summary>
    Task<OAuthConnection?> LoadAsync(string connectionId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the tokens. The old refresh token may no longer work, so when this fails, the person may have to sign in again.
    /// </summary>
    Task SaveAsync(string connectionId, OAuthTokens tokens, CancellationToken cancellationToken);
}

/// <summary>No access token could be had. The message is safe to log.</summary>
/// <param name="statusCode">What the sign-in server answered with, when it refused.</param>
/// <param name="response">Its whole answer. It is text from outside: don't show it to a customer or a model.</param>
public sealed class OAuthTokenException(string message, HttpStatusCode? statusCode = null, string? response = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public string? Response { get; } = response;
}
