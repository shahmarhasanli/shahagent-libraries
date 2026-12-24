using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

/// <summary>Stands in for a model when there is no OPENAI_API_KEY. It picks a tool by keywords and repeats what the tool said.</summary>
internal sealed partial class ScriptedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var last = messages.Last();
        var result = last.Contents.OfType<FunctionResultContent>().LastOrDefault();
        ChatMessage reply = result is null
            ? new(ChatRole.Assistant, [Decide(last.Text)])
            : new(ChatRole.Assistant, ReadResult(result.Result?.ToString() ?? ""));
        return Task.FromResult(new ChatResponse(reply));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private static AIContent Decide(string text)
        => OrderNumber().Match(text) is { Success: true } order
            ? new FunctionCallContent(Guid.NewGuid().ToString("N"), "FindOrder", new Dictionary<string, object?> { ["orderId"] = order.Value })
            : text.Contains("open", StringComparison.OrdinalIgnoreCase)
                ? new FunctionCallContent(Guid.NewGuid().ToString("N"), "OpeningHours")
                : new TextContent("I can tell you about an order or our opening hours. Write \"menu\" to see both.");

    private static string ReadResult(string result)
    {
        if (!result.StartsWith('{'))
        {
            return result;
        }

        using var json = JsonDocument.Parse(result);
        return json.RootElement.TryGetProperty("message", out var message) ? message.GetString()! : result;
    }

    [GeneratedRegex(@"\b[0-9]{4}\b")]
    private static partial Regex OrderNumber();
}
