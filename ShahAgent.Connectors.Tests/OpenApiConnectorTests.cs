using System.Net;
using System.Text.Json;

using Microsoft.Extensions.AI;

using ShahAgent.Agents;

using Xunit;

namespace ShahAgent.Connectors.Tests;

public sealed class OpenApiConnectorTests
{
    private const string Spec = """
        openapi: 3.0.3
        info: { title: Shop, version: "1" }
        servers: [{ url: "https://api.example.com/v1" }]
        paths:
          /orders/{order-id}:
            get:
              operationId: getOrder
              description: Finds an order.
              parameters:
                - { name: order-id, in: path, required: true, description: Order number., schema: { type: string } }
                - { name: full, in: query, schema: { type: boolean, default: false } }
            delete:
              operationId: deleteOrder
              parameters: [{ name: order-id, in: path, required: true, schema: { type: string } }]
          /refunds:
            post:
              operationId: refundOrder
              description: Pays money back.
              requestBody:
                required: true
                content:
                  application/json:
                    schema:
                      type: object
                      required: [orderId]
                      properties: { orderId: { type: string }, amount: { type: number, description: Left out means everything. }, tags: { type: array, items: { type: string } } }
        """;

    private readonly Api _api = new();

    [Fact]
    public void OnlyNamedOperations_BecomeTools()
    {
        var connector = Load();

        var tool = Assert.Single(connector.Tools("getOrder"));

        Assert.Equal(3, connector.Spec.Operations.Count);
        Assert.Equal(("getOrder", "Finds an order."), (tool.Name, tool.Description));
        Assert.Throws<ConnectorException>(() => connector.Tools("getorder"));
        Assert.Throws<ConnectorException>(() => connector.Tool("getOrder", answerPath: "$.items[?("));
    }

    [Fact]
    public void Tool_DescribesItsParametersToTheModel()
    {
        var schema = Load().Tool("getOrder").JsonSchema;

        Assert.Equal(
            """{"type":"object","properties":{"order_id":{"type":"string","description":"Order number. Location: path."},"full":{"type":"boolean","description":"full Location: query. Default: false."}},"required":["order_id"]}""",
            schema.GetRawText());
    }

    [Theory]
    [InlineData("getOrder", false, "GET https://api.example.com/v1/orders/{order-id}")]
    [InlineData("deleteOrder", true, "DELETE https://api.example.com/v1/orders/{order-id}")]
    [InlineData("refundOrder", true, "POST https://api.example.com/v1/refunds")]
    public async Task Rules_SeeWhatTheToolDoes(string operationId, bool isWrite, string toolId)
    {
        ToolCall? seen = null;
        var tool = Load(new() { Group = "shop" }).Tools(operationId).WithGuards(new(), onChecked: (call, _) => seen = call).Cast<AIFunction>().Single();

        await tool.InvokeAsync(new() { ["order_id"] = "7" });

        Assert.Equal((isWrite, toolId, "shop"), (seen!.IsWrite, seen.ToolId, seen.Group));
    }

    [Fact]
    public async Task Call_SendsTheCredentialAndTypedArguments()
    {
        var keys = new Queue<string>(["old-key", "new-key"]);
        var connector = Load(new() { Credential = _ => new(ApiCredential.Bearer(keys.Dequeue())), Headers = [new("Accept-Language", "az")] });
        _api.Answer = """{"id":"A-1","total":2.50,"name":"Çay"}""";

        var read = await connector.Tool("getOrder").InvokeAsync(Json("""{"order_id":"A-1","full":true}"""));
        await connector.Tool("refundOrder").InvokeAsync(new() { ["orderId"] = "00123", ["amount"] = 2.5m, ["tags"] = new[] { "late" } });

        Assert.Equal("""{"status":200,"truncated":false,"body":{"id":"A-1","total":2.50,"name":"Çay"}}""", read);
        Assert.Equal(
            [
                "GET https://api.example.com/v1/orders/A-1?full=true Bearer old-key az ",
                """POST https://api.example.com/v1/refunds Bearer new-key az {"orderId":"00123","amount":2.5,"tags":["late"]}""",
            ],
            _api.Requests);
    }

    [Fact]
    public async Task AnswerPath_GivesTheModelOnlyThatPart()
    {
        _api.Answer = """{"customer":{"email":"private@example.com"},"status":"sent"}""";

        var result = await Load().Tool("getOrder", answerPath: "$.status").InvokeAsync(Json("""{"order_id":"7"}"""));

        Assert.Equal("""{"status":200,"truncated":false,"body":"sent"}""", result);
    }

    [Theory]
    [InlineData("getOrder", "{}", "order_id")]
    [InlineData("getOrder", """{"order_id":".."}""", "path")]
    [InlineData("getOrder", """{"order_id":"7/../../users"}""", "path")]
    [InlineData("refundOrder", """{"orderId":"7","amonut":5}""", "amonut")]
    public async Task UnusableArguments_AreExplainedAndNotSent(string operationId, string arguments, string mention)
    {
        var error = JsonElement.Parse((string)(await Load().Tool(operationId).InvokeAsync(Json(arguments)))!);

        Assert.Empty(_api.Requests);
        Assert.Equal(AiToolErrorCategory.Validation, error.GetProperty("errorCategory").GetString());
        Assert.Contains(mention, error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("getOrder", 503, "transient", true)]
    [InlineData("getOrder", 404, "validation", false)]
    [InlineData("refundOrder", 503, "transient", false)]
    [InlineData("refundOrder", 408, "transient", false)]
    [InlineData("refundOrder", 429, "transient", true)]
    [InlineData("refundOrder", 403, "permission", false)]
    public async Task ErrorFromTheApi_IsRetriedOnlyWhenThatIsSafe(string operationId, int status, string category, bool isRetryable)
    {
        _api.Status = (HttpStatusCode)status;
        _api.Answer = """{"reason":"why"}""";

        var error = JsonElement.Parse((string)(await Load().Tool(operationId).InvokeAsync(Valid(operationId)))!);

        Assert.Equal((category, isRetryable), (error.GetProperty("errorCategory").GetString(), error.GetProperty("isRetryable").GetBoolean()));
        Assert.Equal("why", error.GetProperty("body").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("getOrder", true)]
    [InlineData("refundOrder", false)]
    public async Task NoAnswer_IsRetriedOnlyForAReadAndShowsNoDetails(string operationId, bool isRetryable)
    {
        foreach (var failure in new[] { new HttpRequestException("10.0.0.7 refused"), null })
        {
            _api.Failure = failure;
            _api.Stall = failure is null;

            var result = (string)(await Load(new() { Timeout = TimeSpan.FromMilliseconds(100) }).Tool(operationId).InvokeAsync(Valid(operationId)))!;

            Assert.Equal(isRetryable, JsonElement.Parse(result).GetProperty("isRetryable").GetBoolean());
            Assert.DoesNotContain("10.0.0.7", result);
        }
    }

    [Fact]
    public async Task CancelledRun_IsNotATimeout()
    {
        _api.Stall = true;
        using var cancelled = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Load().Tool("getOrder").InvokeAsync(Valid("getOrder"), cancelled.Token).AsTask());
    }

    [Theory]
    [InlineData("http://api.example.com")]
    [InlineData("https://10.0.0.5")]
    [InlineData("/v1")]
    public void AddressThatMayNotBeUsed_IsRefusedAtOnce(string baseUrl)
        => Assert.Throws<ConnectorException>(() => Load(new() { BaseUrl = baseUrl }));

    [Fact]
    public async Task InternalApi_WorksWithTheDefaultClientWhenNamed()
    {
        await using var server = new LoopbackServer("200 OK", "Content-Length: 2\r\n\r\n{}");

        var tool = OpenApiConnector.Load(Spec, new() { BaseUrl = server.Url, InternalHosts = ["127.0.0.1"] }).Tool("getOrder");

        Assert.Equal("""{"status":200,"truncated":false,"body":{}}""", await tool.InvokeAsync(Valid("getOrder")));
    }

    [Fact]
    public void Credential_NeverShowsItsSecret()
    {
        Assert.Equal("apiKey credential", ApiCredential.Query("key", "s3cret").ToString());
        Assert.Throws<ArgumentException>(() => ApiCredential.Bearer(" "));
    }

    private OpenApiConnector Load(ApiConnection? connection = null)
        => OpenApiConnector.Load(Spec, connection ?? new(), new HttpClient(_api, disposeHandler: false));

    private static AIFunctionArguments Valid(string operationId)
        => Json(operationId == "getOrder" ? """{"order_id":"7"}""" : """{"orderId":"7"}""");

    private static AIFunctionArguments Json(string arguments)
        => new(JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments)!);

    private sealed class Api : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public string Answer { get; set; } = "{}";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Exception? Failure { get; set; }

        public bool Stall { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri} {request.Headers.Authorization} {request.Headers.AcceptLanguage} {body}");
            if (Stall)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Failure is null ? new HttpResponseMessage(Status) { Content = new StringContent(Answer) } : throw Failure;
        }
    }
}
