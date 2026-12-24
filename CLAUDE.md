# ShahAgent libraries

Public .NET libraries for AI assistants. Everything here can be read by anyone: never add customer data, internal addresses, keys,
or details of a private product.

## Commands

```powershell
dotnet test                          # all libraries; the Qdrant tests need: docker compose up -d qdrant
dotnet pack -c Release -o artifacts/packages
```

The samples use the packed packages, not the projects, so they are not in the solution. Pack under a new version
(`-p:Version=0.0.0-local.1`) and run them with `-p:ShahAgentVersion=0.0.0-local.1`: NuGet keeps a cached copy of a version it knows.

## Rules

- The libraries never reference EF Core, Semantic Kernel, ASP.NET or ImageSharp, and know nothing about tenants. `ShahAgent.Rag` may use
  `ShahAgent.Documents`, and `ShahAgent.Connectors` may use `ShahAgent.Agents`. `ShahAgent.Channels` uses only .NET itself. `LibraryContractTests` checks it.
- Apps store what the libraries produce: approvals with their hash, tool ids, imported operations, MCP fingerprints,
  the ids of channel events. Never change
  these formats. `ShahAgent.Agents.Tests/StoredFormats.txt` records some of them.
- Traces never hold prompts, arguments or error messages. Errors and `ToString()` never show a credential.
- A channel accepts a webhook call only with proof from the platform, and never sends a message again when it may have arrived.
- What an app must check itself is stated in the README of the library, for example who may approve a tool call.
- Every change needs a test, and the README when callers notice it.

## Git and releases

- Work on `main`. Commit and push only when asked. Pushing makes the change public.
- A tag `v<version>` on a commit of `main` publishes all five packages to nuget.org with that version. A published version can't be
  replaced or deleted. Raise `Version` in `Directory.Build.props` in the same commit.
