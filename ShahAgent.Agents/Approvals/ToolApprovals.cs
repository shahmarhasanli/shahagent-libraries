using Microsoft.Extensions.Logging;

namespace ShahAgent.Agents;

/// <summary>
/// Lets a tool call wait for a person, for minutes or days, and then runs it at most once with exactly the arguments that
/// person saw. Arguments the model sent as null are not stored: they are not shown, and the tool uses its default.
/// <para>
/// <b>Who may approve is your app's job.</b> Nothing here checks it. Before you call <see cref="ApproveAsync"/> or
/// <see cref="RejectAsync"/>, check that this person may see this approval, may use this tool, and did not ask for it
/// themselves. Never take the decision from a model.
/// </para>
/// </summary>
/// <param name="runner">Needed only for <see cref="ApproveAsync"/>.</param>
public sealed class ToolApprovals<T>(
    IToolApprovalStore<T> store,
    IToolApprovalRunner<T>? runner = null,
    IToolApprovalNotifier<T>? notifier = null,
    ILogger? logger = null,
    TimeProvider? timeProvider = null)
    where T : class, IToolApproval
{
    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>Saves the call and tells the approvers, or returns the same call when it already waits.</summary>
    public async Task<T> RequestAsync(T request, CancellationToken cancellationToken = default)
    {
        var saved = await store.AddOrGetWaitingAsync(request, Now, cancellationToken);
        if (saved.Id == request.Id)
        {
            await NotifyAsync(saved, static (to, item, token) => to.RequestedAsync(item, token), cancellationToken);
        }

        return saved;
    }

    /// <summary>
    /// Claims the approval, runs the call and records what happened. When two people approve at the same moment, one wins
    /// and the call runs once.
    /// </summary>
    /// <returns>The approval, Executed or Failed. Null when it no longer waits: nothing ran.</returns>
    public async Task<T?> ApproveAsync(T approval, string decidedBy, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decidedBy);
        if (runner is null)
        {
            throw new InvalidOperationException("Approving needs an IToolApprovalRunner.");
        }

        var claimed = await store.TryMoveAsync(
            approval,
            new ToolApprovalChange(ToolApprovalStatus.Pending, ToolApprovalStatus.Approved, Now) { DecidedBy = decidedBy },
            cancellationToken);
        if (claimed is null)
        {
            return null;
        }

        var outcome = await RunAsync(runner, claimed, cancellationToken);

        // Not cancellable from here: the tool has run, so the outcome must be saved and told even when the caller is gone.
        var completed = await store.TryMoveAsync(
            claimed,
            new ToolApprovalChange(
                ToolApprovalStatus.Approved,
                outcome.Succeeded ? ToolApprovalStatus.Executed : ToolApprovalStatus.Failed,
                Now)
            {
                ResultJson = outcome.ResultJson,
                Error = outcome.Error,
            },
            CancellationToken.None);
        if (completed is null)
        {
            throw new InvalidOperationException($"Tool approval {approval.Id} ran, but its outcome could not be saved.");
        }

        await NotifyAsync(completed, static (to, item, token) => to.DecidedAsync(item, token), CancellationToken.None);
        return completed;
    }

    /// <returns>The rejected approval. Null when it no longer waits.</returns>
    public async Task<T?> RejectAsync(T approval, string decidedBy, string? note = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decidedBy);
        var rejected = await store.TryMoveAsync(
            approval,
            new ToolApprovalChange(ToolApprovalStatus.Pending, ToolApprovalStatus.Rejected, Now) { DecidedBy = decidedBy, Note = note },
            cancellationToken);
        if (rejected is not null)
        {
            await NotifyAsync(rejected, static (to, item, token) => to.DecidedAsync(item, token), cancellationToken);
        }

        return rejected;
    }

    /// <summary>
    /// Closes approvals nobody decided in time. Run it regularly so people hear about it; an approval past its time can't be
    /// approved even when this has not run yet.
    /// </summary>
    public async Task<int> ExpireAsync(int limit = 500, CancellationToken cancellationToken = default)
    {
        var now = Now;
        var expired = 0;
        foreach (var due in await store.GetDueAsync(now, limit, cancellationToken))
        {
            var closed = await store.TryMoveAsync(
                due,
                new ToolApprovalChange(ToolApprovalStatus.Pending, ToolApprovalStatus.Expired, now),
                cancellationToken);
            if (closed is null)
            {
                continue; // decided meanwhile
            }

            expired++;
            await NotifyAsync(closed, static (to, item, token) => to.DecidedAsync(item, token), cancellationToken);
        }

        return expired;
    }

    private async Task<ToolApprovalOutcome> RunAsync(IToolApprovalRunner<T> run, T approval, CancellationToken cancellationToken)
    {
        try
        {
            if (!approval.HasOriginalArguments())
            {
                logger?.LogError("The arguments of tool approval {ApprovalId} changed after it was saved. It was not run.", approval.Id);
                return new ToolApprovalOutcome(false, null, "The tool call failed.");
            }

            return await run.RunAsync(approval, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Approved tool call {ApprovalId} failed to run.", approval.Id);
            return new ToolApprovalOutcome(false, null, "The tool call failed.");
        }
    }

    private async Task NotifyAsync(
        T approval,
        Func<IToolApprovalNotifier<T>, T, CancellationToken, Task> send,
        CancellationToken cancellationToken)
    {
        if (notifier is null)
        {
            return;
        }

        try
        {
            await send(notifier, approval, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Could not send a notification about tool approval {ApprovalId}.", approval.Id);
        }
    }
}

public static class ToolApprovalExtensions
{
    /// <summary>
    /// The one-time pass for the run after approval, for <see cref="ToolCall.Approval"/>. Create it only for an approval that
    /// <see cref="ToolApprovals{T}"/> just claimed, in its runner.
    /// </summary>
    public static AiApprovedToolCall CreatePass(this IToolApproval approval)
        => new(approval.Id, approval.ToolId, approval.ArgumentsHash);

    /// <summary>False when the saved arguments are not the ones the hash was made from.</summary>
    public static bool HasOriginalArguments(this IToolApproval approval)
        => string.Equals(
            AiToolCallArguments.Hash(AiToolCallArguments.FromJson(approval.ArgumentsJson)),
            approval.ArgumentsHash,
            StringComparison.Ordinal);
}
