using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ShahAgent.Documents;

/// <summary>
/// Server-wide connection to an Azure AI Document Intelligence resource (<c>KnowledgeBase:Ocr:AzureDocumentIntelligence</c>).
/// Keep it apart from any settings your app returns to clients: the API key must never leave the server. Set <see cref="ApiKey"/> through user secrets or environment
/// variables, never in a committed appsettings file.
/// </summary>
public sealed class AzureDocumentIntelligenceOcrSettings
{
    public const string SectionName = "KnowledgeBase:Ocr:AzureDocumentIntelligence";

    /// <summary>Resource endpoint, for example <c>https://my-resource.cognitiveservices.azure.com/</c>.</summary>
    public string? Endpoint { get; set; }

    public string? ApiKey { get; set; }

    public string ApiVersion { get; set; } = "2024-11-30";

    /// <summary><c>prebuilt-layout</c> keeps tables and headings; <c>prebuilt-read</c> is cheaper but returns plain lines.</summary>
    public string Model { get; set; } = "prebuilt-layout";

    /// <summary>Longest time one page may take, from upload to finished analysis.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Wait between status checks of a running analysis.</summary>
    public int PollIntervalMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Page images are shrunk to fit this many pixels on their longest side before upload. The Free (F0) tier accepts
    /// files up to 4 MB; lower this if large scans are rejected there.
    /// </summary>
    public int MaxImageDimension { get; set; } = 4096;

    /// <summary>Extra attempts after a rate limit (429), a server error (500, 502, 503, 504) or a network error.</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Wait before the first retry; it doubles each time, up to 10 seconds. A longer <c>Retry-After</c> wins.</summary>
    public int RetryDelayMilliseconds { get; set; } = 1000;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !ApiKey.Trim().Any(char.IsControl)
        && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}

/// <summary>
/// OCR through Azure AI Document Intelligence's REST analyze API: uploads the page image, polls the
/// <c>Operation-Location</c> until the analysis finishes, and turns the result into Markdown (headings, paragraphs,
/// tables as <c>|</c> rows) that <see cref="PlainTextDocumentBlockExtractor"/> parses. Failures come back as
/// <see cref="KnowledgeOcrPageResult.Error"/>; only caller cancellation throws.
/// </summary>
public sealed class AzureDocumentIntelligenceOcrEngine(
    IHttpClientFactory httpClientFactory,
    IOptions<AzureDocumentIntelligenceOcrSettings> options,
    ILogger<AzureDocumentIntelligenceOcrEngine> logger) : IKnowledgeOcrEngine
{
    public const string HttpClientName = nameof(AzureDocumentIntelligenceOcrEngine);
    public const string NotConfiguredError =
        "Azure Document Intelligence is not configured on this server (KnowledgeBase:Ocr:AzureDocumentIntelligence Endpoint and ApiKey).";

    private const string ApiKeyHeader = "Ocp-Apim-Subscription-Key";
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly AzureDocumentIntelligenceOcrSettings _settings = options.Value;

    // Secrets and environment variables often carry a trailing newline or space.
    private readonly string? _apiKey = options.Value.ApiKey?.Trim();

    public string Name => KnowledgeOcrEngines.AzureDocumentIntelligence;

    public int MaxImageDimension => Math.Clamp(_settings.MaxImageDimension, 1024, 10000);

    public async Task<KnowledgeOcrPageResult> ReadPageAsync(OcrPageImage image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!_settings.IsConfigured)
        {
            return Failure(NotConfiguredError);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
        var client = httpClientFactory.CreateClient(HttpClientName);

        try
        {
            var operationUrl = await StartAnalysisAsync(client, image, timeout.Token);
            if (operationUrl.Error is not null)
            {
                return Failure(operationUrl.Error);
            }

            return await PollAsync(client, operationUrl.Url!, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failure($"Azure Document Intelligence did not finish within {Math.Max(1, _settings.TimeoutSeconds)} seconds.");
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Azure Document Intelligence request failed");
            return Failure("Azure Document Intelligence could not be reached.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a JSON value of an unexpected kind (for example a numeric status).
            logger.LogWarning(exception, "Azure Document Intelligence returned an unreadable response");
            return Failure("Azure Document Intelligence returned an unreadable response.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Only the type is logged: messages of header or URI errors can echo configured values such as the key.
            logger.LogError("Azure Document Intelligence OCR failed with {ExceptionType}", exception.GetType().FullName);
            return Failure("Azure Document Intelligence failed unexpectedly.");
        }
    }

    /// <summary>
    /// Sends a request built fresh for each attempt, retrying rate limits, transient server errors and network errors
    /// up to <see cref="AzureDocumentIntelligenceOcrSettings.MaxRetries"/> times. The last response is returned as is.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken)
    {
        var maxRetries = Math.Clamp(_settings.MaxRetries, 0, 10);
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            using (var request = createRequest())
            {
                try
                {
                    response = await client.SendAsync(request, cancellationToken);
                }
                catch (HttpRequestException) when (attempt < maxRetries)
                {
                    logger.LogInformation("Azure Document Intelligence unreachable; retry {Attempt} of {MaxRetries}", attempt + 1, maxRetries);
                    await DelayAsync(RetryDelay(attempt, retryAfter: null), cancellationToken);
                    continue;
                }
            }

            if (attempt >= maxRetries || !IsTransient(response.StatusCode))
            {
                return response;
            }

            var delay = RetryDelay(attempt, response.Headers.RetryAfter);
            logger.LogInformation(
                "Azure Document Intelligence returned HTTP {Status}; retry {Attempt} of {MaxRetries} in {Delay} ms",
                (int)response.StatusCode,
                attempt + 1,
                maxRetries,
                (int)delay.TotalMilliseconds);
            response.Dispose();
            await DelayAsync(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests
        or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;

    private TimeSpan RetryDelay(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        var backoff = TimeSpan.FromMilliseconds(Math.Max(0, _settings.RetryDelayMilliseconds) * Math.Pow(2, Math.Min(attempt, 10)));
        var requested = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.Zero);
        var delay = requested > backoff ? requested : backoff;
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;

    private async Task<(Uri? Url, string? Error)> StartAnalysisAsync(HttpClient client, OcrPageImage image, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(_settings.Endpoint!.TrimEnd('/') + "/", UriKind.Absolute);
        var model = Uri.EscapeDataString(string.IsNullOrWhiteSpace(_settings.Model) ? "prebuilt-layout" : _settings.Model.Trim());
        var apiVersion = Uri.EscapeDataString(string.IsNullOrWhiteSpace(_settings.ApiVersion) ? "2024-11-30" : _settings.ApiVersion.Trim());
        var analyzeUrl = new Uri(endpoint, $"documentintelligence/documentModels/{model}:analyze?api-version={apiVersion}");

        var mimeType = string.IsNullOrWhiteSpace(image.MimeType) ? "application/octet-stream" : image.MimeType;
        using var response = await SendWithRetryAsync(
            client,
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, analyzeUrl);
                request.Headers.Add(ApiKeyHeader, _apiKey);
                request.Content = new ByteArrayContent(image.Bytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                return request;
            },
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (null, await DescribeHttpErrorAsync(response, cancellationToken));
        }

        var location = response.Headers.TryGetValues("Operation-Location", out var values) ? values.FirstOrDefault() : null;
        if (!Uri.TryCreate(location, UriKind.Absolute, out var operationUrl))
        {
            return (null, "Azure Document Intelligence did not return an operation to poll.");
        }

        // The API key is sent to this URL, so it must stay on the configured resource.
        if (!string.Equals(operationUrl.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase)
            || operationUrl.Scheme != endpoint.Scheme
            || operationUrl.Port != endpoint.Port)
        {
            logger.LogWarning("Azure Document Intelligence returned an operation on another host; ignoring it");
            return (null, "Azure Document Intelligence returned an operation on an unexpected host.");
        }

        return (operationUrl, null);
    }

    private async Task<KnowledgeOcrPageResult> PollAsync(HttpClient client, Uri operationUrl, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(0, _settings.PollIntervalMilliseconds));
        while (true)
        {
            using var response = await SendWithRetryAsync(
                client,
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, operationUrl);
                    request.Headers.Add(ApiKeyHeader, _apiKey);
                    return request;
                },
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Failure(await DescribeHttpErrorAsync(response, cancellationToken));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = json.RootElement;
            var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() : null;
            switch (status?.ToLowerInvariant())
            {
                case "succeeded":
                    if (!root.TryGetProperty("analyzeResult", out var analyzeResult))
                    {
                        return Failure("Azure Document Intelligence returned no result.");
                    }

                    return new KnowledgeOcrPageResult(ToMarkdown(analyzeResult), ModelLabel(), null);
                case "failed":
                case "canceled":
                case "cancelled":
                    return Failure($"Azure Document Intelligence analysis {status}: {ReadErrorMessage(root) ?? "no details"}.");
                case "notstarted":
                case "running":
                    break;
                default:
                    return Failure($"Azure Document Intelligence returned an unknown status '{status}'.");
            }

            var wait = response.Headers.RetryAfter?.Delta is { } retryAfter && retryAfter > interval
                ? (retryAfter < MaxRetryAfter ? retryAfter : MaxRetryAfter)
                : interval;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }
        }
    }

    private string ModelLabel() =>
        $"{KnowledgeOcrEngines.AzureDocumentIntelligence}/{(string.IsNullOrWhiteSpace(_settings.Model) ? "prebuilt-layout" : _settings.Model.Trim())}";

    private static KnowledgeOcrPageResult Failure(string error) => new(null, null, error);

    private static async Task<string> DescribeHttpErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? detail = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var json = JsonDocument.Parse(body);
                detail = ReadErrorMessage(json.RootElement);
            }
        }
        catch (JsonException)
        {
            // Non-JSON error bodies (gateway pages) carry nothing useful.
        }

        var code = (int)response.StatusCode;
        var summary = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "rejected the configured API key",
            HttpStatusCode.TooManyRequests => "is rate limiting requests",
            _ => "request failed",
        };
        return detail is null
            ? $"Azure Document Intelligence {summary} (HTTP {code})."
            : $"Azure Document Intelligence {summary} (HTTP {code}): {detail}";
    }

    private static string? ReadErrorMessage(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
        if (error.TryGetProperty("innererror", out var inner) && inner.ValueKind == JsonValueKind.Object
            && inner.TryGetProperty("message", out var innerMessage) && innerMessage.GetString() is { Length: > 0 } innerText)
        {
            message = string.IsNullOrWhiteSpace(message) ? innerText : $"{message} {innerText}";
        }

        return string.IsNullOrWhiteSpace(message) ? null : message.Trim();
    }

    /// <summary>
    /// Builds Markdown from an <c>analyzeResult</c>: paragraphs in reading order (titles and section headings as
    /// <c>#</c> headings, page headers/footers/numbers dropped) with tables as <c>|</c> rows in their place.
    /// Falls back to the raw <c>content</c> when the model returned no paragraphs (for example <c>prebuilt-read</c>).
    /// </summary>
    public static string ToMarkdown(JsonElement analyzeResult)
    {
        var tables = new List<(int Offset, int End, string Markdown)>();
        if (analyzeResult.TryGetProperty("tables", out var tablesElement) && tablesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var table in tablesElement.EnumerateArray())
            {
                var (offset, end) = SpanRange(table);
                var markdown = TableToMarkdown(table);
                if (markdown.Length > 0)
                {
                    tables.Add((offset, end, markdown));
                }
            }
        }

        var items = new List<(int Offset, string Markdown)>();
        if (analyzeResult.TryGetProperty("paragraphs", out var paragraphs) && paragraphs.ValueKind == JsonValueKind.Array)
        {
            foreach (var paragraph in paragraphs.EnumerateArray())
            {
                var (offset, _) = SpanRange(paragraph);
                if (tables.Any(table => offset >= table.Offset && offset < table.End))
                {
                    continue; // cell text, already in the table
                }

                var content = paragraph.TryGetProperty("content", out var contentElement) ? contentElement.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                var role = paragraph.TryGetProperty("role", out var roleElement) ? roleElement.GetString() : null;
                var line = role switch
                {
                    "pageHeader" or "pageFooter" or "pageNumber" => null,
                    "title" => "# " + OneLine(content),
                    "sectionHeading" => "## " + OneLine(content),
                    _ => content,
                };
                if (line is not null)
                {
                    items.Add((offset, line));
                }
            }
        }

        if (items.Count == 0 && tables.Count == 0)
        {
            return analyzeResult.TryGetProperty("content", out var raw) ? raw.GetString()?.Trim() ?? string.Empty : string.Empty;
        }

        items.AddRange(tables.Select(table => (table.Offset, table.Markdown)));
        return string.Join("\n\n", items.OrderBy(item => item.Offset).Select(item => item.Markdown));
    }

    private static string TableToMarkdown(JsonElement table)
    {
        var rowCount = table.TryGetProperty("rowCount", out var rows) && rows.TryGetInt32(out var r) ? r : 0;
        var columnCount = table.TryGetProperty("columnCount", out var columns) && columns.TryGetInt32(out var c) ? c : 0;
        if (rowCount <= 0 || columnCount <= 0 || rowCount > 1000 || columnCount > 100
            || !table.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var grid = new string[rowCount, columnCount];
        foreach (var cell in cells.EnumerateArray())
        {
            if (!cell.TryGetProperty("rowIndex", out var rowElement) || !rowElement.TryGetInt32(out var row)
                || !cell.TryGetProperty("columnIndex", out var columnElement) || !columnElement.TryGetInt32(out var column)
                || row < 0 || row >= rowCount || column < 0 || column >= columnCount)
            {
                continue;
            }

            var content = cell.TryGetProperty("content", out var contentElement) ? contentElement.GetString() : null;
            // The block extractor splits rows on every '|', so a pipe inside a cell would shift the columns.
            grid[row, column] = OneLine(content ?? string.Empty).Replace('|', '/');
        }

        var builder = new StringBuilder();
        for (var row = 0; row < rowCount; row++)
        {
            builder.Append('|');
            for (var column = 0; column < columnCount; column++)
            {
                builder.Append(' ').Append(grid[row, column] ?? string.Empty).Append(" |");
            }

            builder.Append('\n');
            if (row == 0)
            {
                builder.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", columnCount))).Append('\n');
            }
        }

        return builder.ToString().TrimEnd('\n');
    }

    private static (int Offset, int End) SpanRange(JsonElement element)
    {
        if (!element.TryGetProperty("spans", out var spans) || spans.ValueKind != JsonValueKind.Array)
        {
            return (int.MaxValue, int.MaxValue);
        }

        var start = int.MaxValue;
        var end = 0;
        foreach (var span in spans.EnumerateArray())
        {
            if (span.TryGetProperty("offset", out var offsetElement) && offsetElement.TryGetInt32(out var offset)
                && span.TryGetProperty("length", out var lengthElement) && lengthElement.TryGetInt32(out var length))
            {
                start = Math.Min(start, offset);
                end = Math.Max(end, offset + length);
            }
        }

        return start == int.MaxValue ? (int.MaxValue, int.MaxValue) : (start, end);
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim())).Trim();
}
