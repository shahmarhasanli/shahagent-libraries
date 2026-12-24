using System.Text;

namespace ShahAgent.Channels;

/// <summary>Cuts a long text where a reader expects a break: at a paragraph, a line, a sentence, or else a word.</summary>
internal static class TextSplitter
{
    /// <param name="inBytes">The limit counts UTF-8 bytes, so a text in Azerbaijani or Russian has fewer characters.</param>
    public static List<string> Split(string text, int maxLength, bool inBytes = false)
    {
        var parts = new List<string>();
        var rest = text.Trim();
        while (Fitting(rest, maxLength, inBytes) is var fitting && rest.Length > fitting)
        {
            var end = FindEnd(rest, fitting);
            parts.Add(rest[..end].TrimEnd());
            rest = rest[end..].TrimStart();
        }

        if (rest.Length > 0)
        {
            parts.Add(rest);
        }

        return parts;
    }

    private static int Fitting(string text, int maxLength, bool inBytes)
    {
        if (!inBytes)
        {
            return maxLength;
        }

        var (length, bytes) = (0, 0);
        foreach (var rune in text.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > maxLength)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }

        return length;
    }

    private static int FindEnd(string text, int maxLength)
    {
        // A break in the first half would leave a very short message, so a smaller kind of break later on is better.
        var window = text.AsSpan(0, maxLength);
        var minimum = maxLength / 2;
        foreach (var separator in new[] { "\n\n", "\n" })
        {
            var index = window.LastIndexOf(separator, StringComparison.Ordinal);
            if (index >= minimum)
            {
                return index;
            }
        }

        var word = -1;
        for (var index = maxLength; index >= minimum; index--)
        {
            if (!char.IsWhiteSpace(text[index]))
            {
                continue;
            }

            if (text[index - 1] is '.' or '!' or '?' or '…')
            {
                return index;
            }

            word = Math.Max(word, index);
        }

        if (word > 0)
        {
            return word;
        }

        // No break at all: at least don't cut an emoji's two halves apart.
        return maxLength > 1 && char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
    }
}
