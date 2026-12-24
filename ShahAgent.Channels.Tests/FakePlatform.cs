using System.Net;
using System.Text;
using System.Text.Json;

namespace ShahAgent.Channels.Tests;

/// <summary>Stands in for a platform: it records what is sent to it, and answers with what the test says.</summary>
internal sealed class FakePlatform : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _answers = new();

    public List<(string Path, string Body, string? ContentType)> Requests { get; } = [];

    /// <summary>The host and the access token of each request.</summary>
    public List<(string Host, string? Token)> Access { get; } = [];

    public HttpClient Client => new(this, disposeHandler: false);

    public FakePlatform Answers(string json, HttpStatusCode status = HttpStatusCode.OK)
        => Answers(_ => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    public FakePlatform Answers(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _answers.Enqueue(answer);
        return this;
    }

    public JsonElement Sent(int index) => JsonDocument.Parse(Requests[index].Body).RootElement;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? string.Empty : Encoding.UTF8.GetString(await request.Content.ReadAsByteArrayAsync(cancellationToken));
        Requests.Add((request.RequestUri!.AbsolutePath, body, request.Content?.Headers.ContentType?.MediaType));
        Access.Add((request.RequestUri.Host, request.Headers.Authorization?.Parameter));
        var response = _answers.Dequeue()(request);
        response.RequestMessage ??= request;
        return response;
    }
}
