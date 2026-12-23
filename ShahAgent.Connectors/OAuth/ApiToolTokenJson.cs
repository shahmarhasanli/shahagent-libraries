using System.Globalization;
using System.Text.Json;

namespace ShahAgent.Connectors;

/// <summary>Reads the answer of a sign-in server.</summary>
public static class ApiToolTokenJson
{
    public static string? ReadAccessToken(JsonElement root)
        => ReadString(root, "access_token");

    public static string? ReadRefreshToken(JsonElement root)
        => ReadString(root, "refresh_token");

    public static DateTimeOffset? ReadExpiresAt(JsonElement root, DateTimeOffset now)
    {
        if (!root.TryGetProperty("expires_in", out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numericSeconds))
        {
            return now.AddSeconds(numericSeconds);
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stringSeconds))
        {
            return now.AddSeconds(stringSeconds);
        }

        return null;
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
