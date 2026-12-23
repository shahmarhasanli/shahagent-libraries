using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ShahAgent.Connectors;

/// <summary>What an MCP server is told about the app that connects to it.</summary>
public sealed record McpClientIdentity(string Name, string Version = "1.0.0");

/// <summary>
/// An MCP session on the official SDK. It reads every page of <c>tools/list</c>, negotiates the protocol version and closes
/// the session on the server when it is disposed. Most apps use <see cref="McpConnector"/> instead.
/// </summary>
public sealed class McpSdkClientSession : IMcpClientSession
{
    /// <summary>A longer result is cut before it reaches the model.</summary>
    public const int MaxResultLength = 256 * 1024;

    private readonly McpClient _client;
    private readonly IAsyncDisposable _toolListChangedRegistration;
    private readonly McpTransportAuthContext _auth;
    private readonly TimeSpan _requestTimeout;
    private int _toolListChanged;

    private McpSdkClientSession(McpClient client, McpTransportAuthContext auth, TimeSpan requestTimeout)
    {
        _client = client;
        _auth = auth;
        _requestTimeout = requestTimeout;
        _toolListChangedRegistration = client.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                Interlocked.Exchange(ref _toolListChanged, 1);
                return ValueTask.CompletedTask;
            });
    }

    public McpSessionInfo SessionInfo => new(
        _client.NegotiatedProtocolVersion ?? string.Empty,
        _client.ServerInfo?.Name,
        _client.ServerInfo?.Version,
        _client.ServerInstructions,
        _client.ServerCapabilities?.Resources is not null);

    /// <param name="httpClient">
    /// Must run every request through <see cref="OutboundHttpHandler"/> and, for clear errors,
    /// <see cref="McpAuthChallengeHandler"/>. The first also covers the message endpoint a legacy SSE server
    /// announces. It must not carry its own overall timeout: the SSE stream stays open for the
    /// session's life, so each request is bounded by <paramref name="requestTimeout"/> instead.
    /// </param>
    public static async Task<McpSdkClientSession> ConnectAsync(
        HttpClient httpClient,
        McpTransportEndpoint endpoint,
        McpTransportAuthContext auth,
        TimeSpan requestTimeout,
        McpClientIdentity identity,
        ILoggerFactory? loggerFactory = null,
        CancellationToken cancellationToken = default)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = endpoint.EndpointUrl,
                Name = $"{identity.Name} MCP",
                TransportMode = McpTransportTypes.Normalize(endpoint.Transport) == McpTransportTypes.SseLegacy
                    ? HttpTransportMode.Sse
                    : HttpTransportMode.StreamableHttp,
                AdditionalHeaders = BuildAuthHeaders(auth),
                ConnectionTimeout = requestTimeout,
                // Pooled sessions would each hold an open GET otherwise; tool-list changes still
                // arrive on the responses to calls, as they did before.
                EnableStandaloneGetStream = false,
            },
            httpClient,
            loggerFactory,
            ownsHttpClient: false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);
        try
        {
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = identity.Name, Version = identity.Version },
                    InitializationTimeout = requestTimeout,
                },
                loggerFactory,
                timeout.Token);

            return new McpSdkClientSession(client, auth, requestTimeout);
        }
        catch (Exception ex) when (Translate(ex, auth, "MCP initialize failed", cancellationToken) is { } translated)
        {
            await transport.DisposeAsync();
            throw translated;
        }
    }

    public async Task<IReadOnlyList<McpDiscoveredTool>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            // The SDK follows nextCursor, so servers that page their tool list are read in full.
            var tools = await _client.ListToolsAsync(cancellationToken: timeout.Token);
            return tools
                .Select(tool => tool.ProtocolTool)
                .Where(tool => !string.IsNullOrWhiteSpace(tool.Name))
                .Select(tool => new McpDiscoveredTool(
                    tool.Name.Trim(),
                    tool.Description?.Trim() ?? string.Empty,
                    tool.InputSchema.ValueKind is JsonValueKind.Undefined ? null : tool.InputSchema.Clone(),
                    tool.Annotations?.ReadOnlyHint))
                .ToList();
        }
        catch (Exception ex) when (Translate(ex, _auth, "MCP request failed", cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public async Task<string> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
        => (await CallToolWithStatusAsync(toolName, arguments, cancellationToken)).Text;

    public async Task<McpToolResult> CallToolWithStatusAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            var result = await _client.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token);
            return new McpToolResult(NormalizeResult(result), result.IsError is true);
        }
        catch (Exception ex) when (Translate(ex, _auth, "MCP request failed", cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public bool TryConsumeToolListChanged() => Interlocked.Exchange(ref _toolListChanged, 0) == 1;

    public async Task<IReadOnlyList<McpDiscoveredResource>> ListResourcesAsync(CancellationToken cancellationToken = default)
    {
        if (_client.ServerCapabilities?.Resources is null)
        {
            return [];
        }

        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            var resources = await _client.ListResourcesAsync(cancellationToken: timeout.Token);
            return resources
                .Where(resource => !string.IsNullOrWhiteSpace(resource.Uri))
                .Select(resource => new McpDiscoveredResource(
                    resource.Uri.Trim(),
                    (string.IsNullOrWhiteSpace(resource.Title) ? resource.Name : resource.Title)?.Trim() ?? resource.Uri.Trim(),
                    resource.Description?.Trim() ?? string.Empty,
                    resource.MimeType))
                .ToList();
        }
        catch (Exception ex) when (Translate(ex, _auth, "MCP request failed", cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public async Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            var result = await _client.ReadResourceAsync(uri, cancellationToken: timeout.Token);
            var parts = result.Contents.Select(content => content switch
            {
                TextResourceContents text => text.Text,
                BlobResourceContents blob => $"[binary content, {blob.MimeType ?? "unknown type"}, not shown]",
                _ => string.Empty,
            });
            var combined = string.Join("\n\n", parts.Where(part => !string.IsNullOrEmpty(part)));
            return combined.Length <= MaxResultLength
                ? combined
                : combined[..MaxResultLength] + "\n[truncated: the resource is longer than the platform passes on]";
        }
        catch (Exception ex) when (Translate(ex, _auth, "MCP request failed", cancellationToken) is { } translated)
        {
            throw translated;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _toolListChangedRegistration.DisposeAsync();
        await _client.DisposeAsync();
    }

    /// <summary>
    /// The result goes through the same normalizer as before (structured content first, then the
    /// text blocks, the error text when the tool failed), so the model sees an unchanged shape.
    /// </summary>
    public static string NormalizeResult(CallToolResult result)
    {
        var element = JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions);
        var text = McpToolResultNormalizer.Normalize(element);
        return text.Length <= MaxResultLength
            ? text
            : text[..MaxResultLength] + "\n[truncated: the tool returned more than the platform passes on]";
    }

    /// <summary>The headers <see cref="ApiToolHttpAuth"/> would put on a request, so auth rules live in one place.</summary>
    public static Dictionary<string, string> BuildAuthHeaders(McpTransportAuthContext auth)
    {
        using var probe = new HttpRequestMessage(HttpMethod.Post, "https://localhost/");
        ApiToolHttpAuth.Apply(probe, auth.AuthType, auth.AuthHeaderName, auth.AuthValue);
        return probe.Headers.ToDictionary(
            header => header.Key,
            header => string.Join(",", header.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        return timeout;
    }

    /// <summary>
    /// Keeps the error wording callers already see: an auth failure explains whether a
    /// credential was sent, and a JSON-RPC error reads "MCP error: …". The caller's own cancellation
    /// is left alone; a timeout becomes a plain failure rather than a cancellation.
    /// </summary>
    private static Exception? Translate(
        Exception exception,
        McpTransportAuthContext auth,
        string summary,
        CancellationToken callerToken)
    {
        if (exception is OperationCanceledException && callerToken.IsCancellationRequested)
        {
            return null;
        }

        return exception switch
        {
            OperationCanceledException => new TimeoutException($"{summary}: the server did not answer in time.", exception),
            HttpRequestException { StatusCode: { } status } => new InvalidOperationException(
                McpHttpFailure.Describe(summary, status, auth, exception.Message),
                exception),
            McpProtocolException protocol => new InvalidOperationException($"MCP error: {protocol.Message}", exception),
            McpException mcp when FindStatus(mcp) is { } status => new InvalidOperationException(
                McpHttpFailure.Describe(summary, status, auth, mcp.Message),
                exception),
            _ => null,
        };
    }

    internal static HttpStatusCode? FindStatus(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
            {
                return status;
            }
        }

        return null;
    }
}
