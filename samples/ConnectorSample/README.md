# ConnectorSample

A small console support agent for a shop. It has no tools of its own: orders, products and refunds come from the shop's API through its
OpenAPI file, and delivery times from an MCP server. Both run on your computer while the sample runs, so you need nothing else.

It uses the packed `ShahAgent.Connectors` and `ShahAgent.Agents` packages, not the projects, so it works the way another app would. It
isn't in the solution, because it needs the packages built first.

## Run it

From the root of the repository, build the packages:

```powershell
dotnet pack ShahAgent.Agents -c Release -o artifacts/packages
dotnet pack ShahAgent.Connectors -c Release -o artifacts/packages
cd samples/ConnectorSample
```

Without a model. A script picks the tools by keywords; the connections, rules and approvals are the real ones:

```powershell
dotnet run -- --offline --demo
```

With a model. Set `OPENAI_API_KEY` first. The questions and the answers of the two systems are sent to it:

```powershell
dotnet run -- --demo
```

Leave out `--demo` to write the customer's messages yourself. You are the customer Leyla, and also the team that approves.

## What to look for

| The customer asks | What happens |
|---|---|
| Show me order 1042 | Allowed. The order has a note that tries to give the AI an order; it reaches the model marked as text from outside |
| Show me order 2001 | Refused by the app's own rule: it is someone else's order. The API would have given it out |
| How much is product ../orders/2001 ? | Refused by the library, and nothing is sent: the path would lead to another endpoint |
| When does order 1042 arrive? | The MCP server answers |
| Please delete order 1042 | The API can do it, but nobody named that operation, so the model has no such tool |
| Please refund 20 EUR for order 1042 | Waits for the team. Approve it, and it runs once |
| When does order 1042 arrive?, after the server changed its tool | Held back: the new description tells the AI to refund first |

At the end the sample shows what really arrived at the API.

## Where to look in the code

- `Program.cs`: the two connections and the chat
- `ShopTools.cs`: which operations are offered, the rules, and the marking of text from outside
- `accepted-tools.json`: the checked MCP tool with its fingerprint
- `shop-openapi.yaml`: the API as its company describes it
- `CompanySystems.cs`: the two pretend systems; your app has nothing like it

## Accept a tool

`dotnet run -- --tools` lists the tools of the MCP server with their fingerprints. Read the description and the arguments, then put the
fingerprint into `accepted-tools.json`.

## Before you build on it

- Leave out `InternalHosts` when the systems are on the internet.
- Read the keys from your secret store.
- For everything about approvals, see [AgentSample](../AgentSample/README.md).

`OPENAI_BASE_URL` and `CHAT_MODEL` work as in [RagSample](../RagSample/README.md#settings), and so does packing the same version again.
