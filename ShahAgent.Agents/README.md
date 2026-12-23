# ShahAgent.Agents

Lets an AI agent call tools safely: your rules are checked in code before a tool runs, risky calls wait for a person and then
run once, the model gets errors it can act on, and you can follow what happened. It adds this to the tools and chat clients of Microsoft.Extensions.AI, so it
works with any model that has a client for it. It has no agent loop of its own: `UseFunctionInvocation()` already is one.

A complete app is in [`samples/AgentSample`](https://github.com/shahmarhasanli/shahagent-libraries/tree/main/samples/AgentSample).

## Rules

A rule is a small class. Null lets the call go on; anything else is what the model gets instead of running the tool.

```csharp
sealed class OwnOrdersOnly(OrderDatabase orders) : IToolGuard
{
    public async ValueTask<string?> CheckAsync(ToolCall call, CancellationToken cancellationToken)
        => !call.TryGetArgument("orderId", out var id) || await orders.BelongsToAsync(id, (Customer)call.Context!, cancellationToken)
            ? null
            : AiToolError.Serialize(AiToolErrorCategory.Permission, "This is not the customer's order. Do not retry.");
}
```

Give the model the guarded tools. Do it for each run, because the context says who the run acts for:

```csharp
var refund = AIFunctionFactory.Create(shop.Refund, new AIFunctionFactoryOptions
{
    Name = "RefundOrder",
    AdditionalProperties = ToolMetadata.Create("shop.refund", isWrite: true),
});

var pipeline = new ToolGuardPipeline(new ToolCallLimitGuard(8), new OwnOrdersOnly(orders), approvalGuard);
var options = new ChatOptions { Tools = [.. new[] { refund }.WithGuards(pipeline, context: customer)] };
var reply = await chatClient.AsBuilder().UseFunctionInvocation().Build().GetResponseAsync(messages, options);
```

- Rules run in order, and the first refusal wins. When a rule throws, the tool does not run.
- Create the pipeline for each run when it holds `ToolCallLimitGuard`, and put that rule first.
- Arguments come from the model. Refuse a value you can't read, and remember that a missing one means the tool's default.
- Only tools from `WithGuards` are checked, not other tools in the chat or ones the model provider runs itself.

## Approvals

`ToolApprovalGuard` saves a call instead of running it. Put it last, so nobody is asked about a call that isn't allowed anyway.

```csharp
var approvals = new ToolApprovals<ToolApproval>(store, runner, notifier);
var approvalGuard = new ToolApprovalGuard(approvals, (call, _) => new(NeedsApproval(call)
    ? new ToolApprovalRequest(Scope: chatId, RequestedBy: customer.Id)
    : null));

// Later, when a person decides:
var done = await approvals.ApproveAsync(approval, decidedBy: employee.Id);   // null: it no longer waits, nothing ran
```

You write two parts:

- **The store** (`IToolApprovalStore<T>`) keeps approvals in your database. `TryMoveAsync` must be one conditional UPDATE; that a
  call runs only once depends on it. `InMemoryToolApprovalStore` is for tests and trials.
- **The runner** (`IToolApprovalRunner<T>`) sets the run up like the one that asked and calls `ApprovedToolCallRunner.RunAsync`
  with the guarded tool and `approval.CreatePass()`. The pass answers only the approval rule: every other rule is checked again.

Call `ExpireAsync` regularly. An approval that stays `Approved` was cut off while running: check by hand whether the tool did its
work, and never run it again automatically.

## Your app is responsible for who may approve

**`ToolApprovals` does not check who approves.** Before `ApproveAsync` or `RejectAsync`, your app must check that this person

1. may see this approval,
2. may use this tool themselves, and
3. did not ask for it themselves.

Show them the stored arguments, not the model's description of the call. Never let a model decide.

## Agents with many tools

`ToolSelector` offers the model only the tools that fit the conversation. It compares their descriptions with the latest messages
through an embedding model, and embeds each tool once.

```csharp
var selector = new ToolSelector(embeddingGenerator, memoryCache, new ToolSelectionOptions { MaxToolsOffered = 12 }, logger);
var offered = await selector.SelectAsync(connectedTools, latestMessages);
var options = new ChatOptions { Tools = [.. alwaysOffered.Concat(offered).WithGuards(pipeline, context: customer)] };
```

With fewer than 20 tools, or when the embedding model fails, it returns all of them. It guesses what is useful, not what is
allowed, so keep your rules. Tools the agent must always have, such as handing over to a person, belong in `alwaysOffered`.

## Tracing

Follow each run in any program that reads OpenTelemetry: the model calls, their tokens and time, and what happened to each tool
call (`tool.outcome`: `ran`, `refused`, `waiting` or `failed`).

```csharp
var tracing = new AgentTracing("MyApp.Agent", runTag: "customer.id");      // one for the whole app
services.AddAgentTracing(tracing, new AgentTracingExport(collectorUrl, "my-app"));

var agent = chatClient.AsBuilder()
    .UseFunctionInvocation()
    .UseOpenTelemetry(sourceName: tracing.ChatClientSourceName)
    .Build();
using (tracing.StartRun("support.reply", customer.Id))
{
    var tools = new[] { refund }.WithGuards(pipeline, customer, tracing: tracing);
    var reply = await agent.GetResponseAsync(messages, new ChatOptions { Tools = [.. tools] });
}
```

- Only runs you start are exported. To leave a customer out, don't start one for them.
- Prompts, answers and tool arguments stay out, and `ErrorTextRemover` replaces error messages with the error's type, because they
  often repeat what was sent. Keep `EnableSensitiveData` off, and leave the environment variable
  `OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT` unset: both add the texts.
- `AddAgentTracing` decides for the whole app which spans are kept. If your app already exports its own, set up OpenTelemetry
  yourself with `AgentRunSampler` and `ErrorTextRemover`.
- For a collector that takes HTTP, set `Protocol = "http/protobuf"` and give the full address, including `/v1/traces`.

## Also included

- `AiToolError`: one error format that tells the model whether to retry.
- `AiToolArgumentCheck`: compares arguments with the tool's schema.
- `AiToolExecutionGate`: lets tools that share a service run one at a time.
- `UntrustedPromptContent`: marks documents and messages as information, not instructions.
- `AiReplyLinkGuard`: finds links in a reply that lead to hosts you don't trust.

The stored arguments, their hash and the error format will not change, because saved approvals depend on them.
