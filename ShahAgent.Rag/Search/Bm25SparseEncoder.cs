using System.Text;

namespace ShahAgent.Rag;

/// <summary>A sparse vector: parallel index/value arrays sorted by index, as Qdrant expects.</summary>
public sealed record SparseVector(uint[] Indices, float[] Values)
{
    public static readonly SparseVector Empty = new([], []);

    public bool IsEmpty => Indices.Length == 0;
}

/// <summary>
/// Turns text into a BM25-weighted sparse vector for Qdrant's sparse index. Term frequency saturation is applied here;
/// the inverse document frequency half is applied server-side with <c>Modifier.Idf</c> on the collection, so the
/// weights stay comparable as the corpus grows without re-encoding. Terms map to indices through a stable hash so
/// the encoder needs no vocabulary. Each word contributes its exact form plus an AZ/TR accent-folded form and light
/// stem (<see cref="KnowledgeTermNormalizer"/>), so inflected and diacritic-free spellings still match. Pure and
/// allocation-light; safe to call from any thread.
/// </summary>
public sealed class Bm25SparseEncoder
{
    /// <summary>
    /// Version of the term scheme. Bump it whenever the terms produced for a text change, so stored sparse vectors are
    /// refreshed (each document records the version it was indexed with). 1 = exact lower-cased tokens;
    /// 2 = tokens plus AZ/TR accent-folded forms and light stems.
    /// </summary>
    public const int EncoderVersion = 2;

    public const float DefaultK1 = 1.2f;
    public const float DefaultB = 0.75f;

    /// <summary>Assumed average document length in tokens. Qdrant does not expose corpus statistics to the client, so a fixed estimate keeps TF saturation stable across corpora.</summary>
    public const int DefaultAverageDocumentLength = 200;

    private const int MinTokenLength = 2;

    private readonly float _k1;
    private readonly float _b;
    private readonly int _averageDocumentLength;

    public Bm25SparseEncoder(float k1 = DefaultK1, float b = DefaultB, int averageDocumentLength = DefaultAverageDocumentLength)
    {
        if (k1 < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k1));
        }

        if (b is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(b));
        }

        if (averageDocumentLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(averageDocumentLength));
        }

        _k1 = k1;
        _b = b;
        _averageDocumentLength = averageDocumentLength;
    }

    /// <summary>Encodes a passage for indexing: BM25 TF saturation with document-length normalisation.</summary>
    public SparseVector EncodeDocument(string? text)
    {
        var tokens = Tokenize(text);
        if (tokens.Count == 0)
        {
            return SparseVector.Empty;
        }

        var frequencies = new Dictionary<uint, int>();
        foreach (var token in tokens)
        {
            foreach (var term in KnowledgeTermNormalizer.ExpandTerms(token))
            {
                var index = HashToken(term);
                frequencies[index] = frequencies.TryGetValue(index, out var count) ? count + 1 : 1;
            }
        }

        // Length normalisation counts words, not terms, so folding and stemming do not make a passage look longer.
        var lengthNorm = 1f - _b + _b * (tokens.Count / (float)_averageDocumentLength);
        var indices = new uint[frequencies.Count];
        var values = new float[frequencies.Count];
        var position = 0;
        foreach (var (index, tf) in frequencies.OrderBy(pair => pair.Key))
        {
            indices[position] = index;
            values[position] = tf * (_k1 + 1f) / (tf + _k1 * lengthNorm);
            position++;
        }

        return new SparseVector(indices, values);
    }

    /// <summary>
    /// Encodes a query: each distinct term gets weight 1 (repeating a word in a question should not multiply its
    /// weight). Optional <paramref name="boostTerms"/> (for example keywords from the query rewriter) get a higher weight.
    /// </summary>
    public SparseVector EncodeQuery(string? text, IReadOnlyCollection<string>? boostTerms = null, float boostWeight = 2f)
    {
        var weights = new Dictionary<uint, float>();
        foreach (var token in Tokenize(text))
        {
            foreach (var term in KnowledgeTermNormalizer.ExpandTerms(token))
            {
                weights.TryAdd(HashToken(term), 1f);
            }
        }

        if (boostTerms is not null)
        {
            foreach (var boost in boostTerms)
            {
                foreach (var token in Tokenize(boost))
                {
                    foreach (var term in KnowledgeTermNormalizer.ExpandTerms(token))
                    {
                        var index = HashToken(term);
                        weights[index] = Math.Max(boostWeight, weights.GetValueOrDefault(index));
                    }
                }
            }
        }

        if (weights.Count == 0)
        {
            return SparseVector.Empty;
        }

        var ordered = weights.OrderBy(pair => pair.Key).ToList();
        return new SparseVector(ordered.Select(pair => pair.Key).ToArray(), ordered.Select(pair => pair.Value).ToArray());
    }

    /// <summary>
    /// Unicode letter/digit runs, lower-cased invariantly. Turkish/Azerbaijani dotted and dotless i fold the same way
    /// on both sides, which is what matters for matching. Folding and stemming are added per token by
    /// <see cref="KnowledgeTermNormalizer.ExpandTerms"/>, on top of these exact tokens.
    /// </summary>
    public static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return tokens;
        }

        var current = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                current.Append(Rune.ToLowerInvariant(rune).ToString());
                continue;
            }

            Flush(current, tokens);
        }

        Flush(current, tokens);
        return tokens;

        static void Flush(StringBuilder builder, List<string> output)
        {
            if (builder.Length >= MinTokenLength)
            {
                output.Add(builder.ToString());
            }

            builder.Clear();
        }
    }

    /// <summary>Stable 32-bit FNV-1a hash of the token's UTF-16 code units; identical across processes and runtimes.</summary>
    public static uint HashToken(string token)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var character in token)
        {
            hash ^= (byte)(character & 0xFF);
            hash *= prime;
            hash ^= (byte)(character >> 8);
            hash *= prime;
        }

        return hash;
    }
}
