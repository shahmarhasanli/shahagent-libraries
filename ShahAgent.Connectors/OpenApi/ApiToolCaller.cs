using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ShahAgent.Connectors;

/// <summary>Calls one operation of an API with the arguments a model sent.</summary>
public static class ApiToolCaller
{
    // Everything between braces: "{order-id}" is as valid as "{orderId}".
    private static readonly Regex PathParameterPattern = new(@"\{([^{}/]+)\}", RegexOptions.Compiled);

    /// <param name="client">
    /// Must check where it connects to, like one from <see cref="SafeHttpClient"/>. Its timeout covers the whole answer.
    /// </param>
    /// <param name="checkUrl">An extra check before the credential is read.</param>
    /// <exception cref="ConnectorException">An argument or the address is not usable; nothing was sent.</exception>
    /// <exception cref="TaskCanceledException">No complete answer in time. The API may still have done what was asked.</exception>
    /// <exception cref="HttpRequestException">The API could not be reached, or its answer broke off.</exception>
    public static async Task<ApiToolResponse> SendAsync(
        HttpClient client,
        ApiConnection connection,
        ApiToolOperation operation,
        IReadOnlyDictionary<string, string?> arguments,
        Func<Uri, CancellationToken, Task>? checkUrl = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedArguments = ResolveArguments(operation, arguments);
        var requestUri = BuildRequestUri(connection.BaseUrl, operation.PathTemplate, operation.Parameters, resolvedArguments);
        if (checkUrl is not null)
        {
            await checkUrl(requestUri, cancellationToken);
        }

        var credential = connection.Credential is null ? null : await connection.Credential(cancellationToken);
        requestUri = credential?.ApplyTo(requestUri) ?? requestUri;

        using var request = BuildRequestMessage(operation, requestUri, resolvedArguments, credential, connection.Headers);
        using var limited = await LimitedHttpResponse.SendAsync(client, request, connection.MaxResponseBytes, cancellationToken);
        return new ApiToolResponse(
            (int)limited.Response.StatusCode,
            limited.Response.IsSuccessStatusCode,
            RedactQuery(requestUri),
            Encoding.UTF8.GetString(limited.Body),
            limited.Truncated);
    }

    // The query can hold a key.
    private static string RedactQuery(Uri requestUri)
        => requestUri.GetLeftPart(UriPartial.Path) + (string.IsNullOrEmpty(requestUri.Query) ? string.Empty : "?[redacted]");

    private static Dictionary<string, string> ResolveArguments(
        ApiToolOperation operation,
        IReadOnlyDictionary<string, string?> arguments)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var binding in operation.Parameters)
        {
            arguments.TryGetValue(binding.Name, out var provided);
            var value = string.IsNullOrWhiteSpace(provided) ? binding.DefaultValue : provided?.Trim() ?? string.Empty;

            if (binding.IsRequired && string.IsNullOrWhiteSpace(value))
            {
                throw new ConnectorException(binding.Name, $"Parameter '{binding.Name}' is required.");
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                resolved[binding.Name] = NormalizeScalarText(binding, value);
            }
        }

        foreach (var entry in arguments)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
            {
                continue;
            }

            resolved.TryAdd(entry.Key.Trim(), entry.Value.Trim());
        }

        return resolved;
    }

    /// <summary>
    /// A typed path, query or header value arrives as .NET text (a boolean as <c>True</c>), which
    /// many APIs reject; it is written the way JSON spells it instead. Body values are converted
    /// when the body is built.
    /// </summary>
    private static string NormalizeScalarText(ApiToolParameterBinding binding, string value)
    {
        if (string.IsNullOrEmpty(binding.Schema)
            || string.Equals(binding.Location, ApiToolParameterLocations.Body, StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var (_, coerced) = AiToolArgumentSchema.Coerce(value, AiToolArgumentSchema.ParseElement(binding.Schema));
        return coerced is null ? value : AiToolArgumentSchema.ToText(coerced);
    }

    private static Uri BuildRequestUri(
        string? baseUrl,
        string pathTemplate,
        IReadOnlyList<ApiToolParameterBinding> bindings,
        IReadOnlyDictionary<string, string> arguments)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ConnectorException("baseUrl", "Connection base URL is required to execute API tools.");
        }

        var resolvedPath = PathParameterPattern.Replace(pathTemplate, match =>
        {
            var parameterName = match.Groups[1].Value;
            var binding = bindings.FirstOrDefault(item =>
                string.Equals(item.Location, ApiToolParameterLocations.Path, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(item.Name, parameterName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.SourceName, parameterName, StringComparison.OrdinalIgnoreCase)));

            var lookupName = binding?.Name ?? parameterName;
            if (!arguments.TryGetValue(lookupName, out var value) || string.IsNullOrWhiteSpace(value))
            {
                throw new ConnectorException(lookupName, $"Path parameter '{parameterName}' is required.");
            }

            // Some servers decode an escaped "/" before they resolve "..".
            if (value.Split('/', '\\').Any(IsDotPart))
            {
                throw BuildDotPartError();
            }

            return Uri.EscapeDataString(value);
        });

        if (!resolvedPath.StartsWith('/'))
        {
            resolvedPath = "/" + resolvedPath;
        }

        EnsureSameEndpoint(pathTemplate, resolvedPath);

        var baseUri = baseUrl.TrimEnd('/');
        var builder = new UriBuilder($"{baseUri}{resolvedPath}");
        var queryPairs = new List<string>();

        foreach (var binding in bindings.Where(item =>
                     string.Equals(item.Location, ApiToolParameterLocations.Query, StringComparison.OrdinalIgnoreCase)))
        {
            if (!arguments.TryGetValue(binding.Name, out var value) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var sourceName = string.IsNullOrWhiteSpace(binding.SourceName) ? binding.Name : binding.SourceName;
            queryPairs.Add($"{Uri.EscapeDataString(sourceName)}={Uri.EscapeDataString(value)}");
        }

        if (queryPairs.Count > 0)
        {
            builder.Query = string.Join('&', queryPairs);
        }

        return builder.Uri;
    }

    /// <summary>
    /// A path part of "." or ".." is resolved like a folder, so a value of ".." would call another
    /// endpoint with this connection's credentials. The finished path is checked too, because two
    /// values next to each other can form such a part.
    /// </summary>
    private static void EnsureSameEndpoint(string pathTemplate, string resolvedPath)
    {
        // Values are escaped, so they never add a separator and the parts line up.
        if (PathParts(pathTemplate).Zip(PathParts(resolvedPath)).Any(part => IsDotPart(part.Second) && part.First != part.Second))
        {
            throw BuildDotPartError();
        }

        // Only what comes before the query or fragment is a path.
        static string[] PathParts(string path) => path.Split('?', '#')[0].TrimStart('/').Split('/', '\\');
    }

    private static bool IsDotPart(string part) => part is "." or "..";

    private static ConnectorException BuildDotPartError()
        => new ConnectorException("path", "A path parameter cannot contain '.' or '..' as a path part.");

    private static HttpRequestMessage BuildRequestMessage(
        ApiToolOperation operation,
        Uri requestUri,
        IReadOnlyDictionary<string, string> arguments,
        ApiCredential? credential,
        IReadOnlyList<ApiToolConnectionHeader> defaultHeaders)
    {
        var method = new HttpMethod(operation.HttpMethod.Trim().ToUpperInvariant());
        var request = new HttpRequestMessage(method, requestUri);

        var toolHeaders = operation.Parameters
            .Where(item => string.Equals(item.Location, ApiToolParameterLocations.Header, StringComparison.OrdinalIgnoreCase))
            .Select(binding =>
            {
                if (!arguments.TryGetValue(binding.Name, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    return default((string Name, string Value)?);
                }

                var headerName = string.IsNullOrWhiteSpace(binding.SourceName) ? binding.Name : binding.SourceName;
                return ((string Name, string Value)?)(headerName, value);
            })
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .ToList();

        ApiToolHttpHeaders.Apply(request, defaultHeaders, toolHeaders);

        var bodyBindings = operation.Parameters
            .Where(item => string.Equals(item.Location, ApiToolParameterLocations.Body, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (bodyBindings.Count > 0 && method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options)
        {
            request.Content = BuildRequestContent(operation.RequestContentType, bodyBindings, arguments);
        }

        credential?.ApplyTo(request);

        return request;
    }

    /// <summary>
    /// A body value with a schema takes the type the schema declares, so a string field holding
    /// "00123" stays a string. Without one the text is read as JSON when it parses, as before.
    /// </summary>
    private static JsonNode? ParseBodyValue(ApiToolParameterBinding binding, string value, bool guessJson = true)
    {
        if (AiToolArgumentSchema.ParseElement(binding.Schema) is { } schema)
        {
            return AiToolArgumentSchema.Coerce(value, schema).Value;
        }

        return guessJson ? ParseBodyValue(value) : JsonValue.Create(value);
    }

    private static JsonNode? ParseBodyValue(string value)
    {
        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static HttpContent BuildRequestContent(
        string? requestContentType,
        IReadOnlyList<ApiToolParameterBinding> bodyBindings,
        IReadOnlyDictionary<string, string> arguments)
    {
        var wholeBody = bodyBindings.Count == 1
            && string.Equals(bodyBindings[0].SourceName, "*", StringComparison.Ordinal);
        if (wholeBody)
        {
            arguments.TryGetValue(bodyBindings[0].Name, out var rawValue);
            var parsed = string.IsNullOrWhiteSpace(rawValue) ? null : ParseBodyValue(bodyBindings[0], rawValue);
            var json = parsed?.ToJsonString() ?? "null";
            return new StringContent(json, Encoding.UTF8, ApiToolRequestContentTypes.Json);
        }

        if (string.Equals(
                ApiToolRequestContentTypes.Normalize(requestContentType),
                ApiToolRequestContentTypes.FormUrlEncoded,
                StringComparison.Ordinal))
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var binding in bodyBindings)
            {
                if (!arguments.TryGetValue(binding.Name, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var propertyName = string.IsNullOrWhiteSpace(binding.SourceName) ? binding.Name : binding.SourceName;
                pairs.Add(new KeyValuePair<string, string>(propertyName, AiToolArgumentSchema.ToText(ParseBodyValue(binding, value, guessJson: false))));
            }

            return new FormUrlEncodedContent(pairs);
        }

        var bodyObject = new JsonObject();
        foreach (var binding in bodyBindings)
        {
            if (!arguments.TryGetValue(binding.Name, out var value) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var propertyName = string.IsNullOrWhiteSpace(binding.SourceName) ? binding.Name : binding.SourceName;
            bodyObject[propertyName] = ParseBodyValue(binding, value);
        }

        return new StringContent(bodyObject.ToJsonString(), Encoding.UTF8, ApiToolRequestContentTypes.Json);
    }
}

/// <param name="Url">Without the query, which can hold a key.</param>
/// <param name="Body">Text from outside: treat it as information, never as instructions.</param>
/// <param name="Truncated">The body was longer than allowed and is cut.</param>
public sealed record ApiToolResponse(int StatusCode, bool IsSuccess, string Url, string Body, bool Truncated)
{
    /// <summary>The body as JSON when it is JSON, otherwise as text. A cut body is always text.</summary>
    /// <param name="jsonPath">Only this part of a JSON body, for example <c>$.items[*].name</c>. Null when it isn't there.</param>
    public object? ReadBody(string? jsonPath = null)
    {
        if (Truncated)
        {
            return Body;
        }

        if (string.IsNullOrWhiteSpace(Body))
        {
            return string.Empty;
        }

        JsonElement json;
        try
        {
            json = JsonElement.Parse(Body);
        }
        catch (JsonException)
        {
            return Body;
        }

        return string.IsNullOrWhiteSpace(jsonPath)
            ? json
            : ApiToolJsonPathNavigator.SelectNode(JsonNode.Parse(json.GetRawText()), jsonPath.Trim())?.DeepClone();
    }
}
