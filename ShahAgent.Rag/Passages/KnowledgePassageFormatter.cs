using System.Text;

namespace ShahAgent.Rag;

/// <summary>Renders retrieved passages into a prompt block, with a readable source for each.</summary>
public static class KnowledgePassageFormatter
{
    public const string DefaultPreamble =
        "Knowledge snippets are available below. Use them when relevant. Do not invent facts outside them.";

    /// <summary>
    /// One line per passage: <c>- [Title › Heading, p.N] text</c>.
    /// </summary>
    /// <param name="label">Optional text put before the source, for example an id the model can pass to a tool.</param>
    public static string FormatInstruction(
        IReadOnlyList<KnowledgeRetrievedPassage> passages,
        string preamble = DefaultPreamble,
        Func<KnowledgeRetrievedPassage, string>? label = null)
    {
        if (passages.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.Append(preamble);
        foreach (var passage in passages)
        {
            builder.Append('\n');
            builder.Append("- ");
            if (label is not null)
            {
                builder.Append(label(passage)).Append(' ');
            }

            builder.Append('[').Append(FormatCitation(passage)).Append("] ");
            builder.Append(passage.Text);
        }

        return builder.ToString();
    }

    /// <summary><c>Title › Heading, p.3–4</c> or <c>Title#2</c> when no structure is known.</summary>
    public static string FormatCitation(KnowledgeRetrievedPassage passage)
    {
        var builder = new StringBuilder(passage.DocumentName);
        if (!string.IsNullOrWhiteSpace(passage.HeadingPath))
        {
            builder.Append(" › ").Append(passage.HeadingPath.Trim());
        }

        if (passage.PageStart is { } pageStart)
        {
            builder.Append(", p.").Append(pageStart);
            if (passage.PageEnd is { } pageEnd && pageEnd != pageStart)
            {
                builder.Append('–').Append(pageEnd);
            }
        }
        else if (string.IsNullOrWhiteSpace(passage.HeadingPath))
        {
            builder.Append('#').Append(passage.ChunkIndexStart);
            if (passage.ChunkIndexEnd != passage.ChunkIndexStart)
            {
                builder.Append('–').Append(passage.ChunkIndexEnd);
            }
        }

        return builder.ToString();
    }
}
