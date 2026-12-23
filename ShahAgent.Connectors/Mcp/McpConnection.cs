namespace ShahAgent.Connectors;

/// <summary>How to reach an MCP server.</summary>
public sealed record McpConnection
{
    /// <summary>Called for every call, so a changed key is used at once. Neither the model nor a trace sees it.</summary>
    public Func<CancellationToken, ValueTask<ApiCredential?>>? Credential { get; init; }

    /// <summary>See <see cref="OutboundUrlPolicy"/>. Needed only for a server inside your own network.</summary>
    public IReadOnlyList<string> InternalHosts { get; init; } = [];

    /// <summary>Optional name shared by the tools of this server, for rules and for choosing among many tools.</summary>
    public string? Group { get; init; }

    /// <summary>For one call, including a wait for a free session.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How many calls can run at the same time. Each one has a session of its own meanwhile.</summary>
    public int MaxSessions { get; init; } = 4;

    /// <summary>For an older server that has an SSE address, often ending in <c>/sse</c>. The length of its answers has no limit.</summary>
    public bool UseLegacySse { get; init; }

    /// <summary>The name and version the server sees, for example in its logs.</summary>
    public McpClientIdentity Identity { get; init; } = new("ShahAgent.Connectors");
}

/// <summary>A tool as the server describes it. All of it is text from outside.</summary>
/// <param name="ReadOnlyHint">The server's own claim that the tool changes nothing. Decide yourself whether to believe it.</param>
/// <param name="Fingerprint">Changes when the description or the arguments change. Store it once you have checked the tool.</param>
public sealed record McpToolInfo(
    string Name,
    string Description,
    System.Text.Json.JsonElement? InputSchema,
    bool? ReadOnlyHint,
    string Fingerprint);

/// <summary>A tool you have checked.</summary>
/// <param name="Fingerprint">The <see cref="McpToolInfo.Fingerprint"/> from when you checked it.</param>
/// <param name="IsReadOnly">See <see cref="McpConnector.Tool"/>.</param>
/// <param name="Description">See <see cref="McpConnector.Tool"/>.</param>
/// <param name="ToolName">See <see cref="McpConnector.Tool"/>.</param>
public sealed record McpAcceptedTool(
    string Name,
    string Fingerprint,
    bool IsReadOnly = false,
    string? Description = null,
    string? ToolName = null);

/// <param name="HeldBack">Not offered until you have checked them again.</param>
public sealed record McpToolOffer(IReadOnlyList<Microsoft.Extensions.AI.AIFunction> Tools, IReadOnlyList<McpHeldBackTool> HeldBack);

/// <param name="Current">What the tool looks like now, or null when the server no longer has it.</param>
public sealed record McpHeldBackTool(string Name, McpToolInfo? Current);
