using System.Text.Encodings.Web;
using System.Text.Json;

namespace ShahAgent.Agents;

/// <summary>
/// Error categories for AI tool results. The category tells the model how to recover:
/// retry, fix its input, or explain the outcome to the user.
/// </summary>
public static class AiToolErrorCategory
{
    /// <summary>Temporary failure (timeout, provider down, rate limit). One retry may work.</summary>
    public const string Transient = "transient";

    /// <summary>Bad input or unknown identifier. Fix the arguments; repeating them will fail again.</summary>
    public const string Validation = "validation";

    /// <summary>A business rule says no. Do not retry; explain it to the user.</summary>
    public const string Business = "business";

    /// <summary>A prerequisite is missing or the action is not allowed here. Do not retry as is.</summary>
    public const string Permission = "permission";
}

/// <summary>
/// One JSON shape for every failed AI tool call:
/// <c>{ error: true, errorCategory, isRetryable, message, customerMessage, reasonCode, ...extra }</c>.
/// A query that finds nothing is a normal result, not an error.
/// </summary>
public static class AiToolError
{
    /// <summary>How tool results are written: camelCase properties, and letters of every language left readable.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <param name="message">For the model: what went wrong and what to do next.</param>
    /// <param name="customerMessage">Text the model may pass on to the person it is talking to.</param>
    /// <param name="reasonCode">Stable code for logs and tests.</param>
    /// <param name="extra">More fields for this tool; they cannot replace the shared ones.</param>
    public static string Serialize(
        string category,
        string message,
        bool isRetryable = false,
        string? customerMessage = null,
        string? reasonCode = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                payload[key] = value;
            }
        }

        // Set last so tool-specific fields can't overwrite the shared ones.
        payload["error"] = true;
        payload["errorCategory"] = category;
        payload["isRetryable"] = isRetryable;
        payload["message"] = message;
        payload["customerMessage"] = customerMessage;
        payload["reasonCode"] = reasonCode;
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    /// <summary>Reads the category and reason code back from a tool result. Null for text in another format.</summary>
    internal static (string? Category, string? ReasonCode) ReadCodes(string result)
    {
        try
        {
            using var json = JsonDocument.Parse(result);
            return (Read("errorCategory"), Read("reasonCode"));

            string? Read(string name)
                => json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null;
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>The error category for an HTTP status code from a service the tool called.</summary>
    public static (string Category, bool IsRetryable) CategorizeStatus(int statusCode) => statusCode switch
    {
        400 or 404 or 422 => (AiToolErrorCategory.Validation, false),
        401 or 403 => (AiToolErrorCategory.Permission, false),
        408 or 429 => (AiToolErrorCategory.Transient, true),
        >= 500 => (AiToolErrorCategory.Transient, true),
        _ => (AiToolErrorCategory.Business, false),
    };
}
