using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

using Xunit;

namespace ShahAgent.Connectors.Tests;

/// <summary>Finding the sign-in, and the answers that are not safe to use.</summary>
public sealed class McpOAuthDiscoveryTests : HttpMessageHandler
{
    private const string Metadata = """{"authorization_endpoint":"https://auth.example.test/authorize","token_endpoint":"https://auth.example.test/token","registration_endpoint":"https://auth.example.test/register"}""";

    private static readonly Uri Server = new("https://mcp.example.test/mcp");

    private readonly Dictionary<string, string> _pages = new()
    {
        ["https://mcp.example.test/.well-known/oauth-protected-resource"] = """{"resource":"https://mcp.example.test","authorization_servers":["https://auth.example.test"]}""",
        ["https://auth.example.test/.well-known/oauth-authorization-server"] = Metadata,
        ["https://auth.example.test/register"] = """{"client_id":"registered"}""",
    };

    private readonly ConcurrentQueue<string> _requests = [];

    [Fact]
    public async Task ServerWithASignIn_IsFoundAndRegistersTheApp()
    {
        var discovery = NewDiscovery();

        var metadata = await discovery.DiscoverAsync(Server);
        var client = await discovery.RegisterAsync(metadata!, "https://app.example.test/callback");

        Assert.Equal("https://auth.example.test/token", metadata!.TokenUrl);
        Assert.Equal("https://mcp.example.test", metadata.Resource);
        Assert.Equal("registered", client!.ClientId);
        Assert.Contains("\"client_name\":\"My shop\"", _requests.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerThatWantsATokenForAnotherHost_IsRefusedUnlessAllowed()
    {
        _pages["https://mcp.example.test/.well-known/oauth-protected-resource"] = """{"resource":"https://bank.example.test/mcp","authorization_servers":["https://auth.example.test"]}""";

        var error = await Assert.ThrowsAsync<ConnectorException>(() => NewDiscovery().DiscoverAsync(Server));
        Assert.Equal("resource", error.Field);
        Assert.Equal("https://bank.example.test/mcp", (await NewDiscovery().DiscoverAsync(Server, allowOtherResource: true))!.Resource);
    }

    [Theory]
    [InlineData("""{"authorization_endpoint":"javascript:alert(1)","token_endpoint":"https://auth.example.test/token"}""")]
    [InlineData("""{"authorization_endpoint":"https://auth.example.test/a","token_endpoint":"file:///etc/passwd"}""")]
    [InlineData("""{"authorization_endpoint":"/authorize","token_endpoint":"/token"}""")]
    [InlineData("[1]")]
    public async Task UnsafeOrUnusableAddresses_AreSkipped(string answer)
    {
        _pages["https://auth.example.test/.well-known/oauth-authorization-server"] = answer;

        Assert.Null(await NewDiscovery().DiscoverAsync(Server));
    }

    [Fact]
    public async Task InternalAddressFromTheServer_IsNeverCalled()
    {
        _pages["https://mcp.example.test/.well-known/oauth-protected-resource"] = """{"resource":"https://mcp.example.test","authorization_servers":["http://169.254.169.254"]}""";
        var client = new HttpClient(new OutboundHttpHandler((url, _) =>
        {
            if (!url.Host.EndsWith(".example.test", StringComparison.Ordinal))
            {
                throw new ConnectorException("url", "Blocked.");
            }

            return Task.CompletedTask;
        }) { InnerHandler = this });

        Assert.Null(await new McpOAuthDiscovery(client).DiscoverAsync(Server));
        Assert.DoesNotContain(_requests, request => request.Contains("169.254", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_IsNotTakenForAServerWithoutSignIn()
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewDiscovery().DiscoverAsync(Server, cancellationToken: new CancellationToken(canceled: true)));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var url = request.RequestUri!.ToString();
        _requests.Enqueue($"{request.Method} {url} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken))}");
        if (url == Server.ToString())
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer"));
            return challenge;
        }

        return _pages.TryGetValue(url, out var page)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private McpOAuthDiscovery NewDiscovery() => new(new HttpClient(this, disposeHandler: false), new McpClientIdentity("My shop"));
}
