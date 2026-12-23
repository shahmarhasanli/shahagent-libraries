using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace ShahAgent.Documents;

public static class KnowledgeUnicodeNormalizer
{
    private static readonly CompareInfo SearchCompare = CultureInfo.GetCultureInfo("az-Latn-AZ").CompareInfo;
    private static readonly UTF8Encoding Utf8Encoding = new(encoderShouldEmitUTF8Identifier: false);

    public static string SanitizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Normalize(NormalizationForm.FormC);
        var builder = new StringBuilder(normalized.Length);

        foreach (var character in normalized)
        {
            if (ShouldRemoveCharacter(character))
            {
                continue;
            }

            builder.Append(character);
        }

        return builder.ToString().Trim();
    }

    public static string SanitizeJsonDocument(string jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return string.Empty;
        }

        var decoded = DecodeUtf8Text(jsonText);
        var node = JsonNode.Parse(decoded)
            ?? throw new JsonException("JSON document is empty.");

        SanitizeJsonNode(node);

        return node.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
            WriteIndented = false,
        });
    }

    public static byte[] SanitizeJsonBytes(byte[] content)
    {
        if (content.Length == 0)
        {
            return content;
        }

        var jsonText = DecodeUtf8Text(Utf8Encoding.GetString(content));
        var sanitized = SanitizeJsonDocument(jsonText);
        return Utf8Encoding.GetBytes(sanitized);
    }

    public static string DecodeUtf8Text(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text[0] == '\uFEFF' ? text[1..] : text;
    }

    public static bool Equals(string? fieldValue, string? searchTerm)
        => SearchCompare.Compare(
            fieldValue ?? string.Empty,
            NormalizeSearchTerm(searchTerm),
            CompareOptions.IgnoreCase) == 0;

    public static bool Contains(string? fieldValue, string? searchTerm)
    {
        if (string.IsNullOrWhiteSpace(fieldValue) || string.IsNullOrWhiteSpace(searchTerm))
        {
            return false;
        }

        return SearchCompare.IndexOf(
            fieldValue,
            NormalizeSearchTerm(searchTerm),
            CompareOptions.IgnoreCase) >= 0;
    }

    public static bool StartsWith(string? fieldValue, string? searchTerm)
    {
        if (string.IsNullOrWhiteSpace(fieldValue) || string.IsNullOrWhiteSpace(searchTerm))
        {
            return false;
        }

        return SearchCompare.IsPrefix(
            fieldValue,
            NormalizeSearchTerm(searchTerm),
            CompareOptions.IgnoreCase);
    }

    public static bool EndsWith(string? fieldValue, string? searchTerm)
    {
        if (string.IsNullOrWhiteSpace(fieldValue) || string.IsNullOrWhiteSpace(searchTerm))
        {
            return false;
        }

        return SearchCompare.IsSuffix(
            fieldValue,
            NormalizeSearchTerm(searchTerm),
            CompareOptions.IgnoreCase);
    }

    public static int CompareSortValues(string? left, string? right)
        => SearchCompare.Compare(
            left ?? string.Empty,
            right ?? string.Empty,
            CompareOptions.IgnoreCase);

    public static string NormalizeSearchTerm(string? value) => SanitizeText(value);

    private static void SanitizeJsonNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                foreach (var property in jsonObject.ToList())
                {
                    if (property.Value is JsonValue { } jsonValue
                        && jsonValue.TryGetValue(out string? stringValue))
                    {
                        jsonObject[property.Key] = SanitizeText(stringValue);
                    }
                    else
                    {
                        SanitizeJsonNode(property.Value);
                    }
                }

                break;

            case JsonArray jsonArray:
                for (var index = 0; index < jsonArray.Count; index++)
                {
                    if (jsonArray[index] is JsonValue { } jsonValue
                        && jsonValue.TryGetValue(out string? stringValue))
                    {
                        jsonArray[index] = SanitizeText(stringValue);
                    }
                    else
                    {
                        SanitizeJsonNode(jsonArray[index]);
                    }
                }

                break;
        }
    }

    private static bool ShouldRemoveCharacter(char character)
        => character switch
        {
            '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00AD' => true,
            _ when char.GetUnicodeCategory(character) == UnicodeCategory.Format => true,
            _ when char.GetUnicodeCategory(character) == UnicodeCategory.Control => true,
            _ => false,
        };
}
