using Microsoft.ML.Tokenizers;

namespace ShahAgent.Documents;

/// <summary>
/// Measures knowledge-base text in tokens, using the same encoding as the embedding model
/// (<c>cl100k_base</c>, used by OpenAI's text-embedding-3 models). Chunk sizes and the retrieval context budget are
/// expressed in tokens because model limits and cost are, and because a character count means very different amounts
/// of text in English, Azerbaijani/Turkish and Cyrillic scripts.
/// </summary>
/// <remarks>
/// The vocabulary ships inside the Microsoft.ML.Tokenizers.Data.Cl100kBase package, so nothing is downloaded at
/// runtime. The tokenizer is immutable after creation and safe to share across threads.
/// </remarks>
public static class KnowledgeTokenCounter
{
    public const string EncodingName = "cl100k_base";

    private static readonly Lazy<Tokenizer> SharedTokenizer = new(
        () => TiktokenTokenizer.CreateForEncoding(EncodingName),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static int CountTokens(string? text)
        => string.IsNullOrEmpty(text) ? 0 : SharedTokenizer.Value.CountTokens(text);

    /// <summary>
    /// Length (in characters) of the longest prefix of <paramref name="text"/> that fits in
    /// <paramref name="maxTokens"/> tokens. The cut always falls on a token boundary.
    /// </summary>
    public static int GetPrefixLengthWithinTokens(string text, int maxTokens)
    {
        if (string.IsNullOrEmpty(text) || maxTokens <= 0)
        {
            return 0;
        }

        var index = SharedTokenizer.Value.GetIndexByTokenCount(text, maxTokens, out _, out _);
        return Math.Clamp(index, 0, text.Length);
    }

    /// <summary>
    /// Cuts <paramref name="text"/> to at most <paramref name="maxTokens"/> tokens, preferring the last whitespace in
    /// the kept part so words stay whole. Returns the text unchanged when it already fits.
    /// </summary>
    public static string TruncateToTokens(string text, int maxTokens)
    {
        if (string.IsNullOrEmpty(text) || CountTokens(text) <= maxTokens)
        {
            return text ?? string.Empty;
        }

        // Leave one token for the ellipsis so the result never exceeds maxTokens.
        var cut = GetPrefixLengthWithinTokens(text, Math.Max(1, maxTokens - 1));
        if (cut <= 0)
        {
            return string.Empty;
        }

        var lastSpace = text.LastIndexOf(' ', Math.Max(0, cut - 1), cut);
        if (lastSpace > cut / 2)
        {
            cut = lastSpace;
        }

        return text[..cut].TrimEnd() + "…";
    }
}
