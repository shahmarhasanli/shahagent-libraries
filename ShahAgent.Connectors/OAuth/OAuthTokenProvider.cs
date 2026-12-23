using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ShahAgent.Connectors;

/// <summary>
/// Gives out access tokens and gets a new one shortly before the old one ends. Use it as the credential of an API or MCP server:
/// <c>Credential = ct => tokens.GetCredentialAsync("shop", ct)</c>.
/// </summary>
/// <param name="client">Leave it out for one that only reaches public https addresses, see <see cref="SafeHttpClient"/>.</param>
/// <param name="locks">Needed when you create more than one provider for the same store, for example one per request.</param>
public sealed class OAuthTokenProvider(
    IOAuthTokenStore store,
    HttpClient? client = null,
    OAuthRefreshLocks? locks = null,
    ILogger? logger = null)
{
    private const int MaxResponseBytes = 256 * 1024;

    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly Lazy<HttpClient> PublicClient = new(() => SafeHttpClient.Create());

    private readonly OAuthRefreshLocks _locks = locks ?? new OAuthRefreshLocks();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <exception cref="OAuthTokenException">Nobody is signed in, or the sign-in server refused.</exception>
    public async ValueTask<ApiCredential?> GetCredentialAsync(string connectionId, CancellationToken cancellationToken = default)
        => await GetAccessTokenAsync(connectionId, cancellationToken) is { } token && !string.IsNullOrWhiteSpace(token)
            ? ApiCredential.Bearer(token)
            : throw new OAuthTokenException("Nobody is signed in to this connection.");

    /// <summary>
    /// The stored token while it is valid, otherwise a new one. Callers that need a new one at the same time share it: a sign-in
    /// server that replaces the refresh token each time may take a second use of the old one for theft, and end the sign-in.
    /// </summary>
    /// <returns>Null when nobody is signed in. A token without a refresh token is returned until the API refuses it.</returns>
    /// <remarks>
    /// Once a refresh token has been sent, cancelling no longer interrupts: the answer may hold the only refresh token that
    /// still works, so it is saved first. That takes at most 30 seconds and the time to save.
    /// </remarks>
    /// <exception cref="OAuthTokenException">The sign-in server refused, or its answer has no token.</exception>
    public async Task<string?> GetAccessTokenAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var connection = await store.LoadAsync(connectionId, cancellationToken);
        if (!NeedsNewToken(connectionId, connection))
        {
            return StoredToken(connection);
        }

        using var turn = await _locks.EnterAsync(connectionId, cancellationToken);
        if (turn.Meanwhile is { } meanwhile)
        {
            return meanwhile.Get();
        }

        try
        {
            // Read again: another caller may have finished between the first look and this turn.
            connection = await store.LoadAsync(connectionId, cancellationToken);
            var token = NeedsNewToken(connectionId, connection)
                ? await GetNewTokenAsync(connectionId, connection!, cancellationToken)
                : StoredToken(connection);
            turn.Finish(new OAuthRefreshLocks.Outcome(token));
            return token;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Those who waited fail too, instead of each asking a sign-in server that refuses or doesn't answer.
            turn.Finish(new OAuthRefreshLocks.Outcome(null, ex));
            throw;
        }
    }

    private bool NeedsNewToken(string connectionId, OAuthConnection? connection)
    {
        if (connection is null || IsValid(connection))
        {
            return false;
        }

        if (HasRefreshSettings(connection))
        {
            return true;
        }

        if (IsClientCredentials(connection) || string.IsNullOrWhiteSpace(connection.AccessToken))
        {
            _logger.LogWarning("OAuth connection {ConnectionId} lacks what it needs to get a token. Sign in again or complete its settings.", connectionId);
        }

        return false;
    }

    // An app that signs in as itself never needs its expired token: a missing setting should show at once.
    private static string? StoredToken(OAuthConnection? connection)
        => connection is null || (IsClientCredentials(connection) && !IsValid(connection)) ? null : connection.AccessToken;

    private async Task<string?> GetNewTokenAsync(string connectionId, OAuthConnection connection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _logger.LogInformation(
            "Getting a new access token for OAuth connection {ConnectionId} (resource {OAuthResource}).",
            connectionId,
            string.IsNullOrWhiteSpace(connection.Resource) ? "(none)" : connection.Resource);

        if (IsClientCredentials(connection))
        {
            var own = await RequestAsync(connection, cancellationToken);
            await store.SaveAsync(connectionId, own, cancellationToken);
            return own.AccessToken;
        }

        OAuthTokens tokens;
        try
        {
            tokens = await RequestAsync(connection, CancellationToken.None);
        }
        catch (OAuthTokenException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            // Another server of this app may have used the refresh token first. Then its result is already stored.
            var stored = await store.LoadAsync(connectionId, CancellationToken.None);
            if (stored is not null && stored.RefreshToken != connection.RefreshToken && IsValid(stored))
            {
                return stored.AccessToken;
            }

            throw;
        }

        // Somebody signed out or in again meanwhile. That is newer than the answer to the old refresh token.
        var current = await store.LoadAsync(connectionId, CancellationToken.None);
        if (current?.RefreshToken != connection.RefreshToken)
        {
            return current?.AccessToken;
        }

        tokens = tokens with { RefreshToken = tokens.RefreshToken ?? connection.RefreshToken };
        await store.SaveAsync(connectionId, tokens, CancellationToken.None);
        return tokens.AccessToken;
    }

    private async Task<OAuthTokens> RequestAsync(OAuthConnection connection, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(connection.TokenUrl!.Trim(), UriKind.Absolute, out var url))
        {
            throw new OAuthTokenException("The token address is not a valid URL.");
        }

        (string Name, string? Value)[] form = IsClientCredentials(connection)
            ?
            [
                ("grant_type", "client_credentials"),
                ("client_id", connection.ClientId),
                ("client_secret", connection.ClientSecret),
                ("scope", connection.Scopes),
                ("resource", connection.Resource),
            ]
            :
            [
                ("grant_type", "refresh_token"),
                ("refresh_token", connection.RefreshToken),
                ("client_id", connection.ClientId),
                ("client_secret", connection.ClientSecret),
                ("resource", connection.Resource),
            ];
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form
                .Where(field => !string.IsNullOrWhiteSpace(field.Value))
                .Select(field => KeyValuePair.Create(field.Name, field.Value!))),
        };
        request.Headers.Accept.ParseAdd("application/json");

        // The client may have no timeout, and everyone else who needs this token waits.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var answer = await LimitedHttpResponse.SendAsync(client ?? PublicClient.Value, request, MaxResponseBytes, timeout.Token);
        return Read(answer.Response.StatusCode, Encoding.UTF8.GetString(answer.Body).TrimStart('\uFEFF'));
    }

    private static OAuthTokens Read(HttpStatusCode status, string body)
    {
        JsonElement root = default;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Handled below: an answer that is not an object has no token.
        }

        if ((int)status is < 200 or > 299)
        {
            throw new OAuthTokenException($"Token endpoint returned HTTP {(int)status}{ReadErrorCode(root)}.", status, body);
        }

        return root.ValueKind == JsonValueKind.Object && ApiToolTokenJson.ReadAccessToken(root) is { } accessToken
            ? new OAuthTokens(accessToken, ApiToolTokenJson.ReadRefreshToken(root), ApiToolTokenJson.ReadExpiresAt(root, DateTimeOffset.UtcNow))
            : throw new OAuthTokenException($"Token endpoint did not return an access_token{ReadErrorCode(root)}.");
    }

    // Only a code such as "invalid_grant": the rest of the answer could hold anything.
    private static string ReadErrorCode(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.String
            && error.GetString() is { Length: > 0 and <= 60 } code
            && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                ? $" ({code})"
                : string.Empty;

    private static bool IsValid(OAuthConnection connection)
        => !string.IsNullOrWhiteSpace(connection.AccessToken) && connection.AccessTokenExpiresAt > DateTimeOffset.UtcNow + Margin;

    private static bool IsClientCredentials(OAuthConnection connection)
        => ApiToolOAuthGrantTypes.Normalize(connection.GrantType) == ApiToolOAuthGrantTypes.ClientCredentials;

    private static bool HasRefreshSettings(OAuthConnection connection)
        => !string.IsNullOrWhiteSpace(connection.TokenUrl)
            && !string.IsNullOrWhiteSpace(connection.ClientId)
            && !string.IsNullOrWhiteSpace(IsClientCredentials(connection) ? connection.ClientSecret : connection.RefreshToken);
}
