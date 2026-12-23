using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShahAgent.Agents;

/// <summary>Checks a tool call's arguments against the tool's JSON schema before the call.</summary>
public static class AiToolArgumentCheck
{
    /// <summary>
    /// Checks arguments against a function's schema before the call: required arguments present and
    /// not null, no unknown arguments, and the top-level JSON type of each value. Null when they fit.
    /// </summary>
    public static string? Check(JsonObject schema, JsonObject arguments)
    {
        var properties = schema["properties"] as JsonObject ?? [];
        var problems = new List<string>();
        foreach (var name in arguments.Select(pair => pair.Key))
        {
            if (!properties.ContainsKey(name))
            {
                problems.Add($"{name} is not an argument of this tool");
            }
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var name in required.Select(item => item?.GetValue<string>()).OfType<string>())
            {
                if (arguments[name] is null)
                {
                    problems.Add($"{name} is required");
                }
            }
        }

        foreach (var (name, value) in arguments)
        {
            if (value is null || properties[name] is not JsonObject property || !TryGetTypes(property, out var types))
            {
                continue;
            }

            if (!types.Any(type => Fits(value, type)))
            {
                problems.Add($"{name} must be {string.Join(" or ", types)}");
            }
        }

        return problems.Count == 0 ? null : "Invalid arguments: " + string.Join("; ", problems) + ".";
    }

    private static bool TryGetTypes(JsonObject property, out IReadOnlyList<string> types)
    {
        types = property["type"] switch
        {
            JsonValue value when value.TryGetValue<string>(out var single) => [single],
            JsonArray many => many.Select(item => item?.GetValue<string>()).OfType<string>().ToList(),
            _ => [],
        };
        return types.Count > 0;
    }

    private static bool Fits(JsonNode value, string type)
    {
        var kind = value.GetValueKind();
        return type switch
        {
            "string" => kind == JsonValueKind.String,
            "integer" => kind == JsonValueKind.Number && value.GetValue<decimal>() % 1 == 0,
            "number" => kind == JsonValueKind.Number,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            "null" => kind == JsonValueKind.Null,
            _ => true,
        };
    }
}
