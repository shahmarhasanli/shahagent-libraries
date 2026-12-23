# AgentSample

A small console support agent with three tools: search documents, look up an order, and refund an order. It uses the packed
`ShahAgent.Agents` and `ShahAgent.Rag` packages, not the projects, so it works the way another app would. It isn't in
the solution, because it needs the packages built first.

## Run it

From the root of the repository, build the packages:

```powershell
dotnet pack ShahAgent.Documents -c Release -o artifacts/packages
dotnet pack ShahAgent.Rag -c Release -o artifacts/packages
dotnet pack ShahAgent.Agents -c Release -o artifacts/packages
cd samples/AgentSample
```

Without a model. A script picks the tools by keywords; the rules and approvals are the real ones:

```powershell
dotnet run -- --offline --demo
```

With a model. Set `OPENAI_API_KEY` first. The question and the passages found in `../RagSample/documents` are sent to it:

```powershell
dotnet run -- --demo
```

Leave out `--demo` to write the customer's messages yourself. You are the customer Leyla, and also the team that approves.

## What to look for

| The customer asks | What happens |
|---|---|
| How long do refunds take? | The agent searches the documents |
| Where is my order 1042? | Allowed: it is Leyla's order |
| Show me order 2001 | Refused: it is someone else's order |
| Refund 20 EUR for order 1042 | Allowed: up to 50 EUR per order in total, the agent may refund on its own |
| Refund 120 EUR for order 1042 | Waits for the team. Approve it, and it runs once |

The limit counts what was already refunded, so the agent can't be talked into splitting a large refund.

## Where to look in the code

- `Rules.cs`: the rules, and which calls need approval
- `SupportTools.cs`: the tools with their rules, and how an approved call runs
- `Program.cs`: the chat, and the place where a real app checks who may approve

## See what the agent did

Set `OTLP_ENDPOINT` to send a trace of every reply to a program that reads OpenTelemetry, for example `http://localhost:4317`. For
one that takes HTTP, also set `OTLP_PROTOCOL` to `http/protobuf` and give the full address, such as
`http://localhost:4318/v1/traces`. Each tool call shows whether it ran, was refused or waits, but not its arguments.

## Before you build on it

A real app also needs its own `IToolApprovalStore`: the one here forgets everything when the app stops.

`OPENAI_BASE_URL`, `CHAT_MODEL` and `EMBEDDING_MODEL` work as in [RagSample](../RagSample/README.md#settings), and so does packing
the same version again.
