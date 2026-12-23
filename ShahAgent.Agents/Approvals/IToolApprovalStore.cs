namespace ShahAgent.Agents;

/// <summary>Where approvals are kept. That each call runs at most once depends on <see cref="TryMoveAsync"/>.</summary>
public interface IToolApprovalStore<T>
    where T : class, IToolApproval
{
    /// <summary>
    /// Saves the request. When the same call is already pending and has time left at <paramref name="now"/>, returns that one
    /// instead and saves nothing. "The same" means the same tool, arguments hash, place (such as the chat) <b>and
    /// requester</b>: otherwise someone could get another person's request back and approve what they asked for themselves.
    /// Look up and save in one step (a unique index or a lock) when calls can run at the same time, or the same call can be
    /// saved, and approved, twice.
    /// </summary>
    Task<T> AddOrGetWaitingAsync(T request, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the status in one atomic step, only while it is still <see cref="ToolApprovalChange.From"/> and, for
    /// <see cref="ToolApprovalChange.OnlyBeforeExpiry"/>, only before the approval expires. In SQL that is one UPDATE with
    /// both conditions in its WHERE. Reading first and saving afterwards is not enough: two people could both win.
    /// </summary>
    /// <returns>The approval after the change, or null when it did not apply.</returns>
    Task<T?> TryMoveAsync(T approval, ToolApprovalChange change, CancellationToken cancellationToken);

    /// <summary>Pending approvals whose time ran out by <paramref name="now"/>, oldest first.</summary>
    Task<IReadOnlyList<T>> GetDueAsync(DateTime now, int limit, CancellationToken cancellationToken);
}

/// <summary>What running an approved call gave.</summary>
public sealed record ToolApprovalOutcome(bool Succeeded, string? ResultJson, string? Error);

/// <summary>
/// Runs an approved call. Set the run up like the one that asked, with the same rights, and let your rules check it again
/// with the pass from <see cref="ToolApprovalExtensions.CreatePass"/>. See <see cref="ApprovedToolCallRunner"/>.
/// </summary>
public interface IToolApprovalRunner<T>
    where T : class, IToolApproval
{
    Task<ToolApprovalOutcome> RunAsync(T approval, CancellationToken cancellationToken);
}

/// <summary>Tells people about approvals. The change is already saved, so an exception here is logged and ignored.</summary>
public interface IToolApprovalNotifier<T>
    where T : class, IToolApproval
{
    /// <summary>A new approval waits. Not called again when the model repeats the same call.</summary>
    Task RequestedAsync(T approval, CancellationToken cancellationToken);

    /// <summary>It was rejected, it expired, or it was approved and has run.</summary>
    Task DecidedAsync(T approval, CancellationToken cancellationToken);
}

/// <summary>Keeps approvals in memory, for tests and trials: they are lost on restart and not shared between servers.</summary>
public sealed class InMemoryToolApprovalStore : IToolApprovalStore<ToolApproval>
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, ToolApproval> _approvals = [];

    public ToolApproval? Get(Guid id)
    {
        lock (_lock)
        {
            return _approvals.GetValueOrDefault(id);
        }
    }

    public IReadOnlyList<ToolApproval> List(ToolApprovalStatus? status = null)
    {
        lock (_lock)
        {
            return _approvals.Values.Where(item => status is null || item.Status == status).OrderBy(item => item.CreatedAt).ToList();
        }
    }

    public Task<ToolApproval> AddOrGetWaitingAsync(ToolApproval request, DateTime now, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var waiting = _approvals.Values.FirstOrDefault(item => item.Status == ToolApprovalStatus.Pending
                && item.ExpiresAt > now
                && item.ToolId == request.ToolId
                && item.ArgumentsHash == request.ArgumentsHash
                && item.Scope == request.Scope
                && item.RequestedBy == request.RequestedBy);
            if (waiting is null)
            {
                _approvals.Add(request.Id, request);
            }

            return Task.FromResult(waiting ?? request);
        }
    }

    public Task<ToolApproval?> TryMoveAsync(ToolApproval approval, ToolApprovalChange change, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_approvals.TryGetValue(approval.Id, out var current)
                || current.Status != change.From
                || (change.OnlyBeforeExpiry && current.ExpiresAt <= change.At))
            {
                return Task.FromResult<ToolApproval?>(null);
            }

            return Task.FromResult<ToolApproval?>(_approvals[approval.Id] = current.With(change));
        }
    }

    public Task<IReadOnlyList<ToolApproval>> GetDueAsync(DateTime now, int limit, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ToolApproval>>(_approvals.Values
                .Where(item => item.Status == ToolApprovalStatus.Pending && item.ExpiresAt <= now)
                .OrderBy(item => item.ExpiresAt)
                .Take(limit)
                .ToList());
        }
    }
}
