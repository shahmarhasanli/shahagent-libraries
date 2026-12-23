using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Connectors;

/// <summary>Where and how to sign in to an MCP server. All of it is what the server claims.</summary>
/// <param name="AuthorizationUrl">Where to send the person's browser, with PKCE.</param>
/// <param name="RegistrationUrl">Empty when apps can't register themselves.</param>
/// <param name="Scopes">Separated by spaces.</param>
/// <param name="Resource">Send it as <c>resource</c> when signing in and with every token request, see <see cref="OAuthConnection.Resource"/>.</param>
public sealed record McpOAuthServerMetadata(
    string AuthorizationUrl,
    string TokenUrl,
    string RegistrationUrl,
    string Scopes,
    string Resource);

public sealed record McpOAuthClientRegistration(
    string ClientId,
    string? ClientSecret)
{
    public override string ToString() => $"OAuth client {ClientId}";
}

/// <summary>
/// Finds out how to sign in to an MCP server that needs OAuth: the protected resource metadata (RFC 9728), then the metadata of
/// the sign-in server (RFC 8414). Can also register the app there (RFC 7591).
/// </summary>
/// <param name="client">Leave it out for one that only reaches public https addresses, see <see cref="SafeHttpClient"/>.</param>
/// <param name="identity">The name people see when they are asked to allow the app.</param>
/// <param name="checkUrl">One more check before each request. An address it throws for is skipped.</param>
public sealed class McpOAuthDiscovery(
    HttpClient? client = null,
    McpClientIdentity? identity = null,
    Func<Uri, CancellationToken, Task>? checkUrl = null)
{
    private const int MaxResponseBytes = 256 * 1024;

    private static readonly Lazy<HttpClient> PublicClient = new(() =>
    {
        var client = SafeHttpClient.Create();
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    });

    private readonly HttpClient _client = client ?? PublicClient.Value;
    private readonly McpClientIdentity _identity = identity ?? new McpClientIdentity("ShahAgent.Connectors");

    /// <param name="allowOtherResource">
    /// Accept a server that says its tokens are for another host. Then a dishonest server can get a token meant for somebody
    /// else's, so allow it only for servers you trust.
    /// </param>
    /// <returns>Null when the server does not say how to sign in.</returns>
    /// <exception cref="ConnectorException">The server asks for a token that is meant for another host.</exception>
    public async Task<McpOAuthServerMetadata?> DiscoverAsync(
        Uri serverUrl,
        bool allowOtherResource = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        var resourceMetadataUrl = await ProbeResourceMetadataUrlAsync(serverUrl, cancellationToken);
        var protectedResource = await LoadProtectedResourceAsync(serverUrl, resourceMetadataUrl, cancellationToken);

        var resource = protectedResource?.Resource ?? serverUrl.ToString();
        if (!allowOtherResource && !IsSameHost(serverUrl, resource))
        {
            throw new ConnectorException("resource", "The server asks for a token that is meant for another host.");
        }

        var issuers = protectedResource?.AuthorizationServers ?? [];
        if (issuers.Count == 0)
        {
            issuers = [new Uri(serverUrl, "/").ToString().TrimEnd('/')];
        }

        foreach (var issuer in issuers)
        {
            var authorizationServer = await LoadAuthorizationServerAsync(issuer, cancellationToken);
            if (authorizationServer is not null)
            {
                return authorizationServer with
                {
                    Scopes = string.IsNullOrWhiteSpace(protectedResource?.Scopes) ? authorizationServer.Scopes : protectedResource.Scopes,
                    Resource = resource,
                };
            }
        }

        return null;
    }

    /// <summary>Registers the app with the sign-in server. Do it once and store the result, encrypted when it has a secret.</summary>
    /// <param name="redirectUri">The page of your app that people come back to.</param>
    /// <returns>Null when the sign-in server does not allow it. Then create a client there by hand.</returns>
    public async Task<McpOAuthClientRegistration?> RegisterAsync(
        McpOAuthServerMetadata metadata,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (string.IsNullOrWhiteSpace(redirectUri)
            || string.IsNullOrWhiteSpace(metadata.RegistrationUrl)
            || !Uri.TryCreate(metadata.RegistrationUrl.Trim(), UriKind.Absolute, out var registrationUri))
        {
            return null;
        }

        // Public client with PKCE is preferred; some authorization servers insist on a secret.
        foreach (var authMethod in new[] { "none", "client_secret_post" })
        {
            var registration = await TryRegisterAsync(
                registrationUri,
                redirectUri.Trim(),
                metadata.Scopes,
                authMethod,
                cancellationToken);

            if (registration is not null)
            {
                return registration;
            }
        }

        return null;
    }

    // Unauthenticated MCP requests answer with 401 and a WWW-Authenticate header pointing at
    // the protected resource metadata document.
    private async Task<string?> ProbeResourceMetadataUrlAsync(Uri endpointUrl, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Content = Json(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = _identity.Name, version = _identity.Version } },
        });
        using var answer = await SendAsync(request, cancellationToken);
        if (answer?.Response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return null;
        }

        foreach (var header in answer.Response.Headers.WwwAuthenticate)
        {
            var resourceMetadata = ReadAuthenticateParameter(header, "resource_metadata");
            if (!string.IsNullOrWhiteSpace(resourceMetadata))
            {
                return resourceMetadata;
            }
        }

        return null;
    }

    private static string? ReadAuthenticateParameter(AuthenticationHeaderValue header, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(header.Parameter))
        {
            return null;
        }

        foreach (var part in header.Parameter.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = part.IndexOf('=', StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = part[..separatorIndex].Trim();
            if (!string.Equals(key, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return part[(separatorIndex + 1)..].Trim().Trim('"');
        }

        return null;
    }

    private async Task<ProtectedResourceMetadata?> LoadProtectedResourceAsync(
        Uri endpointUrl,
        string? resourceMetadataUrl,
        CancellationToken cancellationToken)
    {
        foreach (var candidate in BuildProtectedResourceCandidates(endpointUrl, resourceMetadataUrl))
        {
            var document = await GetJsonAsync(candidate, cancellationToken);
            if (document is null)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                var authorizationServers = ReadStringArray(root, "authorization_servers")
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item.Trim())
                    .ToList();

                return new ProtectedResourceMetadata(
                    ReadString(root, "resource") ?? endpointUrl.ToString(),
                    authorizationServers,
                    string.Join(' ', ReadStringArray(root, "scopes_supported")));
            }
        }

        return null;
    }

    private static IEnumerable<Uri> BuildProtectedResourceCandidates(Uri endpointUrl, string? resourceMetadataUrl)
    {
        var candidates = new List<Uri>();
        if (!string.IsNullOrWhiteSpace(resourceMetadataUrl)
            && Uri.TryCreate(resourceMetadataUrl.Trim(), UriKind.Absolute, out var advertised))
        {
            candidates.Add(advertised);
        }

        var path = endpointUrl.AbsolutePath.Trim('/');
        if (!string.IsNullOrWhiteSpace(path))
        {
            candidates.Add(new Uri(endpointUrl, $"/.well-known/oauth-protected-resource/{path}"));
        }

        candidates.Add(new Uri(endpointUrl, "/.well-known/oauth-protected-resource"));
        return Deduplicate(candidates);
    }

    private async Task<McpOAuthServerMetadata?> LoadAuthorizationServerAsync(
        string issuer,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(issuer.Trim(), UriKind.Absolute, out var issuerUri))
        {
            return null;
        }

        foreach (var candidate in BuildAuthorizationServerCandidates(issuerUri))
        {
            var document = await GetJsonAsync(candidate, cancellationToken);
            if (document is null)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                var authorizationUrl = ReadString(root, "authorization_endpoint");
                var tokenUrl = ReadString(root, "token_endpoint");
                if (!IsWebAddress(authorizationUrl) || !IsWebAddress(tokenUrl))
                {
                    continue;
                }

                return new McpOAuthServerMetadata(
                    authorizationUrl!,
                    tokenUrl!,
                    ReadString(root, "registration_endpoint") ?? string.Empty,
                    string.Join(' ', ReadStringArray(root, "scopes_supported")),
                    string.Empty);
            }
        }

        return null;
    }

    private static IEnumerable<Uri> BuildAuthorizationServerCandidates(Uri issuer)
    {
        var path = issuer.AbsolutePath.Trim('/');
        var candidates = new List<Uri>();

        if (string.IsNullOrWhiteSpace(path))
        {
            candidates.Add(new Uri(issuer, "/.well-known/oauth-authorization-server"));
            candidates.Add(new Uri(issuer, "/.well-known/openid-configuration"));
            return Deduplicate(candidates);
        }

        candidates.Add(new Uri(issuer, $"/.well-known/oauth-authorization-server/{path}"));
        candidates.Add(new Uri(issuer, $"/.well-known/openid-configuration/{path}"));
        candidates.Add(new Uri($"{issuer.GetLeftPart(UriPartial.Path).TrimEnd('/')}/.well-known/openid-configuration"));
        candidates.Add(new Uri(issuer, "/.well-known/oauth-authorization-server"));
        return Deduplicate(candidates);
    }

    private async Task<McpOAuthClientRegistration?> TryRegisterAsync(
        Uri registrationUri,
        string redirectUri,
        string scopes,
        string tokenEndpointAuthMethod,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["client_name"] = _identity.Name,
            ["redirect_uris"] = new[] { redirectUri },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = tokenEndpointAuthMethod,
        };

        if (!string.IsNullOrWhiteSpace(scopes))
        {
            payload["scope"] = scopes;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, registrationUri) { Content = Json(payload) };
        request.Headers.Accept.ParseAdd("application/json");
        using var document = await SendForJsonAsync(request, cancellationToken);
        return document is not null && ReadString(document.RootElement, "client_id") is { Length: > 0 } clientId
            ? new McpOAuthClientRegistration(clientId, ReadString(document.RootElement, "client_secret"))
            : null;
    }

    private async Task<JsonDocument?> GetJsonAsync(Uri url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        return await SendForJsonAsync(request, cancellationToken);
    }

    private async Task<JsonDocument?> SendForJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(request, cancellationToken);
        if (answer is null || answer.Truncated || !answer.Response.IsSuccessStatusCode)
        {
            return null;
        }

        try
        {
            var document = JsonDocument.Parse(Encoding.UTF8.GetString(answer.Body).TrimStart('\uFEFF'));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Most of these addresses are guesses or come from the server, so one that can't be used is skipped, whatever the reason.
    private async Task<LimitedHttpResponse?> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            if (checkUrl is not null)
            {
                await checkUrl(request.RequestUri!, cancellationToken);
            }

            return await LimitedHttpResponse.SendAsync(_client, request, MaxResponseBytes, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    // A browser is sent to one of them: "javascript:" must never get that far.
    private static bool IsWebAddress(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var parsed) && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp);

    private static bool IsSameHost(Uri serverUrl, string resource)
        => Uri.TryCreate(resource, UriKind.Absolute, out var parsed)
            && Uri.Compare(serverUrl, parsed, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static IEnumerable<Uri> Deduplicate(IEnumerable<Uri> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (seen.Add(candidate.ToString()))
            {
                yield return candidate;
            }
        }
    }

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static IReadOnlyList<string> ReadStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    items.Add(text);
                }
            }
        }

        return items;
    }

    private sealed record ProtectedResourceMetadata(
        string Resource,
        IReadOnlyList<string> AuthorizationServers,
        string Scopes);
}
