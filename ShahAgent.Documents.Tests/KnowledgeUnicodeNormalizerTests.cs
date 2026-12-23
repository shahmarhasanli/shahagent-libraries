using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Documents.Tests;

public sealed class KnowledgeUnicodeNormalizerTests
{
    [Fact]
    public void Contains_MatchesAzerbaijaniCapitalIWithAsciiSearchTerm()
    {
        const string storedValue = "MAGİSTRATURA";

        Assert.True(KnowledgeUnicodeNormalizer.Contains(storedValue, "mag"));
        Assert.True(KnowledgeUnicodeNormalizer.Contains(storedValue, "magi"));
        Assert.True(KnowledgeUnicodeNormalizer.Contains(storedValue, "magistratura"));
    }

    [Fact]
    public void NormalizeSearchTerm_RemovesZeroWidthCharacters()
    {
        const string value = "mag\u200Bistratura";

        var normalized = KnowledgeUnicodeNormalizer.NormalizeSearchTerm(value);

        Assert.Equal("magistratura", normalized);
    }

    [Fact]
    public void SanitizeJsonDocument_NormalizesStringValues()
    {
        const string json = """
            {
              "items": [
                { "category": "MAG\u200BİSTRATURA" }
              ]
            }
            """;

        var sanitized = KnowledgeUnicodeNormalizer.SanitizeJsonDocument(json);
        using var document = System.Text.Json.JsonDocument.Parse(sanitized);
        var category = document.RootElement.GetProperty("items")[0].GetProperty("category").GetString();

        Assert.Equal("MAGİSTRATURA", category);
        Assert.True(KnowledgeUnicodeNormalizer.Contains(category, "magi"));
    }
}
