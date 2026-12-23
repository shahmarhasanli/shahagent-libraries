using System.Text.Json;

namespace ShahAgent.Connectors;

public static class McpToolResultNormalizer
{
    public static string Normalize(JsonElement result)
    {
        if (result.TryGetProperty("isError", out var isErrorElement)
            && isErrorElement.ValueKind == JsonValueKind.True)
        {
            return ExtractTextContent(result);
        }

        if (result.TryGetProperty("structuredContent", out var structuredContent))
        {
            return structuredContent.GetRawText();
        }

        return ExtractTextContent(result);
    }

    private static string ExtractTextContent(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var contentElement) || contentElement.ValueKind != JsonValueKind.Array)
        {
            return result.GetRawText();
        }

        var parts = new List<string>();
        foreach (var item in contentElement.EnumerateArray())
        {
            if (item.TryGetProperty("type", out var typeElement)
                && string.Equals(typeElement.GetString(), "text", StringComparison.OrdinalIgnoreCase)
                && item.TryGetProperty("text", out var textElement))
            {
                var text = textElement.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text);
                }
            }
        }

        return parts.Count == 0 ? result.GetRawText() : string.Join("\n", parts);
    }
}

public static class McpInputSchemaMapper
{
    public const int MaxParameters = 50;

    public static IReadOnlyList<McpToolParameterDefinition> MapParameters(JsonElement? inputSchema)
    {
        if (inputSchema is null || inputSchema.Value.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var schema = inputSchema.Value;
        if (!schema.TryGetProperty("properties", out var propertiesElement)
            || propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (schema.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in requiredElement.EnumerateArray())
            {
                var name = item.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    required.Add(name);
                }
            }
        }

        var parameters = new List<McpToolParameterDefinition>();
        foreach (var property in propertiesElement.EnumerateObject())
        {
            var description = property.Value.TryGetProperty("description", out var descriptionElement)
                ? descriptionElement.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            var defaultValue = property.Value.TryGetProperty("default", out var defaultElement)
                ? defaultElement.ToString()
                : string.Empty;

            parameters.Add(new McpToolParameterDefinition(
                property.Name,
                description,
                required.Contains(property.Name),
                defaultValue,
                string.Empty));

            if (parameters.Count >= MaxParameters)
            {
                break;
            }
        }

        return parameters;
    }

    /// <summary>
    /// Builds the <c>tools/call</c> arguments. Values arrive as text, so each one is converted back
    /// to the type the tool's <paramref name="inputSchema"/> declares: a server that validates its
    /// input rejects <c>"5"</c> where it asked for an integer.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> BuildArguments(
        IReadOnlyList<McpToolParameterDefinition> parameters,
        IReadOnlyDictionary<string, string?> argumentValues,
        JsonElement? inputSchema = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            var propertySchema = AiToolArgumentSchema.FindProperty(inputSchema, parameter.Name);
            if (argumentValues.TryGetValue(parameter.Name, out var rawValue))
            {
                if (propertySchema is null)
                {
                    result[parameter.Name] = rawValue;
                    continue;
                }

                var (provided, value) = AiToolArgumentSchema.Coerce(rawValue, propertySchema);
                if (provided)
                {
                    result[parameter.Name] = value;
                    continue;
                }
            }

            if (propertySchema is { } schema
                && schema.TryGetProperty("default", out var schemaDefault)
                && schemaDefault.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                result[parameter.Name] = schemaDefault.Clone();
            }
            else if (!string.IsNullOrWhiteSpace(parameter.DefaultValue))
            {
                result[parameter.Name] = parameter.DefaultValue;
            }
        }

        return result;
    }

    public static string ComputeSchemaHash(JsonElement? inputSchema)
        => McpToolSchemaFingerprint.Compute(inputSchema);
}

/// <summary>
/// A stable fingerprint of a tool's input schema. Property order and whitespace are ignored, so only a
/// change the model would notice (a new, renamed or retyped argument) counts as a change.
/// </summary>
public static class McpToolSchemaFingerprint
{
    public const string Prefix = "sha256:";

    public static string Compute(JsonElement? inputSchema)
    {
        var canonical = inputSchema is { } schema && schema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            ? Canonicalize(schema)
            : "null";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return Prefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Canonicalize(JsonElement element)
    {
        var builder = new System.Text.StringBuilder();
        Write(element, builder);
        return builder.ToString();
    }

    private static void Write(JsonElement element, System.Text.StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    builder.Append(JsonSerializer.Serialize(property.Name)).Append(':');
                    Write(property.Value, builder);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) builder.Append(',');
                    firstItem = false;
                    Write(item, builder);
                }

                builder.Append(']');
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }
}
