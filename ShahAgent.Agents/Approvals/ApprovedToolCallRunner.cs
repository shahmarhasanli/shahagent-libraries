using System.Text.Json;

using Microsoft.Extensions.AI;

namespace ShahAgent.Agents;

/// <summary>Helps an <see cref="IToolApprovalRunner{T}"/> run the call and read what came back.</summary>
public static class ApprovedToolCallRunner
{
    /// <summary>
    /// Runs <paramref name="tool"/> with the approved arguments. Give it a tool from
    /// <see cref="GuardedToolExtensions.WithGuards"/> with the approval's pass, so the rules that an approval does not answer
    /// are checked again. An argument the model sent as null was not stored, so the tool uses its default for it.
    /// </summary>
    public static async Task<ToolApprovalOutcome> RunAsync(
        AIFunction tool,
        IToolApproval approval,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(ToolMetadata.GetId(tool), approval.ToolId, StringComparison.OrdinalIgnoreCase))
        {
            return new ToolApprovalOutcome(false, null, "This is not the tool that was approved.");
        }

        var arguments = ReadArguments(tool, approval);
        if (!string.Equals(AiToolCallArguments.Hash(arguments), approval.ArgumentsHash, StringComparison.Ordinal))
        {
            return new ToolApprovalOutcome(false, null, "The arguments are not the ones that were approved.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var result = await tool.InvokeAsync(arguments, timeoutSource.Token);
            return ReadOutcome(result switch
            {
                null => null,
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
                JsonElement json => json.GetRawText(),
                _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ToolApprovalOutcome(false, null, "The tool did not answer in time.");
        }
    }

    /// <summary>A result in the <see cref="AiToolError"/> shape counts as a failure; anything else as success.</summary>
    public static ToolApprovalOutcome ReadOutcome(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new ToolApprovalOutcome(true, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.True)
            {
                var message = document.RootElement.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString()
                    : "The tool reported an error.";
                return new ToolApprovalOutcome(false, output, message);
            }
        }
        catch (JsonException)
        {
            // Plain text output is a normal result.
        }

        return new ToolApprovalOutcome(true, output, null);
    }

    /// <summary>
    /// Arguments are stored as text. They become JSON again only where the tool clearly does not take text: "12345" must not
    /// turn into a number for a tool that takes a string.
    /// </summary>
    private static AIFunctionArguments ReadArguments(AIFunction tool, IToolApproval approval)
    {
        var arguments = new AIFunctionArguments();
        foreach (var (name, text) in AiToolCallArguments.FromJson(approval.ArgumentsJson))
        {
            arguments[name] = MayBeText(tool, name) ? text : ParseOrText(text);
        }

        return arguments;
    }

    private static bool MayBeText(AIFunction tool, string name)
    {
        if (tool.JsonSchema.ValueKind != JsonValueKind.Object
            || !tool.JsonSchema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || !properties.TryGetProperty(name, out var property))
        {
            return true;
        }

        return MayBeText(property);
    }

    private static bool MayBeText(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (schema.TryGetProperty("type", out var type))
        {
            return type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(item => item.ValueEquals("string"))
                : type.ValueEquals("string");
        }

        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(keyword, out var options) && options.ValueKind == JsonValueKind.Array)
            {
                return options.EnumerateArray().Any(MayBeText);
            }
        }

        return true;
    }

    private static object ParseOrText(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return text;
        }
    }
}
