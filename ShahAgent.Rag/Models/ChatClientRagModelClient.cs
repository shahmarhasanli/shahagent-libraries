using System.Text.Json;

using Microsoft.Extensions.AI;

namespace ShahAgent.Rag;

/// <summary>
/// Runs model calls on any <see cref="IChatClient"/>. Use a fast model with reasoning off: query rewriting has
/// 3 seconds and reranking 4 before search goes on without them.
/// </summary>
/// <param name="configure">Optional last change to the options of each call, for example to choose a model.</param>
public sealed class ChatClientRagModelClient(IChatClient chatClient, Action<RagModelCall, ChatOptions>? configure = null) : IRagModelClient
{
    public async Task<string?> CompleteJsonAsync(RagModelCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);

        var messages = new List<ChatMessage> { new(ChatRole.System, call.Instructions) };
        messages.AddRange(call.Messages.Select(message =>
            new ChatMessage(new ChatRole(message.Role), message.Content) { AuthorName = message.AuthorName }));
        messages.Add(new ChatMessage(ChatRole.User, $"{call.InputPrefix}: {call.Input}"));

        using var schema = JsonDocument.Parse(call.ResponseFormat.SchemaJson);
        var options = new ChatOptions
        {
            MaxOutputTokens = call.MaxOutputTokens,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), call.ResponseFormat.Name),
        };
        configure?.Invoke(call, options);

        var response = await chatClient.GetResponseAsync(messages, options, cancellationToken);
        return string.IsNullOrWhiteSpace(response.Text) ? null : response.Text;
    }
}
