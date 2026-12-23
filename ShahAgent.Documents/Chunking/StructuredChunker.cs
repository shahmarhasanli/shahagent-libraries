using System.Text;

namespace ShahAgent.Documents;

/// <summary>
/// Packs <see cref="DocumentBlock"/>s into chunks that respect structure: a chunk never straddles a heading of
/// equal or higher level than its section, whole blocks are kept together when they fit, oversize blocks are split
/// at sentence boundaries, and the trailing sentence(s) of a chunk are repeated at the start of the next one as
/// overlap. Each chunk records the heading path it sits under and the pages it spans.
/// </summary>
/// <remarks>
/// Sizes are measured in tokens of the embedding model's encoding (see <see cref="KnowledgeTokenCounter"/>), so a
/// chunk carries a similar amount of text whatever the language, and never exceeds <see cref="MaxChunkTokens"/>.
/// </remarks>
public sealed class StructuredChunker
{
    /// <summary>Smallest allowed chunk size; below this chunks stop carrying enough context to be retrievable.</summary>
    public const int MinChunkTokens = 64;

    /// <summary>Largest allowed chunk size; well under the embedding model's input limit and still focused enough to rank well.</summary>
    public const int MaxChunkTokens = 1000;

    /// <summary>Upper bound on overlap, whatever the chunk size.</summary>
    public const int MaxOverlapTokens = 200;

    public const int DefaultChunkTokens = 400;
    public const int DefaultOverlapTokens = 60;

    private static readonly char[] SentenceTerminators = ['.', '!', '?', '؟', '。'];

    private readonly int _maxTokens;
    private readonly int _overlapTokens;

    public StructuredChunker(int maxTokens, int overlapTokens)
    {
        _maxTokens = Math.Clamp(maxTokens, MinChunkTokens, MaxChunkTokens);
        _overlapTokens = ClampOverlap(overlapTokens, _maxTokens);
    }

    public int MaxTokens => _maxTokens;
    public int OverlapTokens => _overlapTokens;

    /// <summary>Overlap is capped at half the chunk (and <see cref="MaxOverlapTokens"/>) so every chunk adds new text.</summary>
    public static int ClampOverlap(int overlapTokens, int maxTokens)
        => Math.Clamp(overlapTokens, 0, Math.Min(MaxOverlapTokens, Math.Max(0, maxTokens / 2)));

    public List<StructuredChunk> Chunk(IReadOnlyList<DocumentBlock> blocks)
    {
        var chunks = new List<StructuredChunk>();
        if (blocks.Count == 0)
        {
            return chunks;
        }

        var headings = new List<(int Level, string Text)>();
        var current = new ChunkBuilder();
        string? headingPathAtStart = null;
        var pendingOverlap = string.Empty;

        void Flush()
        {
            if (current.Length == 0)
            {
                return;
            }

            var text = current.ToString();
            chunks.Add(new StructuredChunk(text, headingPathAtStart, current.PageStart, current.PageEnd));
            pendingOverlap = _overlapTokens > 0 ? TailSentences(text, _overlapTokens) : string.Empty;
            current = new ChunkBuilder();
        }

        foreach (var block in blocks)
        {
            var text = NormalizeBlockText(block.Text);
            if (text.Length == 0)
            {
                continue;
            }

            if (block.Kind == DocumentBlockKind.Heading)
            {
                // A new section at this level or above closes the running chunk so sections stay separable.
                if (current.Length > 0 && (headings.Count == 0 || block.HeadingLevel <= headings[^1].Level || current.Tokens > _maxTokens / 2))
                {
                    Flush();
                    pendingOverlap = string.Empty; // overlap must not leak across sections
                }

                while (headings.Count > 0 && headings[^1].Level >= block.HeadingLevel)
                {
                    headings.RemoveAt(headings.Count - 1);
                }

                headings.Add((block.HeadingLevel, text));

                // The heading itself opens the chunk so the text is self-describing. While the chunk holds only
                // heading text (H1 immediately followed by H2), the deepest heading describes it best.
                if (current.Length == 0 || !current.HasBody)
                {
                    headingPathAtStart = BuildHeadingPath(headings);
                }

                var headingSeparator = current.Length == 0 ? string.Empty : "\n\n";
                if (current.Length > 0 && !current.Fits(headingSeparator, text, _maxTokens))
                {
                    Flush();
                    pendingOverlap = string.Empty;
                    headingSeparator = string.Empty;
                    headingPathAtStart = BuildHeadingPath(headings);
                }

                // A heading longer than a whole chunk (rare: extraction glitches) is cut rather than overflowing.
                var headingText = KnowledgeTokenCounter.CountTokens(text) > _maxTokens
                    ? KnowledgeTokenCounter.TruncateToTokens(text, _maxTokens)
                    : text;
                current.Append(headingText, block.Page, headingSeparator, isHeading: true);
                continue;
            }

            var separator = block.Kind == DocumentBlockKind.TableRow || block.Kind == DocumentBlockKind.ListItem ? "\n" : "\n\n";
            var pieces = KnowledgeTokenCounter.CountTokens(text) <= _maxTokens
                ? [text]
                : SplitLongText(text, _maxTokens - Math.Min(_overlapTokens, _maxTokens / 4));

            foreach (var piece in pieces)
            {
                if (current.Length > 0 && !current.Fits(separator, piece, _maxTokens))
                {
                    Flush();
                }

                if (current.Length == 0)
                {
                    headingPathAtStart = BuildHeadingPath(headings);
                    if (pendingOverlap.Length > 0 && KnowledgeTokenCounter.CountTokens(pendingOverlap + "\n\n" + piece) <= _maxTokens)
                    {
                        current.Append(pendingOverlap, null, string.Empty);
                        current.Append(piece, block.Page, "\n\n");
                    }
                    else
                    {
                        current.Append(piece, block.Page, string.Empty);
                    }

                    pendingOverlap = string.Empty;
                    continue;
                }

                current.Append(piece, block.Page, separator);
            }
        }

        Flush();
        return chunks;
    }

    /// <summary>Text handed to the embedding model: title and section path first so the vector carries context the raw chunk lacks.</summary>
    public static string BuildEmbeddingText(string? documentTitle, StructuredChunk chunk)
    {
        var builder = new StringBuilder(chunk.Text.Length + 128);
        var title = documentTitle?.Trim();
        if (!string.IsNullOrEmpty(title))
        {
            builder.Append(title).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(chunk.HeadingPath))
        {
            builder.Append(chunk.HeadingPath).Append('\n');
        }

        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(chunk.Text);
        return builder.ToString();
    }

    public static string? BuildHeadingPath(IReadOnlyList<(int Level, string Text)> headings)
        => headings.Count == 0 ? null : string.Join(" › ", headings.Select(heading => heading.Text));

    /// <summary>
    /// Splits text that is too large for one chunk into pieces of at most <paramref name="maxTokens"/> tokens:
    /// at sentence boundaries first, then at whitespace, then (for unbroken runs) at token boundaries.
    /// </summary>
    public static List<string> SplitLongText(string text, int maxTokens)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        maxTokens = Math.Max(16, maxTokens);
        var sentences = SplitSentences(text);
        var builder = new StringBuilder();

        foreach (var sentence in sentences)
        {
            if (KnowledgeTokenCounter.CountTokens(sentence) > maxTokens)
            {
                if (builder.Length > 0)
                {
                    result.Add(builder.ToString().Trim());
                    builder.Clear();
                }

                result.AddRange(HardSplit(sentence, maxTokens));
                continue;
            }

            if (builder.Length > 0 && KnowledgeTokenCounter.CountTokens(builder + " " + sentence) > maxTokens)
            {
                result.Add(builder.ToString().Trim());
                builder.Clear();
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(sentence);
        }

        if (builder.Length > 0)
        {
            result.Add(builder.ToString().Trim());
        }

        return result;
    }

    /// <summary>Sentence-ish segmentation: split after terminators followed by whitespace, and on line breaks.</summary>
    public static List<string> SplitSentences(string text)
    {
        var sentences = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            var isBreak = character == '\n'
                || (Array.IndexOf(SentenceTerminators, character) >= 0 && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])));
            if (!isBreak)
            {
                continue;
            }

            var segment = text[start..(i + 1)].Trim();
            if (segment.Length > 0)
            {
                sentences.Add(segment);
            }

            start = i + 1;
        }

        if (start < text.Length)
        {
            var tail = text[start..].Trim();
            if (tail.Length > 0)
            {
                sentences.Add(tail);
            }
        }

        return sentences;
    }

    /// <summary>
    /// The last whole sentence(s) of <paramref name="text"/> fitting in <paramref name="maxTokens"/> tokens; empty when
    /// the last sentence alone is too long.
    /// </summary>
    public static string TailSentences(string text, int maxTokens)
    {
        if (maxTokens <= 0 || string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sentences = SplitSentences(text);
        var tail = new List<string>();
        for (var i = sentences.Count - 1; i >= 0; i--)
        {
            tail.Insert(0, sentences[i]);
            if (KnowledgeTokenCounter.CountTokens(string.Join(' ', tail)) > maxTokens)
            {
                tail.RemoveAt(0);
                break;
            }
        }

        // Never repeat the whole chunk as overlap.
        return tail.Count == 0 || tail.Count == sentences.Count ? string.Empty : string.Join(' ', tail);
    }

    /// <summary>Cuts an unbroken run into token-bounded pieces, preferring the last space inside each piece.</summary>
    private static IEnumerable<string> HardSplit(string text, int maxTokens)
    {
        var remaining = text;
        while (remaining.Length > 0)
        {
            if (KnowledgeTokenCounter.CountTokens(remaining) <= maxTokens)
            {
                var last = remaining.Trim();
                if (last.Length > 0)
                {
                    yield return last;
                }

                yield break;
            }

            var end = KnowledgeTokenCounter.GetPrefixLengthWithinTokens(remaining, maxTokens);
            if (end <= 0)
            {
                end = 1; // always make progress, even on a single oversized token
            }

            var lastSpace = remaining.LastIndexOf(' ', end - 1, end);
            if (lastSpace > end / 3)
            {
                end = lastSpace;
            }

            var piece = remaining[..end].Trim();
            if (piece.Length > 0)
            {
                yield return piece;
            }

            remaining = remaining[end..];
        }
    }

    private static string NormalizeBlockText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var builder = new StringBuilder(normalized.Length);
        var pendingSpace = false;
        var pendingNewline = false;
        foreach (var character in normalized)
        {
            if (character == '\n')
            {
                pendingNewline = true;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                pendingSpace = true;
                continue;
            }

            if (pendingNewline)
            {
                builder.Append('\n');
                pendingNewline = false;
                pendingSpace = false;
            }
            else if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private sealed class ChunkBuilder
    {
        private readonly StringBuilder _text = new();
        private int? _tokens;

        public int Length => _text.Length;

        /// <summary>Exact token count of the text so far (cached until the next append).</summary>
        public int Tokens => _tokens ??= KnowledgeTokenCounter.CountTokens(_text.ToString());

        public int? PageStart { get; private set; }
        public int? PageEnd { get; private set; }

        /// <summary>True once something other than heading text has been appended.</summary>
        public bool HasBody { get; private set; }

        /// <summary>Whether appending <paramref name="text"/> after <paramref name="separator"/> keeps the chunk within <paramref name="maxTokens"/>.</summary>
        public bool Fits(string separator, string text, int maxTokens)
        {
            var candidate = _text.Length == 0 ? text : _text + separator + text;
            return KnowledgeTokenCounter.CountTokens(candidate) <= maxTokens;
        }

        public void Append(string text, int? page, string separator, bool isHeading = false)
        {
            HasBody |= !isHeading;
            if (_text.Length > 0 && separator.Length > 0)
            {
                _text.Append(separator);
            }

            _text.Append(text);
            _tokens = null;

            if (page is { } value)
            {
                PageStart ??= value;
                PageEnd = PageEnd is { } end ? Math.Max(end, value) : value;
            }
        }

        public override string ToString() => _text.ToString();
    }
}
