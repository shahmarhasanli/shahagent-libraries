using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;

using Microsoft.Extensions.AI;

namespace ShahAgent.Agents;

/// <summary>What the rules need to know about a tool, stored in <see cref="AITool.AdditionalProperties"/>.</summary>
public static class ToolMetadata
{
    public const string ToolIdKey = "shahagent.tool.id";
    public const string GroupKey = "shahagent.tool.group";
    public const string IsWriteKey = "shahagent.tool.isWrite";

    /// <summary>The tool's id, or its name when it has none.</summary>
    public static string GetId(AITool tool) => tool.AdditionalProperties.GetValueOrDefault(ToolIdKey) as string ?? tool.Name;

    /// <summary>For <see cref="AIFunctionFactoryOptions.AdditionalProperties"/>.</summary>
    /// <param name="toolId">Unique per function: an approval for one function would also fit another with the same id.</param>
    public static IReadOnlyDictionary<string, object?> Create(string toolId, bool isWrite, string? group = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolId);
        return new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>
        {
            [ToolIdKey] = toolId,
            [IsWriteKey] = isWrite,
            [GroupKey] = group,
        });
    }
}

/// <summary>
/// A tool that runs only when the rules allow it. A tool without <see cref="ToolMetadata"/> has its name as id and counts
/// as one that can change something, so give tools from outside (MCP, plugins) their own ids. Inside
/// <c>FunctionInvokingChatClient</c> an exception from a rule reaches the model as a failed call; the tool still does not run.
/// </summary>
/// <param name="context">See <see cref="ToolCall.Context"/>.</param>
/// <param name="approval">See <see cref="ToolCall.Approval"/>.</param>
/// <param name="onChecked">
/// Called after the rules, before the tool runs, with the refusal or null. Log <see cref="ToolCall.Notes"/> here. Not called
/// when a rule throws.
/// </param>
/// <param name="tracing">
/// Adds a span per call to a traced run: the tool, and whether it ran, was refused, waits for approval or failed. Never the
/// arguments or the result.
/// </param>
public sealed class GuardedAIFunction(
    AIFunction tool,
    ToolGuardPipeline pipeline,
    object? context = null,
    AiApprovedToolCall? approval = null,
    Action<ToolCall, string?>? onChecked = null,
    AgentTracing? tracing = null) : DelegatingAIFunction(tool)
{
    public const string ArgumentNameReasonCode = "tool_guard.argument_name";
    private const string OutcomeTag = "tool.outcome";

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var call = new ToolCall(
            ToolMetadata.GetId(this),
            Name,
            AdditionalProperties.GetValueOrDefault(ToolMetadata.GroupKey) as string,
            AdditionalProperties.GetValueOrDefault(ToolMetadata.IsWriteKey) is not false,
            // A copy, so the rules can't change the call and the check sees one fixed set.
            new Dictionary<string, object?>(arguments, StringComparer.Ordinal))
        {
            Context = context,
            Approval = approval,
        };

        using var span = tracing?.StartStep($"tool {Name}", new Dictionary<string, object?> { ["tool.id"] = call.ToolId });
        try
        {
            var refused = CheckArgumentNames(arguments) ?? await pipeline.CheckAsync(call, cancellationToken);
            onChecked?.Invoke(call, refused);
            if (refused is not null)
            {
                RecordRefusal(span, refused);
                return refused;
            }

            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            span?.SetTag(OutcomeTag, "ran");
            return result;
        }
        catch (Exception ex)
        {
            span?.SetTag(OutcomeTag, "failed");
            AgentTracing.RecordError(span, ex);
            throw;
        }
    }

    private static void RecordRefusal(Activity? span, string refused)
    {
        if (span is null)
        {
            return;
        }

        var (category, reasonCode) = AiToolError.ReadCodes(refused);
        span.SetTag(OutcomeTag, category == ToolApprovalGuard.PendingCategory ? "waiting" : "refused");
        span.SetTag("tool.reason_code", reasonCode);
    }

    /// <summary>
    /// Rules and approvals ignore the casing of a name, but the tool does not: it would use its default for "Amount" when
    /// the parameter is "amount".
    /// </summary>
    private string? CheckArgumentNames(AIFunctionArguments arguments)
    {
        if (JsonSchema.ValueKind != JsonValueKind.Object
            || !JsonSchema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var expected = properties.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var folded = expected.Select(Fold).ToHashSet(StringComparer.Ordinal);
        return arguments.Keys.FirstOrDefault(name => !expected.Contains(name) && folded.Contains(Fold(name))) is null
            ? null
            : AiToolError.Serialize(
                AiToolErrorCategory.Validation,
                "Use the argument names exactly as the tool defines them, then call it again.",
                reasonCode: ArgumentNameReasonCode);

        static string Fold(string name) => name.Trim().ToLowerInvariant();
    }
}

public static class GuardedToolExtensions
{
    /// <summary>
    /// The tools for one run, for <see cref="ChatOptions.Tools"/>. Do this per run, because the context says who the run
    /// acts for. Only functions can be guarded: a tool that the model provider runs itself never reaches your code,
    /// and a tool you add to the chat in another way is not guarded.
    /// </summary>
    public static List<AITool> WithGuards(
        this IEnumerable<AIFunction> tools,
        ToolGuardPipeline pipeline,
        object? context = null,
        AiApprovedToolCall? approval = null,
        Action<ToolCall, string?>? onChecked = null,
        AgentTracing? tracing = null)
        => tools.Select(AITool (tool) => new GuardedAIFunction(tool, pipeline, context, approval, onChecked, tracing)).ToList();
}
