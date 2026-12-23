using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Agents;

/// <summary>
/// Stores a tool call's arguments as a flat name → text map and hashes them, so an approved call
/// can be replayed with exactly the arguments the approver saw. Every value is kept as text.
/// The text and the hash are stored with saved approvals, so neither may ever change for the same arguments.
/// </summary>
public static class AiToolCallArguments
{
    public static IReadOnlyDictionary<string, string> Normalize(IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            if (string.IsNullOrWhiteSpace(name) || value is null || value is CancellationToken)
            {
                continue;
            }

            var text = ToText(value);
            if (text is not null)
            {
                result[name.Trim()] = text;
            }
        }

        return result;
    }

    public static string ToJson(IReadOnlyDictionary<string, string> arguments)
        => JsonSerializer.Serialize(arguments);

    public static IReadOnlyDictionary<string, string> FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new SortedDictionary<string, string>(StringComparer.Ordinal);
        }

        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        return new SortedDictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    /// <summary>SHA-256 (hex) of the arguments, independent of order and of name casing.</summary>
    public static string Hash(IReadOnlyDictionary<string, string> arguments)
    {
        var canonical = arguments
            .Select(pair => new KeyValuePair<string, string>(pair.Key.ToLowerInvariant(), pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(canonical)));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string Hash(IEnumerable<KeyValuePair<string, object?>> arguments) => Hash(Normalize(arguments));

    private static string? ToText(object value)
        => value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement element => element.GetRawText(),
            bool boolean => boolean ? "true" : "false",
            IFormattable formattable when value.GetType().IsPrimitive || value is decimal || value is Guid
                => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => JsonSerializer.Serialize(value),
        };
}

/// <summary>
/// A one-time pass for one approved call: the check before the tool lets exactly this function and argument hash
/// through once, then the pass is spent.
/// </summary>
public sealed class AiApprovedToolCall(Guid actionId, string functionId, string argumentsHash)
{
    private int _used;

    public Guid ActionId { get; } = actionId;
    public string FunctionId { get; } = functionId;
    public string ArgumentsHash { get; } = argumentsHash;
    public bool IsUsed => Volatile.Read(ref _used) == 1;

    /// <summary>True (once) when this call matches the pass.</summary>
    public bool TryUse(string? functionId, IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        if (IsUsed
            || !string.Equals(functionId, FunctionId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(AiToolCallArguments.Hash(arguments), ArgumentsHash, StringComparison.Ordinal))
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _used, 1, 0) == 0;
    }
}
