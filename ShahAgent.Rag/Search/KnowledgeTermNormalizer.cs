using System.Text;

namespace ShahAgent.Rag;

/// <summary>
/// Expands one lower-cased token into the keyword terms the BM25 index stores for it, so Azerbaijani and Turkish word
/// forms meet on a shared term:
/// <list type="number">
///   <item>the token itself (exact matches keep the highest score, since they match every term below too);</item>
///   <item>an accent-folded form (<c>qiymət → qiymet</c>, <c>şirkət → sirket</c>), for text typed without diacritics;</item>
///   <item>a light stem of the folded form with common AZ/TR inflection endings removed
///   (<c>qiymətlərimizdən → qiymet</c>).</item>
/// </list>
/// The stemmer only strips inflection (plural, case, possessive, copula), never derivation, and keeps a minimum stem
/// length, so it stays conservative on English and other Latin-script text. Pure and thread-safe.
/// </summary>
public static class KnowledgeTermNormalizer
{
    private const int MinStemmableLength = 4;
    private const int MinStemLength = 3;
    private const int MinStemLengthForSingleLetterSuffix = 4;
    private const int MaxSuffixPasses = 4;

    /// <summary>Inflection endings in folded form, longest first so the longest match wins in each pass.</summary>
    private static readonly string[] Suffixes =
    [
        // possessive plural: -ımız/-imiz/-umuz/-ümüz, -ınız/-iniz/-unuz/-ünüz
        "imiz", "umuz", "iniz", "unuz",
        // ablative after a possessive: -ndan/-ndən
        "ndan", "nden",
        // ablative: -dan/-dən/-tan/-tən (TR -den/-ten)
        "dan", "den", "tan", "ten",
        // locative after a possessive: -nda/-ndə
        "nda", "nde",
        // plural: -lar/-lər (TR -ler)
        "lar", "ler",
        // genitive after a vowel: -nın/-nin/-nun/-nün
        "nin", "nun",
        // copula: -dır/-dir/-dur/-dür/-tır/-tir/-tur/-tür
        "dir", "dur", "tir", "tur",
        // instrumental: ilə/ile, -yla/-ylə
        "ile", "yla", "yle",
        // possessive plural after a vowel: -mız/-miz/-muz/-müz, -nız/-niz/-nuz/-nüz
        "miz", "muz", "niz", "nuz",
        // locative: -da/-də/-ta/-tə (TR -de/-te)
        "da", "de", "ta", "te",
        // genitive: -ın/-in/-un/-ün
        "in", "un",
        // dative after a vowel: -ya/-yə
        "ya", "ye",
        // possessive after a vowel: -sı/-si/-su/-sü
        "si", "su",
        // accusative after a vowel: -nı/-ni/-nu/-nü, -yı/-yi/-yu/-yü
        "ni", "nu", "yi", "yu",
        // accusative / possessive / dative single vowels: -ı/-i/-u/-ü, -a/-ə
        "i", "u", "a", "e",
    ];

    /// <summary>The token followed by its folded form and stem, each only when it differs from the previous ones.</summary>
    public static IReadOnlyList<string> ExpandTerms(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return [];
        }

        var folded = Fold(token);
        var stem = Stem(folded);

        if (folded == token)
        {
            return stem == folded ? [token] : [token, stem];
        }

        return stem == folded ? [token, folded] : [token, folded, stem];
    }

    /// <summary>Maps Azerbaijani and Turkish letters to their plain Latin base (ə→e, ı→i, ş→s, ç→c, ğ→g, ö→o, ü→u).</summary>
    public static string Fold(string token)
    {
        StringBuilder? builder = null;
        for (var i = 0; i < token.Length; i++)
        {
            var original = token[i];
            var mapped = original switch
            {
                'ə' or 'Ə' => 'e',
                'ı' or 'İ' or 'î' => 'i',
                'ş' => 's',
                'ç' => 'c',
                'ğ' => 'g',
                'ö' => 'o',
                'ü' or 'û' => 'u',
                'â' => 'a',
                '̇' => '\0', // combining dot left behind when İ lower-cases to i + dot
                _ => original,
            };

            if (mapped == original)
            {
                builder?.Append(original);
                continue;
            }

            builder ??= new StringBuilder(token.Length).Append(token, 0, i);
            if (mapped != '\0')
            {
                builder.Append(mapped);
            }
        }

        return builder?.ToString() ?? token;
    }

    /// <summary>
    /// Strips up to <see cref="MaxSuffixPasses"/> inflection endings from a folded token. Tokens with digits or
    /// non-ASCII letters (other scripts) are returned unchanged.
    /// </summary>
    public static string Stem(string folded)
    {
        if (folded.Length < MinStemmableLength || !IsPlainLatinWord(folded))
        {
            return folded;
        }

        var stem = folded;
        for (var pass = 0; pass < MaxSuffixPasses; pass++)
        {
            var stripped = StripOne(stem);
            if (stripped is null)
            {
                break;
            }

            stem = stripped;
        }

        return stem;
    }

    private static string? StripOne(string word)
    {
        foreach (var suffix in Suffixes)
        {
            if (!word.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var remaining = word.Length - suffix.Length;
            var minimum = suffix.Length == 1 ? MinStemLengthForSingleLetterSuffix : MinStemLength;
            if (remaining >= minimum)
            {
                return word[..remaining];
            }
        }

        return null;
    }

    private static bool IsPlainLatinWord(string word)
    {
        foreach (var character in word)
        {
            if (character is < 'a' or > 'z')
            {
                return false;
            }
        }

        return true;
    }
}
