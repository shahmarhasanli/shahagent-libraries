using System.Runtime.ExceptionServices;

namespace ShahAgent.Connectors;

/// <summary>
/// Lets one refresh run at a time for each connection. Share one instance between all <see cref="OAuthTokenProvider"/>s of a
/// store, for the whole life of the app. It works within one process, not across servers.
/// </summary>
public sealed class OAuthRefreshLocks
{
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    internal int Count
    {
        get
        {
            lock (_gates)
            {
                return _gates.Count;
            }
        }
    }

    internal async Task<Turn> EnterAsync(string connectionId, CancellationToken cancellationToken)
    {
        Gate? gate;
        Outcome? before;
        lock (_gates)
        {
            if (!_gates.TryGetValue(connectionId, out gate))
            {
                _gates[connectionId] = gate = new Gate();
            }

            gate.Users++;
            before = gate.Last;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(connectionId, gate);
            throw;
        }

        return new Turn(this, connectionId, gate, ReferenceEquals(gate.Last, before) ? null : gate.Last);
    }

    private void Leave(string connectionId, Gate gate)
    {
        lock (_gates)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(connectionId);
            }
        }
    }

    internal sealed record Outcome(string? AccessToken, Exception? Error = null)
    {
        public string? Get()
        {
            if (Error is not null)
            {
                ExceptionDispatchInfo.Throw(Error);
            }

            return AccessToken;
        }
    }

    /// <param name="Meanwhile">What another caller got while this one waited. It is as good as asking again.</param>
    internal sealed record Turn(OAuthRefreshLocks Locks, string ConnectionId, Gate Gate, Outcome? Meanwhile) : IDisposable
    {
        public void Finish(Outcome outcome)
        {
            lock (Locks._gates)
            {
                Gate.Last = outcome;
            }
        }

        public void Dispose()
        {
            Gate.Semaphore.Release();
            Locks.Leave(ConnectionId, Gate);
        }
    }

    internal sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
        public Outcome? Last { get; set; }
    }
}
