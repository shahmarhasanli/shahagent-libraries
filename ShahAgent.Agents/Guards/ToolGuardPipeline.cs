namespace ShahAgent.Agents;

/// <summary>
/// A rule checked in code before a tool runs, so it holds even when the model ignores the prompt or a message tries to
/// steer it.
/// </summary>
public interface IToolGuard
{
    /// <summary>
    /// True for a rule that a person's approval answers, for example "this needs approval". False (the default) for a rule
    /// that also holds for approved calls, for example "only this user's own data".
    /// </summary>
    bool SkipWhenApproved => false;

    /// <summary>
    /// Null lets the call go on. Anything else is what the model gets instead of running the tool; use
    /// <see cref="AiToolError.Serialize"/>. When this throws, the tool does not run. Refuse a value you can't read, and remember that a
    /// missing argument means the tool's default. Calls can run at the same time when the app allows it, so a rule that
    /// counts must count atomically.
    /// </summary>
    ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the rules in order and stops at the first one that refuses. Create it per run when a rule keeps state, such as
/// <see cref="ToolCallLimitGuard"/>.
/// </summary>
public sealed class ToolGuardPipeline(params IReadOnlyList<IToolGuard> guards)
{
    public const string AmbiguousArgumentsReasonCode = "tool_guard.ambiguous_arguments";

    /// <summary>
    /// Null when the tool may run; otherwise the result to give the model instead. An exception from a rule is passed on:
    /// the caller must not run the tool then.
    /// </summary>
    public async ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);

        // A rule or an approval could match one of the two and the tool use the other. Names are compared the way the
        // approval hash compares them.
        if (call.Arguments.Count > 1
            && call.Arguments.Keys.Select(name => name.Trim().ToLowerInvariant()).Distinct().Count() != call.Arguments.Count)
        {
            return AiToolError.Serialize(
                AiToolErrorCategory.Validation,
                "Two arguments have the same name. Send each argument once.",
                reasonCode: AmbiguousArgumentsReasonCode);
        }

        var approved = call.Approval?.TryUse(call.ToolId, call.Arguments) == true;
        foreach (var guard in guards)
        {
            if (approved && guard.SkipWhenApproved)
            {
                continue;
            }

            if (await guard.CheckAsync(call, cancellationToken) is { } refused)
            {
                return refused;
            }
        }

        return null;
    }
}

/// <summary>
/// Refuses further calls once a run has made <paramref name="maxCalls"/>. Create one per run and put it
/// first: it counts only the calls that reach it, so calls refused by an earlier rule are not counted. Calls to tools that
/// don't exist never reach a rule.
/// </summary>
public sealed class ToolCallLimitGuard(int maxCalls) : IToolGuard
{
    public const string ReasonCode = "tool_guard.call_limit";

    private int _calls;

    public ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
        => new(Interlocked.Increment(ref _calls) <= maxCalls
            ? null
            : AiToolError.Serialize(
                AiToolErrorCategory.Business,
                "No more tool calls are allowed for this request. Do not retry. Answer with what you have.",
                reasonCode: ReasonCode));
}
