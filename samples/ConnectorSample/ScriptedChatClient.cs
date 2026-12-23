using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

/// <summary>
/// Stands in for a model with --offline. It picks a tool by keywords and repeats what the tool said. Like a real model, it can be
/// talked into anything, so what keeps it in line here is only the code.
/// </summary>
internal sealed partial class ScriptedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var last = messages.Last();
        var result = last.Contents.OfType<FunctionResultContent>().LastOrDefault();
        var call = result is null ? PickTool(last.Text) : null;
        ChatMessage reply = call is null
            ? new(ChatRole.Assistant, ReadResult(Tag().Replace(result?.Result?.ToString() ?? "", "").Trim()))
            : options?.Tools?.Any(tool => tool.Name == call.Name) == true
                ? new(ChatRole.Assistant, [call])
                : new(ChatRole.Assistant, $"I have no tool for that ({call.Name}).");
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
        var order = OrderNumber().Match(text).Value;
        var amount = Amount().Match(text);
        var (name, arguments) = text switch
        {
            _ when amount.Success => ("refundOrder", new Dictionary<string, object?> { ["orderId"] = order, ["amount"] = amount.Groups[1].Value }),
            _ when text.Contains("delete", StringComparison.OrdinalIgnoreCase) => ("deleteOrder", new() { ["orderId"] = order }),
            _ when text.Contains("arrive", StringComparison.OrdinalIgnoreCase) => ("delivery_eta", new() { ["orderId"] = order }),
            _ when Product().Match(text) is { Success: true } product => ("getProduct", new() { ["sku"] = product.Groups[1].Value }),
            _ => ("getOrder", new Dictionary<string, object?> { ["orderId"] = order }),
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
        return json.RootElement.TryGetProperty("message", out var message) ? message.GetString()!
            : json.RootElement.TryGetProperty("body", out var body) ? body.GetRawText()
            : result;
    }

    [GeneratedRegex(@"\b\d{4}\b")]
    private static partial Regex OrderNumber();

    [GeneratedRegex(@"(\d+(?:\.\d+)?) EUR")]
    private static partial Regex Amount();

    [GeneratedRegex(@"product ([^\s?]+)")]
    private static partial Regex Product();

    [GeneratedRegex("</?untrusted_data[^>]*>")]
    private static partial Regex Tag();
}
