using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace ShahAgent.Connectors;

/// <summary>One caller's turn with a session. Nobody else uses the session until this is disposed.</summary>
public interface IMcpPooledSessionLease : IAsyncDisposable
{
    IMcpClientSession Session { get; }

    /// <summary>Call this after a failure: the next caller gets a new session.</summary>
    void MarkUnhealthy();
}

/// <summary>
/// Keeps sessions with MCP servers open between calls. A session is only ever used for the key it was opened for, so put
/// everything into the key that must stay apart, for example the customer and the server.
/// </summary>
public sealed class McpConnectionPool : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<McpTransportEndpoint, McpTransportAuthContext, CancellationToken, Task<IMcpClientSession>> _connect;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Timer _cleanupTimer;
    private volatile bool _disposed;

    public McpConnectionPool(Func<McpTransportEndpoint, McpTransportAuthContext, CancellationToken, Task<IMcpClientSession>> connect)
    {
        ArgumentNullException.ThrowIfNull(connect);
        _connect = connect;
        _cleanupTimer = new Timer(
            static state => ((McpConnectionPool)state!).EvictIdleSessions(DateTimeOffset.UtcNow),
            this,
            CleanupInterval,
            CleanupInterval);
    }

    /// <summary>
    /// Waits for the session of this key, or opens one. Another address or credential than last time also opens a new one.
    /// </summary>
    public async Task<IMcpPooledSessionLease> LeaseAsync(
        string key,
        McpTransportEndpoint transport,
        McpTransportAuthContext auth,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var profile = Fingerprint(transport, auth);

        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var entry = _entries.GetOrAdd(key, static _ => new Entry());
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                // Removed while we waited. A session opened here would never be found, or closed, again.
                if (entry.Retired)
                {
                    Release(entry);
                    continue;
                }

                if (entry.Session is null || entry.Profile != profile)
                {
                    _ = CloseSessionAsync(entry);
                    entry.Session = await _connect(transport, auth, cancellationToken);
                    entry.Profile = profile;
                }

                entry.LastUsedAt = DateTimeOffset.UtcNow;
                return new Lease(this, key, entry, entry.Session);
            }
            catch
            {
                Release(entry);
                throw;
            }
        }
    }

    /// <summary>Closes the session of this key once nobody uses it. Later callers get a new one.</summary>
    public async Task InvalidateAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            return;
        }

        Retire(key, entry);
        if (!entry.Gate.Wait(0, CancellationToken.None))
        {
            // When this is cancelled, whoever has the session closes it.
            await entry.Gate.WaitAsync(cancellationToken);
        }

        await CloseAndReleaseAsync(entry);
    }

    /// <summary>Sessions in use are closed when their caller is done.</summary>
    public void Dispose()
    {
        _disposed = true;
        _cleanupTimer.Dispose();
        var closing = new List<Task>();
        foreach (var (key, entry) in _entries)
        {
            Retire(key, entry);
            if (entry.Gate.Wait(0))
            {
                closing.Add(CloseAndReleaseAsync(entry));
            }
        }

        Task.WhenAll(closing).GetAwaiter().GetResult();
    }

    internal void EvictIdleSessions(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (now - entry.LastUsedAt < IdleTimeout || !entry.Gate.Wait(0))
            {
                continue;
            }

            if (now - entry.LastUsedAt < IdleTimeout)
            {
                Release(entry);
                continue;
            }

            Retire(key, entry);
            _ = CloseAndReleaseAsync(entry);
        }
    }

    private void Retire(string key, Entry entry)
    {
        entry.Retired = true;

        // Only this entry: a newer one with the same key belongs to someone else.
        _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
    }

    private void Return(string key, Entry entry, bool unhealthy)
    {
        entry.LastUsedAt = DateTimeOffset.UtcNow;
        if (unhealthy || _disposed)
        {
            Retire(key, entry);
        }

        Release(entry);
    }

    /// <summary>
    /// Nobody waits for the closing here, because a server that hangs would then also hang the caller. The check comes after
    /// the release: someone who removes the entry before it can't take the gate and leaves the closing to us.
    /// </summary>
    private static void Release(Entry entry)
    {
        entry.Gate.Release();
        if (entry.Retired && entry.Gate.Wait(0))
        {
            _ = CloseSessionAsync(entry);
            entry.Gate.Release();
        }
    }

    private static async Task CloseAndReleaseAsync(Entry entry)
    {
        await CloseSessionAsync(entry);
        entry.Gate.Release();
    }

    /// <summary>The caller holds the gate.</summary>
    private static async Task CloseSessionAsync(Entry entry)
    {
        var session = entry.Session;
        entry.Session = null;
        entry.Profile = null;
        try
        {
            if (session is not null)
            {
                await session.DisposeAsync().AsTask().WaitAsync(CloseTimeout);
            }
        }
        catch
        {
            // The server may be gone, or hang. There is nothing left to do for this session.
        }
    }

    private static string Fingerprint(McpTransportEndpoint transport, McpTransportAuthContext auth)
        => string.Join(
            '\n',
            transport.EndpointUrl.ToString(),
            McpTransportTypes.Normalize(transport.Transport),
            ApiToolAuthTypes.Normalize(auth.AuthType),
            auth.AuthHeaderName.Trim(),
            string.IsNullOrEmpty(auth.AuthValue) ? "none" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(auth.AuthValue))));

    private sealed class Entry
    {
        /// <summary>Never disposed: others may still wait for it.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IMcpClientSession? Session { get; set; }

        public string? Profile { get; set; }

        public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

        public volatile bool Retired;
    }

    private sealed class Lease(McpConnectionPool pool, string key, Entry entry, IMcpClientSession session) : IMcpPooledSessionLease
    {
        private int _disposed;
        private volatile bool _unhealthy;

        public IMcpClientSession Session { get; } = session;

        public void MarkUnhealthy() => _unhealthy = true;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                pool.Return(key, entry, _unhealthy);
            }

            return ValueTask.CompletedTask;
        }
    }
}
