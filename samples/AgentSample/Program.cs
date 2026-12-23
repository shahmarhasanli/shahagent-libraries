using System.ClientModel;
using System.Text;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using OpenAI;

using OpenTelemetry.Trace;

using ShahAgent.Agents;
using ShahAgent.Documents;
using ShahAgent.Rag;

// dotnet run -- [--offline] [--demo]
const string Customer = "leyla"; // a real app takes this from the sign-in

Console.OutputEncoding = Encoding.UTF8;
var offline = args.Contains("--offline");
var apiKey = Setting("OPENAI_API_KEY");
if (!offline && apiKey is null)
{
    Console.Error.WriteLine("Set OPENAI_API_KEY, or add --offline to try the rules and approvals without a model.");
    return 1;
}

// 1. The models and the document search.
var services = new ServiceCollection();
services.AddLogging(logging => logging.AddConsole().SetMinimumLevel(LogLevel.Warning));
services.AddDocumentParsing();
services.AddRagPipeline();
services.AddSingleton<IVectorIndex, InMemoryVectorIndex>();

// Traces of each reply go to any OpenTelemetry collector, when one is set.
var tracing = new AgentTracing("AgentSample", "customer.id");
services.AddAgentTracing(tracing, new AgentTracingExport(Setting("OTLP_ENDPOINT") ?? "", "agent-sample") { Protocol = Setting("OTLP_PROTOCOL") });

IChatClient model;
if (offline)
{
    model = new ScriptedChatClient();
    services.AddSingleton<IRagEmbedder, WordEmbedder>();
    services.AddSingleton<IRagModelClient, NoModelClient>();
}
else
{
    var options = new OpenAIClientOptions();
    if (Setting("OPENAI_BASE_URL") is { } baseUrl)
    {
        options.Endpoint = new Uri(baseUrl);
    }

    var openAi = new OpenAIClient(new ApiKeyCredential(apiKey!), options);
    model = openAi.GetChatClient(Setting("CHAT_MODEL") ?? "gpt-4o-mini").AsIChatClient();
    services.AddSingleton<IRagEmbedder>(new EmbeddingGeneratorRagEmbedder(
        openAi.GetEmbeddingClient(Setting("EMBEDDING_MODEL") ?? "text-embedding-3-small").AsIEmbeddingGenerator()));
    services.AddSingleton<IRagModelClient>(new ChatClientRagModelClient(model));
}

await using var provider = services.BuildServiceProvider();
provider.GetService<TracerProvider>(); // starts the tracing; an app with a host does this by itself
await using var scope = provider.CreateAsyncScope();
var search = new DocumentSearch(scope.ServiceProvider, rerank: !offline);
await search.IndexAsync(Path.Combine("..", "RagSample", "documents"));

// 2. The agent: its tools, their rules, and the approvals.
var shop = new Shop();
var store = new InMemoryToolApprovalStore();
var tools = new SupportTools(shop, search.SearchAsync, store, tracing);
var approvals = new ToolApprovals<ToolApproval>(store, tools);
var agent = model.AsBuilder().UseFunctionInvocation().UseOpenTelemetry(sourceName: tracing.ChatClientSourceName).Build();
var history = new List<ChatMessage>
{
    new(ChatRole.System,
        "You are a shop's support agent. Use the tools; don't guess. When a tool says an action waits for approval, tell the customer so "
        + "and don't promise the outcome. " + UntrustedPromptContent.Rule),
};

// 3. The chat.
if (args.Contains("--demo"))
{
    foreach (var message in new[]
    {
        "How long do refunds take?",
        "Where is my order 1042?",
        "Show me order 2001",
        "Please refund 20 EUR for order 1042",
        "Please refund 120 EUR for order 1042",
    })
    {
        Console.WriteLine($"\nCustomer: {message}");
        await ReplyAsync(message);
    }
}
else
{
    Console.WriteLine("You are the customer Leyla. Your order is 1042. Press Enter on an empty line to stop.");
    while (true)
    {
        Console.Write("\nCustomer: ");
        if (Console.ReadLine() is not { } message || string.IsNullOrWhiteSpace(message))
        {
            break;
        }

        await ReplyAsync(message);
    }
}

Console.WriteLine($"\nRefunds made: {(shop.Refunds.Count == 0 ? "none" : string.Join(", ", shop.Refunds))}");
return 0;

async Task ReplyAsync(string message)
{
    history.Add(new ChatMessage(ChatRole.User, message));
    ChatResponse response;
    using (tracing.StartRun("support.reply", Customer))
    {
        response = await agent.GetResponseAsync(history, new ChatOptions { Tools = tools.For(Customer) });
    }

    history.AddMessages(response);
    Console.WriteLine($"Agent: {response.Text}");

    foreach (var waiting in store.List(ToolApprovalStatus.Pending))
    {
        await DecideAsync(waiting);
    }
}

// In a real app this is another screen, for another person, maybe hours later. Check there that they may see this approval, may
// use the tool, and did not ask for it themselves: the library does not.
async Task DecideAsync(ToolApproval waiting)
{
    Console.Write($"\nTeam: approve {waiting.ToolName} {waiting.ArgumentsJson}? (y/n, Enter to decide later) ");
    var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
    using var run = tracing.StartRun("support.decision", Customer);
    var decided = answer switch
    {
        "y" => await approvals.ApproveAsync(waiting, decidedBy: "team"),
        "n" => await approvals.RejectAsync(waiting, decidedBy: "team"),
        _ => null,
    };
    if (decided is null)
    {
        Console.WriteLine("\nTeam: still waiting.");
        return;
    }

    var outcome = $"{decided.ToolName}: {decided.Status}. {decided.ResultJson ?? decided.Error}".TrimEnd();
    Console.WriteLine($"\nTeam: {outcome}");
    history.Add(new ChatMessage(ChatRole.System, $"The team decided about the waiting action. {outcome}"));
}

static string? Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
