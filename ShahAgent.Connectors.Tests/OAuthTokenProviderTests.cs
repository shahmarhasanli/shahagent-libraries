using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;

using Microsoft.Extensions.AI;

using Xunit;

namespace ShahAgent.Connectors.Tests;

public sealed class OAuthTokenProviderTests
{
    private readonly SignInServer _server = new();
    private readonly Store _store = new();
    private readonly OAuthRefreshLocks _locks = new();

    public OAuthTokenProviderTests() => _store.Connections["shop"] = Expired("refresh-0");

    [Fact]
    public async Task ManyCallersAtOnce_RefreshOnceAndShareTheToken()
    {
        _server.Release = new TaskCompletionSource();
        // One provider per caller, as in an app that creates it for every request.
        var callers = Enumerable.Range(0, 20).Select(_ => NewProvider().GetAccessTokenAsync("shop")).ToArray();
        await _server.Received.WaitAsync(TimeSpan.FromSeconds(5));
        await _store.WaitForLoadsAsync(21); // everyone looked once, and the first one twice
        _server.Release.SetResult();

        Assert.All(await Task.WhenAll(callers), token => Assert.Equal("access-1", token));
        Assert.Equal("refresh-0", Assert.Single(_server.Requests)["refresh_token"]);
        Assert.Equal("refresh-1", _store.Connections["shop"].RefreshToken);
        Assert.Equal(0, _locks.Count);
    }

    [Fact]
    public async Task ServerThatReplacesTheRefreshToken_GetsTheNewOneNextTime()
    {
        await NewProvider().GetAccessTokenAsync("shop");
        Assert.Equal("access-1", await NewProvider().GetAccessTokenAsync("shop"));
        _store.Connections["shop"] = _store.Connections["shop"] with { AccessTokenExpiresAt = DateTimeOffset.UtcNow };

        Assert.Equal("access-2", await NewProvider().GetAccessTokenAsync("shop"));
        Assert.Equal(["refresh-0", "refresh-1"], _server.Requests.Select(form => form["refresh_token"]));
    }

    [Fact]
    public async Task OtherConnections_DoNotWait()
    {
        _store.Connections["post"] = Expired("post-0") with { GrantType = ApiToolOAuthGrantTypes.ClientCredentials };
        _server.Release = new TaskCompletionSource();
        var slow = NewProvider().GetAccessTokenAsync("shop");
        await _server.Received.WaitAsync(TimeSpan.FromSeconds(5));
        _server.Release = null;

        Assert.NotNull(await NewProvider().GetAccessTokenAsync("post").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(slow.IsCompleted);
        _server.ReleaseFirst();
        await slow;
    }

    [Fact]
    public async Task RefusedRefresh_FailsForEveryoneWhoWaited_AndKeepsWhatIsStored()
    {
        _server.Answer = (400, """{"error":"invalid_grant","error_description":"refresh-0 was revoked"}""");
        _server.Release = new TaskCompletionSource();
        var callers = Enumerable.Range(0, 5).Select(_ => NewProvider().GetAccessTokenAsync("shop")).ToArray();
        await _store.WaitForLoadsAsync(6);
        _server.Release.SetResult();

        foreach (var caller in callers)
        {
            var error = await Assert.ThrowsAsync<OAuthTokenException>(() => caller);
            Assert.Equal("Token endpoint returned HTTP 400 (invalid_grant).", error.Message);
            Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        }

        Assert.Single(_server.Requests);
        Assert.Equal("refresh-0", _store.Connections["shop"].RefreshToken);

        // The next call asks again: the person may have fixed it.
        await Assert.ThrowsAsync<OAuthTokenException>(() => NewProvider().GetAccessTokenAsync("shop"));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task RefusedBecauseAnotherServerWasFaster_UsesItsToken()
    {
        _server.Answer = (400, """{"error":"invalid_grant"}""");
        _server.OnRequest = () => _store.Connections["shop"] = Valid("theirs", "refresh-theirs");

        Assert.Equal("theirs", await NewProvider().GetAccessTokenAsync("shop"));
    }

    [Fact]
    public async Task CallerThatGivesUp_DoesNotLoseTheNewRefreshToken()
    {
        using var cancelled = new CancellationTokenSource();
        _server.Release = new TaskCompletionSource();
        var caller = NewProvider().GetAccessTokenAsync("shop", cancelled.Token);
        await _server.Received.WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.CancelAsync();
        _server.Release.SetResult();

        Assert.Equal("access-1", await caller);
        Assert.Equal("refresh-1", _store.Connections["shop"].RefreshToken);
    }

    [Fact]
    public async Task WaitingCallerThatGivesUp_LeavesAtOnce()
    {
        using var cancelled = new CancellationTokenSource();
        _server.Release = new TaskCompletionSource();
        var first = NewProvider().GetAccessTokenAsync("shop");
        await _server.Received.WaitAsync(TimeSpan.FromSeconds(5));
        var second = NewProvider().GetAccessTokenAsync("shop", cancelled.Token);
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
        _server.Release.SetResult();
        Assert.Equal("access-1", await first);
        Assert.Equal(0, _locks.Count);
    }

    [Fact]
    public async Task FirstCallerThatGivesUp_DoesNotFailTheOthers()
    {
        _store.Connections["shop"] = Expired(null) with { GrantType = ApiToolOAuthGrantTypes.ClientCredentials };
        using var cancelled = new CancellationTokenSource();
        _server.Release = new TaskCompletionSource();
        var first = NewProvider().GetAccessTokenAsync("shop", cancelled.Token);
        await _server.Received.WaitAsync(TimeSpan.FromSeconds(5));
        var second = NewProvider().GetAccessTokenAsync("shop");
        await _store.WaitForLoadsAsync(3);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        _server.Release.TrySetResult();

        Assert.StartsWith("access-", await second.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignedOutWhileRefreshing_StaysSignedOut()
    {
        _server.OnRequest = () => _store.Connections["shop"] = new OAuthConnection();

        Assert.Null(await NewProvider().GetAccessTokenAsync("shop"));
        Assert.Null(_store.Connections["shop"].RefreshToken);
    }

    [Fact]
    public async Task SignedInAgainWhileRefreshing_KeepsTheNewSignIn()
    {
        _server.OnRequest = () => _store.Connections["shop"] = Valid("signed-in", "refresh-signed-in");

        Assert.Equal("signed-in", await NewProvider().GetAccessTokenAsync("shop"));
        Assert.Equal("refresh-signed-in", _store.Connections["shop"].RefreshToken);
    }

    [Fact]
    public async Task PublicClient_RefreshesWithoutASecretAndNamesTheResource()
    {
        _store.Connections["shop"] = Expired("refresh-0") with { ClientSecret = null, Resource = "https://mcp.example.test/mcp" };

        await NewProvider().GetAccessTokenAsync("shop");

        var form = Assert.Single(_server.Requests);
        Assert.Null(form["client_secret"]);
        Assert.Equal("https://mcp.example.test/mcp", form["resource"]);
        Assert.Equal("application/json", _server.Accept);
    }

    [Theory]
    [InlineData(200, """{"error":"bad_refresh_token"}""", "Token endpoint did not return an access_token (bad_refresh_token).")]
    [InlineData(200, "access_token=a&token_type=bearer", "Token endpoint did not return an access_token.")]
    [InlineData(200, "[]", "Token endpoint did not return an access_token.")]
    [InlineData(500, """{"error":"refresh-0 is wrong"}""", "Token endpoint returned HTTP 500.")]
    public async Task AnswerWithoutAToken_IsAnErrorThatShowsNoSecret(int status, string answer, string message)
    {
        _server.Answer = (status, answer);

        var error = await Assert.ThrowsAsync<OAuthTokenException>(() => NewProvider().GetAccessTokenAsync("shop"));

        Assert.Equal(message, error.Message);
        Assert.Equal("old-access", _store.Connections["shop"].AccessToken);
    }

    [Fact]
    public async Task ExpiryAsText_IsUnderstood()
    {
        _server.Answer = (200, """{"access_token":"a","expires_in":"3600"}""");

        await NewProvider().GetAccessTokenAsync("shop");

        Assert.InRange(_store.Connections["shop"].AccessTokenExpiresAt!.Value, DateTimeOffset.UtcNow.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal("refresh-0", _store.Connections["shop"].RefreshToken);
    }

    [Fact]
    public async Task ToolOfASignedOutConnection_SendsNothing()
    {
        _store.Connections.Clear();
        var api = OpenApiConnector.Load(
            """{"openapi":"3.0.0","info":{"title":"s","version":"1"},"servers":[{"url":"https://api.example.test"}],"paths":{"/pay":{"post":{"operationId":"pay","responses":{}}}}}""",
            new ApiConnection { Credential = ct => NewProvider().GetCredentialAsync("shop", ct) },
            new HttpClient(_server));

        var answer = (await api.Tool("pay").InvokeAsync())!.ToString()!;

        Assert.Contains("The sign-in to this system failed. Nothing was sent.", answer, StringComparison.Ordinal);
        Assert.Contains("\"isRetryable\":false", answer, StringComparison.Ordinal);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task McpToolWhoseSignInEnds_SaysSo()
    {
        _store.Connections["shop"] = Valid("a", "refresh-0");
        await using var mcp = await McpConnector.ConnectAsync(
            "https://mcp.example.test/mcp",
            new McpConnection { Credential = ct => NewProvider().GetCredentialAsync("shop", ct) },
            new HttpClient(new McpTestServer()));
        _store.Connections["shop"] = Expired("refresh-0");
        _server.Answer = (400, """{"error":"invalid_grant"}""");

        var answer = (await mcp.Tool("cancel").InvokeAsync(new() { ["orderId"] = "1" }))!.ToString()!;

        Assert.Contains("The sign-in to this system failed. Nothing was sent.", answer, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_ShowsNoSecret()
    {
        var text = $"{Expired("refresh-0")} {new OAuthTokens("access-1", "refresh-1", null)} {new McpOAuthClientRegistration("id", "client-secret")}";

        Assert.DoesNotContain("refresh-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("access-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
    }

    private OAuthTokenProvider NewProvider() => new(_store, new HttpClient(_server, disposeHandler: false), _locks);

    private static OAuthConnection Expired(string? refreshToken) => new()
    {
        TokenUrl = "https://auth.example.test/token",
        ClientId = "client",
        ClientSecret = "secret",
        AccessToken = "old-access",
        AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        RefreshToken = refreshToken,
    };

    private static OAuthConnection Valid(string accessToken, string refreshToken)
        => Expired(refreshToken) with { AccessToken = accessToken, AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };

    private sealed class Store : IOAuthTokenStore
    {
        private int _loads;

        public ConcurrentDictionary<string, OAuthConnection> Connections { get; } = [];

        public async Task<OAuthConnection?> LoadAsync(string connectionId, CancellationToken cancellationToken)
        {
            await Task.Yield();
            var connection = Connections.GetValueOrDefault(connectionId);
            Interlocked.Increment(ref _loads);
            return connection;
        }

        public Task SaveAsync(string connectionId, OAuthTokens tokens, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Connections[connectionId] = Connections[connectionId] with
            {
                AccessToken = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken,
                AccessTokenExpiresAt = tokens.ExpiresAt,
            };
            return Task.CompletedTask;
        }

        public async Task WaitForLoadsAsync(int count)
        {
            for (var waited = 0; Volatile.Read(ref _loads) < count && waited < 500; waited++)
            {
                await Task.Delay(10);
            }

            Assert.True(_loads >= count);
            await Task.Delay(50); // from the read to the place in the queue
        }
    }

    /// <summary>Replaces the refresh token each time, and takes a second use of an old one for theft.</summary>
    private sealed class SignInServer : HttpMessageHandler
    {
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _first;
        private int _count;

        public ConcurrentQueue<System.Collections.Specialized.NameValueCollection> Requests { get; } = [];

        public Task Received => _received.Task;

        public TaskCompletionSource? Release { get; set; }

        public (int Status, string Body)? Answer { get; set; }

        public Action? OnRequest { get; set; }

        public string? Accept { get; private set; }

        public void ReleaseFirst() => _first!.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            var reused = form["refresh_token"] is { } token && Requests.Any(earlier => earlier["refresh_token"] == token);
            Requests.Enqueue(form);
            Accept = request.Headers.Accept.ToString();
            OnRequest?.Invoke();
            if (Release is { } release)
            {
                _first ??= release;
                _received.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            var number = Interlocked.Increment(ref _count);
            var (status, body) = Answer ?? (reused
                ? (400, """{"error":"invalid_grant"}""")
                : (200, JsonSerializer.Serialize(new { access_token = $"access-{number}", refresh_token = $"refresh-{number}", expires_in = 3600 })));
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        }
    }
}
