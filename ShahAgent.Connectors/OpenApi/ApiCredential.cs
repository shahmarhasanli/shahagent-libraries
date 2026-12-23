namespace ShahAgent.Connectors;

/// <summary>How a request proves who it is from. <see cref="ToString"/> never shows the secret.</summary>
public sealed class ApiCredential
{
    private readonly string _type;
    private readonly string? _name;
    private readonly string? _value;
    private readonly bool _inQuery;

    /// <summary>From stored settings. Without a value the request is sent without a credential.</summary>
    /// <param name="type">One of <see cref="ApiToolAuthTypes"/>.</param>
    /// <param name="name">Name of the header or query parameter, for an API key.</param>
    /// <param name="keyLocation">One of <see cref="ApiToolAuthKeyLocations"/>, for an API key.</param>
    public ApiCredential(string type, string? name, string? value, string? keyLocation = null)
    {
        _type = ApiToolAuthTypes.Normalize(type);
        _name = name;
        _value = value;
        _inQuery = _type == ApiToolAuthTypes.ApiKey
            && string.Equals(keyLocation, ApiToolAuthKeyLocations.Query, StringComparison.OrdinalIgnoreCase);
    }

    public static ApiCredential Bearer(string token) => new(ApiToolAuthTypes.Bearer, null, Required(token));

    public static ApiCredential Basic(string userName, string password)
        => new(ApiToolAuthTypes.Basic, null, $"{Required(userName)}:{password}");

    public static ApiCredential Header(string name, string value) => new(ApiToolAuthTypes.ApiKey, Required(name), Required(value));

    /// <summary>A key in the URL can end up in logs of the API. Prefer <see cref="Header"/> when the API offers it.</summary>
    public static ApiCredential Query(string name, string value)
        => new(ApiToolAuthTypes.ApiKey, Required(name), Required(value), ApiToolAuthKeyLocations.Query);

    public override string ToString() => $"{_type} credential";

    internal Uri ApplyTo(Uri url) => _inQuery ? ApiToolHttpAuth.AppendQueryApiKey(url, _name, _value) : url;

    internal void ApplyTo(HttpRequestMessage request)
    {
        if (!_inQuery)
        {
            ApiToolHttpAuth.Apply(request, _type, _name, _value);
        }
    }

    /// <summary>A key for the query belongs in the address, see <see cref="ApplyTo(Uri)"/>.</summary>
    internal McpTransportAuthContext ToMcpAuth()
        => _inQuery ? new(ApiToolAuthTypes.None, string.Empty, null) : new(_type, _name ?? string.Empty, _value);

    // A missing secret would send the request without a credential and fail in a confusing way.
    private static string Required(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value;
    }
}
