using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShahAgent.Rag;

/// <param name="ScopeId">Whose call this is; handed to <see cref="IRagModelClient"/> unchanged.</param>
public sealed record KnowledgeRerankRequest(
    string Query,
    IReadOnlyList<KnowledgeChunkCandidate> Candidates,
    Guid? ScopeId,
    int CandidateCount,
    int MinGrade = KnowledgeReranker.MinKeptGrade);

/// <param name="Ranked">Candidates the model kept, best first; a candidate's <see cref="KnowledgeChunkCandidate.Score"/> is replaced by its 0–3 grade normalised to (0,1].</param>
/// <param name="Dropped">Candidates graded below the minimum grade (0 is always dropped).</param>
/// <param name="Trace">What the cut was made from, so the result can be replayed at another minimum grade.</param>
public sealed record KnowledgeRerankResult(IReadOnlyList<KnowledgeChunkCandidate> Ranked, int Dropped, KnowledgeRerankTrace? Trace = null);

/// <summary>
/// The inputs of one rerank cut: the graded head (grades keyed by position in <see cref="Head"/>; a missing key means
/// the model skipped it) and the tail past the candidate count. Feeding it back to <see cref="KnowledgeReranker.Apply"/>
/// with another minimum grade gives exactly what the live pipeline would have kept.
/// </summary>
public sealed record KnowledgeRerankTrace(
    IReadOnlyList<KnowledgeChunkCandidate> Head,
    IReadOnlyList<KnowledgeChunkCandidate> Tail,
    IReadOnlyDictionary<int, int> Grades);

public interface IKnowledgeReranker
{
    /// <summary>Returns null when the model is unavailable, times out or answers unusably; callers keep the fused order.</summary>
    Task<KnowledgeRerankResult?> RerankAsync(KnowledgeRerankRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Listwise LLM rerank: the top N fused candidates (text truncated) are graded 0–3 in one call. Graded candidates are
/// reordered by grade (fused order breaks ties), zeros are dropped, and anything the model skipped keeps its place after
/// the graded ones. Candidates past N are appended in their fused order. Grades below the request's minimum
/// grade (default 1) are dropped too.
/// </summary>
public sealed class KnowledgeReranker(
    IRagModelClient modelClient,
    ILogger<KnowledgeReranker> logger) : IKnowledgeReranker
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    public const int PassageChars = 600;
    public const int MaxScore = 3;
    public const int MaxOutputTokens = 400;

    public const string DefaultInputPrefix = "Grade these passages";

    public const string DefaultInstructions =
        "You grade search results from a company knowledge base for how well they answer a question. "
        + "You receive JSON with the question and a list of passages, each with an id and text. "
        + "Grade every passage on its own: 3 = directly answers the question, 2 = contains clearly relevant information, "
        + "1 = only loosely related, 0 = irrelevant or about a different topic. "
        + "Return JSON only, no markdown, in this exact shape: {\"scores\":[{\"id\":\"p1\",\"score\":3}]}. "
        + "Include every passage id exactly once. Do not invent ids. Do not include explanations.";

    /// <summary>Default lowest grade a candidate needs to stay: 1 keeps everything the model did not grade irrelevant.</summary>
    public const int MinKeptGrade = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public async Task<KnowledgeRerankResult?> RerankAsync(KnowledgeRerankRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var count = Math.Clamp(request.CandidateCount, 1, 50);
        if (request.Candidates.Count <= 1 || string.IsNullOrWhiteSpace(request.Query))
        {
            return null;
        }

        var head = request.Candidates.Take(count).ToList();
        var tail = request.Candidates.Skip(count).ToList();

        var prompt = BuildPrompt(request.Query, head);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Timeout);

        try
        {
            var reply = await modelClient.CompleteJsonAsync(
                new RagModelCall(
                    RagModelPurposes.Rerank,
                    DefaultInstructions,
                    DefaultInputPrefix,
                    [],
                    prompt,
                    ResponseFormat,
                    MaxOutputTokens,
                    request.ScopeId),
                timeoutCts.Token);

            var grades = ParseScores(reply, head.Count);
            if (grades is null || grades.Count == 0)
            {
                logger.LogDebug("Knowledge rerank returned no usable grades.");
                return null;
            }

            return Apply(head, tail, grades, request.MinGrade);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Knowledge rerank timed out after {Timeout}s; keeping fused order.", Timeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Knowledge rerank failed; keeping fused order.");
            return null;
        }
    }

    public static string BuildPrompt(string query, IReadOnlyList<KnowledgeChunkCandidate> candidates)
    {
        var payload = new
        {
            question = query,
            passages = candidates.Select((candidate, index) => new
            {
                id = PassageId(index),
                source = candidate.DocumentName,
                section = candidate.HeadingPath,
                text = KnowledgeQueryText.TruncateAtWordBoundary(KnowledgeQueryText.NormalizeWhitespace(candidate.Text), PassageChars),
            }),
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Parses <c>{"scores":[{"id":"p1","score":3}]}</c>; ids outside 1..count and out-of-range scores are ignored (scores clamp).</summary>
    public static Dictionary<int, int>? ParseScores(string? content, int count)
    {
        var json = AiJsonResponse.ExtractObject(content);
        if (json is null)
        {
            return null;
        }

        RerankPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<RerankPayload>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload?.Scores is null)
        {
            return null;
        }

        var grades = new Dictionary<int, int>();
        foreach (var entry in payload.Scores)
        {
            if (entry?.Id is null || !TryParsePassageId(entry.Id, out var index) || index < 0 || index >= count)
            {
                continue;
            }

            var score = entry.Score ?? 0;
            grades[index] = Math.Clamp((int)Math.Round(score), 0, MaxScore);
        }

        return grades;
    }

    public static KnowledgeRerankResult Apply(
        IReadOnlyList<KnowledgeChunkCandidate> head,
        IReadOnlyList<KnowledgeChunkCandidate> tail,
        IReadOnlyDictionary<int, int> grades,
        int minGrade = MinKeptGrade)
    {
        var threshold = Math.Clamp(minGrade, MinKeptGrade, MaxScore);
        var graded = new List<(int Grade, int Position, KnowledgeChunkCandidate Candidate)>();
        var ungraded = new List<KnowledgeChunkCandidate>();
        var dropped = 0;

        for (var i = 0; i < head.Count; i++)
        {
            if (!grades.TryGetValue(i, out var grade))
            {
                ungraded.Add(head[i]);
                continue;
            }

            if (grade < threshold)
            {
                dropped++;
                continue;
            }

            graded.Add((grade, i, head[i] with { Score = grade / (float)MaxScore, RerankGrade = grade }));
        }

        var ranked = graded
            .OrderByDescending(entry => entry.Grade)
            .ThenBy(entry => entry.Position)
            .Select(entry => entry.Candidate)
            .Concat(ungraded)
            .Concat(tail)
            .ToList();

        return new KnowledgeRerankResult(ranked, dropped, new KnowledgeRerankTrace(head, tail, grades));
    }

    private static string PassageId(int index) => $"p{index + 1}";

    private static bool TryParsePassageId(string id, out int index)
    {
        index = -1;
        var trimmed = id.Trim();
        if (trimmed.Length < 2 || (trimmed[0] != 'p' && trimmed[0] != 'P'))
        {
            return int.TryParse(trimmed, out var bare) && (index = bare - 1) >= 0;
        }

        if (!int.TryParse(trimmed[1..], out var parsed))
        {
            return false;
        }

        index = parsed - 1;
        return true;
    }

    /// <summary>The reply shape <see cref="RerankPayload"/> reads; providers that take a schema are held to it.</summary>
    public static readonly AiJsonResponseFormat ResponseFormat = new(
        "knowledge_rerank",
        """
        {
          "type": "object",
          "properties": {
            "scores": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "id": { "type": "string" },
                  "score": { "type": "number" }
                },
                "required": ["id", "score"],
                "additionalProperties": false
              }
            }
          },
          "required": ["scores"],
          "additionalProperties": false
        }
        """);

    private sealed class RerankPayload
    {
        [JsonPropertyName("scores")]
        public List<ScoreEntry?>? Scores { get; set; }
    }

    private sealed class ScoreEntry
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("score")]
        public double? Score { get; set; }
    }
}
