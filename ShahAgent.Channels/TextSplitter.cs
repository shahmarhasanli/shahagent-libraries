namespace ShahAgent.Channels;

/// <summary>Cuts a long text where a reader expects a break: at a paragraph, a line, a sentence, or else a word.</summary>
internal static class TextSplitter
{
    public static List<string> Split(string text, int maxLength)
    {
        var parts = new List<string>();
        var rest = text.Trim();
        while (rest.Length > maxLength)
        {
            var end = FindEnd(rest, maxLength);
            parts.Add(rest[..end].TrimEnd());
            rest = rest[end..].TrimStart();
        }

        if (rest.Length > 0)
        {
            parts.Add(rest);
        }

        return parts;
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
