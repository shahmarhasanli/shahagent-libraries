using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShahAgent.Connectors;

/// <summary>
/// Typed parameter schemas for tools whose shape is only known at runtime (MCP and API tools).
/// Without one a parameter is offered to the model as a bare string, so it cannot pass a number,
/// a list or an object the way the remote end expects; and the text it sends back has to be turned
/// into the JSON value the schema asked for before it goes over the wire.
/// </summary>
public static class AiToolArgumentSchema
{
    /// <summary>Above this size a parameter schema is dropped and the parameter falls back to a string.</summary>
    public const int MaxSchemaLength = 16_000;

    private const int MaxDepth = 8;

    /// <summary>
    /// Only keywords every chat provider understands are kept. Extras such as
    /// <c>additionalProperties</c> or <c>$schema</c> add nothing in non-strict tool calling and some
    /// OpenAI-compatible endpoints (Gemini among them) reject the whole request over them.
    /// </summary>
    private static readonly HashSet<string> AllowedKeywords = new(StringComparer.Ordinal)
    {
        "type", "description", "enum", "items", "properties", "required", "format", "title", "nullable",
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "minLength", "maxLength", "pattern",
        "minItems", "maxItems", "anyOf", "oneOf", "allOf", "const",
    };

    /// <summary>
    /// Builds the schema of one property of an object schema (an MCP tool's <c>inputSchema</c>),
    /// inlining local <c>$ref</c>s against that root. Returns null when there is nothing usable.
    /// </summary>
    public static JsonElement? ForProperty(JsonElement? objectSchema, string propertyName, string? description)
    {
        var property = FindProperty(objectSchema, propertyName);
        if (property is null)
        {
            return null;
        }

        var root = JsonNode.Parse(objectSchema!.Value.GetRawText());
        var node = Sanitize(JsonNode.Parse(property.Value.GetRawText()), root, depth: 0);
        return Describe(node as JsonObject, description);
    }

    /// <summary>Parses a stored parameter schema (an API tool binding's), or null when it is missing or invalid.</summary>
    public static JsonElement? Parse(string? schemaJson, string? description)
    {
        var node = TryParseObject(schemaJson);
        return node is null ? null : Describe(Sanitize(node, node, depth: 0) as JsonObject, description);
    }

    /// <summary>
    /// Returns the schema as normalized JSON text fit to store, or an empty string when it is not a
    /// JSON object or is too large to be worth offering to the model.
    /// </summary>
    public static string Normalize(string? schemaJson)
    {
        var node = TryParseObject(schemaJson);
        if (node is null)
        {
            return string.Empty;
        }

        var text = Sanitize(node, node, depth: 0)?.ToJsonString() ?? string.Empty;
        return text.Length is > 2 and <= MaxSchemaLength ? text : string.Empty;
    }

    /// <summary>Parses stored schema text into an element for <see cref="Coerce"/>, or null when there is none.</summary>
    public static JsonElement? ParseElement(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(schemaJson);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text form of a coerced value for places that only carry text (a URL, a header): strings
    /// as they are, anything else as JSON, so a boolean reads <c>true</c> rather than .NET's <c>True</c>.
    /// </summary>
    public static string ToText(JsonNode? value)
        => value switch
        {
            null => string.Empty,
            JsonValue text when text.GetValueKind() == JsonValueKind.String => text.GetValue<string>(),
            _ => value.ToJsonString(),
        };

    public static JsonElement? FindProperty(JsonElement? objectSchema, string propertyName)
    {
        if (objectSchema is not { ValueKind: JsonValueKind.Object } schema
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (properties.TryGetProperty(propertyName, out var exact) && exact.ValueKind == JsonValueKind.Object)
        {
            return exact;
        }

        foreach (var candidate in properties.EnumerateObject())
        {
            if (string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && candidate.Value.ValueKind == JsonValueKind.Object)
            {
                return candidate.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Turns an argument back into the JSON value its schema asks for. Connectors hand tool
    /// arguments over as text (a number arrives as "5", a list as its JSON), so a parameter typed
    /// anything but string is parsed again. Text that does not fit the schema is passed through
    /// unchanged and left for the remote end to reject with a message the model can act on.
    /// </summary>
    /// <returns>
    /// <c>Provided: false</c> when an optional non-string parameter came back blank, so the caller
    /// can leave it out instead of sending an empty string where a number or list belongs.
    /// </returns>
    public static (bool Provided, JsonNode? Value) Coerce(string? rawValue, JsonElement? propertySchema)
    {
        if (rawValue is null)
        {
            return (true, null);
        }

        var types = AllowedTypes(propertySchema);
        if (types.Count == 0 || types.Contains("string") && types.Count == 1)
        {
            return (true, JsonValue.Create(rawValue));
        }

        var trimmed = rawValue.Trim();
        if (trimmed.Length == 0)
        {
            return types.Contains("string") ? (true, JsonValue.Create(rawValue)) : (false, null);
        }

        if (types.Contains("boolean") && bool.TryParse(trimmed, out var boolean))
        {
            return (true, JsonValue.Create(boolean));
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(trimmed);
        }
        catch (JsonException)
        {
            return (true, JsonValue.Create(rawValue));
        }

        if (parsed is null)
        {
            return types.Contains("null") ? (true, null) : (true, JsonValue.Create(rawValue));
        }

        return Matches(parsed, types) ? (true, parsed) : (true, JsonValue.Create(rawValue));
    }

    /// <summary>The JSON types a schema accepts, read from <c>type</c>, <c>enum</c> and any <c>anyOf</c>/<c>oneOf</c> branches.</summary>
    public static IReadOnlySet<string> AllowedTypes(JsonElement? schema)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (schema is { ValueKind: JsonValueKind.Object } value)
        {
            CollectTypes(value, types, depth: 0);
        }

        return types;
    }

    private static void CollectTypes(JsonElement schema, HashSet<string> types, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
            {
                types.Add(type.GetString()!);
            }
            else if (type.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in type.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
                {
                    types.Add(item.GetString()!);
                }
            }
        }
        else if (schema.TryGetProperty("properties", out _))
        {
            types.Add("object");
        }
        else if (schema.TryGetProperty("items", out _))
        {
            types.Add("array");
        }
        else if (schema.TryGetProperty("enum", out var enumValues) && enumValues.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in enumValues.EnumerateArray())
            {
                types.Add(item.ValueKind switch
                {
                    JsonValueKind.Number => "number",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    JsonValueKind.Null => "null",
                    JsonValueKind.Array => "array",
                    JsonValueKind.Object => "object",
                    _ => "string",
                });
            }
        }

        if (schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True)
        {
            types.Add("null");
        }

        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
            {
                foreach (var branch in branches.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                {
                    CollectTypes(branch, types, depth + 1);
                }
            }
        }
    }

    private static bool Matches(JsonNode node, IReadOnlySet<string> types) => node switch
    {
        JsonObject => types.Contains("object"),
        JsonArray => types.Contains("array"),
        JsonValue value when value.GetValueKind() == JsonValueKind.Number =>
            types.Contains("number") || types.Contains("integer") && IsIntegral(value),
        JsonValue value when value.GetValueKind() is JsonValueKind.True or JsonValueKind.False => types.Contains("boolean"),
        JsonValue value when value.GetValueKind() == JsonValueKind.String => types.Contains("string"),
        _ => false,
    };

    private static bool IsIntegral(JsonValue value)
        => decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && decimal.Truncate(number) == number;

    private static JsonElement? Describe(JsonObject? schema, string? description)
    {
        if (schema is null || schema.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            // The owner can reword a parameter's description; the schema is what the model reads.
            schema["description"] = description.Trim();
        }

        var text = schema.ToJsonString();
        if (text.Length > MaxSchemaLength)
        {
            return null;
        }

        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static JsonObject? TryParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies a schema keeping only <see cref="AllowedKeywords"/>, with local <c>$ref</c>s
    /// (<c>#/$defs/…</c>, <c>#/definitions/…</c>) inlined from <paramref name="root"/>. Recursive or
    /// unresolvable references become an empty schema, which accepts any value.
    /// </summary>
    private static JsonNode? Sanitize(JsonNode? node, JsonNode? root, int depth)
    {
        if (node is not JsonObject schema)
        {
            return node?.DeepClone();
        }

        if (depth > MaxDepth)
        {
            return new JsonObject();
        }

        if (schema["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var pointer))
        {
            var target = ResolvePointer(root, pointer);
            var resolved = target is null ? new JsonObject() : Sanitize(target, root, depth + 1) as JsonObject ?? new JsonObject();
            if (schema["description"] is JsonValue ownDescription)
            {
                resolved["description"] = ownDescription.DeepClone();
            }

            return resolved;
        }

        var result = new JsonObject();
        foreach (var (key, value) in schema)
        {
            if (!AllowedKeywords.Contains(key) || value is null)
            {
                continue;
            }

            switch (key)
            {
                case "properties" when value is JsonObject properties:
                    var copiedProperties = new JsonObject();
                    foreach (var (name, propertySchema) in properties)
                    {
                        copiedProperties[name] = Sanitize(propertySchema, root, depth + 1) ?? new JsonObject();
                    }

                    result[key] = copiedProperties;
                    break;
                case "items":
                    result[key] = Sanitize(value, root, depth + 1);
                    break;
                case "anyOf" or "oneOf" or "allOf" when value is JsonArray branches:
                    result[key] = new JsonArray(branches.Select(branch => Sanitize(branch, root, depth + 1)).ToArray());
                    break;
                default:
                    result[key] = value.DeepClone();
                    break;
            }
        }

        return result;
    }

    private static JsonNode? ResolvePointer(JsonNode? root, string pointer)
    {
        if (root is null || !pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? current = root;
        foreach (var rawSegment in pointer[2..].Split('/'))
        {
            var segment = Uri.UnescapeDataString(rawSegment).Replace("~1", "/").Replace("~0", "~");
            current = current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next) ? next : null;
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }
}
