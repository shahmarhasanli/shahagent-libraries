using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

/// <summary>
/// Stands in for a model with --offline. It picks a tool by keywords and repeats what the tool said. Like a real model, it can be
/// talked into anything, so what keeps it in line here is only the rules.
/// </summary>
internal sealed partial class ScriptedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var last = messages.Last();
        var result = last.Contents.OfType<FunctionResultContent>().LastOrDefault();
        ChatMessage reply = result is null
            ? new(ChatRole.Assistant, [PickTool(last.Text)])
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

    private static FunctionCallContent PickTool(string text)
    {
        var order = OrderNumber().Match(text);
        var amount = Amount().Match(text);
        var (name, arguments) = (order.Success, amount.Success) switch
        {
            (true, true) => ("RefundOrder", new Dictionary<string, object?>
            {
                ["orderId"] = order.Value,
                ["amount"] = decimal.Parse(amount.Groups[1].Value, CultureInfo.InvariantCulture),
            }),
            (true, false) => ("FindOrder", new Dictionary<string, object?> { ["orderId"] = order.Value }),
            _ => ("SearchDocuments", new Dictionary<string, object?> { ["question"] = text }),
        };
        return new FunctionCallContent(Guid.NewGuid().ToString("N"), name, arguments);
    }

    private static string ReadResult(string result)
    {
        if (!result.StartsWith('{'))
        {
            return result;
        }

        using var json = JsonDocument.Parse(result);
        return json.RootElement.TryGetProperty("message", out var message) ? message.GetString()! : result;
    }

    [GeneratedRegex(@"\b\d{4}\b")]
    private static partial Regex OrderNumber();

    [GeneratedRegex(@"(\d+(?:\.\d+)?) EUR")]
    private static partial Regex Amount();
}
