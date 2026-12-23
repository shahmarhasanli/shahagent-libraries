using System.Collections.ObjectModel;

namespace ShahAgent.Agents;

/// <summary>
/// Lets the tool calls of one model turn run at the same time without two of them using the same service together, for
/// example a database context that allows one operation at a time. Tools marked <see cref="IsolatedScopeKey"/>, which open
/// their own services per call, run freely; every other tool runs one at a time through the gate. Use one gate per run.
/// </summary>
public sealed class AiToolExecutionGate
{
    /// <summary>Metadata flag on a function that resolves its own services per call and shares no scoped state.</summary>
    public const string IsolatedScopeKey = "shahagent.isolatedScope";

    public static readonly ReadOnlyDictionary<string, object?> IsolatedScopeMetadata =
        new(new Dictionary<string, object?> { [IsolatedScopeKey] = true });

    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>
    /// Set inside <see cref="RunExclusiveAsync{T}"/> so work it starts re-enters without
    /// waiting on itself; the semaphore is not re-entrant.
    /// </summary>
    private readonly AsyncLocal<bool> _heldOnThisFlow = new();

    /// <param name="toolMetadata">The additional properties of the tool.</param>
    public static bool IsIsolated(IReadOnlyDictionary<string, object?> toolMetadata)
        => toolMetadata.TryGetValue(IsolatedScopeKey, out var flag) && flag is true;

    public async Task RunExclusiveAsync(Func<Task> action, CancellationToken cancellationToken = default)
        => await RunExclusiveAsync(async () => { await action(); return true; }, cancellationToken);

    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        if (_heldOnThisFlow.Value)
        {
            return await action();
        }

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            // Flows into the action and everything it awaits, and ends with this method.
            _heldOnThisFlow.Value = true;
            return await action();
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
