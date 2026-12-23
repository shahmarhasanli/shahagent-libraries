using System.Net;
using System.Net.Sockets;
using System.Text;

using Xunit;

namespace ShahAgent.Connectors.Tests;

public sealed class SafeHttpClientTests
{
    [Fact]
    public async Task CheckedAddresses_AreConnected()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;

        await using var stream = await SafeHttpClient.ConnectAsync("localhost", port, isBlocked: _ => false, CancellationToken.None);

        using var accepted = await server.AcceptTcpClientAsync();
        await stream.WriteAsync("hi"u8.ToArray());
        var buffer = new byte[2];
        await accepted.GetStream().ReadExactlyAsync(buffer);
        Assert.Equal("hi"u8.ToArray(), buffer);
    }

    /// <summary>One handler can serve several customers, so a cookie set for one would be sent for the next.</summary>
    [Fact]
    public void Cookies_AreNotKept()
    {
        using var handler = SafeHttpClient.CreateHandler();

        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task InternalHost_IsReachedOnlyWhenTheAppNamedIt()
    {
        await using var server = new LoopbackServer("200 OK", "Content-Length: 2\r\n\r\nok");
        using var allowed = SafeHttpClient.Create(new OutboundUrlPolicy("127.0.0.1"));
        using var standard = SafeHttpClient.Create();

        Assert.Equal("ok", await allowed.GetStringAsync(server.Url));
        await Assert.ThrowsAsync<ConnectorException>(() => standard.GetStringAsync(server.Url));
        await Assert.ThrowsAsync<ConnectorException>(() => allowed.GetStringAsync(server.Url.Replace("127.0.0.1", "localhost")));
        Assert.Equal(1, server.Requests);
    }

    /// <summary>Otherwise any public API the app calls could send it to the internal system the app is allowed to reach.</summary>
    [Fact]
    public async Task Redirect_NeverLeadsToAnInternalHost()
    {
        await using var target = new LoopbackServer("200 OK", "Content-Length: 2\r\n\r\nok");
        await using var first = new LoopbackServer("302 Found", $"Location: {target.Url}\r\nContent-Length: 0\r\n\r\n");
        using var client = SafeHttpClient.Create(new OutboundUrlPolicy("127.0.0.1"));

        await Assert.ThrowsAsync<ConnectorException>(() => client.GetStringAsync(first.Url));

        Assert.Equal((1, 0), (first.Requests, target.Requests));
    }

    [Fact]
    public async Task RedirectOnTheSameInternalHost_IsFollowed()
    {
        await using var server = new LoopbackServer("302 Found", "Location: /again\r\nContent-Length: 0\r\n\r\n");
        using var client = SafeHttpClient.Create(new OutboundUrlPolicy("127.0.0.1"));

        using var response = await client.GetAsync(server.Url);

        Assert.Equal(1 + OutboundHttpHandler.MaxRedirects, server.Requests);
    }

    [Theory]
    [InlineData("http://api.example.com/")]
    [InlineData("https://erp.company.local/")]
    [InlineData("https://sub.shop.internal/")]
    [InlineData("ftp://shop.internal/")]
    public void UrlsOutsideThePolicy_AreRefused(string url)
        => Assert.Throws<ConnectorException>(() => new OutboundUrlPolicy("Shop.Internal.").CheckUrl(new Uri(url)));

    [Theory]
    [InlineData("https://api.example.com/")]
    [InlineData("http://shop.internal/")]
    [InlineData("https://shop.internal/")]
    public void UrlsInsideThePolicy_AreAllowed(string url) => new OutboundUrlPolicy("Shop.Internal.").CheckUrl(new Uri(url));
}

internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task _loop;

    public LoopbackServer(string status, string rest)
    {
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        _loop = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync() is { Length: > 0 })
                {
                }

                Requests++;
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n{rest}"));
            }
        });
    }

    public string Url { get; }

    public int Requests { get; private set; }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        await _loop.ContinueWith(_ => { }, TaskScheduler.Default);
    }
}
