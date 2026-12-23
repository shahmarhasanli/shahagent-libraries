namespace ShahAgent.Connectors;

public sealed record ApiToolConnectionHeader(string Name, string Value);

public static class ApiToolAuthTypes
{
    public const string None = "none";
    public const string ApiKey = "apiKey";
    public const string Bearer = "bearer";
    public const string Basic = "basic";
    public const string OAuth = "oauth";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        None,
        ApiKey,
        Bearer,
        Basic,
        OAuth,
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return None;
        }

        var trimmed = value.Trim();
        foreach (var candidate in All)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return None;
    }

    public static bool RequiresStoredCredential(string? value)
    {
        var normalized = Normalize(value);
        return normalized is ApiKey or Bearer or Basic;
    }

    public static bool RequiresAuthConfiguration(string? value)
    {
        var normalized = Normalize(value);
        return normalized is ApiKey or Bearer or Basic or OAuth;
    }
}

public static class ApiToolParameterLocations
{
    public const string Path = "path";
    public const string Query = "query";
    public const string Header = "header";
    public const string Body = "body";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Path,
        Query,
        Header,
        Body,
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Query;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return All.Contains(normalized) ? normalized : Query;
    }
}

public static class ApiToolRequestContentTypes
{
    public const string Json = "application/json";
    public const string FormUrlEncoded = "application/x-www-form-urlencoded";

    public static string Normalize(string? value)
        => string.Equals(value?.Trim(), FormUrlEncoded, StringComparison.OrdinalIgnoreCase)
            ? FormUrlEncoded
            : Json;
}

public static class ApiToolAuthKeyLocations
{
    public const string Header = "header";
    public const string Query = "query";

    public static string Normalize(string? value)
        => string.Equals(value?.Trim(), Query, StringComparison.OrdinalIgnoreCase)
            ? Query
            : Header;
}

/// <param name="Name">What the model calls the parameter.</param>
/// <param name="Location">One of <see cref="ApiToolParameterLocations"/>.</param>
/// <param name="SourceName">What the API calls it. <c>*</c> for a value that is the whole body.</param>
/// <param name="Schema">
/// JSON schema of the value, captured from the OpenAPI spec, so the model is offered a typed parameter (a number, a list,
/// an object) rather than a string. Empty when unknown.
/// </param>
public sealed record ApiToolParameterBinding(
    string Name,
    string Description,
    string Location,
    string SourceName,
    bool IsRequired,
    string DefaultValue,
    string Example,
    string Schema = "")
{
    /// <summary>What the model reads about this parameter.</summary>
    public string DescribeForModel()
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(Description))
        {
            parts.Add(Description.Trim());
        }

        if (!string.IsNullOrWhiteSpace(Location))
        {
            parts.Add($"Location: {Location.Trim()}.");
        }

        if (!string.IsNullOrWhiteSpace(Example))
        {
            parts.Add($"Example: {Example.Trim()}.");
        }

        if (!string.IsNullOrWhiteSpace(DefaultValue))
        {
            parts.Add($"Default: {DefaultValue.Trim()}.");
        }

        return parts.Count == 0 ? $"Parameter {Name}." : string.Join(" ", parts);
    }
}

public sealed record ApiToolSuggestedAuth(
    string AuthType,
    string AuthHeaderName,
    string SchemeName,
    string Description,
    string? OAuthGrantType = null,
    string? OAuthAuthorizationUrl = null,
    string? OAuthTokenUrl = null,
    string? OAuthScopes = null,
    string? AuthKeyLocation = null);

public static class ApiToolOAuthGrantTypes
{
    public const string AuthorizationCode = "authorizationCode";
    public const string ClientCredentials = "clientCredentials";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        AuthorizationCode,
        ClientCredentials,
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return AuthorizationCode;
        }

        var trimmed = value.Trim();
        foreach (var candidate in All)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return AuthorizationCode;
    }
}
