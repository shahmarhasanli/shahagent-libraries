namespace ShahAgent.Rag;

/// <summary>Names of the model calls this library makes, so an app can choose a prompt, model or budget for each.</summary>
public static class RagModelPurposes
{
    public const string QueryRewrite = "query-rewrite";
    public const string Rerank = "rerank";
}

public sealed record RagMessage(string Role, string Content, string? AuthorName = null);

/// <summary>
/// A JSON schema the reply must follow. Written for strict mode: every object lists all of its
/// properties as required and sets <c>additionalProperties</c> to false, and an optional value is
/// expressed as a nullable type rather than an omitted property.
/// </summary>
public sealed record AiJsonResponseFormat(string Name, string SchemaJson);

/// <param name="Purpose">One of <see cref="RagModelPurposes"/>.</param>
/// <param name="Instructions">Default system prompt. An app may use its own for this purpose, as long as the reply keeps the same JSON shape.</param>
/// <param name="InputPrefix">Default label put before <paramref name="Input"/>, as <c>prefix: input</c>.</param>
/// <param name="Messages">Earlier messages, oldest first; may be empty.</param>
/// <param name="Input">The final user message.</param>
/// <param name="ResponseFormat">Schema of the reply. Replies are parsed tolerantly, so a model without schema support works too.</param>
/// <param name="ScopeId">Whose call this is, exactly as given in the request; use it to pick settings or record usage.</param>
public sealed record RagModelCall(
    string Purpose,
    string Instructions,
    string InputPrefix,
    IReadOnlyList<RagMessage> Messages,
    string Input,
    AiJsonResponseFormat ResponseFormat,
    int MaxOutputTokens,
    Guid? ScopeId);

/// <summary>The one place this library talks to a language model.</summary>
public interface IRagModelClient
{
    /// <summary>
    /// The model's reply text, or null when there is none. May throw: callers log the failure and carry on without the
    /// model. Must stop when <paramref name="cancellationToken"/> is cancelled, because callers use it for their time limit.
    /// </summary>
    Task<string?> CompleteJsonAsync(RagModelCall call, CancellationToken cancellationToken);
}
