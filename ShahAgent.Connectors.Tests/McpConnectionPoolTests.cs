using System.Collections.Concurrent;

using Xunit;

namespace ShahAgent.Connectors.Tests;

public sealed class McpConnectionPoolTests
{
    private static readonly McpTransportAuthContext NoAuth = new("none", "", null);

    private readonly ConcurrentQueue<Session> _opened = [];

    [Fact]
    public async Task IdleSession_IsClosed_ButNotOneInUse()
    {
        using var pool = NewPool();
        await (await LeaseAsync(pool, "idle")).DisposeAsync();
        var used = await LeaseAsync(pool, "used");

        pool.EvictIdleSessions(DateTimeOffset.UtcNow.AddMinutes(4));
        Assert.All(_opened, session => Assert.False(session.Closed));
        pool.EvictIdleSessions(DateTimeOffset.UtcNow.AddMinutes(6));

        Assert.Equal([true, false], _opened.Select(session => session.Closed));
        await used.DisposeAsync();
        await using var again = await LeaseAsync(pool, "idle");
        Assert.Equal(3, _opened.Count);
    }

    [Fact]
    public async Task Invalidate_ClosesASessionInUseAfterwards_EvenWhenNobodyWaitsForIt()
    {
        using var pool = NewPool();
        var lease = await LeaseAsync(pool, "a");
        using var impatient = new CancellationTokenSource(20);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.InvalidateAsync("a", impatient.Token));
        Assert.False(_opened.Single().Closed);
        await lease.DisposeAsync();

        Assert.True(_opened.Single().Closed);
    }

    [Fact]
    public async Task Invalidate_ClosesAFreeSession_AlsoWhenTheRequestWasCancelled()
    {
        using var pool = NewPool();
        await (await LeaseAsync(pool, "a")).DisposeAsync();

        await pool.InvalidateAsync("a", new CancellationToken(canceled: true));

        Assert.True(_opened.Single().Closed);
    }

    /// <summary>Many short rounds, because each one has only a moment in which a session could be missed.</summary>
    [Fact]
    public async Task Dispose_WhileOthersWait_MissesNoSession()
    {
        for (var round = 0; round < 3_000; round++)
        {
            var pool = NewPool();
            var callers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                try
                {
                    for (var count = 0; count < 5; count++)
                    {
                        await (await LeaseAsync(pool, "a")).DisposeAsync();
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            })).ToList();
            await callers[round % 4].WaitAsync(TimeSpan.FromMilliseconds(round % 2)).ContinueWith(_ => { }, TaskScheduler.Default);
            pool.Dispose();
            await Task.WhenAll(callers);
        }

        Assert.All(_opened, session => Assert.True(session.Closed && session.Problem is null));
    }

    [Fact]
    public async Task Dispose_ClosesEverything()
    {
        var pool = NewPool();
        await (await LeaseAsync(pool, "free")).DisposeAsync();
        var used = await LeaseAsync(pool, "used");

        pool.Dispose();
        await used.DisposeAsync();

        Assert.All(_opened, session => Assert.True(session.Closed));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => LeaseAsync(pool, "free"));
    }

    [Fact]
    public async Task FailedConnection_DoesNotBlockTheKey()
    {
        var fail = true;
        using var pool = new McpConnectionPool((_, _, _) => fail ? throw new HttpRequestException() : Task.FromResult<IMcpClientSession>(new Session("a")));

        await Assert.ThrowsAsync<HttpRequestException>(() => LeaseAsync(pool, "a"));
        fail = false;

        await using var lease = await LeaseAsync(pool, "a");
    }

    /// <summary>
    /// Everything at once: a session must serve one key and one caller at a time, and none may stay open without being found.
    /// </summary>
    [Fact]
    public async Task ManyCallers_NeverMixKeysOrLoseSessions()
    {
        using (var pool = NewPool())
        {
            await Task.WhenAll(Enumerable.Range(0, 32).Select(worker => Task.Run(async () =>
            {
                var random = new Random(worker);
                for (var round = 0; round < 1_500; round++)
                {
                    var key = $"key{random.Next(5)}";
                    switch (random.Next(20))
                    {
                        case 0:
                            await pool.InvalidateAsync(key);
                            break;
                        case 1:
                            pool.EvictIdleSessions(DateTimeOffset.UtcNow.AddHours(1));
                            break;
                        default:
                            var auth = NoAuth with { AuthType = "bearer", AuthValue = $"{key}/{random.Next(20) == 0}" };
                            await using (var lease = await pool.LeaseAsync(key, Endpoint(key), auth))
                            {
                                await ((Session)lease.Session).UseAsync(auth.AuthValue!);
                                if (random.Next(20) == 0)
                                {
                                    lease.MarkUnhealthy();
                                }
                            }

                            break;
                    }
                }
            })));

            Assert.All(_opened, session => Assert.Null(session.Problem));
            Assert.InRange(_opened.Count(session => !session.Closed), 0, 5);
        }

        Assert.All(_opened, session => Assert.True(session.Closed));
        Assert.True(_opened.Count > 1_000);
    }

    private McpConnectionPool NewPool() => new((_, auth, _) =>
    {
        var session = new Session(auth.AuthValue);
        _opened.Enqueue(session);
        return Task.FromResult<IMcpClientSession>(session);
    });

    private static McpTransportEndpoint Endpoint(string key) => new(new Uri($"https://{key}.example.com/"), McpTransportTypes.StreamableHttp);

    private static Task<IMcpPooledSessionLease> LeaseAsync(McpConnectionPool pool, string key) => pool.LeaseAsync(key, Endpoint(key), NoAuth);

    private sealed class Session(string? owner) : IMcpClientSession
    {
        private int _users;

        public bool Closed { get; private set; }

        public string? Problem { get; private set; }

        public McpSessionInfo SessionInfo => new("", null, null);

        public async Task UseAsync(string user)
        {
            if (Interlocked.Increment(ref _users) != 1)
            {
                Problem = "two callers";
            }

            await Task.Yield();
            Problem ??= user != owner ? $"{user} used the session of {owner}" : Closed ? "used after closing" : null;
            Interlocked.Decrement(ref _users);
        }

        public Task<IReadOnlyList<McpDiscoveredTool>> ListToolsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Problem ??= Closed ? "closed twice" : _users > 0 ? "closed while in use" : null;
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }
}
