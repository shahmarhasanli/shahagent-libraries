namespace ShahAgent.Agents;

/// <summary>Why a call needs approval and whose it is; see the same names on <see cref="ToolApproval"/>.</summary>
public sealed record ToolApprovalRequest(string? Scope, string? RequestedBy, string? Reason = null);

/// <summary>
/// Saves a call for approval instead of running it. Put it after the rules that refuse a call for good, so people are never
/// asked about something that is not allowed anyway.
/// </summary>
/// <param name="needsApproval">Null when the call may run without approval. When you can't tell, ask for approval.</param>
/// <param name="lifetime">How long the approval waits. Default: 24 hours.</param>
public sealed class ToolApprovalGuard(
    ToolApprovals<ToolApproval> approvals,
    Func<ToolCall, CancellationToken, ValueTask<ToolApprovalRequest?>> needsApproval,
    TimeSpan? lifetime = null,
    TimeProvider? timeProvider = null) : IToolGuard
{
    public const string PendingCategory = "pending_approval";
    public const string ReasonCode = "tool_guard.approval_requested";
    public const string MismatchReasonCode = "tool_guard.approval_mismatch";

    public bool SkipWhenApproved => true;

    public async ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (await needsApproval(call, cancellationToken) is not { } request)
        {
            return null;
        }

        // This run repeats an approved call, and this call is not it. Asking again here would never end.
        if (call.Approval is not null)
        {
            return AiToolError.Serialize(
                AiToolErrorCategory.Permission,
                "Only the approved call may run here.",
                reasonCode: MismatchReasonCode);
        }

        var arguments = AiToolCallArguments.Normalize(call.Arguments);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var saved = await approvals.RequestAsync(
            new ToolApproval
            {
                Id = Guid.NewGuid(),
                ToolId = call.ToolId ?? throw new InvalidOperationException("A tool without an id can't be sent for approval."),
                ToolName = call.Name,
                ArgumentsJson = AiToolCallArguments.ToJson(arguments),
                ArgumentsHash = AiToolCallArguments.Hash(arguments),
                Scope = request.Scope,
                RequestedBy = request.RequestedBy,
                Reason = request.Reason,
                CreatedAt = now,
                ExpiresAt = now + (lifetime ?? TimeSpan.FromHours(24)),
            },
            cancellationToken);

        return AiToolError.Serialize(
            PendingCategory,
            "This action was sent for approval and has not run yet. Say that it waits for approval, without promising the outcome. "
                + "Do not retry, and do not try another tool to do the same thing.",
            reasonCode: ReasonCode,
            extra: new Dictionary<string, object?> { ["approvalId"] = saved.Id });
    }
}
