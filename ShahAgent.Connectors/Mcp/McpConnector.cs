using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

using ModelContextProtocol;

using ShahAgent.Agents;

namespace ShahAgent.Connectors;

/// <summary>
/// Turns an MCP server into tools for an agent. Create it once per server and credential and keep it; the tools can be used
/// for many runs at the same time. A server may remember things per session, and runs take turns with the sessions, so when
/// people sign in to the server themselves, give each of them a connector of their own.
/// </summary>
public sealed partial class McpConnector : IAsyncDisposable
{
    private const long MaxAnswerBytes = 10 * 1024 * 1024;
    private const int MaxServerMessageLength = 600;

    private readonly Uri _url;
    private readonly McpConnection _connection;
    private readonly HttpClient? _ownClient;
    private readonly McpConnectionPool _sessions;
    private readonly SemaphoreSlim _free;
    private readonly ConcurrentStack<int> _freeSessions;
    private readonly string _toolIdPrefix;
    private volatile bool _toolsChanged;

    private McpConnector(Uri url, McpConnection connection, HttpClient? client)
    {
        _url = url;
        _connection = connection;
        _ownClient = client is null ? NewClient(connection) : null;
        _free = new SemaphoreSlim(connection.MaxSessions);
        _freeSessions = new ConcurrentStack<int>(Enumerable.Range(0, connection.MaxSessions));
        _toolIdPrefix = BuildToolIdPrefix(url);

        var http = client ?? _ownClient!;
        _sessions = new McpConnectionPool(async (endpoint, auth, cancellationToken) => await McpSdkClientSession.ConnectAsync(
            http, endpoint, auth, connection.Timeout, connection.Identity, cancellationToken: cancellationToken));
    }

    /// <summary>Everything the server offered at the last <see cref="RefreshAsync"/>. Nothing of it reaches a model by itself.</summary>
    public IReadOnlyList<McpToolInfo> Available { get; private set; } = [];

    /// <summary>
    /// What the server says about its use. Text from outside: show it to a model only inside <c>UntrustedPromptContent</c>.
    /// </summary>
    public string? Instructions { get; private set; }

    /// <summary>The server has announced other tools since the last <see cref="RefreshAsync"/>. Not every server does.</summary>
    public bool ToolsChanged => _toolsChanged;

    /// <summary>Connects and reads which tools there are.</summary>
    /// <param name="client">
    /// Leave it out. The default connects only to where <paramref name="connection"/> allows; your own client is used as it is,
    /// for example in tests.
    /// </param>
    /// <exception cref="ConnectorException">The address is not allowed.</exception>
    /// <exception cref="InvalidOperationException">The server refused. The message says why.</exception>
    /// <exception cref="TimeoutException">The server did not answer in time.</exception>
    /// <exception cref="HttpRequestException">The server could not be reached.</exception>
    public static async Task<McpConnector> ConnectAsync(
        string url,
        McpConnection? connection = null,
        HttpClient? client = null,
        CancellationToken cancellationToken = default)
    {
        connection ??= new McpConnection();
        ArgumentOutOfRangeException.ThrowIfLessThan(connection.MaxSessions, 1);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
        {
            throw new ConnectorException("url", "The address of the MCP server is not complete.");
        }

        new OutboundUrlPolicy(connection.InternalHosts).CheckUrl(address);

        var connector = new McpConnector(address, connection, client);
        try
        {
            await connector.RefreshAsync(cancellationToken);
            return connector;
        }
        catch
        {
            await connector.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Reads again which tools there are, for example once an hour and when <see cref="ToolsChanged"/> is true. Tools you
    /// already have keep the description they had; ask for them again to use, or hold back, a changed one.
    /// </summary>
    /// <inheritdoc cref="ConnectAsync" path="/exception"/>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_connection.Timeout);
        try
        {
            await using var turn = await TakeSessionAsync(await GetCredentialAsync(timeout.Token), timeout.Token);
            // What was announced before this moment is in the list we read now.
            turn.Session.TryConsumeToolListChanged();
            _toolsChanged = false;
            try
            {
                var tools = await turn.Session.ListToolsAsync(timeout.Token);
                Available = tools
                    .Select(tool => new McpToolInfo(tool.Name, tool.Description, tool.InputSchema, tool.ReadOnlyHint, Fingerprint(tool)))
                    .ToList();
                Instructions = turn.Session.SessionInfo.Instructions;
            }
            catch
            {
                turn.MarkUnhealthy();
                throw;
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The MCP server did not answer in time.", ex);
        }
    }

    /// <summary>
    /// The named tools, as the server describes them now. Nothing is offered unless you name it. All of them count as tools
    /// that can change something. Add <c>WithGuards</c> before you give them to a model. The server can change a description at
    /// any time and so talk to your model: for a server you don't run yourself, use <see cref="AcceptedTools"/>.
    /// </summary>
    /// <exception cref="ConnectorException">The server has no such tool, or two tools would get the same name.</exception>
    public IReadOnlyList<AIFunction> Tools(params IEnumerable<string> names)
        => CheckNames(names.Select(name => Tool(name)).ToList());

    /// <summary>The tools that are still what you checked. A tool whose description or arguments changed is held back.</summary>
    /// <exception cref="ConnectorException">Two tools would get the same name.</exception>
    public McpToolOffer AcceptedTools(params IEnumerable<McpAcceptedTool> accepted)
    {
        var available = Available;
        var tools = new List<AIFunction>();
        var heldBack = new List<McpHeldBackTool>();
        foreach (var item in accepted)
        {
            var current = Find(available, item.Name);
            if (current is not null && current.Fingerprint == item.Fingerprint)
            {
                tools.Add(new McpToolFunction(this, current, item.IsReadOnly, item.Description, item.ToolName));
            }
            else
            {
                heldBack.Add(new McpHeldBackTool(item.Name, current));
            }
        }

        return new McpToolOffer(CheckNames(tools), heldBack);
    }

    /// <inheritdoc cref="Tools"/>
    /// <param name="isReadOnly">
    /// Set it only when you know that the tool changes nothing. Rules and approvals trust it, and a failed read may be repeated.
    /// </param>
    /// <param name="description">Better words for the model than the ones of the server.</param>
    /// <param name="toolName">Another name for the model, for example when two servers both have a tool named "search".</param>
    public AIFunction Tool(string name, bool isReadOnly = false, string? description = null, string? toolName = null)
        => new McpToolFunction(
            this,
            Find(Available, name) ?? throw new ConnectorException("name", $"The MCP server has no tool '{name}'."),
            isReadOnly,
            description,
            toolName);

    /// <summary>Closes the sessions. Calls that are still running fail.</summary>
    public ValueTask DisposeAsync()
    {
        _sessions.Dispose();
        _ownClient?.Dispose();
        return ValueTask.CompletedTask;
    }

    private static McpToolInfo? Find(IReadOnlyList<McpToolInfo> tools, string name)
        => tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));

    private static List<AIFunction> CheckNames(List<AIFunction> tools)
        => tools.GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } same
            ? throw new ConnectorException("toolName", $"Two tools would be named '{same.Key}'. Give one of them another name.")
            : tools;

    private static string Fingerprint(McpDiscoveredTool tool)
    {
        var text = $"{JsonSerializer.Serialize(tool.Description)}\n{McpToolSchemaFingerprint.Compute(tool.InputSchema)}";
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}";
    }

    /// <summary>
    /// The id says what the call really does, so an approval never fits a tool of another server. It is shown in traces, and
    /// some servers have a key in their path or query, so only a hash of those is in it.
    /// </summary>
    private static string BuildToolIdPrefix(Uri url)
    {
        var server = url.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return $"MCP {server}#{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url.PathAndQuery)))[..16]} ";
    }

    private static HttpClient NewClient(McpConnection connection)
        => new(new McpAuthChallengeHandler
        {
            InnerHandler = new McpResponseLimitHandler(MaxAnswerBytes, hasOpenStream: connection.UseLegacySse)
            {
                InnerHandler = SafeHttpClient.CreatePipeline(new OutboundUrlPolicy(connection.InternalHosts)),
            },
        })
        {
            // The session has its own limit per request; this one would also end the stream of an SSE session.
            Timeout = Timeout.InfiniteTimeSpan,
        };

    private async ValueTask<ApiCredential?> GetCredentialAsync(CancellationToken cancellationToken)
        => _connection.Credential is { } credential ? await credential(cancellationToken) : null;

    private async Task<Turn> TakeSessionAsync(ApiCredential? credential, CancellationToken cancellationToken)
    {
        await _free.WaitAsync(cancellationToken);

        // Last used first, so sessions that are not needed get old and are closed.
        _freeSessions.TryPop(out var number);
        try
        {
            var lease = await _sessions.LeaseAsync(
                number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new McpTransportEndpoint(
                    credential?.ApplyTo(_url) ?? _url,
                    _connection.UseLegacySse ? McpTransportTypes.SseLegacy : McpTransportTypes.StreamableHttp),
                credential?.ToMcpAuth() ?? new McpTransportAuthContext(ApiToolAuthTypes.None, string.Empty, null),
                cancellationToken);
            return new Turn(this, lease, number);
        }
        catch
        {
            GiveBack(number);
            throw;
        }
    }

    private void GiveBack(int number)
    {
        _freeSessions.Push(number);
        _free.Release();
    }

    [GeneratedRegex("[^A-Za-z0-9_-]+")]
    private static partial Regex NotAllowedInToolName();

    private sealed class Turn(McpConnector connector, IMcpPooledSessionLease lease, int number) : IAsyncDisposable
    {
        public IMcpClientSession Session => lease.Session;

        public void MarkUnhealthy() => lease.MarkUnhealthy();

        public async ValueTask DisposeAsync()
        {
            if (Session.TryConsumeToolListChanged())
            {
                connector._toolsChanged = true;
            }

            try
            {
                await lease.DisposeAsync();
            }
            finally
            {
                connector.GiveBack(number);
            }
        }
    }

    private sealed class McpToolFunction(
        McpConnector connector,
        McpToolInfo tool,
        bool isReadOnly,
        string? description,
        string? toolName) : AIFunction
    {
        public override string Name { get; } = BuildName(toolName ?? tool.Name);

        public override string Description { get; } = string.IsNullOrWhiteSpace(description) ? tool.Description : description.Trim();

        public override JsonElement JsonSchema { get; } = BuildSchema(tool.InputSchema);

        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            ToolMetadata.Create(connector._toolIdPrefix + tool.Name, !isReadOnly, connector._connection.Group);

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var properties = JsonSchema.GetProperty("properties");
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (name, value) in arguments)
            {
                // Without this, a refund with a misspelled "amount" could be sent without an amount.
                if (!properties.TryGetProperty(name, out _))
                {
                    return AiToolError.Serialize(AiToolErrorCategory.Validation, $"There is no parameter '{name}'. Nothing was sent.");
                }

                values[name] = ToArgument(value, AiToolArgumentSchema.FindProperty(tool.InputSchema, name));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(connector._connection.Timeout);

            var (answer, status) = await CallAsync(values, timeout.Token, cancellationToken);

            // Usually the server was restarted and no longer knows the session. But the tool may also have run, so only a
            // read is sent again.
            return status == HttpStatusCode.NotFound && isReadOnly
                ? (await CallAsync(values, timeout.Token, cancellationToken)).Answer
                : answer;
        }

        private async Task<(string Answer, HttpStatusCode? FailedWith)> CallAsync(
            Dictionary<string, object?> arguments,
            CancellationToken timeout,
            CancellationToken cancellationToken)
        {
            // Outside the try: a mistake in the app's own code must not look like a problem of the server.
            ApiCredential? credential;
            try
            {
                credential = await connector.GetCredentialAsync(timeout);
            }
            catch (OAuthTokenException ex)
            {
                return (ToolFailure.NotSignedIn(ex), null);
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return (DescribeNotConnected(ex), null);
            }

            Turn turn;
            try
            {
                turn = await connector.TakeSessionAsync(credential, timeout);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ObjectDisposedException)
            {
                return (DescribeNotConnected(ex), null);
            }

            await using (turn)
            {
                try
                {
                    var result = await turn.Session.CallToolWithStatusAsync(tool.Name, arguments, timeout);
                    return (result.IsError
                        ? AiToolError.Serialize(
                            AiToolErrorCategory.Validation,
                            "The tool reported an error.",
                            extra: new Dictionary<string, object?> { ["result"] = result.Text })
                        : result.Text, null);
                }
                catch (Exception ex) when (Refusal(ex) is { } refusal)
                {
                    return (refusal, null);
                }
                catch (Exception ex)
                {
                    turn.MarkUnhealthy();
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    return McpSdkClientSession.FindStatus(ex) switch
                    {
                        null => (ToolFailure.NoAnswer("The MCP server did not answer, or its answer could not be read.", !isReadOnly), null),
                        HttpStatusCode.NotFound => (ToolFailure.NoAnswer("The MCP server answered with status 404.", !isReadOnly), HttpStatusCode.NotFound),
                        { } status => (ToolFailure.FromStatus("The MCP server", (int)status, !isReadOnly), status),
                    };
                }
            }
        }

        private static string DescribeNotConnected(Exception exception)
            => exception is ConnectorException
                || McpSdkClientSession.FindStatus(exception) is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? AiToolError.Serialize(AiToolErrorCategory.Permission, "The MCP server can't be used with the current settings. Nothing was sent.")
                : AiToolError.Serialize(AiToolErrorCategory.Transient, "The MCP server could not be reached. Nothing was sent.", isRetryable: true);

        /// <summary>The server understood the call and refused it before it ran. The session is still good.</summary>
        private static string? Refusal(Exception exception)
        {
            if (exception.InnerException is not McpProtocolException
                { ErrorCode: McpErrorCode.InvalidParams or McpErrorCode.MethodNotFound or McpErrorCode.InvalidRequest } refusal)
            {
                return null;
            }

            var message = refusal.Message.Length <= MaxServerMessageLength ? refusal.Message : refusal.Message[..MaxServerMessageLength];
            return AiToolError.Serialize(
                AiToolErrorCategory.Validation,
                "The MCP server refused the call.",
                extra: new Dictionary<string, object?> { ["result"] = message });
        }

        private static string BuildName(string name)
        {
            var allowed = NotAllowedInToolName().Replace(name.Trim(), "_");
            return allowed.Length <= 64 ? allowed : allowed[..64];
        }

        /// <summary>Models sometimes send <c>"5"</c> for a number, or a number for a text. Servers that check their input refuse it.</summary>
        private static object? ToArgument(object? value, JsonElement? property)
        {
            var json = value as JsonElement? ?? JsonSerializer.SerializeToElement(value, AiToolError.JsonOptions);
            if (property is null)
            {
                return json;
            }

            if (json.ValueKind == JsonValueKind.String)
            {
                var (provided, converted) = AiToolArgumentSchema.Coerce(json.GetString(), property);
                return provided ? converted : json;
            }

            var types = AiToolArgumentSchema.AllowedTypes(property);
            var fits = json.ValueKind switch
            {
                JsonValueKind.Number => types.Contains("number") || types.Contains("integer"),
                JsonValueKind.True or JsonValueKind.False => types.Contains("boolean"),
                _ => true,
            };
            return fits || !types.Contains("string") ? json : json.GetRawText();
        }

        private static JsonElement BuildSchema(JsonElement? inputSchema)
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            if (inputSchema is { ValueKind: JsonValueKind.Object } schema)
            {
                if (schema.TryGetProperty("properties", out var declared) && declared.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in declared.EnumerateObject())
                    {
                        properties[property.Name] = AiToolArgumentSchema.ForProperty(schema, property.Name, description: null) is { } usable
                            ? JsonObject.Create(usable)
                            : new JsonObject { ["type"] = "string" };
                    }
                }

                if (schema.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array)
                {
                    foreach (var name in names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!))
                    {
                        if (properties.ContainsKey(name))
                        {
                            required.Add((JsonNode)name);
                        }
                    }
                }
            }

            return JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required });
        }
    }
}
