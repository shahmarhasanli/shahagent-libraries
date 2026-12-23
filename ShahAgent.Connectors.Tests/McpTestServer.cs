using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Connectors.Tests;

/// <summary>A small MCP server. It gives every connection its own session and refuses a session it does not know.</summary>
internal sealed class McpTestServer : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, int> _busy = new();
    private int _sessions;

    public string Tools { get; set; } = """
        [{"name":"delivery.eta","description":"When an order arrives.","annotations":{"readOnlyHint":true},
          "inputSchema":{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","description":"Order number."},"days":{"type":"integer"}},"required":["orderId"]}},
         {"name":"cancel","description":"Cancels a delivery.","inputSchema":{"type":"object","properties":{"orderId":{"type":"string"}}}}]
        """;

    /// <summary>Answers a tool call: a status, and the <c>result</c> or <c>error</c> of the message.</summary>
    public Func<JsonElement, Task<(int Status, string Message)>> OnCall { get; set; } =
        _ => Task.FromResult((200, """ "result":{"content":[{"type":"text","text":"Tomorrow"}]} """));

    public ConcurrentQueue<JsonElement> Calls { get; } = [];

    public ConcurrentQueue<(string Url, string? Key)> Requests { get; } = [];

    public ConcurrentDictionary<string, bool> OpenSessions { get; } = [];

    public bool SharedByTwoCalls { get; private set; }

    public bool AnnounceChange { get; set; }

    public int Status { get; set; } = 200;

    public bool HangsOnClose { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
        if (Status != 200)
        {
            return new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent("Refused") };
        }

        var session = request.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.Single() : null;
        if (session is not null && !OpenSessions.ContainsKey(session))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Session not found") };
        }

        if (request.Method == HttpMethod.Delete)
        {
            if (HangsOnClose)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            OpenSessions.TryRemove(session!, out _);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        var message = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
        if (!message.TryGetProperty("id", out var id))
        {
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        var status = 200;
        string answer;
        var notice = string.Empty;
        switch (message.GetProperty("method").GetString())
        {
            case "initialize":
                session = $"s{Interlocked.Increment(ref _sessions)}";
                OpenSessions[session] = true;
                answer = """ "result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":true}},"serverInfo":{"name":"post","version":"1"},"instructions":"Be quick."} """;
                break;
            case "tools/list":
                answer = $$""" "result":{"tools":{{Tools}}} """;
                break;
            case "tools/call":
                var call = message.GetProperty("params");
                Calls.Enqueue(call);
                SharedByTwoCalls |= _busy.AddOrUpdate(session!, 1, (_, count) => count + 1) > 1;
                (status, answer) = await OnCall(call).WaitAsync(cancellationToken);
                _busy.AddOrUpdate(session!, 0, (_, count) => count - 1);
                notice = AnnounceChange ? "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\n\n" : string.Empty;
                break;
            default:
                answer = """ "error":{"code":-32601,"message":"Method not found"} """;
                break;
        }

        var body = $$"""{"jsonrpc":"2.0","id":{{id}},{{answer.ReplaceLineEndings(" ")}}}""";
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($"{notice}event: message\ndata: {body}\n\n", Encoding.UTF8, "text/event-stream"),
        };
        response.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        return response;
    }
}
