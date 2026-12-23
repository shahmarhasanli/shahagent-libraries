using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Caching.Memory;

namespace ShahAgent.Rag;

/// <summary>What the model made of the conversation: a standalone query, alternative phrasings, literal terms, and whether retrieval is worth running at all.</summary>
public sealed record KnowledgeQueryRewriteResult(
    string Standalone,
    IReadOnlyList<string> Variants,
    bool NeedsKnowledge,
    IReadOnlyList<string> Keywords);

/// <param name="Messages">Recent conversation messages, oldest first; the last one is the message being answered.</param>
/// <param name="ScopeId">Whose call this is; handed to <see cref="IRagModelClient"/> unchanged.</param>
/// <param name="LastMessageId">Id of the newest message; with <paramref name="ConversationId"/> it keys the cache so reply/draft/follow-up share one rewrite.</param>
public sealed record KnowledgeQueryRewriteRequest(
    IReadOnlyList<RagMessage> Messages,
    Guid? ScopeId,
    Guid? ConversationId,
    Guid? LastMessageId);

public interface IKnowledgeQueryRewriter
{
    /// <summary>Returns null when the model is unavailable, times out or answers unusably; callers keep their heuristic query.</summary>
    Task<KnowledgeQueryRewriteResult?> RewriteAsync(KnowledgeQueryRewriteRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Asks a model for a standalone search query, with a short cache per conversation message and a hard time limit.</summary>
public sealed class KnowledgeQueryRewriter(
    IRagModelClient modelClient,
    IMemoryCache memoryCache,
    ILogger<KnowledgeQueryRewriter> logger) : IKnowledgeQueryRewriter
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    public const int MaxVariants = 2;
    public const int MaxKeywords = 6;
    public const int MaxStandaloneChars = 300;
    public const int MaxMessages = 8;
    public const int MaxMessageChars = 600;
    public const int MaxOutputTokens = 300;

    public const string DefaultInputPrefix = "Prepare the knowledge search for this conversation";

    public const string DefaultInstructions =
        "You prepare search queries for a company knowledge base from a customer-support conversation. "
        + "You receive the most recent messages (oldest first). Focus on the LAST user message and resolve pronouns and "
        + "references using the earlier messages. Keep the language of the user's message; do not translate. "
        + "Return JSON only, no markdown, in this exact shape: "
        + "{\"standalone\":\"...\",\"variants\":[\"...\"],\"needsKnowledge\":true,\"keywords\":[\"...\"]}. "
        + "standalone: one self-contained question or request that captures what the user wants to know (max 200 characters). "
        + "variants: up to 2 alternative phrasings or sub-questions that could match differently worded documents; empty array if none. "
        + "needsKnowledge: false only when the message is a greeting, thanks, small talk, a pure confirmation, or otherwise cannot be "
        + "answered from company documents (prices, policies, products, procedures, contacts and similar DO need knowledge). "
        + "keywords: up to 6 exact terms worth matching literally (product names, codes, SKUs, numbers, place names); empty array if none. "
        + "Do not answer the question. Do not include explanations.";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public async Task<KnowledgeQueryRewriteResult?> RewriteAsync(KnowledgeQueryRewriteRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var messages = request.Messages
            .Where(message => !string.IsNullOrWhiteSpace(message.Content))
            .TakeLast(MaxMessages)
            .Select(message => message with { Content = Bound(message.Content.Trim(), MaxMessageChars) })
            .ToList();
        if (messages.Count == 0)
        {
            return null;
        }

        var cacheKey = BuildCacheKey(request);
        if (cacheKey is not null && memoryCache.TryGetValue(cacheKey, out KnowledgeQueryRewriteResult? cached) && cached is not null)
        {
            return cached;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Timeout);

        try
        {
            var reply = await modelClient.CompleteJsonAsync(
                new RagModelCall(
                    RagModelPurposes.QueryRewrite,
                    DefaultInstructions,
                    DefaultInputPrefix,
                    messages,
                    "Return the JSON for the last user message.",
                    ResponseFormat,
                    MaxOutputTokens,
                    request.ScopeId),
                timeoutCts.Token);

            var parsed = Parse(reply);
            if (parsed is null)
            {
                logger.LogDebug("Knowledge query rewrite returned no usable JSON for conversation {ConversationId}.", request.ConversationId);
                return null;
            }

            if (cacheKey is not null)
            {
                memoryCache.Set(cacheKey, parsed, CacheDuration);
            }

            return parsed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Knowledge query rewrite timed out after {Timeout}s for conversation {ConversationId}.", Timeout.TotalSeconds, request.ConversationId);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Knowledge query rewrite failed for conversation {ConversationId}.", request.ConversationId);
            return null;
        }
    }

    /// <summary>Parses the model's JSON (tolerating markdown fences and surrounding prose). Null when there is no usable standalone query.</summary>
    public static KnowledgeQueryRewriteResult? Parse(string? content)
    {
        var json = AiJsonResponse.ExtractObject(content);
        if (json is null)
        {
            return null;
        }

        RewritePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<RewritePayload>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload is null)
        {
            return null;
        }

        var standalone = KnowledgeQueryText.NormalizeWhitespace(payload.Standalone ?? string.Empty);
        var needsKnowledge = payload.NeedsKnowledge ?? true;
        if (standalone.Length == 0 && needsKnowledge)
        {
            return null;
        }

        standalone = Bound(standalone, MaxStandaloneChars);

        var variants = (payload.Variants ?? [])
            .Select(variant => KnowledgeQueryText.NormalizeWhitespace(variant ?? string.Empty))
            .Where(variant => variant.Length > 0 && !string.Equals(variant, standalone, StringComparison.OrdinalIgnoreCase))
            .Select(variant => Bound(variant, MaxStandaloneChars))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxVariants)
            .ToList();

        var keywords = (payload.Keywords ?? [])
            .Select(keyword => KnowledgeQueryText.NormalizeWhitespace(keyword ?? string.Empty))
            .Where(keyword => keyword.Length is >= 2 and <= 64)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxKeywords)
            .ToList();

        return new KnowledgeQueryRewriteResult(standalone, variants, needsKnowledge, keywords);
    }

    private static string? BuildCacheKey(KnowledgeQueryRewriteRequest request)
        => request.ConversationId is { } conversationId && conversationId != Guid.Empty
            && request.LastMessageId is { } messageId && messageId != Guid.Empty
            ? $"knowledge-query-rewrite:{conversationId:N}:{messageId:N}"
            : null;

    private static string Bound(string value, int maxChars)
        => value.Length <= maxChars ? value : KnowledgeQueryText.TruncateAtWordBoundary(value, maxChars);

    /// <summary>The reply shape <see cref="RewritePayload"/> reads; providers that take a schema are held to it.</summary>
    public static readonly AiJsonResponseFormat ResponseFormat = new(
        "knowledge_query_rewrite",
        """
        {
          "type": "object",
          "properties": {
            "standalone": { "type": ["string", "null"] },
            "variants": { "type": "array", "items": { "type": "string" } },
            "needsKnowledge": { "type": "boolean" },
            "keywords": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["standalone", "variants", "needsKnowledge", "keywords"],
          "additionalProperties": false
        }
        """);

    private sealed class RewritePayload
    {
        [JsonPropertyName("standalone")]
        public string? Standalone { get; set; }

        [JsonPropertyName("variants")]
        public List<string?>? Variants { get; set; }

        [JsonPropertyName("needsKnowledge")]
        public bool? NeedsKnowledge { get; set; }

        [JsonPropertyName("keywords")]
        public List<string?>? Keywords { get; set; }
    }
}

