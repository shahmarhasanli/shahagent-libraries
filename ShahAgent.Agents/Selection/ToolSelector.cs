using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ShahAgent.Agents;

public sealed record ToolSelectionOptions
{
    /// <summary>Below this many tools, every one is offered.</summary>
    public int MinToolsToFilter { get; init; } = 20;

    /// <summary>How many tools are offered once filtering applies.</summary>
    public int MaxToolsOffered { get; init; } = 12;

    /// <summary>How many of the latest messages describe what the user wants.</summary>
    public int RecentMessagesInQuery { get; init; } = 3;

    /// <summary>How long a tool's embedding is reused. An edited tool is embedded again at once.</summary>
    public TimeSpan EmbeddingLifetime { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>
/// Offers the model only the tools that fit the conversation, for agents with many of them. That saves prompt tokens and keeps
/// the model from picking a similar but wrong tool. Each tool is embedded once and cached; after that only the conversation is.
/// <para>
/// This is not an access check: it guesses what is useful, not what is allowed. Use <see cref="IToolGuard"/> for that. Leave
/// out of the selection any tool the agent must always have, such as handing over to a person, and add it afterwards.
/// </para>
/// </summary>
/// <param name="embeddings">Receives the tools' descriptions and the latest messages.</param>
public sealed class ToolSelector(
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    IMemoryCache cache,
    ToolSelectionOptions? options = null,
    ILogger? logger = null)
{
    private const int EmbeddingBatchSize = 128;
    private const int MaxQueryLength = 4000;

    private readonly ToolSelectionOptions _options = options ?? new ToolSelectionOptions();

    /// <summary>
    /// The tools worth offering, best first. Returns <paramref name="tools"/> itself when all of them should be offered: there
    /// are few enough, nothing was said yet, or the selection failed.
    /// </summary>
    /// <param name="describe">What a tool is compared by. Default: <see cref="Describe"/>.</param>
    public async Task<IReadOnlyList<T>> SelectAsync<T>(
        IReadOnlyList<T> tools,
        IReadOnlyList<string> recentMessages,
        Func<T, string>? describe = null,
        CancellationToken cancellationToken = default)
        where T : AITool
    {
        var maxOffered = Math.Max(1, _options.MaxToolsOffered);
        if (tools.Count < Math.Max(_options.MinToolsToFilter, maxOffered + 1))
        {
            return tools;
        }

        var query = BuildQuery(recentMessages, Math.Max(1, _options.RecentMessagesInQuery));
        if (query.Length == 0)
        {
            return tools;
        }

        try
        {
            var queryVector = (await EmbedAsync([query], cancellationToken))[0];
            if (queryVector.Length == 0)
            {
                return tools;
            }

            var toolVectors = await GetToolVectorsAsync(tools.Select(describe ?? Describe).ToList(), cancellationToken);
            var selected = tools
                .Select((tool, index) => (Tool: tool, Score: CosineSimilarity(queryVector, toolVectors[index])))
                .OrderByDescending(item => item.Score)
                .Take(maxOffered)
                .Select(item => item.Tool)
                .ToList();

            logger?.LogDebug(
                "Offering {Selected} of {Total} tools: {Names}",
                selected.Count,
                tools.Count,
                string.Join(", ", selected.Select(tool => tool.Name)));

            return selected;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Without a selection the agent still works, only with more tools to choose from.
            logger?.LogWarning(ex, "Tool selection failed; offering every tool.");
            return tools;
        }
    }

    /// <summary>What the model itself reads about a tool: group, name, description and parameters.</summary>
    public static string Describe(AITool tool)
    {
        var builder = new StringBuilder();
        if (tool.AdditionalProperties.GetValueOrDefault(ToolMetadata.GroupKey) is string { Length: > 0 } group)
        {
            builder.Append(group).Append('.');
        }

        builder.Append(tool.Name);
        if (!string.IsNullOrWhiteSpace(tool.Description))
        {
            builder.Append(": ").Append(tool.Description.Trim());
        }

        if (tool is AIFunctionDeclaration { JsonSchema: { ValueKind: JsonValueKind.Object } schema }
            && schema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            var parameters = properties.EnumerateObject()
                .Select(property => property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.TryGetProperty("description", out var description)
                    && description.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(description.GetString())
                        ? $"{property.Name} ({description.GetString()!.Trim()})"
                        : property.Name)
                .ToList();
            if (parameters.Count > 0)
            {
                builder.Append(" Parameters: ").Append(string.Join("; ", parameters));
            }
        }

        return builder.ToString();
    }

    /// <summary>The latest messages, newest last, trimmed to a size worth embedding.</summary>
    internal static string BuildQuery(IReadOnlyList<string> recentMessages, int count)
    {
        var text = string.Join(
            "\n",
            recentMessages
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .TakeLast(count)
                .Select(message => message.Trim()));

        return text.Length <= MaxQueryLength ? text : text[^MaxQueryLength..];
    }

    private async Task<float[][]> GetToolVectorsAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        // The model is part of the key, so vectors of two models are never compared.
        var modelId = (embeddings.GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata)?.DefaultModelId;
        var vectors = new float[texts.Count][];
        var missing = new List<(int Index, string Key, string Text)>();
        for (var index = 0; index < texts.Count; index++)
        {
            var key = $"ai-tool-embedding:{modelId}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(texts[index])))}";
            if (cache.TryGetValue(key, out float[]? cached) && cached is not null)
            {
                vectors[index] = cached;
            }
            else
            {
                missing.Add((index, key, texts[index]));
            }
        }

        foreach (var batch in missing.Chunk(EmbeddingBatchSize))
        {
            var generated = await EmbedAsync(batch.Select(item => item.Text).ToList(), cancellationToken);
            for (var position = 0; position < batch.Length; position++)
            {
                var vector = generated[position];
                vectors[batch[position].Index] = vector;
                if (vector.Length > 0)
                {
                    cache.Set(batch[position].Key, vector, new MemoryCacheEntryOptions
                    {
                        SlidingExpiration = _options.EmbeddingLifetime,
                        Size = vector.Length,
                    });
                }
            }
        }

        return vectors;
    }

    /// <summary>An empty vector means the model gave none for that text; it then scores 0.</summary>
    private async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        => (await embeddings.GenerateAsync(texts, cancellationToken: cancellationToken)).Select(item => item.Vector.ToArray()).ToArray();

    private static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return 0f;
        }

        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        return normA == 0 || normB == 0 ? 0f : (float)(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }
}
