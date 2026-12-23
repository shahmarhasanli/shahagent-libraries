using System.Net;
using System.Text;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using ShahAgent.Documents;

using Xunit;

namespace ShahAgent.Documents.Tests;

public sealed class AzureDocumentIntelligenceOcrEngineTests
{
    private const string Endpoint = "https://ocr.example.test/";
    private const string OperationUrl = "https://ocr.example.test/documentintelligence/documentModels/prebuilt-layout/analyzeResults/op-1?api-version=2024-11-30";
    private static readonly OcrPageImage Page = new([1, 2, 3], "image/jpeg", 100, 100);

    private const string LayoutResult = """
        {
          "status": "succeeded",
          "analyzeResult": {
            "content": "Warranty Terms ...",
            "paragraphs": [
              { "role": "pageHeader", "content": "ACME Corp", "spans": [{ "offset": 0, "length": 9 }] },
              { "role": "title", "content": "Warranty Terms", "spans": [{ "offset": 10, "length": 14 }] },
              { "content": "Two years on all parts.", "spans": [{ "offset": 25, "length": 23 }] },
              { "content": "Part", "spans": [{ "offset": 50, "length": 4 }] },
              { "content": "Years", "spans": [{ "offset": 55, "length": 5 }] },
              { "role": "pageNumber", "content": "1", "spans": [{ "offset": 90, "length": 1 }] }
            ],
            "tables": [
              {
                "rowCount": 2,
                "columnCount": 2,
                "spans": [{ "offset": 50, "length": 30 }],
                "cells": [
                  { "rowIndex": 0, "columnIndex": 0, "content": "Part" },
                  { "rowIndex": 0, "columnIndex": 1, "content": "Years" },
                  { "rowIndex": 1, "columnIndex": 0, "content": "Motor | pump" },
                  { "rowIndex": 1, "columnIndex": 1, "content": "2" }
                ]
              }
            ]
          }
        }
        """;

    [Fact]
    public async Task ReadPageAsync_AnalysisSucceeds_ReturnsMarkdownWithHeadingsAndTableRows()
    {
        var server = new FakeDocumentIntelligence(
            Accepted(),
            Json(LayoutResult));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("azure-document-intelligence/prebuilt-layout", result.Model);
        Assert.Equal(
            "# Warranty Terms\n\nTwo years on all parts.\n\n| Part | Years |\n| --- | --- |\n| Motor / pump | 2 |",
            result.Text);

        var upload = server.Requests[0];
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal(
            "https://ocr.example.test/documentintelligence/documentModels/prebuilt-layout:analyze?api-version=2024-11-30",
            upload.Uri.ToString());
        Assert.Equal("image/jpeg", upload.ContentType);
        Assert.Equal("test-key", upload.ApiKey);
    }

    [Fact]
    public async Task ReadPageAsync_MarkdownParsesIntoHeadingParagraphAndTableBlocks()
    {
        var server = new FakeDocumentIntelligence(Accepted(), Json(LayoutResult));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);
        var blocks = PlainTextDocumentBlockExtractor.Extract(result.Text!);

        Assert.Contains(blocks, block => block is { Kind: DocumentBlockKind.Heading, Text: "Warranty Terms" });
        Assert.Contains(blocks, block => block.Kind == DocumentBlockKind.TableRow && block.Text.Contains("Motor / pump", StringComparison.Ordinal));
        Assert.DoesNotContain(blocks, block => block.Text.Contains("ACME Corp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadPageAsync_AnalysisStillRunning_PollsUntilItFinishes()
    {
        var server = new FakeDocumentIntelligence(
            Accepted(),
            Json("""{ "status": "notStarted" }"""),
            Json("""{ "status": "running" }"""),
            Json("""{ "status": "succeeded", "analyzeResult": { "content": "Plain page text" } }"""));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Equal("Plain page text", result.Text);
        Assert.Equal(4, server.Requests.Count);
        Assert.All(server.Requests.Skip(1), request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(OperationUrl, request.Uri.ToString());
            Assert.Equal("test-key", request.ApiKey);
        });
    }

    [Fact]
    public async Task ReadPageAsync_AnalysisFails_ReturnsTheServiceErrorInsteadOfThrowing()
    {
        var server = new FakeDocumentIntelligence(
            Accepted(),
            Json("""{ "status": "failed", "error": { "code": "InvalidContent", "message": "The file is corrupted." } }"""));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Contains("The file is corrupted.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadPageAsync_KeyRejected_ReturnsErrorWithoutTheKey()
    {
        var server = new FakeDocumentIntelligence(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{ "error": { "code": "401", "message": "Access denied due to invalid subscription key." } }"""),
            });

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Contains("HTTP 401", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadPageAsync_ServiceUnreachable_ReturnsError()
    {
        var server = new FakeDocumentIntelligence(_ => throw new HttpRequestException("connection refused"));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Equal("Azure Document Intelligence could not be reached.", result.Error);
    }

    [Fact]
    public async Task ReadPageAsync_AnalysisNeverFinishes_TimesOutWithError()
    {
        var server = new FakeDocumentIntelligence(request => request.Method == HttpMethod.Post
            ? Accepted()
            : Json("""{ "status": "running" }"""));

        var result = await CreateEngine(server, settings => { settings.TimeoutSeconds = 1; settings.PollIntervalMilliseconds = 50; })
            .ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Contains("did not finish within 1 seconds", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadPageAsync_OperationOnAnotherHost_IsNotPolledWithTheKey()
    {
        var server = new FakeDocumentIntelligence(Accepted("https://attacker.example.test/op"));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.NotNull(result.Error);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(null, "test-key")]
    [InlineData(Endpoint, null)]
    [InlineData("not a url", "test-key")]
    public async Task ReadPageAsync_NotConfigured_ReturnsErrorWithoutCallingTheService(string? endpoint, string? apiKey)
    {
        var server = new FakeDocumentIntelligence(Json("{}"));

        var result = await CreateEngine(server, settings => { settings.Endpoint = endpoint; settings.ApiKey = apiKey; })
            .ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Equal(AzureDocumentIntelligenceOcrEngine.NotConfiguredError, result.Error);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ReadPageAsync_RateLimitedThenAccepted_RetriesAndReadsThePage()
    {
        var server = new FakeDocumentIntelligence(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            Accepted(),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            Json("""{ "status": "succeeded", "analyzeResult": { "content": "Page after retry" } }"""));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal("Page after retry", result.Text);
        Assert.Equal(4, server.Requests.Count);
        Assert.All(server.Requests.Take(2), request => Assert.Equal(HttpMethod.Post, request.Method));
        Assert.All(server.Requests.Take(2), request => Assert.Equal("image/jpeg", request.ContentType));
    }

    [Fact]
    public async Task ReadPageAsync_StillRateLimitedAfterAllRetries_ReturnsError()
    {
        var server = new FakeDocumentIntelligence(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var result = await CreateEngine(server, settings => settings.MaxRetries = 2).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Contains("HTTP 429", result.Error, StringComparison.Ordinal);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task ReadPageAsync_BadRequest_IsNotRetried()
    {
        var server = new FakeDocumentIntelligence(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{ "error": { "code": "InvalidRequest", "message": "Image too large." } }"""),
        });

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Contains("Image too large.", result.Error, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ReadPageAsync_KeyWithTrailingNewline_IsSentTrimmed()
    {
        var server = new FakeDocumentIntelligence(Accepted(), Json("""{ "status": "succeeded", "analyzeResult": { "content": "Text" } }"""));

        var result = await CreateEngine(server, settings => settings.ApiKey = "test-key\r\n").ReadPageAsync(Page, CancellationToken.None);

        Assert.Equal("Text", result.Text);
        Assert.All(server.Requests, request => Assert.Equal("test-key", request.ApiKey));
    }

    [Fact]
    public async Task ReadPageAsync_KeyWithControlCharacterInside_IsTreatedAsNotConfigured()
    {
        var server = new FakeDocumentIntelligence(Json("{}"));

        var result = await CreateEngine(server, settings => settings.ApiKey = "test\nkey").ReadPageAsync(Page, CancellationToken.None);

        Assert.Equal(AzureDocumentIntelligenceOcrEngine.NotConfiguredError, result.Error);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ReadPageAsync_StatusOfUnexpectedType_ReturnsErrorInsteadOfThrowing()
    {
        var server = new FakeDocumentIntelligence(Accepted(), Json("""{ "status": 3 }"""));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Equal("Azure Document Intelligence returned an unreadable response.", result.Error);
    }

    [Fact]
    public async Task ReadPageAsync_OperationOnAnotherPort_IsNotPolledWithTheKey()
    {
        var server = new FakeDocumentIntelligence(Accepted("https://ocr.example.test:8443/op"));

        var result = await CreateEngine(server).ReadPageAsync(Page, CancellationToken.None);

        Assert.Null(result.Text);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ReadPageAsync_CallerCancels_Throws()
    {
        var server = new FakeDocumentIntelligence(Accepted(), Json("""{ "status": "running" }"""));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateEngine(server).ReadPageAsync(Page, cancellation.Token));
    }

    private static AzureDocumentIntelligenceOcrEngine CreateEngine(
        FakeDocumentIntelligence server,
        Action<AzureDocumentIntelligenceOcrSettings>? configure = null)
    {
        var settings = new AzureDocumentIntelligenceOcrSettings
        {
            Endpoint = Endpoint,
            ApiKey = "test-key",
            PollIntervalMilliseconds = 0,
            RetryDelayMilliseconds = 0,
        };
        configure?.Invoke(settings);
        return new AzureDocumentIntelligenceOcrEngine(
            new SingleClientFactory(server),
            Options.Create(settings),
            NullLogger<AzureDocumentIntelligenceOcrEngine>.Instance);
    }

    private static HttpResponseMessage Accepted(string operationUrl = OperationUrl)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Accepted);
        response.Headers.Add("Operation-Location", operationUrl);
        return response;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? ApiKey, string? ContentType);

    private sealed class FakeDocumentIntelligence : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public FakeDocumentIntelligence(params HttpResponseMessage[] responses)
        {
            var queue = new Queue<HttpResponseMessage>(responses);
            _respond = _ => queue.Dequeue();
        }

        public FakeDocumentIntelligence(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var keys) ? keys.Single() : null,
                request.Content?.Headers.ContentType?.MediaType));
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
