using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Readers;

namespace ShahAgent.Connectors;

/// <summary>One operation of an API, ready to be offered as a tool.</summary>
/// <param name="ToolName">Unique in the specification and valid as a function name.</param>
public sealed record ApiToolOperation(
    string OperationId,
    string HttpMethod,
    string PathTemplate,
    string Summary,
    string Description,
    IReadOnlyList<string> Tags,
    IReadOnlyList<ApiToolParameterBinding> Parameters,
    string ToolName,
    string DisplayName,
    string RequestContentType = ApiToolRequestContentTypes.Json);

/// <summary>What an OpenAPI 3 file says about an API.</summary>
/// <param name="BaseUrl">Empty when the file names no server.</param>
/// <param name="Format"><c>json</c> or <c>yaml</c>.</param>
/// <param name="Warnings">Parts that could not be used. Read them: a tool may miss a parameter.</param>
public sealed record OpenApiSpec(
    string BaseUrl,
    string Format,
    IReadOnlyList<ApiToolOperation> Operations,
    IReadOnlyList<string> Warnings,
    ApiToolSuggestedAuth? SuggestedAuth)
{
    /// <summary>An operation gets at most this many parameters; the rest are left out with a warning.</summary>
    public const int MaxParameters = 50;

    private const int MaxDisplayNameLength = 200;
    private const int MaxDescriptionLength = 4000;

    private static readonly Regex FunctionNamePattern = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex OperationIdSanitizer = new("[^A-Za-z0-9_]+", RegexOptions.Compiled);

    private static readonly (OperationType Type, string Method)[] SupportedOperations =
    [
        (OperationType.Get, "GET"),
        (OperationType.Post, "POST"),
        (OperationType.Put, "PUT"),
        (OperationType.Patch, "PATCH"),
        (OperationType.Delete, "DELETE"),
        (OperationType.Head, "HEAD"),
        (OperationType.Options, "OPTIONS"),
    ];

    /// <summary>Reads JSON or YAML. For text from users, check its length first: there is no limit here.</summary>
    /// <exception cref="ConnectorException">The text is not an OpenAPI 3 specification.</exception>
    public static OpenApiSpec Parse(string specContent, string? baseUrlOverride = null)
    {
        if (string.IsNullOrWhiteSpace(specContent))
        {
            throw new ConnectorException("specContent", "OpenAPI spec content is required.");
        }

        var trimmed = specContent.Trim();
        var specFormat = DetectSpecFormat(trimmed);
        var document = ReadDocument(trimmed, out var diagnostics);
        var warnings = diagnostics.Errors
            .Select(error => error.Message)
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (document is null)
        {
            var message = warnings.FirstOrDefault() ?? "OpenAPI spec could not be parsed.";
            throw new ConnectorException("specContent", message);
        }

        if (!IsOpenApi3Spec(trimmed, document))
        {
            throw new ConnectorException("specContent", "Only OpenAPI 3.x specifications are supported.");
        }

        var baseUrl = ResolveBaseUrl(document, baseUrlOverride);
        var operations = ExtractOperations(document, warnings);
        var suggestedAuth = ExtractSuggestedAuth(document, warnings);

        return new OpenApiSpec(
            baseUrl,
            specFormat,
            operations,
            warnings,
            suggestedAuth);
    }

    private static ApiToolSuggestedAuth? ExtractSuggestedAuth(OpenApiDocument document, List<string> warnings)
    {
        if (document.Components?.SecuritySchemes is null || document.Components.SecuritySchemes.Count == 0)
        {
            return null;
        }

        foreach (var entry in document.Components.SecuritySchemes)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value is null)
            {
                continue;
            }

            var mapped = MapSecurityScheme(entry.Key, entry.Value, warnings);
            if (mapped is not null)
            {
                return mapped;
            }
        }

        return null;
    }

    private static ApiToolSuggestedAuth? MapSecurityScheme(
        string schemeName,
        OpenApiSecurityScheme scheme,
        List<string> warnings)
    {
        if (scheme.Type == SecuritySchemeType.Http)
        {
            var httpScheme = scheme.Scheme?.Trim().ToLowerInvariant() ?? string.Empty;
            if (httpScheme is "bearer")
            {
                return new ApiToolSuggestedAuth(
                    ApiToolAuthTypes.Bearer,
                    string.Empty,
                    schemeName,
                    FirstNonEmpty(scheme.Description, "Bearer token authentication"));
            }

            if (httpScheme is "basic")
            {
                return new ApiToolSuggestedAuth(
                    ApiToolAuthTypes.Basic,
                    string.Empty,
                    schemeName,
                    FirstNonEmpty(scheme.Description, "HTTP Basic authentication"));
            }

            warnings.Add($"Security scheme '{schemeName}' uses unsupported HTTP scheme '{httpScheme}'.");
            return null;
        }

        if (scheme.Type == SecuritySchemeType.ApiKey
            && scheme.In is ParameterLocation.Header or ParameterLocation.Query)
        {
            var keyName = string.IsNullOrWhiteSpace(scheme.Name) ? "X-Api-Key" : scheme.Name.Trim();
            var location = scheme.In == ParameterLocation.Query
                ? ApiToolAuthKeyLocations.Query
                : ApiToolAuthKeyLocations.Header;
            return new ApiToolSuggestedAuth(
                ApiToolAuthTypes.ApiKey,
                keyName,
                schemeName,
                FirstNonEmpty(scheme.Description, $"API key {location} '{keyName}'"),
                AuthKeyLocation: location);
        }

        if (scheme.Type == SecuritySchemeType.OAuth2)
        {
            return MapOAuthSecurityScheme(schemeName, scheme);
        }

        warnings.Add($"Security scheme '{schemeName}' is not supported for automatic auth configuration.");
        return null;
    }

    private static ApiToolSuggestedAuth? MapOAuthSecurityScheme(string schemeName, OpenApiSecurityScheme scheme)
    {
        var flows = scheme.Flows;
        if (flows?.AuthorizationCode is not null)
        {
            return new ApiToolSuggestedAuth(
                ApiToolAuthTypes.OAuth,
                string.Empty,
                schemeName,
                FirstNonEmpty(scheme.Description, "OAuth2 authorization code"),
                ApiToolOAuthGrantTypes.AuthorizationCode,
                flows.AuthorizationCode.AuthorizationUrl?.ToString(),
                flows.AuthorizationCode.TokenUrl?.ToString(),
                flows.AuthorizationCode.Scopes?.Keys is null
                    ? string.Empty
                    : string.Join(' ', flows.AuthorizationCode.Scopes.Keys));
        }

        if (flows?.ClientCredentials is not null)
        {
            return new ApiToolSuggestedAuth(
                ApiToolAuthTypes.OAuth,
                string.Empty,
                schemeName,
                FirstNonEmpty(scheme.Description, "OAuth2 client credentials"),
                ApiToolOAuthGrantTypes.ClientCredentials,
                null,
                flows.ClientCredentials.TokenUrl?.ToString(),
                flows.ClientCredentials.Scopes?.Keys is null
                    ? string.Empty
                    : string.Join(' ', flows.ClientCredentials.Scopes.Keys));
        }

        return null;
    }

    private static OpenApiDocument? ReadDocument(string specContent, out OpenApiDiagnostic diagnostics)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(specContent));
        var reader = new OpenApiStreamReader();
        return reader.Read(stream, out diagnostics);
    }

    private static bool IsOpenApi3Spec(string specContent, OpenApiDocument document)
    {
        if (document.Paths is null)
        {
            return false;
        }

        if (specContent.Contains("openapi:", StringComparison.OrdinalIgnoreCase)
            || specContent.Contains("\"openapi\"", StringComparison.OrdinalIgnoreCase))
        {
            return Regex.IsMatch(
                specContent,
                """openapi\s*:\s*["']?3\.|\"openapi\"\s*:\s*\"3\.""",
                RegexOptions.IgnoreCase);
        }

        return !specContent.Contains("swagger:", StringComparison.OrdinalIgnoreCase)
            && !specContent.Contains("\"swagger\"", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectSpecFormat(string specContent)
        => specContent.StartsWith('{') || specContent.StartsWith('[') ? "json" : "yaml";

    private static string ResolveBaseUrl(OpenApiDocument document, string? baseUrlOverride)
    {
        if (!string.IsNullOrWhiteSpace(baseUrlOverride))
        {
            return NormalizeBaseUrl(baseUrlOverride);
        }

        var serverUrl = document.Servers?
            .Select(server => server.Url?.Trim())
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));

        return string.IsNullOrWhiteSpace(serverUrl) ? string.Empty : NormalizeBaseUrl(serverUrl);
    }

    private static string NormalizeBaseUrl(string value)
    {
        var normalized = value.Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return normalized.TrimEnd('/');
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static List<ApiToolOperation> ExtractOperations(OpenApiDocument document, List<string> warnings)
    {
        var operations = new List<ApiToolOperation>();
        var usedOperationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (document.Paths is null || document.Paths.Count == 0)
        {
            warnings.Add("No paths were found in the OpenAPI specification.");
            return operations;
        }

        foreach (var pathEntry in document.Paths.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            var pathTemplate = NormalizePathTemplate(pathEntry.Key);
            var pathItem = pathEntry.Value;
            if (pathItem is null)
            {
                continue;
            }

            foreach (var (operationType, httpMethod) in SupportedOperations)
            {
                if (!pathItem.Operations.TryGetValue(operationType, out var operation) || operation is null)
                {
                    continue;
                }

                var operationId = ResolveOperationId(operation, httpMethod, pathTemplate, usedOperationIds);
                var summary = FirstNonEmpty(operation.Summary, operation.OperationId, $"{httpMethod} {pathTemplate}");
                var description = FirstNonEmpty(operation.Description, summary);
                var tags = operation.Tags?
                    .Select(tag => tag.Name?.Trim())
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Select(tag => tag!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? [];

                var (parameterBindings, requestContentType) = ExtractParameterBindings(document, operation, warnings, operationId);
                var toolName = BuildToolName(operationId, usedToolNames);
                var displayName = Truncate(summary, MaxDisplayNameLength);

                operations.Add(new ApiToolOperation(
                    operationId,
                    httpMethod,
                    pathTemplate,
                    Truncate(summary, 500),
                    Truncate(description, MaxDescriptionLength),
                    tags,
                    parameterBindings,
                    toolName,
                    displayName,
                    requestContentType));
            }
        }

        return operations;
    }

    private static (List<ApiToolParameterBinding> Bindings, string ContentType) ExtractParameterBindings(
        OpenApiDocument document,
        OpenApiOperation operation,
        List<string> warnings,
        string operationId)
    {
        var bindings = new List<ApiToolParameterBinding>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contentType = ApiToolRequestContentTypes.Json;

        if (operation.Parameters is not null)
        {
            foreach (var parameter in operation.Parameters)
            {
                var resolved = ResolveParameter(document, parameter);
                if (resolved is null || string.IsNullOrWhiteSpace(resolved.Name))
                {
                    continue;
                }

                var location = MapParameterLocation(resolved.In);
                if (location is null)
                {
                    warnings.Add($"Operation '{operationId}' skipped unsupported parameter location '{resolved.In}'.");
                    continue;
                }

                AddBinding(
                    bindings,
                    usedNames,
                    resolved.Name,
                    FirstNonEmpty(resolved.Description, resolved.Name),
                    location,
                    resolved.Name,
                    resolved.Required,
                    resolved.Example,
                    resolved.Schema);
            }
        }

        if (operation.RequestBody is not null)
        {
            var requestBody = ResolveRequestBody(document, operation.RequestBody);
            contentType = AppendRequestBodyBindings(document, requestBody, bindings, usedNames, warnings, operationId);
        }

        if (bindings.Count > MaxParameters)
        {
            warnings.Add(
                $"Operation '{operationId}' has more than {MaxParameters} parameters; only the first {MaxParameters} were imported.");
            return (bindings.Take(MaxParameters).ToList(), contentType);
        }

        return (bindings, contentType);
    }

    private static string AppendRequestBodyBindings(
        OpenApiDocument document,
        OpenApiRequestBody? requestBody,
        List<ApiToolParameterBinding> bindings,
        HashSet<string> usedNames,
        List<string> warnings,
        string operationId)
    {
        var content = requestBody?.Content;
        if (content is null || content.Count == 0)
        {
            return ApiToolRequestContentTypes.Json;
        }

        var jsonMedia = FindMedia(content, ApiToolRequestContentTypes.Json);
        if (jsonMedia?.Schema is not null)
        {
            var schema = ResolveSchema(document, jsonMedia.Schema);
            if (schema is not null)
            {
                AppendBodyBindings(document, schema, bindings, usedNames, warnings, operationId, requestBody!.Required);
            }

            return ApiToolRequestContentTypes.Json;
        }

        var formMedia = FindMedia(content, ApiToolRequestContentTypes.FormUrlEncoded);
        if (formMedia?.Schema is not null)
        {
            var schema = ResolveSchema(document, formMedia.Schema);
            if (schema is not null)
            {
                AppendBodyBindings(document, schema, bindings, usedNames, warnings, operationId, requestBody!.Required);
            }

            return ApiToolRequestContentTypes.FormUrlEncoded;
        }

        var mediaType = content.Keys.FirstOrDefault() ?? "unknown";
        warnings.Add(
            $"Operation '{operationId}' request body uses '{mediaType}', which is not imported. Add the body fields on the tool if you need them.");
        return ApiToolRequestContentTypes.Json;
    }

    private static OpenApiMediaType? FindMedia(IDictionary<string, OpenApiMediaType> content, string mediaType)
        => content.FirstOrDefault(entry => string.Equals(entry.Key, mediaType, StringComparison.OrdinalIgnoreCase)).Value;

    private static void AppendBodyBindings(
        OpenApiDocument document,
        OpenApiSchema schema,
        List<ApiToolParameterBinding> bindings,
        HashSet<string> usedNames,
        List<string> warnings,
        string operationId,
        bool bodyRequired)
    {
        if (schema.Properties is null || schema.Properties.Count == 0)
        {
            if (IsJsonContainer(schema))
            {
                AddBinding(
                    bindings,
                    usedNames,
                    "body",
                    "Pass a JSON value for the request body.",
                    ApiToolParameterLocations.Body,
                    "*",
                    bodyRequired,
                    schema.Example,
                    schema);
                return;
            }

            if (schema.Type is null && schema.Reference is null)
            {
                warnings.Add($"Operation '{operationId}' has a JSON request body without resolvable properties.");
            }

            return;
        }

        var requiredFields = schema.Required?.ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var propertyEntry in schema.Properties)
        {
            if (string.IsNullOrWhiteSpace(propertyEntry.Key))
            {
                continue;
            }

            var propertySchema = ResolveSchema(document, propertyEntry.Value);
            var description = FirstNonEmpty(propertySchema?.Description, propertyEntry.Key);
            if (IsJsonContainer(propertySchema))
            {
                description = $"{description.Trim()} Pass a JSON value.".Trim();
            }

            AddBinding(
                bindings,
                usedNames,
                propertyEntry.Key,
                description,
                ApiToolParameterLocations.Body,
                propertyEntry.Key,
                requiredFields.Contains(propertyEntry.Key),
                propertySchema?.Example,
                propertySchema);
        }
    }

    private static bool IsJsonContainer(OpenApiSchema? schema)
    {
        if (schema is null)
        {
            return false;
        }

        var type = schema.Type?.Trim().ToLowerInvariant();
        return type is "object" or "array"
            || schema.Items is not null
            || schema.Properties?.Count > 0;
    }

    private static void AddBinding(
        List<ApiToolParameterBinding> bindings,
        HashSet<string> usedNames,
        string name,
        string description,
        string location,
        string sourceName,
        bool isRequired,
        object? example,
        OpenApiSchema? schema)
    {
        var normalizedName = SanitizeParameterName(name);
        if (!FunctionNamePattern.IsMatch(normalizedName))
        {
            normalizedName = $"param_{bindings.Count + 1}";
        }

        normalizedName = EnsureUniqueName(normalizedName, usedNames);
        usedNames.Add(normalizedName);

        bindings.Add(new ApiToolParameterBinding(
            normalizedName,
            Truncate(description, 500),
            location,
            sourceName,
            isRequired,
            ReadSchemaDefault(schema),
            FormatExample(example, schema),
            BuildBindingSchema(schema, location)));
    }

    private const int MaxSchemaDepth = 6;

    /// <summary>
    /// The binding's JSON schema, so the model sees a typed parameter. Path, query and header values
    /// travel as single strings, so only scalar types are kept there; a list or object would come
    /// back as JSON text in the URL. Body values keep their full shape.
    /// </summary>
    private static string BuildBindingSchema(OpenApiSchema? schema, string location)
    {
        var json = ToJsonSchema(schema, depth: 0, new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance));
        if (json is null)
        {
            return string.Empty;
        }

        if (!string.Equals(location, ApiToolParameterLocations.Body, StringComparison.OrdinalIgnoreCase)
            && json["type"]?.GetValue<string>() is not ("string" or "integer" or "number" or "boolean"))
        {
            return string.Empty;
        }

        return AiToolArgumentSchema.Normalize(json.ToJsonString());
    }

    private static JsonObject? ToJsonSchema(OpenApiSchema? schema, int depth, HashSet<OpenApiSchema> visiting)
    {
        if (schema is null)
        {
            return null;
        }

        // A recursive schema (a tree node that lists its children) ends in an open schema.
        if (depth > MaxSchemaDepth || !visiting.Add(schema))
        {
            return new JsonObject();
        }

        try
        {
            var result = new JsonObject();
            var type = schema.Type?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(type))
            {
                type = schema.Properties?.Count > 0 ? "object" : schema.Items is not null ? "array" : null;
            }

            if (type is not null)
            {
                result["type"] = type;
            }

            if (!string.IsNullOrWhiteSpace(schema.Format))
            {
                result["format"] = schema.Format.Trim();
            }

            if (depth > 0 && !string.IsNullOrWhiteSpace(schema.Description))
            {
                result["description"] = Truncate(schema.Description, 500);
            }

            var enumValues = schema.Enum?
                .Select(ToJsonValue)
                .Where(value => value is not null)
                .ToArray();
            if (enumValues is { Length: > 0 })
            {
                result["enum"] = new JsonArray(enumValues);
            }

            if (schema.Nullable)
            {
                result["nullable"] = true;
            }

            if (schema.Minimum is { } minimum) result["minimum"] = minimum;
            if (schema.Maximum is { } maximum) result["maximum"] = maximum;
            if (schema.MinLength is { } minLength) result["minLength"] = minLength;
            if (schema.MaxLength is { } maxLength) result["maxLength"] = maxLength;
            if (schema.MinItems is { } minItems) result["minItems"] = minItems;
            if (schema.MaxItems is { } maxItems) result["maxItems"] = maxItems;
            if (!string.IsNullOrWhiteSpace(schema.Pattern)) result["pattern"] = schema.Pattern;

            if (schema.Items is not null)
            {
                result["items"] = ToJsonSchema(schema.Items, depth + 1, visiting) ?? new JsonObject();
            }

            if (schema.Properties?.Count > 0)
            {
                var properties = new JsonObject();
                foreach (var (name, propertySchema) in schema.Properties)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        properties[name] = ToJsonSchema(propertySchema, depth + 1, visiting) ?? new JsonObject();
                    }
                }

                result["properties"] = properties;
                var required = schema.Required?.Where(name => schema.Properties.ContainsKey(name)).ToArray();
                if (required is { Length: > 0 })
                {
                    result["required"] = new JsonArray(required.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
                }
            }

            foreach (var (keyword, branches) in new[] { ("anyOf", schema.AnyOf), ("oneOf", schema.OneOf), ("allOf", schema.AllOf) })
            {
                if (branches?.Count > 0)
                {
                    result[keyword] = new JsonArray(branches
                        .Select(branch => (JsonNode?)(ToJsonSchema(branch, depth + 1, visiting) ?? new JsonObject()))
                        .ToArray());
                }
            }

            return result;
        }
        finally
        {
            visiting.Remove(schema);
        }
    }

    private static JsonNode? ToJsonValue(IOpenApiAny? value) => value switch
    {
        OpenApiString text => JsonValue.Create(text.Value),
        OpenApiBoolean boolean => JsonValue.Create(boolean.Value),
        OpenApiInteger integer => JsonValue.Create(integer.Value),
        OpenApiLong number => JsonValue.Create(number.Value),
        OpenApiDouble number => JsonValue.Create(number.Value),
        OpenApiFloat number => JsonValue.Create(number.Value),
        OpenApiDate date => JsonValue.Create(date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        OpenApiDateTime dateTime => JsonValue.Create(dateTime.Value.ToString("O", CultureInfo.InvariantCulture)),
        _ => null,
    };

    private static OpenApiParameter? ResolveParameter(OpenApiDocument document, OpenApiParameter parameter)
    {
        if (parameter.Reference is not null)
        {
            if (document.Components?.Parameters is not null
                && document.Components.Parameters.TryGetValue(parameter.Reference.Id, out var componentParameter))
            {
                return componentParameter;
            }

            return null;
        }

        return parameter;
    }

    private static OpenApiRequestBody? ResolveRequestBody(OpenApiDocument document, OpenApiRequestBody requestBody)
    {
        if (requestBody.Reference is not null)
        {
            if (document.Components?.RequestBodies is not null
                && document.Components.RequestBodies.TryGetValue(requestBody.Reference.Id, out var componentBody))
            {
                return componentBody;
            }

            return null;
        }

        return requestBody;
    }

    private static OpenApiSchema? ResolveSchema(OpenApiDocument document, OpenApiSchema? schema)
    {
        if (schema is null)
        {
            return null;
        }

        if (schema.Reference is not null)
        {
            if (document.Components?.Schemas is not null
                && document.Components.Schemas.TryGetValue(schema.Reference.Id, out var componentSchema))
            {
                return componentSchema;
            }

            return schema;
        }

        if (schema.AllOf?.Count > 0)
        {
            var mergedProperties = new Dictionary<string, OpenApiSchema>(StringComparer.OrdinalIgnoreCase);
            var mergedRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in schema.AllOf)
            {
                var resolved = ResolveSchema(document, entry);
                if (resolved?.Properties is null)
                {
                    continue;
                }

                foreach (var property in resolved.Properties)
                {
                    mergedProperties[property.Key] = property.Value;
                }

                if (resolved.Required is not null)
                {
                    foreach (var required in resolved.Required)
                    {
                        mergedRequired.Add(required);
                    }
                }
            }

            if (mergedProperties.Count > 0)
            {
                return new OpenApiSchema
                {
                    Type = "object",
                    Properties = mergedProperties,
                    Required = mergedRequired.ToHashSet(),
                };
            }
        }

        return schema;
    }

    private static string? MapParameterLocation(ParameterLocation? location)
        => location switch
        {
            ParameterLocation.Path => ApiToolParameterLocations.Path,
            ParameterLocation.Query => ApiToolParameterLocations.Query,
            ParameterLocation.Header => ApiToolParameterLocations.Header,
            _ => null,
        };

    private static string ResolveOperationId(
        OpenApiOperation operation,
        string httpMethod,
        string pathTemplate,
        HashSet<string> usedOperationIds)
    {
        var baseId = string.IsNullOrWhiteSpace(operation.OperationId)
            ? BuildOperationIdFromPath(httpMethod, pathTemplate)
            : operation.OperationId.Trim();

        return EnsureUniqueName(baseId, usedOperationIds);
    }

    private static string BuildOperationIdFromPath(string httpMethod, string pathTemplate)
    {
        var slug = pathTemplate.Trim('/');
        slug = slug.Replace("{", string.Empty).Replace("}", string.Empty);
        slug = OperationIdSanitizer.Replace(slug, "_").Trim('_');
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "root";
        }

        return $"{httpMethod.ToLowerInvariant()}_{slug}";
    }

    private static string BuildToolName(string operationId, HashSet<string> usedToolNames)
    {
        var candidate = SanitizeToolName(operationId);
        if (!FunctionNamePattern.IsMatch(candidate))
        {
            candidate = "api_operation";
        }

        return EnsureUniqueName(candidate, usedToolNames);
    }

    private static string SanitizeToolName(string value)
    {
        var normalized = OperationIdSanitizer.Replace(value.Trim(), "_").Trim('_');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "api_operation";
        }

        if (char.IsDigit(normalized[0]))
        {
            normalized = $"op_{normalized}";
        }

        return normalized.Length > 64 ? normalized[..64].Trim('_') : normalized;
    }

    private static string SanitizeParameterName(string value)
    {
        var normalized = OperationIdSanitizer.Replace(value.Trim(), "_").Trim('_');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "param";
        }

        if (char.IsDigit(normalized[0]))
        {
            normalized = $"p_{normalized}";
        }

        return normalized.Length > 64 ? normalized[..64].Trim('_') : normalized;
    }

    private static string EnsureUniqueName(string baseName, HashSet<string> usedNames)
    {
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        var index = 2;
        while (true)
        {
            var suffix = $"_{index}";
            var maxLength = Math.Max(1, 64 - suffix.Length);
            var candidate = $"{baseName[..Math.Min(baseName.Length, maxLength)]}{suffix}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }

            index++;
        }
    }

    private static string NormalizePathTemplate(string path)
    {
        var normalized = path.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return normalized;
    }

    private static string ReadSchemaDefault(OpenApiSchema? schema)
        => FormatOpenApiValue(schema?.Default);

    private static string FormatExample(object? example, OpenApiSchema? schema)
    {
        if (example is not null)
        {
            return FormatOpenApiValue(example);
        }

        if (schema?.Example is not null)
        {
            return FormatOpenApiValue(schema.Example);
        }

        return string.Empty;
    }

    private static string FormatOpenApiValue(object? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var formatted = value switch
        {
            OpenApiString text => text.Value,
            OpenApiPassword password => password.Value,
            OpenApiBoolean boolean => boolean.Value ? "true" : "false",
            OpenApiInteger integer => integer.Value.ToString(CultureInfo.InvariantCulture),
            OpenApiLong number => number.Value.ToString(CultureInfo.InvariantCulture),
            OpenApiDouble number => number.Value.ToString(CultureInfo.InvariantCulture),
            OpenApiFloat number => number.Value.ToString(CultureInfo.InvariantCulture),
            OpenApiNull => string.Empty,
            _ => value.ToString(),
        };

        return formatted?.Trim() ?? string.Empty;
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }
}
