using System.Globalization;
using System.Text;

namespace ShahAgent.Documents;

/// <summary>
/// Text helpers shared by the retrieval stages: whitespace normalisation, tokenisation, a small stop list and the
/// heuristic intent gate. Everything here is culture-neutral so Azerbaijani, Turkish and English input behave alike.
/// </summary>
public static class KnowledgeQueryText
{
    public const int DefaultKeywordTermCount = 3;
    private const int MinTermLength = 3;

    /// <summary>Greetings, acknowledgements and filler that never warrant a knowledge lookup on their own.</summary>
    private static readonly HashSet<string> SocialTokens = new(StringComparer.Ordinal)
    {
        // English
        "hi", "hello", "hey", "thanks", "thank", "you", "ok", "okay", "yes", "no", "bye", "good", "morning", "evening", "afternoon", "night", "please", "sure", "great", "fine", "cool", "yep", "nope", "welcome",
        // Azerbaijani
        "salam", "sagol", "sağol", "təşəkkür", "tesekkur", "təşəkkürlər", "bəli", "beli", "xeyr", "yox", "hə", "he", "tamam", "oldu", "sabahınız", "axşamınız", "xeyir", "zəhmət", "olmasa", "çox", "cox", "yaxşı", "yaxsi",
        // Turkish
        "merhaba", "selam", "teşekkürler", "tesekkurler", "teşekkür", "sağ", "ol", "evet", "hayır", "hayir", "peki", "günaydın", "gunaydin", "iyi", "günler", "akşamlar", "geceler", "lütfen", "lutfen", "harika", "güzel", "guzel",
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        // English
        "the", "and", "for", "are", "but", "not", "you", "all", "any", "can", "had", "her", "was", "one", "our", "out", "has", "his", "how", "its", "may", "new", "now", "old", "see", "two", "way", "who", "did", "get", "let", "say", "she", "too", "use", "with", "that", "this", "from", "have", "what", "when", "where", "which", "will", "would", "could", "should", "about", "there", "their", "they", "them", "then", "than", "into", "your", "does", "much", "many", "some", "want", "need", "know", "like", "just", "also", "please", "tell", "give", "show",
        // Azerbaijani
        "və", "ve", "ilə", "ile", "üçün", "ucun", "bir", "bu", "o", "mən", "men", "sən", "sen", "biz", "siz", "onlar", "nə", "ne", "necə", "nece", "hansı", "hansi", "harada", "haçan", "niyə", "niye", "amma", "lakin", "ki", "da", "də", "de", "var", "yox", "olan", "edir", "etmək", "etmek", "istəyirəm", "isteyirem", "zəhmət", "olmasa", "mümkün", "mumkun", "haqqında", "haqqinda", "barədə", "barede",
        // Turkish
        "ve", "ile", "için", "icin", "bir", "bu", "şu", "su", "ben", "sen", "biz", "siz", "onlar", "ne", "nasıl", "nasil", "hangi", "nerede", "neden", "niçin", "ama", "fakat", "ki", "da", "de", "var", "yok", "olan", "ediyor", "etmek", "istiyorum", "lütfen", "lutfen", "mümkün", "mumkun", "hakkında", "hakkinda", "mı", "mi", "mu", "mü",
    };

    /// <summary>Collapses all whitespace runs to a single space and trims.</summary>
    public static string NormalizeWhitespace(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(content.Length);
        var pendingSpace = false;
        foreach (var character in content.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>Lower-cased letter/digit runs, in order of appearance.</summary>
    public static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var current = new StringBuilder();
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(char.ToLowerInvariant(character));
                continue;
            }

            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>
    /// True when the message is too short or too social to be a knowledge question ("ok", "thanks a lot", "hi there").
    /// Conservative on purpose: anything with a real content word runs retrieval.
    /// </summary>
    public static bool IsSocialOrTrivial(string? query)
    {
        var tokens = Tokenize(query);
        if (tokens.Count == 0)
        {
            return true;
        }

        if (tokens.Count > 4)
        {
            return false;
        }

        return tokens.All(token => token.Length <= 1 || SocialTokens.Contains(token) || StopWords.Contains(token));
    }

    /// <summary>
    /// The most specific terms of a query for lexical matching: stop words and short tokens removed, duplicates
    /// collapsed, numbers and longer words first (they discriminate better in a LIKE scan).
    /// </summary>
    public static List<string> ExtractKeywordTerms(string? query, int maxTerms = DefaultKeywordTermCount)
    {
        if (maxTerms <= 0)
        {
            return [];
        }

        return Tokenize(query)
            .Where(token => token.Length >= MinTermLength && !StopWords.Contains(token) && !SocialTokens.Contains(token))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(token => token.Any(char.IsDigit) ? 1 : 0)
            .ThenByDescending(token => token.Length)
            .Take(maxTerms)
            .ToList();
    }

    /// <summary>Cuts text to <paramref name="maxChars"/> at the last word boundary, appending an ellipsis.</summary>
    public static string TruncateAtWordBoundary(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        // Leave one character for the ellipsis so the result never exceeds maxChars.
        var limit = Math.Max(1, maxChars - 1);
        var cut = text.LastIndexOf(' ', Math.Min(limit, text.Length - 1));
        if (cut < limit / 2)
        {
            cut = limit;
        }

        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>Case-insensitive count of <paramref name="term"/> occurrences in <paramref name="text"/>.</summary>
    public static int CountOccurrences(string text, string term)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(term))
        {
            return 0;
        }

        var count = 0;
        var index = 0;
        var comparison = CompareInfo.GetCompareInfo(CultureInfo.InvariantCulture.Name);
        while ((index = comparison.IndexOf(text, term, index, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace)) >= 0)
        {
            count++;
            index += term.Length;
        }

        return count;
    }
}
