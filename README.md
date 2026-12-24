# ShahAgent libraries

.NET libraries for AI assistants that work with a company's documents and systems. They add to
[Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai), so they work with any model that has a client
for it. Each one can be used on its own.

| Package | What it does |
|---|---|
| [`ShahAgent.Documents`](ShahAgent.Documents/README.md) | Reads PDF, Office, HTML, CSV and text files, with OCR for scans, and splits them into chunks |
| [`ShahAgent.Rag`](ShahAgent.Rag/README.md) | Answers from your documents: indexes, searches, reranks, and returns passages with their sources |
| [`ShahAgent.Agents`](ShahAgent.Agents/README.md) | Checks your rules before a tool runs, lets risky calls wait for a person, and traces each run |
| [`ShahAgent.Connectors`](ShahAgent.Connectors/README.md) | Turns an API with an OpenAPI file, or an MCP server, into tools that follow those rules |
| [`ShahAgent.Channels`](ShahAgent.Channels/README.md) | Receives and sends customer messages on Telegram, WhatsApp, Messenger and Instagram |

## Install

They need .NET 10.

```powershell
dotnet add package ShahAgent.Agents
```

`ShahAgent.Rag` brings `ShahAgent.Documents` along, and `ShahAgent.Connectors` brings `ShahAgent.Agents`. `ShahAgent.Channels` needs nothing else.

While the version is `0.x`, a new minor version may break callers.

## Samples

Each one runs without a model or an API key when you add `--offline`.

- [RagSample](samples/RagSample/README.md) answers questions from a folder of documents.
- [AgentSample](samples/AgentSample/README.md) is a support agent with rules, approvals and tracing.
- [ConnectorSample](samples/ConnectorSample/README.md) gets its tools from an API and an MCP server.
- [ChannelSample](samples/ChannelSample/README.md) is a shop assistant that answers on Telegram, WhatsApp, Messenger and Instagram.

## Build and test

```powershell
dotnet test
```

The tests against a real Qdrant are skipped unless one is running: `docker compose up -d qdrant`.

## Security

Please don't report a security problem in a public issue. See [SECURITY.md](SECURITY.md).

## Licence

[MIT](LICENSE)
