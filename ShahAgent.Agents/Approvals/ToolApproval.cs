namespace ShahAgent.Agents;

/// <summary>Only moves forward: Pending → Approved → Executed or Failed, or Pending → Rejected or Expired.</summary>
public enum ToolApprovalStatus
{
    Pending = 0,

    /// <summary>
    /// Claimed by one approver and running. When it stays like this, the run was cut off and nobody knows whether the tool
    /// did its work: let a person check, never run it again automatically.
    /// </summary>
    Approved = 1,
    Rejected = 2,
    Expired = 3,
    Executed = 4,
    Failed = 5,
}

/// <summary>A tool call waiting for a person. Implement it on your own table row, or use <see cref="ToolApproval"/>.</summary>
public interface IToolApproval
{
    Guid Id { get; }
    string ToolId { get; }

    /// <summary>From <see cref="AiToolCallArguments.ToJson"/>: exactly what the approver must be shown. Can hold personal data.</summary>
    string ArgumentsJson { get; }

    /// <summary>From <see cref="AiToolCallArguments.Hash(IReadOnlyDictionary{string, string})"/>.</summary>
    string ArgumentsHash { get; }
}

/// <summary>One change of status, for <see cref="IToolApprovalStore{T}.TryMoveAsync"/>.</summary>
public sealed record ToolApprovalChange(ToolApprovalStatus From, ToolApprovalStatus To, DateTime At)
{
    /// <summary>True for a decision: it must fail when the approval's time ran out by <see cref="At"/>.</summary>
    public bool OnlyBeforeExpiry => To is ToolApprovalStatus.Approved or ToolApprovalStatus.Rejected;

    /// <summary>Set for Approved and Rejected.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>Set for Rejected, when the person gave a reason.</summary>
    public string? Note { get; init; }

    /// <summary>What the tool returned, for Executed and Failed.</summary>
    public string? ResultJson { get; init; }

    /// <summary>Set for Failed.</summary>
    public string? Error { get; init; }
}

/// <summary>A ready-made approval for apps that don't have their own.</summary>
public sealed record ToolApproval : IToolApproval
{
    public required Guid Id { get; init; }
    public required string ToolId { get; init; }
    public required string ToolName { get; init; }
    public required string ArgumentsJson { get; init; }
    public required string ArgumentsHash { get; init; }

    /// <summary>Where the call belongs, for example a chat id. Check it before you show or decide an approval.</summary>
    public string? Scope { get; init; }

    /// <summary>Who the run acted for. The run after approval must act for the same one.</summary>
    public string? RequestedBy { get; init; }
    public string? Reason { get; init; }
    public ToolApprovalStatus Status { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public string? DecidedBy { get; init; }
    public DateTime? DecidedAt { get; init; }
    public string? Note { get; init; }
    public DateTime? CompletedAt { get; init; }
    public string? ResultJson { get; init; }
    public string? Error { get; init; }

    /// <summary>The approval after <paramref name="change"/>. Checks nothing: that is the store's job.</summary>
    public ToolApproval With(ToolApprovalChange change) => change.OnlyBeforeExpiry
        ? this with { Status = change.To, DecidedBy = change.DecidedBy, DecidedAt = change.At, Note = change.Note }
        : this with { Status = change.To, CompletedAt = change.At, ResultJson = change.ResultJson, Error = change.Error };
}
