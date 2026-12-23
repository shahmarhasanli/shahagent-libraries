using System.Text.Json;

namespace ShahAgent.Connectors;

public static class McpTransportTypes
{
    public const string StreamableHttp = "streamableHttp";
    public const string SseLegacy = "sseLegacy";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        StreamableHttp,
        SseLegacy,
    };

    public static string Normalize(string? value)
        => string.Equals(value, SseLegacy, StringComparison.OrdinalIgnoreCase) ? SseLegacy : StreamableHttp;
}

/// <param name="Transport">One of <see cref="McpTransportTypes"/>.</param>
public sealed record McpTransportEndpoint(
    Uri EndpointUrl,
    string Transport);

/// <summary>The credential for a session. <see cref="ToString"/> never shows it.</summary>
/// <param name="AuthType">One of <see cref="ApiToolAuthTypes"/>.</param>
public sealed record McpTransportAuthContext(
    string AuthType,
    string AuthHeaderName,
    string? AuthValue)
{
    public override string ToString() => $"{AuthType} credential";
}

/// <param name="Instructions">What the server says about its use. Text from outside: never put it into a prompt as your own.</param>
/// <param name="SupportsResources">Whether the server announced resources.</param>
public sealed record McpSessionInfo(
    string ProtocolVersion,
    string? ServerName,
    string? ServerVersion,
    string? Instructions = null,
    bool SupportsResources = false);

/// <param name="ReadOnlyHint">The server's own claim that the tool changes nothing.</param>
public sealed record McpDiscoveredTool(
    string Name,
    string Description,
    JsonElement? InputSchema,
    bool? ReadOnlyHint = null);

/// <summary>A resource an MCP server publishes (<c>resources/list</c>).</summary>
public sealed record McpDiscoveredResource(
    string Uri,
    string Name,
    string Description,
    string? MimeType = null);

/// <summary>A tool parameter as text fields, for storing and for forms.</summary>
public sealed record McpToolParameterDefinition(
    string Name,
    string Description,
    bool IsRequired,
    string DefaultValue,
    string Example);

/// <param name="IsError">The tool ran, or was refused by the server, and reported a failure in <paramref name="Text"/>.</param>
public sealed record McpToolResult(string Text, bool IsError);

public interface IMcpClientSession : IAsyncDisposable
{
    McpSessionInfo SessionInfo { get; }

    Task<IReadOnlyList<McpDiscoveredTool>> ListToolsAsync(CancellationToken cancellationToken = default);

    Task<string> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default);

    /// <summary>Like <see cref="CallToolAsync"/>, and says whether the tool reported a failure.</summary>
    async Task<McpToolResult> CallToolWithStatusAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
        => new(await CallToolAsync(toolName, arguments, cancellationToken), IsError: false);

    /// <summary>
    /// True once after the server announced that its tool list changed, so the caller can schedule a
    /// refresh. Sessions that cannot hear notifications always answer false.
    /// </summary>
    bool TryConsumeToolListChanged() => false;

    /// <summary>Resources the server publishes. Sessions without resource support return none.</summary>
    Task<IReadOnlyList<McpDiscoveredResource>> ListResourcesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<McpDiscoveredResource>>([]);

    /// <summary>Reads one resource and returns its text content.</summary>
    Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This MCP client does not support reading resources.");
}
